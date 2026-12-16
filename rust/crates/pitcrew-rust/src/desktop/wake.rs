use super::{
    hotkeys::{notes, Hotkeys},
    Snapshot, Worker, WorkerCommand,
};
use eframe::egui;
use pitcrew_services::{
    audio::{
        wake::{Listener, WakeEvent},
        Speech,
    },
    engine::stand_ins::TtsService,
    phrases::{CoachSpeech, L},
    storage::LocalTelemetryStore,
};
use std::{
    path::Path,
    sync::{mpsc, Arc, Weak},
    time::Duration,
};
const NAMES: [&str; 3] = ["Jack", "Carlo", "Fred"];
struct Capture {
    id: u64,
    coach: &'static str,
    session: i32,
    context: serde_json::Value,
    live: Weak<()>,
}
impl Capture {
    fn valid(&self, id: u64, coach: &str, session: i32) -> bool {
        self.id == id
            && self.coach == coach
            && self.session == session
            && session > 0
            && self.live.upgrade().is_some()
    }
    fn save(
        self,
        profile: &Path,
        samples: &[f32],
        heard: &str,
        reply: mpsc::Receiver<Option<(String, String)>>,
    ) -> std::io::Result<()> {
        if self.live.upgrade().is_none() {
            return Ok(());
        }
        let Some(file) = notes::wake_note(profile, &self.context, samples, heard)? else {
            return Ok(());
        };
        // An answer may be delayed by a local language model. Never hold the
        // recorder, microphone or game polling thread while waiting.
        if let Ok(Some((_, line))) = reply.recv_timeout(Duration::from_secs(60)) {
            if self.live.upgrade().is_some() {
                notes::annotate(&file, "answered", &line)?;
            }
        }
        Ok(())
    }
}

#[derive(Default)]
pub(super) struct Wake {
    enabled: bool,
    capture: Option<Capture>,
    live: Arc<()>,
    phrases: [String; 3],
    accept: [String; 3],
    session: i32,
    language: String,
    listener: Option<Listener>,
    attempted: bool,
    status: String,
}
impl Wake {
    pub fn load(store: &LocalTelemetryStore) -> Self {
        let enabled = store
            .get_coach_setting("ui_voicenote_wake_word")
            .ok()
            .flatten()
            .is_some_and(|s| s.eq_ignore_ascii_case("true"));
        let phrases = NAMES.map(|n| {
            store
                .get_coach_setting(&format!("ui_wake_phrase_{}", n.to_ascii_lowercase()))
                .ok()
                .flatten()
                .unwrap_or_default()
        });
        Self {
            enabled,
            accept: phrases.clone(),
            phrases,
            ..Default::default()
        }
    }
    fn stop(&mut self) {
        self.capture = None;
        self.live = Arc::new(());
        self.listener = None;
        self.attempted = false;
        self.session = 0;
        self.status.clear();
    }
    pub fn update(
        &mut self,
        worker: &Worker,
        s: &Snapshot,
        root: &Path,
        speech: Option<&Arc<Speech>>,
        other_microphone: bool,
        hotkeys: &Hotkeys,
        profile: &Path,
    ) {
        if !self.enabled || s.session_id <= 0 || !s.wake_driver || other_microphone {
            if self.attempted {
                self.stop();
            }
            return;
        }
        let lang = L::lang();
        if self.session != s.session_id || self.language != lang {
            self.stop();
        }
        if !self.attempted {
            self.session = s.session_id;
            self.language = lang.clone();
            self.attempted = true;
            self.status = L::get("x.loading");
            let speech = speech.cloned();
            self.listener = Some(Listener::start(
                root.to_owned(),
                lang.clone(),
                self.accept.clone(),
                move || {
                    speech
                        .as_ref()
                        .is_some_and(|tts| tts.is_busy() || tts.seconds_since_speech_ended() < 0.5)
                },
            ));
        }
        let mut failed = false;
        if let Some(listener) = &self.listener {
            for event in listener.events.try_iter() {
                match event {
                    WakeEvent::Listening => {
                        let words = NAMES
                            .into_iter()
                            .zip(&self.accept)
                            .map(|(n, p)| {
                                if p.is_empty() {
                                    format!("hey {n}")
                                } else {
                                    p.clone()
                                }
                            })
                            .collect::<Vec<_>>()
                            .join(" · ");
                        self.status =
                            L::get_args("ui.voicenote.wake_word_listening_for", &[words.into()]);
                    }
                    WakeEvent::Triggered { id, coach } => {
                        let mut context = hotkeys.note_context(s);
                        context["WokenBy"] = coach.into();
                        self.capture = Some(Capture {
                            id,
                            coach,
                            session: self.session,
                            context,
                            live: Arc::downgrade(&self.live),
                        });
                    }
                    WakeEvent::Question {
                        id,
                        coach,
                        text,
                        heard,
                        samples,
                    } => {
                        let Some(note) = self
                            .capture
                            .take()
                            .filter(|n| n.valid(id, coach, s.session_id))
                        else {
                            continue;
                        };
                        let (reply, rx) = mpsc::sync_channel(1);
                        if !text.trim().is_empty() {
                            let _ = worker.stop.send(WorkerCommand::Wake {
                                query: text,
                                language: lang.clone(),
                                session_id: self.session,
                                reply,
                            });
                        }
                        let folder = profile.to_owned();
                        let events = worker.stop.clone();
                        let live = note.live.clone();
                        std::thread::spawn(move || {
                            if let Err(e) = note.save(&folder, &samples, &heard, rx) {
                                if live.upgrade().is_some() {
                                    let _ = events.send(WorkerCommand::Notice(e.to_string()));
                                }
                            }
                        });
                    }
                    WakeEvent::Failed(message) => {
                        self.status = if message.starts_with("ui.") {
                            L::get(&message)
                        } else {
                            message
                        };
                        failed = true;
                    }
                }
            }
        }
        if failed {
            self.listener = None;
        }
    }
    /// "Hey Jack" is on (the Sound tab then shows the speech model panel too).
    pub fn enabled(&self) -> bool {
        self.enabled
    }
    /// The C# WakeWordCheck (9, #C0FFFFFF), the three phrases indented 18 (Jack, Carlo, Fred) and the teal status.
    pub fn ui(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) {
        let enabled = self.enabled;
        ui.add_space(4.);
        if ui
            .checkbox(
                &mut self.enabled,
                egui::RichText::new(L::get("ui.voicenote.wake_word"))
                    .size(9.)
                    .color(egui::Color32::from_white_alpha(0xC0)),
            )
            .on_hover_text(L::get("ui.voicenote.wake_word_hint"))
            .changed()
        {
            match store.save_coach_settings_atomically(
                &[(
                    "ui_voicenote_wake_word",
                    if self.enabled { "true" } else { "false" },
                )],
                true,
            ) {
                Ok(()) => self.stop(),
                Err(e) => {
                    self.enabled = enabled;
                    self.status = e.to_string();
                }
            }
        }
        ui.add_enabled_ui(self.enabled, |ui| {
            for (i, n) in NAMES.into_iter().enumerate() {
                ui.horizontal(|ui| {
                    ui.add_space(18.);
                    ui.add_sized(
                        [34., 16.],
                        egui::Label::new(
                            egui::RichText::new(n)
                                .size(9.)
                                .color(egui::Color32::from_white_alpha(0x80)),
                        ),
                    );
                    let edit = ui
                        .add(
                            egui::TextEdit::singleline(&mut self.phrases[i])
                                .hint_text(format!("hey {n}"))
                                .font(egui::FontId::proportional(10.))
                                .desired_width(ui.available_width())
                                .char_limit(40),
                        )
                        .on_hover_text(L::get("ui.voicenote.wake_phrase_tip"));
                    if edit.lost_focus() {
                        let mut phrase = self.phrases[i]
                            .split_whitespace()
                            .collect::<Vec<_>>()
                            .join(" ");
                        if phrase.eq_ignore_ascii_case(&format!("hey {n}")) {
                            phrase.clear();
                        }
                        self.phrases[i].clone_from(&phrase);
                        if self.accept[i] != phrase {
                            let key = format!("ui_wake_phrase_{}", n.to_ascii_lowercase());
                            match store.save_coach_settings_atomically(&[(&key, &phrase)], true) {
                                Ok(()) => {
                                    self.accept[i] = phrase;
                                    self.stop();
                                }
                                Err(e) => {
                                    self.phrases[i].clone_from(&self.accept[i]);
                                    self.status = e.to_string();
                                }
                            }
                        }
                    }
                });
            }
        });
        ui.horizontal_wrapped(|ui| {
            ui.add_space(18.);
            if !self.status.is_empty() {
                ui.label(
                    egui::RichText::new(&self.status)
                        .size(9.)
                        .color(egui::Color32::from_rgb(0x4E, 0xCD, 0xC4)),
                );
            }
            if self.attempted
                && self.listener.is_none()
                && ui.small_button(L::get("x.refresh")).clicked()
            {
                self.stop();
            }
        });
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn wake_keeps_only_the_triggered_drivers_audio_and_pairs_the_answer_with_that_call() {
        let temp = tempfile::tempdir().unwrap();
        let mut wake = Wake::default();
        let capture = |live: &Arc<()>| Capture {
            id: 9,
            coach: "Carlo",
            session: 22,
            live: Arc::downgrade(live),
            context: serde_json::json!({"WokenBy":"Carlo","Lap":7,"At":"2026-10-22T18:00:00Z"}),
        };
        let cancelled = capture(&wake.live);
        assert!(cancelled.valid(9, "Carlo", 22));
        assert!(!cancelled.valid(9, "Jack", 22));
        assert!(!cancelled.valid(8, "Carlo", 22));
        assert!(!cancelled.valid(9, "Carlo", 23));
        wake.stop();
        assert!(!cancelled.valid(9, "Carlo", 22));
        let (_, rx) = mpsc::sync_channel(1);
        cancelled
            .save(temp.path(), &[0.4; 16000], "fuel", rx)
            .unwrap();
        assert!(!temp.path().join("VoiceNotes").exists());
        let note = capture(&wake.live);
        let (tx, rx) = mpsc::sync_channel(1);
        tx.send(Some(("Carlo".into(), "Three laps".into())))
            .unwrap();
        note.save(temp.path(), &[0.4; 16000], "hey Carlo, fuel?", rx)
            .unwrap();
        let folder = temp.path().join("VoiceNotes");
        let file = std::fs::read_dir(folder)
            .unwrap()
            .filter_map(Result::ok)
            .map(|p| p.path())
            .find(|p| p.extension().is_some_and(|ext| ext == "wav"))
            .unwrap();
        assert_eq!(hound::WavReader::open(&file).unwrap().duration(), 16000);
        let meta: serde_json::Value =
            serde_json::from_slice(&std::fs::read(file.with_extension("json")).unwrap()).unwrap();
        assert_eq!(meta["context"]["WokenBy"], "Carlo");
        assert_eq!(meta["context"]["Lap"], 7);
        assert_eq!(meta["heard"], "hey Carlo, fuel?");
        assert_eq!(meta["answered"], "Three laps");
    }
    #[test]
    fn profile_switch_restores_only_that_drivers_microphone_preferences() {
        let a = tempfile::tempdir().unwrap();
        let b = tempfile::tempdir().unwrap();
        let data = |p: &Path| {
            let s = LocalTelemetryStore::new();
            assert!(s.initialize(p.to_str()));
            s
        };
        let first = data(a.path());
        let second = data(b.path());
        first
            .save_coach_settings_atomically(
                &[
                    ("ui_voicenote_wake_word", "true"),
                    ("ui_wake_phrase_jack", "radio Jack"),
                ],
                true,
            )
            .unwrap();
        let enabled = Wake::load(&first);
        assert!(enabled.enabled);
        assert_eq!(enabled.accept[0], "radio Jack");
        assert!(enabled.listener.is_none());
        let other = Wake::load(&second);
        assert!(!other.enabled);
        assert!(other.accept.iter().all(String::is_empty));
        assert!(other.listener.is_none());
        let resumed = Wake::load(&first);
        assert!(resumed.enabled);
        assert_eq!(resumed.session, 0);
        assert!(!resumed.attempted);
    }
}
