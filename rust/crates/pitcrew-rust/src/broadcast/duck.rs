use eframe::egui;
use pitcrew_services::phrases::L;
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, HashSet},
    ffi::{c_char, c_void, CStr},
    fs, io,
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    thread,
    time::Duration,
};

#[derive(Clone, Copy, Serialize, Deserialize)]
struct Options {
    on: bool,
    depth: u8,
}
impl Default for Options {
    fn default() -> Self {
        Self {
            on: false,
            depth: 50,
        }
    }
}
#[derive(Clone, Serialize, Deserialize)]
struct Held {
    own: Vec<f32>,
    applied: Vec<f32>,
}
type Ledger = BTreeMap<String, Held>;
fn equal(a: &[f32], b: &[f32]) -> bool {
    a.len() == b.len() && a.iter().zip(b).all(|(a, b)| (a - b).abs() < 0.001)
}
use crate::game_window::game_process;
fn save(path: &Path, state: &Ledger) -> io::Result<()> {
    if state.is_empty() {
        match fs::remove_file(path) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(()),
            Err(e) => Err(e),
        }
    } else {
        crate::resources::save_setting(
            path.parent().unwrap(),
            "game_volume.json",
            &serde_json::to_string(state)?,
        )
    }
}
#[cfg(target_os = "linux")]
fn wine_audio_owner(game: &str, pid: u32) -> bool {
    use std::io::Read;
    if game.is_empty() || pid == 0 {
        return false;
    }
    // Wine can report a loader as the audio client. Inspect only the owning process.
    let Ok(file) = fs::File::open(format!("/proc/{pid}/cmdline")) else {
        return false;
    };
    let mut args = Vec::new();
    if file.take(4096).read_to_end(&mut args).is_err() {
        return false;
    }
    args.split(|b| *b == 0).next().is_some_and(|first| game_process(game, &String::from_utf8_lossy(first)))
}

struct Scan<'a> {
    path: &'a Path,
    ledger: &'a mut Ledger,
    game: &'a str,
    factor: f32,
    seen: HashSet<String>,
    restored: Vec<String>,
    err: Option<io::Error>,
}
impl Scan<'_> {
    fn decide(&mut self, key: &str, name: &str, pid: u32, current: &[f32]) -> Option<Vec<f32>> {
        if current.is_empty()
            || current.len() > 32
            || current.iter().any(|v| !v.is_finite() || *v < 0.)
        {
            return None;
        }
        let matched = game_process(self.game, name);
        #[cfg(target_os = "linux")]
        let matched = matched || wine_audio_owner(self.game, pid);
        #[cfg(not(target_os = "linux"))]
        let _ = pid;
        self.seen.insert(key.into());
        let old = self.ledger.get(key).cloned();
        if self.factor >= 1. || !matched {
            if let Some(h) = old {
                self.restored.push(key.into());
                // A manual mixer edit after the crash or during ducking belongs to the driver.
                if equal(&h.applied, current) && !equal(&h.own, current) {
                    return Some(h.own);
                }
            }
            return None;
        }
        let own = old
            .filter(|h| equal(&h.applied, current))
            .map_or_else(|| current.to_vec(), |h| h.own);
        let target: Vec<_> = own.iter().map(|v| v * self.factor).collect();
        if equal(&target, current) {
            return None;
        }
        let previous = self.ledger.insert(
            key.to_owned(),
            Held {
                own,
                applied: target.clone(),
            },
        );
        if let Err(e) = save(self.path, self.ledger) {
            if let Some(h) = previous {
                self.ledger.insert(key.into(), h);
            } else {
                self.ledger.remove(key);
            }
            self.err = Some(e);
            return None;
        }
        Some(target)
    }
}
#[cfg(any(windows, target_os = "linux"))]
unsafe extern "C" {
    fn pitcrew_mix_sessions(
        decide: extern "C" fn(
            *mut c_void,
            *const c_char,
            *const c_char,
            u32,
            *const f32,
            u32,
            *mut f32,
        ) -> i32,
        data: *mut c_void,
    ) -> i32;
}
extern "C" fn callback(
    data: *mut c_void,
    id: *const c_char,
    name: *const c_char,
    pid: u32,
    current: *const f32,
    n: u32,
    out: *mut f32,
) -> i32 {
    if data.is_null()
        || id.is_null()
        || name.is_null()
        || out.is_null()
        || current.is_null()
        || !(1..=32).contains(&n)
    {
        return 0;
    }
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
        let scan = &mut *data.cast::<Scan<'_>>();
        let key = CStr::from_ptr(id).to_string_lossy();
        let binary = CStr::from_ptr(name).to_string_lossy();
        if let Some(v) = scan.decide(
            &key,
            &binary,
            pid,
            std::slice::from_raw_parts(current, n as usize),
        ) {
            std::ptr::copy_nonoverlapping(v.as_ptr(), out, n as usize);
            1
        } else {
            0
        }
    }))
    .unwrap_or(0)
}
fn scan(path: &Path, ledger: &mut Ledger, game: &str, factor: f32) {
    let mut scan = Scan {
        path,
        ledger,
        game,
        factor,
        seen: Default::default(),
        restored: Vec::new(),
        err: None,
    };
    #[cfg(any(windows, target_os = "linux"))]
    let ok = unsafe { pitcrew_mix_sessions(callback, (&mut scan as *mut Scan<'_>).cast()) != 0 };
    #[cfg(not(any(windows, target_os = "linux")))]
    let ok = false;
    if ok && scan.err.is_none() {
        let n = scan.ledger.len();
        for key in scan.restored {
            scan.ledger.remove(&key);
        }
        scan.ledger.retain(|key, _| scan.seen.contains(key));
        if n != scan.ledger.len() {
            let _ = save(path, scan.ledger);
        }
    }
}
pub struct Ducker {
    options: Options,
    control: Arc<Mutex<(Options, String)>>,
    end: Arc<AtomicBool>,
    worker: Option<thread::JoinHandle<()>>,
    path: PathBuf,
}
impl Ducker {
    pub fn new(root: &Path) -> Self {
        let mut o: Options = fs::read(root.join("game-duck.json"))
            .ok()
            .and_then(|b| serde_json::from_slice(&b).ok())
            .unwrap_or_default();
        o.depth = o.depth.clamp(20, 90);
        Self {
            options: o,
            control: Arc::new(Mutex::new((o, String::new()))),
            end: Default::default(),
            worker: None,
            path: root.join("game_volume.json"),
        }
    }
    /// The Sound tab's "Game sound lower while a coach speaks" (C# DuckGameCheck) and the depth slider under it,
    /// indented 20, with "-50%" beside it.
    pub fn ui(&mut self, ui: &mut egui::Ui) {
        let enabled = ui
            .checkbox(
                &mut self.options.on,
                egui::RichText::new(L::get("x.duck_game")).size(11.).color(egui::Color32::WHITE),
            )
            .on_hover_text(L::get(if cfg!(windows) {
                "x.duck_game_tip"
            } else {
                "ui.linux.duck_game_tip"
            }))
            .changed();
        let depth = ui
            .horizontal(|ui| {
                ui.add_space(20.);
                ui.spacing_mut().slider_width = (ui.available_width() - 44.).max(40.);
                let moved = ui
                    .add_enabled(
                        self.options.on,
                        egui::Slider::new(&mut self.options.depth, 20..=90)
                            .show_value(false)
                            .trailing_fill(true),
                    )
                    .on_hover_text(L::get("x.duck_depth_tip"))
                    .changed();
                ui.label(
                    egui::RichText::new(format!("-{}%", self.options.depth))
                        .size(9.)
                        .color(egui::Color32::from_white_alpha(0x80)),
                );
                moved
            })
            .inner;
        if enabled || depth {
            if let Err(e) = crate::resources::save_setting(
                self.path.parent().unwrap(),
                "game-duck.json",
                &serde_json::to_string(&self.options).unwrap(),
            ) {
                ui.label(e.to_string());
            }
        }
    }
    pub fn update(&mut self, game: Option<&str>) {
        *self.control.lock().unwrap() = (self.options, game.unwrap_or("").into());
        if self.worker.is_some() || (!self.options.on && !self.path.is_file()) {
            return;
        }
        let path = self.path.clone();
        let ctl = self.control.clone();
        let quit = self.end.clone();
        self.worker = Some(thread::spawn(move || {
            let mut ledger: Ledger = fs::read(&path)
                .ok()
                .and_then(|b| serde_json::from_slice(&b).ok())
                .unwrap_or_default();
            let mut amount = 0f32;
            let mut last_scan = std::time::Instant::now() - Duration::from_secs(3);
            while !quit.load(Ordering::Acquire) {
                let (o, game) = ctl.lock().unwrap().clone();
                let target =
                    if o.on && !game.is_empty() && pitcrew_services::audio::game_duck_audible() {
                        f32::from(o.depth) / 100.
                    } else {
                        0.
                    };
                let old = amount;
                amount += (target - amount).clamp(-0.15, 0.25);
                if (old != amount
                    || (!ledger.is_empty() || amount > 0.)
                        && last_scan.elapsed() > Duration::from_secs(2))
                    && (!ledger.is_empty() || amount > 0.)
                {
                    scan(&path, &mut ledger, &game, 1. - amount);
                    last_scan = std::time::Instant::now();
                }
                thread::sleep(Duration::from_millis(70));
            }
            if !ledger.is_empty() {
                scan(&path, &mut ledger, "", 1.);
            }
        }));
    }
}
impl Drop for Ducker {
    fn drop(&mut self) {
        self.end.store(true, Ordering::Release);
        if let Some(w) = self.worker.take() {
            let _ = w.join();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_matching_game_is_ducked_and_crash_recovery_preserves_edits() {
        let d = tempfile::tempdir().unwrap();
        let path = d.path().join("game_volume.json");
        let mut state = Ledger::new();
        let decision = |state: &mut Ledger, process: &str, current: &[f32], factor| {
            Scan {
                path: &path,
                ledger: state,
                game: "Automobilista 2",
                factor,
                seen: Default::default(),
                restored: Vec::new(),
                err: None,
            }
            .decide("test:31", process, 0, current)
        };
        assert!(decision(&mut state, "Music Player", &[0.8, 0.6], 0.5).is_none());
        assert_eq!(
            decision(&mut state, r"C:\Games\AMS2AVX.exe", &[0.8, 0.6], 0.5),
            Some(vec![0.4, 0.3])
        );
        let mut recovered: Ledger = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        assert_eq!(
            decision(&mut recovered, "AMS2AVX.exe", &[0.4, 0.3], 1.),
            Some(vec![0.8, 0.6])
        );
        assert!(decision(&mut recovered, "AMS2AVX.exe", &[0.7, 0.6], 1.).is_none());
        assert!(game_process("Assetto Corsa Rally", "acr.exe"));
        assert!(!game_process("Automobilista 2", "AMS2AVX-helper.exe"));
    }
    #[test]
    fn disabled_ducker_does_not_open_a_mixer() {
        let d = tempfile::tempdir().unwrap();
        let mut mix = Ducker::new(d.path());
        mix.update(Some("Automobilista 2"));
        assert!(mix.worker.is_none());
        assert_eq!(fs::read_dir(d.path()).unwrap().count(), 0);
    }
}
