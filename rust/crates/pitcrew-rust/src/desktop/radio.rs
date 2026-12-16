//! Route a driver's own question to the coach that owns the active recording, and the speech model it needs (the
//! Sound tab's TalkBackModelPanel and the text field in MainWindow.Radio.cs).
use super::{Worker, WorkerCommand};
use crate::coach_controls::style;
use eframe::egui;
use pitcrew_services::{audio::TalkButton, phrases::L};
use std::{path::Path, sync::mpsc};

type Answer = mpsc::Receiver<Option<(String, String)>>;

#[derive(Default)]
pub(super) struct Radio {
    session_id: i32,
    button: TalkButton,
    model: Option<(String, bool)>,
    draft: String,
    reply: Option<Answer>,
    line: Option<(String, String)>,
    status: Option<&'static str>,
}

impl Radio {
    pub(super) fn microphone_busy(&self) -> bool {
        self.button.is_recording() || (self.button.busy() && self.button.download_progress().is_none())
    }
    /// Both input methods go to the current recording worker. A typed question
    /// does not use a microphone route, create a voice note or start recognition.
    fn request(&mut self, commands: &mpsc::Sender<WorkerCommand>, id: i32, question: String) -> Option<Answer> {
        if question.trim().is_empty() {
            return None;
        }
        let (reply, recv) = mpsc::sync_channel(1);
        let cmd = WorkerCommand::Talk { query: question, language: L::lang(), session_id: id, reply };
        if commands.send(cmd).is_err() {
            self.status = Some("ui.bet.no_answer");
            return None;
        }
        if self.session_id != id {
            self.draft.clear();
            self.session_id = id;
        }
        self.line = None;
        self.status = None;
        Some(recv)
    }

    pub(super) fn ask_from_key(&mut self, worker: &Worker, id: i32, question: String, note: Option<std::path::PathBuf>) {
        if let Some(recv) = self.request(&worker.stop, id, question) {
            // The coach can answer with the Settings page closed. Record that answer
            // beside the original WAV even when there is no UI polling the receiver.
            let (send_line, line) = mpsc::sync_channel(1);
            std::thread::spawn(move || {
                let result = recv.recv_timeout(std::time::Duration::from_secs(60)).ok().flatten();
                if let (Some(path), Some((_, answer))) = (note.as_ref(), result.as_ref()) {
                    let _ = super::hotkeys::notes::annotate(path, "answered", answer);
                } else if result.is_none() {
                    super::hotkeys::notes::beep(false);
                }
                let _ = send_line.send(result);
            });
            self.reply = Some(line);
        }
    }
    pub(super) fn hidden(&mut self) {
        if self.button.busy() && self.button.download_progress().is_none() {
            self.button.cancel();
            let _ = self.button.poll();
        }
    }
    /// Keep up with the session, the answer to a spoken or typed question, and the model download.
    fn poll(&mut self, session_id: i32, root: &Path) {
        if self.session_id != session_id {
            self.hidden();
            self.session_id = session_id;
            self.draft.clear();
            self.reply = None;
            self.line = None;
            self.status = None;
        }
        if let Some(rx) = &self.reply {
            match rx.try_recv() {
                Ok(Some(line)) => {
                    self.line = Some(line);
                    self.reply = None;
                }
                Ok(None) | Err(mpsc::TryRecvError::Disconnected) => {
                    self.status = Some("ui.bet.no_answer");
                    self.reply = None;
                }
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        let downloading = self.button.download_progress().is_some();
        if let Some(Err(key)) = self.button.poll() {
            self.status = Some(key);
        }
        let language = L::lang();
        if self.model.as_ref().is_none_or(|(lang, _)| lang != &language) || (downloading && self.button.download_progress().is_none()) {
            self.model = Some((language.clone(), TalkButton::installed(root, &language)));
        }
    }
    fn text_id(&self, ui: &egui::Ui) -> egui::Id {
        // Keep egui's undo history in the profile and session that wrote it.
        ui.make_persistent_id(("radio_text", self.session_id))
    }

    fn text_ui(&mut self, ui: &mut egui::Ui, commands: Option<&mpsc::Sender<WorkerCommand>>) {
        ui.add_space(4.);
        style::subheader(ui, format!("{} · {}", L::get("ui.talk_route.coaches"), L::get("x.text")), style::TEAL);
        let id = self.text_id(ui);
        ui.horizontal_wrapped(|ui| {
            let send = L::get("x.send");
            let width = ui.painter().layout_no_wrap(send.clone(), egui::FontId::proportional(9.), egui::Color32::WHITE).size().x;
            let edit = ui.add(egui::TextEdit::singleline(&mut self.draft)
                .id(id)
                .desired_width((ui.available_width() - width - 36.).max(80.)));
            let enter = edit.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
            let ready = commands.filter(|_| self.reply.is_none() && !self.draft.trim().is_empty());
            let clicked = style::button(ui, send, style::RED, egui::Color32::WHITE, 9., ready.is_some()).clicked();
            if let Some(commands) = ready.filter(|_| clicked || enter) {
                if let Some(answer) = self.request(commands, self.session_id, self.draft.trim().to_owned()) {
                    self.reply = Some(answer);
                    self.draft.clear();
                }
            }
        });
    }

    /// The speech model controls are optional. The radio text field is always
    /// available, even when the selected push-to-talk destination is a room.
    pub(super) fn ui(
        &mut self,
        ui: &mut egui::Ui,
        session_id: i32,
        root: &Path,
        show_model: bool,
        commands: Option<&mpsc::Sender<WorkerCommand>>,
    ) {
        self.poll(session_id, root);
        let language = L::lang();
        let installed = self.model.as_ref().is_some_and(|(_, yes)| *yes);
        let mb = TalkButton::model_size_mb(&language);
        if show_model {
            if let Some(progress) = self.button.download_progress() {
                ui.horizontal_wrapped(|ui| {
                    style::text(ui, L::get_args("ui.talkback.downloading", &[i32::from(progress).into()]), 9., 0x80);
                    if style::grey(ui, L::get("x.cancel"), 9., true).clicked() {
                        self.button.cancel();
                    }
                });
                ui.ctx().request_repaint_after(std::time::Duration::from_millis(200));
            } else if !installed {
                if style::grey(ui, L::get_args("ui.talkback.download", &[mb.into()]), 9., true).clicked() {
                    self.button.download(root, &language);
                }
            } else {
                style::text(ui, L::get_args("ui.talkback.installed", &[mb.into()]), 9., 0x80);
            }
            ui.add_space(4.);
        }
        self.text_ui(ui, commands);
        if self.reply.is_some() {
            ui.horizontal_wrapped(|ui| {
                ui.spinner();
                style::text(ui, L::get("x.waiting_for_coaching"), 9., 0x80);
            });
            ui.ctx().request_repaint_after(std::time::Duration::from_millis(100));
        }
        if let Some((voice, line)) = &self.line {
            style::colored(ui, format!("{voice}: {line}"), 9., style::TEAL);
        }
        if let Some(key) = self.status {
            style::text(ui, L::get(key), 9., 0x80);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_core::models::{GameState, RaceState, SessionState, TelemetryData};
    use pitcrew_services::storage::LocalTelemetryStore;

    fn enter(ctx: &egui::Context, radio: &mut Radio, commands: Option<&mpsc::Sender<WorkerCommand>>, text: &str) {
        // The text field must already own the focus at the start of the Enter frame.
        let _ = ctx.run(egui::RawInput::default(), |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| {
                let id = radio.text_id(ui);
                ui.memory_mut(|m| m.request_focus(id));
                radio.text_ui(ui, commands);
            });
        });
        let mut input = egui::RawInput::default();
        input.events.push(egui::Event::Text(text.into()));
        for pressed in [true, false] {
            input.events.push(egui::Event::Key {
                key: egui::Key::Enter, physical_key: None, pressed, repeat: false, modifiers: Default::default(),
            });
        }
        let _ = ctx.run(input, |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| {
                radio.text_ui(ui, commands);
            });
        });
    }

    #[test]
    fn typed_fuel_question_reaches_carlo_without_a_speech_model_or_voice_note() {
        let root = tempfile::tempdir().unwrap();
        let store = std::sync::Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(root.path().to_str()));
        let responses = crate::resources::initialize_text(root.path()).unwrap();
        let mut drive = crate::drive::Drive::new("Automobilista 2", &store, responses);
        drive.tick(&TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            track_name: "Fixture".into(), car_name: "Fixture GT".into(),
            track_length: 2000., current_lap: 2, speed: 30., fuel_level: 0.6, fuel_capacity: 100.,
            ..Default::default()
        });
        let (tx, rx) = mpsc::channel();
        let mut radio = Radio::default();
        radio.poll(drive.session_id(), root.path());
        let ctx = egui::Context::default();
        enter(&ctx, &mut radio, Some(&tx), " Carlo, how much fuel do I have left? ");
        let WorkerCommand::Talk { query, language, session_id, reply } = rx.try_recv().unwrap() else { panic!("expected Talk") };
        assert_eq!(session_id, drive.session_id());
        assert_eq!(query, "Carlo, how much fuel do I have left?");
        assert_eq!(language, L::lang());
        assert!(radio.draft.is_empty());
        enter(&ctx, &mut radio, Some(&tx), "Carlo, repeat that");
        assert!(rx.try_recv().is_err(), "wait for the previous reply");
        reply.send(drive.driver_request(&query, &language)).unwrap();
        radio.poll(session_id, root.path());
        let (name, answer) = radio.line.as_ref().unwrap();
        assert_eq!(name, "Carlo");
        assert!(!answer.is_empty());
        assert!(!radio.microphone_busy());
        assert!(!root.path().join("VoiceNotes").exists());
    }

    #[test]
    fn empty_drafts_and_profile_changes_do_not_send_or_leak_replies() {
        crate::resources::initialize_tool_language("en");
        let root = tempfile::tempdir().unwrap();
        let (tx, rx) = mpsc::channel();
        let mut radio = Radio::default();
        let ctx = egui::Context::default();
        enter(&ctx, &mut radio, Some(&tx), "   ");
        enter(&ctx, &mut radio, None, "Jack, quiet");
        assert!(rx.try_recv().is_err());
        radio.poll(7, root.path());
        assert!(radio.draft.is_empty());
        enter(&ctx, &mut radio, Some(&tx), "Jack, quiet");
        let WorkerCommand::Talk { reply, .. } = rx.try_recv().unwrap() else { panic!("expected Talk") };
        radio.poll(8, root.path());
        assert!(reply.send(Some(("Jack".into(), "Old reply".into()))).is_err());
        assert!(radio.line.is_none() && radio.reply.is_none());
    }
}
