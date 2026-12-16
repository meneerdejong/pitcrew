//! Coach voice selection in both the settings and the Voice Lab.
use super::{
    download::{self, Entry, Progress, CATALOGUE},
    model,
};
use crate::coach_controls::style;
use eframe::egui;
use pitcrew_services::{
    audio::{converted_piper, Speech, SUPERTONIC_NAMES},
    phrases::L,
};
use std::{collections::BTreeSet, fs, io, path::Path, sync::atomic::Ordering, thread::JoinHandle};

const COACHES: [&str; 3] = ["Jack", "Carlo", "Fred"];

fn title(tag: &str) -> String {
    if let Some(name) = tag.strip_prefix("supertonic:") {
        let key = if name.starts_with('F') {
            "ui.voice.supertonic_female"
        } else {
            "ui.voice.supertonic_male"
        };
        return L::get_args(key, &[name[1..].into()]);
    }
    if let Some(entry) = CATALOGUE.iter().find(|e| e.tag == tag) {
        return entry.name.into();
    }
    tag.trim_end_matches(".onnx").to_owned()
}

fn installed(root: &Path) -> BTreeSet<String> {
    model::folders(root)
        .iter()
        .filter_map(|dir| fs::read_dir(dir).ok())
        .flatten()
        .flatten()
        .map(|f| f.path())
        .filter(|file| file.extension().is_some_and(|ext| ext == "onnx") && converted_piper(file))
        .filter_map(|file| file.file_name()?.to_str().map(str::to_owned))
        .collect()
}

struct Download {
    entry: &'static Entry,
    lang: String,
    coach: usize,
    before: Option<String>,
    progress: Progress,
    task: JoinHandle<io::Result<()>>,
}

#[derive(Default)]
pub(super) struct Picker {
    user: Option<i32>,
    download: Option<Download>,
    status: Option<(usize, String, String)>,
}

impl Drop for Picker {
    fn drop(&mut self) {
        if let Some(job) = &self.download {
            job.progress.cancelled.store(true, Ordering::Release);
        }
    }
}

impl Picker {
    pub(super) fn for_user(user: Option<i32>) -> Self {
        Self {
            user,
            status: None,
            download: None,
        }
    }

    pub(super) fn profile(&self, root: &Path) -> std::path::PathBuf {
        crate::desktop::profile_root(root, self.user)
    }

    fn choose(
        &mut self,
        root: &Path,
        lang: &str,
        coach: usize,
        tag: Option<String>,
        speech: Option<&Speech>,
    ) {
        let status = match model::save(&self.profile(root), lang, coach, tag) {
            Ok(()) => {
                if let Some(s) = speech.filter(|_| lang == L::lang()) {
                    model::apply(s, root, &self.profile(root), lang);
                }
                L::get_args("ui.coach.voice_saved", &[COACHES[coach].into()])
            }
            Err(e) => L::get_args("ui.coach.save_error", &[e.to_string().into()]),
        };
        self.status = Some((coach, lang.into(), status));
    }

    pub(super) fn poll(&mut self, root: &Path, speech: Option<&Speech>) {
        if !self.download.as_ref().is_some_and(|d| d.task.is_finished()) {
            return;
        }
        let d = self.download.take().unwrap();
        let ok = matches!(d.task.join(), Ok(Ok(())));
        let message = if d.progress.cancelled.load(Ordering::Acquire) {
            L::get("ui.lang.install_cancelled")
        } else if !ok {
            L::get("ui.coach.download_failed")
        } else {
            // Voice Lab may have assigned another voice while this was downloading.
            if model::saved(&self.profile(root), &d.lang)[d.coach] == d.before {
                self.choose(root, &d.lang, d.coach, Some(d.entry.tag.into()), speech);
            }
            return;
        };
        self.status = Some((d.coach, d.lang, message));
    }

    pub(super) fn status(&mut self, ui: &mut egui::Ui, coach: usize, lang: &str) {
        if let Some(d) = &self.download {
            let percent = d.progress.percent.load(Ordering::Acquire);
            let line = L::get_args(
                "ui.coach.downloading_voice_progress",
                &[percent.to_string().into()],
            );
            style::text(
                ui,
                format!("{} · {} · {line}", COACHES[d.coach], d.entry.name),
                10.,
                0xcc,
            );
            ui.horizontal(|ui| {
                ui.add(
                    egui::ProgressBar::new(percent as f32 / 100.)
                        .desired_width((ui.available_width() - 100.).max(60.)),
                );
                if style::grey(ui, L::get("x.cancel"), 10., true).clicked() {
                    d.progress.cancelled.store(true, Ordering::Release);
                }
            });
        } else if let Some((i, language, msg)) = &self.status {
            if coach == *i && lang == language {
                style::text(ui, msg, 10., 0xbb);
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub(super) fn combo(
        &mut self,
        ui: &mut egui::Ui,
        root: &Path,
        lang: &str,
        i: usize,
        speech: Option<&Speech>,
        width: f32,
        downloads: bool,
    ) {
        let coach = COACHES[i];
        let current = model::saved(&self.profile(root), lang)[i].clone();
        let mut selected = current.clone();
        let mut request = None;
        let shown = current.as_deref().map(title).unwrap_or_else(|| {
            speech
                .and_then(|s| s.local_voice_tag(coach, lang))
                .map_or_else(|| coach.into(), |tag| format!("{coach} · {}", title(&tag)))
        });
        style::combo(("use-voice", coach, lang), shown, width)
            .height(340.)
            .show_ui(ui, |ui| {
                ui.selectable_value(&mut selected, None, coach);
                style::subheader(ui, "Supertonic", style::TEAL);
                for name in SUPERTONIC_NAMES {
                    let tag = format!("supertonic:{name}");
                    ui.selectable_value(&mut selected, Some(tag.clone()), title(&tag));
                }
                let mut local = installed(root);
                let mut header = false;
                for entry in CATALOGUE.iter().filter(|v| v.family == lang) {
                    let available = local.remove(entry.tag);
                    if !available && !downloads {
                        continue;
                    }
                    if !header {
                        style::subheader(ui, L::get("ui.voice.piper_header"), style::TEAL);
                        header = true;
                    }
                    if available {
                        ui.selectable_value(&mut selected, Some(entry.tag.into()), entry.name);
                    } else {
                        let enabled = self.download.is_none()
                            && std::env::var_os("PITCREW_OFFLINE").is_none();
                        let text =
                            format!("↓ {}  ·  {:.0} MB", entry.name, entry.bytes as f32 / 1e6);
                        if ui
                            .add_enabled(enabled, egui::SelectableLabel::new(false, text))
                            .on_hover_text(L::get("ui.lang.download_voice"))
                            .clicked()
                        {
                            request = Some(entry);
                            ui.close_menu();
                        }
                    }
                }
                if !local.is_empty() {
                    style::subheader(ui, L::get("ui.lang.other_installed"), style::TEAL);
                    for tag in local {
                        let text = title(&tag);
                        ui.selectable_value(&mut selected, Some(tag), text);
                    }
                }
            });
        if let Some(entry) = request {
            let dir = root.join("Voices");
            let progress = Progress::default();
            let state = progress.clone();
            let task = std::thread::spawn(move || download::fetch(&dir, entry, &state));
            self.status = None;
            self.download = Some(Download {
                entry,
                lang: lang.into(),
                coach: i,
                before: current,
                progress,
                task,
            });
        } else if selected != current {
            self.choose(root, lang, i, selected, speech);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn completion_respects_a_newer_assignment_and_the_original_language() {
        let d = tempfile::tempdir().unwrap();
        let root = d.path();
        let job = || Download {
            entry: &CATALOGUE[0],
            lang: "en".into(),
            coach: 1,
            before: None,
            progress: Progress::default(),
            task: std::thread::spawn(|| Ok(())),
        };
        let mut picker = Picker::default();
        for changed in [false, true] {
            model::save(root, "en", 1, None).unwrap();
            let pending = job();
            if changed {
                model::save(root, "en", 1, Some("supertonic:F4".into())).unwrap();
            }
            for _ in 0..100 {
                if pending.task.is_finished() {
                    break;
                }
                std::thread::sleep(std::time::Duration::from_millis(5));
            }
            picker.download = Some(pending);
            picker.poll(root, None);
            let expected = if changed {
                "supertonic:F4"
            } else {
                CATALOGUE[0].tag
            };
            assert_eq!(model::saved(root, "en")[1].as_deref(), Some(expected));
            assert_eq!(model::saved(root, "nl"), [None, None, None]);
        }
    }
}
