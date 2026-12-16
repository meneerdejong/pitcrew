//! VoiceLabWindow's room check and recording step. Only a take for the active
//! project can reach the WAV writer. Closing a tab drops its receiver.
use super::{
    fmt,
    sound::{room_noise, Capture},
    t, Project, Recording, Take, VoiceLab,
};
use eframe::egui::{self, Key};
use pitcrew_services::{
    audio::routing::{self, Endpoint},
    phrases::L,
};
use std::{
    fs, io,
    path::Path,
    time::{Duration, Instant},
};

pub(super) const MIN_TAKES: usize = 300;
const MILESTONES: [usize; 5] = [50, 150, MIN_TAKES, 600, 900];

pub(super) fn auto_stop(folder: &Path) -> bool {
    !folder.join("autostop.off").is_file()
}
fn set_auto_stop(folder: &Path, enabled: bool) -> io::Result<()> {
    let flag = folder.join("autostop.off");
    if enabled {
        match fs::remove_file(flag) {
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(()),
            result => result,
        }
    } else {
        super::dataset::atomic(&flag, b"")
    }
}

fn progress(ui: &mut egui::Ui, p: &Project) {
    let count = p.recorded.len();
    let total = p.lines.len();
    let mut coaches = [("Fred", 0, 0), ("Jack", 0, 0), ("Carlo", 0, 0)];
    let mut words = 0;
    for line in &p.lines {
        let done = p.recorded.contains(&line.id);
        if !done {
            words += line.text.split_whitespace().count();
        }
        if let Some((_, kept, all)) = coaches.iter_mut().find(|c| c.0 == line.coach) {
            *kept += usize::from(done);
            *all += 1;
        }
    }
    let minutes = (words as f64 / 150.).round_ties_even() as usize;
    ui.label(fmt(
        "record_count",
        &[count.to_string(), total.to_string(), minutes.to_string()],
    ));
    ui.add(
        egui::ProgressBar::new(count as f32 / total.max(1) as f32)
            .fill(crate::coach_controls::style::TEAL),
    );
    ui.label(if count >= total {
        t("milestone_all")
    } else if count >= MIN_TAKES {
        fmt("milestone_can_train", &[(total - count).to_string()])
    } else {
        let next = MILESTONES
            .into_iter()
            .find(|n| *n > count)
            .unwrap_or(total)
            .min(total);
        fmt(
            "milestone_next",
            &[next.to_string(), (next - count).to_string()],
        )
    });
    ui.horizontal_wrapped(|ui| {
        for (coach, kept, all) in coaches {
            ui.weak(format!("{coach} {kept}/{all}"));
        }
    });
}

/// The lab remembers its own microphone while the app runs. No change is
/// written to the profile or sent to the live voice chat.
#[derive(Default)]
pub(super) struct Microphones {
    selected: Option<Endpoint>,
    inputs: Vec<Endpoint>,
    searching: Option<std::thread::JoinHandle<Result<Vec<Endpoint>, String>>>,
    error: Option<String>,
}
impl Microphones {
    pub(super) fn refresh(&mut self) {
        if self.searching.is_none() {
            self.searching = Some(std::thread::spawn(|| {
                routing::devices().map(|(inputs, _)| inputs)
            }));
        }
    }
    fn ui(&mut self, ui: &mut egui::Ui, idle: bool) {
        if self.searching.as_ref().is_some_and(|job| job.is_finished()) {
            let result = self
                .searching
                .take()
                .unwrap()
                .join()
                .unwrap_or_else(|_| Err(L::get("ui.sound.stalled")));
            match result {
                Ok(inputs) => {
                    self.inputs = inputs;
                    self.error = None;
                }
                Err(error) => self.error = Some(error),
            }
        }
        let default = format!("{} · {}", L::get("x.sound"), L::get("x.microphone"));
        let selected = self
            .selected
            .as_ref()
            .map(|e| e.name.clone())
            .unwrap_or_else(|| default.clone());
        ui.add_enabled_ui(idle, |ui| {
            ui.horizontal_wrapped(|ui| {
                egui::ComboBox::from_id_salt("voice-lab-input")
                    .selected_text(selected)
                    .width(ui.available_width().min(300.))
                    .show_ui(ui, |ui| {
                        ui.selectable_value(&mut self.selected, None, &default);
                        for input in &self.inputs {
                            ui.push_id(&input.id, |ui| {
                                ui.selectable_value(
                                    &mut self.selected,
                                    Some(input.clone()),
                                    &input.name,
                                );
                            });
                        }
                    });
                if self.searching.is_some() {
                    ui.spinner();
                    ui.ctx().request_repaint_after(Duration::from_millis(100));
                } else if ui.button(L::get("x.refresh")).clicked() {
                    self.refresh();
                }
            });
        });
        if let Some(error) = &self.error {
            ui.weak(error);
        } else if self.searching.is_none() {
            if self
                .selected
                .as_ref()
                .is_some_and(|e| !self.inputs.iter().any(|d| d.id == e.id))
            {
                ui.weak(L::get("ui.sound.missing_device"));
            } else if self.inputs.is_empty() {
                ui.weak(t("no_mic"));
            }
        }
    }
}

impl VoiceLab {
    fn start_recording(&mut self, kind: Capture) {
        self.player = None;
        self.take = None;
        self.editing = None;
        match Recording::start(kind, self.microphones.selected.clone()) {
            Ok(r) => {
                self.recording = Some(r);
                self.message = match kind {
                    Capture::Room => t("room_check_quiet"),
                    Capture::Take { .. } => {
                        self.recording_since.get_or_insert_with(Instant::now);
                        t("recording_now")
                    }
                };
            }
            Err(key) => self.message = L::get(key),
        }
    }
    pub(super) fn poll_recording(&mut self) {
        let Some(result) = self.recording.as_ref().and_then(Recording::poll) else {
            return;
        };
        let kind = self.recording.take().unwrap().kind;
        let pcm = match result {
            Ok(pcm) => pcm,
            Err(key) => {
                self.message = L::get(key);
                return;
            }
        };
        if kind == Capture::Room {
            self.message = match room_noise(&pcm) {
                Some((key, db)) => fmt(key, &[format!("{db:.0}")]),
                None => t("take_empty"),
            };
            return;
        }
        if let Some(mut p) = self.project.take() {
            let take = Take::assess(pcm, &p.line().text);
            if let Some(issue) = take.issue {
                self.message = L::get(issue);
                self.take = take.can_keep().then_some(take);
            } else {
                self.persist_take(&mut p, take);
            }
            self.project = Some(p);
        }
    }
    fn persist_take(&mut self, p: &mut Project, take: Take) {
        if let Err(e) = take.save(&p.take()) {
            self.message = e.to_string();
            return;
        }
        self.last = Some(p.cursor);
        let added = p.kept();
        let count = p.recorded.len();
        self.message = if p.finished {
            t("milestone_all")
        } else if added && MILESTONES.contains(&count) {
            fmt(
                if count == MIN_TAKES {
                    "milestone_reached_train"
                } else {
                    "milestone_reached"
                },
                &[count.to_string()],
            )
        } else {
            t(["take_ok1", "take_ok2", "take_ok3", "take_ok4"][count.saturating_sub(1) % 4])
        };
        if !self.break_hinted
            && self
                .recording_since
                .is_some_and(|s| s.elapsed() >= Duration::from_secs(20 * 60))
        {
            self.message.push('\n');
            self.message.push_str(&t("break_hint"));
            self.break_hinted = true;
        }
    }
    fn meter(&self, ui: &mut egui::Ui) {
        if let Some(r) = &self.recording {
            let peak = r.peak();
            let color = if peak >= 0.998 {
                crate::coach_controls::style::RED
            } else {
                crate::coach_controls::style::TEAL
            };
            ui.add(egui::ProgressBar::new(peak).fill(color));
        }
    }
    pub(super) fn room_ui(&mut self, ui: &mut egui::Ui, idle: bool) {
        ui.strong(t("mic_heading"));
        self.microphones.ui(ui, idle && self.recording.is_none());
        if ui
            .add_enabled(
                idle && self.recording.is_none(),
                egui::Button::new(t("room_check")),
            )
            .clicked()
        {
            self.start_recording(Capture::Room);
        }
        self.meter(ui);
    }
    fn discard_take(&mut self) {
        self.recording = None;
        self.take = None;
        self.editing = None;
        self.player = None;
        self.message.clear();
    }
    pub(super) fn record_ui(
        &mut self,
        ui: &mut egui::Ui,
        p: &mut Project,
        idle: bool,
        folder: &Path,
    ) {
        progress(ui, p);
        ui.separator();
        let current = !p.finished && p.take().is_file();
        if p.finished {
            ui.heading(t("all_recorded"));
        } else {
            let line = p.line();
            let coach = if line.part == 'C' {
                t("numbers")
            } else {
                line.coach.clone()
            };
            ui.label(format!("{}   {coach}", line.id));
            ui.heading(&line.text);
            ui.weak(t(if line.part == 'C' {
                "tone_numbers"
            } else {
                match line.coach.as_str() {
                    "Fred" => "tone_fred",
                    "Jack" => "tone_jack",
                    _ => "tone_carlo",
                }
            }));
            if current {
                ui.label(t("redo_hint"));
            }
        }
        let keyboard = idle && !ui.ctx().wants_keyboard_input() && self.editing.is_none();
        let ctx = ui.ctx().clone();
        let hot =
            |key| {
                keyboard
                    && ctx.input(|i| {
                        i.events.iter().any(|event| matches!(
                    event,
                    egui::Event::Key { key: k, pressed: true, repeat: false, modifiers, .. }
                        if *k==key && modifiers.is_none()
                ))
                    })
            };
        let reading = self.recording.is_some();
        let toggle = ui
            .add_enabled(
                idle && !p.finished,
                egui::Button::new(t(if reading { "stop" } else { "record" })),
            )
            .clicked()
            || (!p.finished && (hot(Key::Space) || hot(Key::Enter)));
        if toggle {
            if let Some(r) = &self.recording {
                r.stop();
            } else {
                self.start_recording(Capture::Take {
                    auto_stop: self.auto_stop,
                });
            }
        }
        self.meter(ui);
        ui.add_enabled_ui(idle && !reading && self.recording.is_none(), |ui| {
            if ui.checkbox(&mut self.auto_stop, t("auto_stop")).changed() {
                if let Err(e) = set_auto_stop(folder, self.auto_stop) {
                    self.auto_stop = auto_stop(folder);
                    self.message = e.to_string();
                }
            }
        });
        ui.weak(t("keys_hint"));
        let mut previous = hot(Key::ArrowLeft) || hot(Key::Backspace);
        let mut skip = hot(Key::ArrowRight) || hot(Key::S);
        let mut redo = hot(Key::R);
        if self.recording.is_none() {
            ui.add_enabled_ui(idle, |ui| {
                if self.take.is_some() && ui.button(t("keep_anyway")).clicked() {
                    let take = self.take.take().unwrap();
                    self.persist_take(p, take);
                    return;
                }
                ui.horizontal_wrapped(|ui| {
                    previous |= ui.button(t("previous")).clicked();
                    skip |= ui
                        .add_enabled(!p.finished, egui::Button::new(t("skip")))
                        .clicked();
                    let play = hot(Key::P);
                    if ui
                        .add_enabled(current, egui::Button::new(t("play")))
                        .clicked()
                        || (play && current)
                    {
                        self.play(&p.take());
                    }
                    if let Some(last) = self.last {
                        if ui.button(t("last_take")).clicked() || (play && !current) {
                            let id = &p.lines[p.order[last]].id;
                            self.play(&p.dir.join("takes").join(format!("{id}.wav")));
                        }
                        redo |= ui.button(t("redo_last")).clicked();
                    }
                    if !p.finished && ui.button("✎").on_hover_text(&p.line().text).clicked() {
                        self.editing = Some(p.line().text.clone());
                    }
                });
                if let Some(text) = &mut self.editing {
                    ui.text_edit_multiline(text);
                    if ui.button(L::get("ui.account.rename_save")).clicked() {
                        match p.edit(text) {
                            Ok(()) => self.editing = None,
                            Err(e) => self.message = e.to_string(),
                        }
                    }
                }
            });
        }
        if previous {
            self.discard_take();
            p.review(p.cursor.saturating_sub(1));
        } else if skip {
            self.discard_take();
            p.skip();
        } else if redo {
            if let Some(last) = self.last {
                self.discard_take();
                p.review(last);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn auto_stop_defaults_on_and_persists_across_languages_in_the_lab_folder() {
        let d = tempfile::tempdir().unwrap();
        let lab = d.path().join("VoiceLab");
        assert!(auto_stop(&lab));
        set_auto_stop(&lab, false).unwrap();
        assert!(!auto_stop(&lab));
        assert!(auto_stop(d.path()));
        set_auto_stop(&lab, true).unwrap();
        assert!(auto_stop(&lab));
    }

    #[test]
    fn recording_screen_shortcuts_do_not_skip_lines_while_editing() {
        let d = tempfile::tempdir().unwrap();
        let mut project = Project::open(d.path().join("nl"), "nl", "Test".into()).unwrap();
        let mut lab = VoiceLab::default();
        let ctx = egui::Context::default();
        let draw = |lab: &mut VoiceLab, p: &mut Project, key: Key| {
            let mut input = egui::RawInput::default();
            for pressed in [true, false] {
                input.events.push(egui::Event::Key {
                    key,
                    physical_key: None,
                    pressed,
                    repeat: false,
                    modifiers: Default::default(),
                });
            }
            let out = ctx.run(input, |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| {
                    lab.record_ui(ui, p, true, d.path());
                });
            });
            assert!(!out.shapes.is_empty());
        };
        draw(&mut lab, &mut project, Key::S);
        assert_eq!(project.cursor, 1);
        draw(&mut lab, &mut project, Key::Backspace);
        assert_eq!(project.cursor, 0);
        lab.last = Some(2);
        draw(&mut lab, &mut project, Key::R);
        assert_eq!(project.cursor, 2);
        lab.editing = Some("test".into());
        draw(&mut lab, &mut project, Key::S);
        assert_eq!(project.cursor, 2);
    }
}
