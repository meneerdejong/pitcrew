//! SteamVR's audio preferences are read only while the overlay is connected.
//! Route only PitCrew streams and never change the OS or stored defaults.
use crate::account::look;
use eframe::egui;
use pitcrew_core::install::steam_library;
use pitcrew_services::{
    audio::routing::{self, Endpoint, Headset},
    phrases::L,
};
use serde_json::Value;
use std::{
    io::Read,
    path::{Path, PathBuf},
    thread::JoinHandle,
    time::{Duration, Instant},
};

fn json(path: &Path) -> Option<Value> {
    let file = std::fs::File::open(path).ok()?;
    if !file.metadata().ok()?.is_file() {
        return None;
    }
    let mut bytes = Vec::new();
    file.take(2 * 1024 * 1024).read_to_end(&mut bytes).ok()?;
    serde_json::from_slice(bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes)).ok()
}
fn config() -> Option<Value> {
    let env = |name: &str| {
        std::env::var_os(name)
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
    };
    let base = if cfg!(windows) {
        env("LOCALAPPDATA")
    } else {
        env("XDG_CONFIG_HOME").or_else(|| env("HOME").map(|dir| dir.join(".config")))
    };
    let registry =
        env("VR_PATHREG_OVERRIDE").or_else(|| base.map(|p| p.join("openvr/openvrpaths.vrpath")));
    let dirs = registry.and_then(|path| json(&path)).unwrap_or_default();
    env("VR_CONFIG_PATH")
        .into_iter()
        .chain(
            dirs["config"]
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(Value::as_str)
                .map(PathBuf::from),
        )
        .chain(
            steam_library::install_paths()
                .into_iter()
                .map(|dir| dir.join("config")),
        )
        .filter(|dir| dir.is_absolute())
        .find_map(|dir| json(&dir.join("steamvr.vrsettings")))
}

#[derive(Default)]
struct Preferences {
    speaker: Option<String>,
    mic: Option<String>,
}
impl Preferences {
    fn read(settings: &Value) -> Self {
        let value = |key: &str| {
            settings["audio"][key]
                .as_str()
                .map(str::trim)
                .filter(|v| !v.is_empty() && v.len() <= 1024)
                .map(str::to_owned)
        };
        Self {
            speaker: value("onPlaybackDevice"),
            mic: value("onRecordDevice"),
        }
    }
    fn resolve(&self, inputs: &[Endpoint], outputs: &[Endpoint]) -> Headset {
        Headset {
            microphone: resolve(self.mic.as_deref(), inputs),
            speaker: resolve(self.speaker.as_deref(), outputs),
        }
    }
}

fn resolve(request: Option<&str>, devices: &[Endpoint]) -> Option<Endpoint> {
    let request = request?;
    let mut matching = devices.iter().filter(|d| {
        d.id.eq_ignore_ascii_case(request)
            || d.id
                .split_once(':')
                .is_some_and(|(_, id)| id.eq_ignore_ascii_case(request))
            || d.name.trim().eq_ignore_ascii_case(request)
    });
    let device = matching.next()?;
    matching.next().is_none().then(|| device.clone())
}

#[derive(Default)]
pub(super) struct Audio {
    prefs: Preferences,
    routed: Headset,
    mode: Option<bool>,
    probe: Option<JoinHandle<(Preferences, Headset)>>,
    last: Option<Instant>,
}
impl Audio {
    fn route(&mut self, headset: Headset) {
        if self.routed != headset {
            routing::set_headset(headset.clone());
            self.routed = headset;
        }
    }
    pub(super) fn update(&mut self, connected: bool, auto: bool) {
        let mode = connected.then_some(auto);
        if self.mode != mode {
            self.mode = mode;
            self.last = None;
            self.prefs = Preferences::default();
            self.route(Headset::default());
        }
        // Keep at most one probe alive. A mode change discards any late result.
        if self.probe.as_ref().is_some_and(JoinHandle::is_finished) {
            let result = self.probe.take().unwrap().join();
            if self.last.is_some() {
                let (prefs, headset) = result.unwrap_or_default();
                self.prefs = prefs;
                self.route(headset);
            }
        }
        if !connected
            || self.probe.is_some()
            || self
                .last
                .is_some_and(|start| start.elapsed() < Duration::from_secs(15))
        {
            return;
        }
        self.last = Some(Instant::now());
        self.probe = Some(std::thread::spawn(move || {
            let prefs = Preferences::read(&config().unwrap_or_default());
            let headset = if auto && (prefs.mic.is_some() || prefs.speaker.is_some()) {
                routing::devices()
                    .map(|(i, o)| prefs.resolve(&i, &o))
                    .unwrap_or_default()
            } else {
                Headset::default()
            };
            (prefs, headset)
        }));
    }

    pub(super) fn ui(&self, ui: &mut egui::Ui, auto: &mut bool) {
        look::rule(ui, 12., 12.);
        look::header(ui, L::get("x.headset_audio"), look::RED);
        ui.checkbox(
            auto,
            egui::RichText::new(L::get("x.switch_audio_to_headset_automatically"))
                .size(11.)
                .color(egui::Color32::WHITE),
        );
        for (key, missing, pref, device) in [
            (
                "ui.vr.speaker",
                "ui.vr.speaker_none",
                &self.prefs.speaker,
                &self.routed.speaker,
            ),
            (
                "ui.vr.microphone",
                "ui.vr.microphone_none",
                &self.prefs.mic,
                &self.routed.microphone,
            ),
        ] {
            let value = if *auto {
                device.as_ref().map(|p| &p.name)
            } else {
                pref.as_ref()
            };
            let text = value.map_or_else(
                || L::get(missing),
                |v| L::get_args(key, &[v.clone().into()]),
            );
            look::text(ui, text, 10., 0xcc);
        }
    }
}
impl Drop for Audio {
    fn drop(&mut self) {
        self.route(Headset::default());
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_headset_preference_per_direction_only() {
        let path = tempfile::tempdir().unwrap();
        let file = path.path().join("steamvr.vrsettings");
        std::fs::write(
            &file,
            r#"{"audio":{"onPlaybackDevice":"{0.0.0}.{AA}","onRecordDevice":" Headset Mic "}}"#,
        )
        .unwrap();
        let prefs = Preferences::read(&json(&file).unwrap());
        let speaker = Endpoint {
            id: "wasapi:{0.0.0}.{aa}".into(),
            name: "Index".into(),
        };
        let mic = Endpoint {
            id: "8:mic".into(),
            name: "HEADSET MIC".into(),
        };
        let headset = prefs.resolve(std::slice::from_ref(&mic), std::slice::from_ref(&speaker));
        assert_eq!(headset.microphone, Some(mic.clone()));
        assert_eq!(headset.speaker, Some(speaker.clone()));
        assert_eq!(
            prefs.resolve(&[mic.clone(), mic.clone()], &[]),
            Headset::default()
        );
        assert_eq!(prefs.resolve(&[speaker], &[mic]), Headset::default());
    }

    #[test]
    fn a_late_result_cannot_route_audio_after_disconnect() {
        let mut audio = Audio {
            mode: Some(true),
            last: Some(Instant::now()),
            probe: Some(std::thread::spawn(|| {
                (
                    Preferences::default(),
                    Headset {
                        speaker: Some(Endpoint::default()),
                        microphone: None,
                    },
                )
            })),
            prefs: Preferences::default(),
            routed: Headset::default(),
        };
        audio.update(false, true);
        for _ in 0..100 {
            audio.update(false, true);
            if audio.probe.is_none() {
                break;
            }
            std::thread::sleep(Duration::from_millis(5));
        }
        assert!(audio.probe.is_none());
        assert_eq!(audio.routed, Headset::default());
    }
}
