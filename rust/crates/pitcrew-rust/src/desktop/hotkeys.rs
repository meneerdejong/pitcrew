use super::{radio::Radio, Snapshot, Worker, WorkerCommand};
use crate::coach_controls::style;
use eframe::egui;
use pitcrew_services::{audio::{Speech, TalkButton}, phrases::L, storage::LocalTelemetryStore};
use serde::{Deserialize, Serialize};
use std::{
    path::{Path, PathBuf},
    sync::{mpsc, Arc},
    time::Duration,
};
mod game_chat;
mod keys;
pub(super) mod notes;
mod wheel;

const PREF: &str = "rust_radio_keys_v1";
const ROUTES: [&str; 5] = ["room", "team", "coaches", "game", "note"];
#[derive(Clone, Serialize, Deserialize)]
#[serde(default)]
struct Config {
    keys: [String; 4],
    // Separate fields keep existing four-key profile data readable.
    note_key: String,
    note_use_ptt: bool,
    wheel:[Option<wheel::Binding>;3],
    route: usize,
    enabled: [bool; 5],
}
impl Default for Config {
    fn default() -> Self {
        Self {
            wheel:Default::default(),
            keys: ["V".into(), String::new(), String::new(), String::new()],
            note_key: String::new(),
            note_use_ptt: true,
            route: 2,
            enabled: [true; 5],
        }
    }
}
impl Config {
    fn monitored_keys(&self) -> [&str; 4] {
        [&self.keys[0], &self.keys[1], &self.keys[2], &self.note_key]
    }

    // Like Avalonia's TalkRoutePressRouter, both buttons use the displayed destination.
    // The game-chat activation key is output only and must never start recording.
    fn pressed(&self, keys: [bool; 4], wheel: [bool; 3], in_room: bool) -> [bool; 3] {
        [
            keys[3] || ((keys[0] || wheel[0]) && (self.note_use_ptt || in_room)),
            keys[1] || wheel[1],
            keys[2] || wheel[2],
        ]
    }

    fn cycle(&mut self, step: isize) {
        for i in 1..=5 {
            let target = (self.route as isize + i * step).rem_euclid(5) as usize;
            if self.enabled[target] {
                self.route = target;
                break;
            }
        }
    }
}
enum Hold {
    Room(bool),
    Note {
        note: notes::Note,
        route: usize,
        id: i32,
        game: String,
    },
}
enum Done {
    Note(usize, Option<(PathBuf, usize)>),
    Heard(String),
    Error(String),
}
pub(super) struct Hotkeys {
    config: Config,
    keyboard: keys::Keyboard,
    wheel:wheel::Wheel,
    binding: Option<usize>,
    previous: [bool; 3],
    hold: Option<Hold>,
    pending: Option<(i32, usize, mpsc::Receiver<Done>)>,
    status: String,
    last_note: Option<PathBuf>,
    await_release: bool,
    note_count: Option<(usize, std::time::Instant)>,
    speech: Option<Arc<Speech>>,
}
impl Hotkeys {
    pub fn load(store: &LocalTelemetryStore, speech: Option<Arc<Speech>>) -> Self {
        let mut config = store
            .get_coach_setting(PREF)
            .ok()
            .flatten()
            .and_then(|v| serde_json::from_str::<Config>(&v).ok())
            .unwrap_or_default();
        config.route = config.route.min(4);
        Self {
            config,
            keyboard: Default::default(),
            wheel:Default::default(),
            binding: None,
            previous: [false; 3],
            hold: None,
            pending: None,
            status: String::new(),
            last_note: None,
            await_release: false,
            note_count: None,
            speech,
        }
    }
    fn save(&mut self, store: &LocalTelemetryStore) {
        if let Err(e) =
            store.save_coach_setting(PREF, &serde_json::to_string(&self.config).unwrap())
        {
            self.status = e.to_string();
        }
    }
    pub(super) fn note_context(&self, snapshot:&Snapshot) -> serde_json::Value {
        notes::context(snapshot, self.speech.as_deref())
    }
    pub(super) fn microphone_busy(&self) -> bool {
        self.hold.is_some() || self.pending.is_some()
    }
    fn release(&mut self, voice: &mut crate::voice::Voice) {
        match self.hold.take() {
            Some(Hold::Room(team)) => {
                voice.routed_press(false, team);
            }
            Some(Hold::Note {
                note, route, id, ..
            }) => {
                let (tx, rx) = mpsc::sync_channel(1);
                self.pending = Some((id, route, rx));
                std::thread::spawn(move || {
                    let _ = tx.send(match note.finish() {
                        Ok(v) => Done::Note(route, v),
                        Err(e) => Done::Error(e.to_string()),
                    });
                });
            }
            None => {}
        }
    }
    fn poll(&mut self, s: &Snapshot, root: &Path, worker: &Worker, radio: &mut Radio) {
        let Some((id, route, rx)) = &self.pending else {
            return;
        };
        let (id, route) = (*id, *route);
        let done = match rx.try_recv() {
            Ok(r) => r,
            Err(mpsc::TryRecvError::Empty) => return,
            Err(_) => Done::Error(L::get("ui.voicelab.take_empty")),
        };
        self.pending = None;
        match done {
            Done::Error(e) => {
                self.status = e;
                let _ = worker.stop.send(WorkerCommand::Notice(self.status.clone()));
            }
            Done::Note(_, None) => self.status.clear(),
            Done::Note(action, Some((path, samples))) => {
                let seconds = (samples as f64 / 16_000.).round() as i32;
                self.status = L::get_args("ui.voicenote.saved", &[seconds.into()]);
                self.last_note = Some(path.clone());
                self.note_count = None;
                if !matches!(action, 2 | 3) || s.session_id != id || samples > 8 * 16_000 {
                    notes::beep(false);
                    let _ = worker.stop.send(WorkerCommand::Notice(self.status.clone()));
                    return;
                }
                let root = root.to_owned();
                let language = L::lang();
                let (tx, rx) = mpsc::sync_channel(1);
                self.pending = Some((id, route, rx));
                std::thread::spawn(move || {
                    let text = (|| {
                        let mut wave = hound::WavReader::open(&path).map_err(|e| e.to_string())?;
                        if wave.duration() > 16000 * 8 {
                            return Err(L::get("ui.voicelab.take_empty"));
                        }
                        let floats = wave
                            .samples::<i16>()
                            .map(|v| v.map(|v| f32::from(v) / 32768.).map_err(|e| e.to_string()))
                            .collect::<Result<Vec<_>, _>>()?;
                        TalkButton::decode_pcm(&root, &language, floats).map_err(L::get)
                    })();
                    let _ = tx.send(match text {
                        Ok(text) => {
                            let _ = notes::annotate(&path, "heard", &text);
                            Done::Heard(text)
                        }
                        Err(e) => {
                            notes::beep(false);
                            Done::Error(e)
                        },
                    });
                });
            }
            Done::Heard(heard) if s.session_id == id && id > 0 && route == 2 => {
                self.status = heard.clone();
                radio.ask_from_key(worker, id, heard, self.last_note.clone());
            }
            Done::Heard(heard) if s.session_id == id && route == 3 => {
                notes::beep(false);
                let game = s.live.game.unwrap_or("").to_owned();
                let key = self.config.keys[3].clone();
                let (tx, rx) = mpsc::sync_channel(1);
                self.pending = Some((id, 5, rx));
                std::thread::spawn(move || {
                    let _ = tx.send(match game_chat::send(&game, &key, &heard) {
                        Ok(()) => Done::Error(L::get("ui.game_chat.sent").replace("{0}", &heard)),
                        Err(key) => Done::Error(L::get(key)),
                    });
                });
            }
            _ => {}
        }
    }
    pub fn update(
        &mut self,
        ctx: &egui::Context,
        s: &Snapshot,
        root: &Path,
        profile: &Path,
        worker: &Worker,
        radio: &mut Radio,
        voice: &mut crate::voice::Voice,
        store: &LocalTelemetryStore,
    ) {
        if voice.switching() {
            // Never carry a held button, pending recognition or game-chat action across profiles.
            self.hold = None;
            self.pending = None;
            self.await_release = true;
            return;
        }
        self.poll(s, root, worker, radio);
        voice.update_route(ctx, self.config.route);
        let focus = ctx.wants_keyboard_input() && ctx.input(|i| i.focused);
        let active=s.live.game.is_some();let capture=self.wheel.capturing();
        let (wheel,changed)=self.wheel.read(&mut self.config.wheel,active);if changed{self.save(store);}
        if capture || active&&self.config.wheel.iter().any(Option::is_some){ctx.request_repaint_after(Duration::from_millis(20));}
        // Outside a game only an already joined channel can use the keyboard button.
        // Leave the physical wheel asleep until a game is detected.
        let in_room = self.config.route <= 1 && voice.has_channel(self.config.route == 1);
        let eligible = (active || (in_room && ctx.input(|i|i.focused))) && self.binding.is_none() && !capture && (!focus || wheel.iter().any(|b|*b));
        if in_room || self.hold.is_some() { ctx.request_repaint_after(Duration::from_millis(40)); }
        if !eligible && self.hold.is_none() {
            self.previous = [false; 3];
            return;
        }
        let keys = if focus { [false; 4] } else { self.keyboard.read(self.config.monitored_keys()) };
        let down = self.config.pressed(keys, wheel, in_room);
        if !down[0] {
            self.await_release = false;
        }
        if eligible && self.hold.is_none() {
            for (key, step) in [(1, 1), (2, -1)] {
                if down[key] && !self.previous[key] {
                    self.config.cycle(step);
                    self.save(store);
                    let key = format!("ui.talk_route.{}", ROUTES[self.config.route]);
                    let _ = worker.stop.send(WorkerCommand::Notice(L::get(&key)));
                }
            }
        }
        let expired = match &self.hold {
            Some(Hold::Note { note, id, game, .. }) => {
                note.began.elapsed() >= Duration::from_secs(120)
                    || s.session_id != *id
                    || s.live.game != Some(game)
            }
            _ => false,
        };
        if self.hold.is_some() && (!eligible || !down[0] || expired) {
            self.release(voice);
            self.await_release = down[0];
        } else if let Some(Hold::Room(team)) = &self.hold {
            voice.routed_press(true, *team);
        } else if eligible
            && !self.await_release
            && self.pending.is_none()
            && self.hold.is_none()
            && down[0]
            && !self.previous[0]
        {
            let route = self.config.route;
            if route <= 1 && voice.routed_press(true, route == 1) {
                self.hold = Some(Hold::Room(route == 1));
                if let Some(key) = voice.press_warning() {
                    let _ = worker.stop.send(WorkerCommand::Notice(L::get(key)));
                }
            } else if active && (self.config.note_use_ptt || keys[3])
                && !radio.microphone_busy() && !voice.microphone_busy() {
                let meta = self.note_context(s);
                match notes::Note::start(profile, meta) {
                    Ok(note) => {
                        self.hold = Some(Hold::Note {
                            note,
                            route,
                            id: s.session_id,
                            game: s.live.game.unwrap_or("").into(),
                        });
                        self.status = match route {
                            0 => L::get("ui.talk_route.no_room"),
                            1 => L::get("ui.talk_route.no_team_room"),
                            _ => L::get("x.push_to_talk_active"),
                        };
                        if route <= 1 { let _ = worker.stop.send(WorkerCommand::Notice(self.status.clone())); }
                    }
                    Err(key) => self.status = L::get(key),
                }
            }
        }
        self.previous = down;
    }
    /// The chosen talk route (0 room, 1 team, 2 coaches, 3 game chat, 4 note).
    pub fn route(&self) -> usize {
        self.config.route
    }
    /// "WHERE YOUR VOICE GOES": per route a checkbox (in the next/previous cycle) and a chip (the route now), the cycle
    /// hint, the hint of the chosen route and, for the game chat, its key (C# GameChatPanel).
    pub fn routes_ui(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) {
        style::header(ui, L::get("ui.talk_route.section"));
        style::text(ui, L::get("ui.talk_route.title"), 10., 0x80);
        let mut changed = false;
        // A route and its cycle checkbox must stay together, even with long translations.
        let columns = if ui.available_width() < 260. { 1 } else { 2 };
        for start in (0..ROUTES.len()).step_by(columns) {
            ui.columns(columns, |cols| {
                for (id, ui) in cols.iter_mut().enumerate() {
                    let i = start + id;
                    let Some(route) = ROUTES.get(i) else { continue };
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 2.;
                        changed |= ui.checkbox(&mut self.config.enabled[i], "").on_hover_text(L::get("ui.talk_route.in_cycle")).changed();
                        let label = L::get(&format!("ui.talk_route.{route}"));
                        ui.style_mut().wrap_mode = Some(egui::TextWrapMode::Wrap);
                        if style::chip(ui, label, self.config.route == i, style::tint(style::TEAL, 0x40), 10., (6, 3)) {
                            self.config.route = i;
                            changed = true;
                        }
                    });
                }
            });
        }
        style::text(ui, L::get("ui.talk_route.cycle_hint"), 9., 0x60);
        let hint = match self.config.route {
            0 => "ui.talk_route.room_hint",
            1 => "ui.talk_route.team_hint",
            3 => "ui.talk_route.game_hint",
            4 => "x.voice_notes_hint",
            _ => "x.talkback_hint",
        };
        style::text(ui, L::get(hint), 9., 0x80);
        ui.add_space(4.);
        if self.config.route == 3 {
            ui.horizontal_wrapped(|ui| {
                let caption = if self.binding == Some(3) {
                    L::get("ui.game_chat.press")
                } else if self.config.keys[3].is_empty() {
                    L::get("ui.game_chat.key_none")
                } else {
                    L::get_args("ui.game_chat.key", &[(&self.config.keys[3]).into()])
                };
                ui.label(egui::RichText::new(caption).size(10.).color(egui::Color32::WHITE));
                let choose = style::grey(ui, L::get("ui.game_chat.choose"), 9., true).on_hover_text(L::get("ui.talk_route.bind_tip"));
                if choose.clicked() {
                    self.wheel.cancel();
                    self.binding = Some(3);
                } else if choose.secondary_clicked() {
                    self.config.keys[3].clear();
                    self.binding = None;
                    changed = true;
                }
            });
            ui.add_space(4.);
        }
        if changed {
            self.save(store);
        }
        self.capture_key(ui, store);
    }
    /// A key or controller box of the button grid: #20FFFFFF, corner 4, the text cut off when it is too long.
    fn binding_box(ui: &mut egui::Ui, text: &str, width: f32, key: bool) {
        egui::Frame::new().fill(style::white(0x20)).corner_radius(4).inner_margin(egui::Margin::symmetric(6, 3)).show(ui, |ui| {
            ui.set_width(width);
            let set = !text.is_empty();
            let shown = if set { text.to_owned() } else if key { "—".to_owned() } else { L::get("x.not_set") };
            let rich = egui::RichText::new(shown).size(if key { 10. } else { 9. }).color(if key { egui::Color32::WHITE } else { style::white(0xC0) });
            let rich = if key { rich.strong() } else { rich };
            let label = ui.add(egui::Label::new(rich).truncate());
            label.on_hover_text(if set { text.to_owned() } else { L::get("x.not_set") });
        });
    }
    /// "BUTTONS": push-to-talk, next route and previous route, each a key and/or a button on a controller.
    pub fn buttons_ui(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) {
        ui.add_space(2.);
        style::subheader(ui, L::get("ui.talk_route.buttons"), style::TEAL);
        ui.add_space(4.);
        let mut changed = false;
        let room = ui.available_width();
        let bind_w = ui.painter().layout_no_wrap(L::get("x.bind"), egui::FontId::proportional(9.), egui::Color32::WHITE).size().x + 18.;
        let label_w = (room * 0.22).clamp(44., 104.);
        let box_w = ((room - label_w - 2. * bind_w - 48.) / 2.).max(30.);
        egui::Grid::new("talk-buttons").num_columns(5).spacing([4., 4.]).show(ui, |ui| {
            ui.label("");
            ui.label(egui::RichText::new(L::get("x.key")).size(9.).color(style::white(0x60)));
            ui.label("");
            let label = egui::RichText::new(L::get("ui.talk_route.controller")).size(9.).color(style::white(0x60));
            ui.add_sized([box_w + 12., 18.], egui::Label::new(label).wrap());
            ui.label("");
            ui.end_row();
            for (i, key) in ["ui.talk_route.ptt", "ui.talk_route.next", "ui.talk_route.previous"].iter().enumerate() {
                ui.add_sized([label_w, 18.], egui::Label::new(egui::RichText::new(L::get(key)).size(10.).color(style::white(0x80))).truncate());
                let caption = if self.binding == Some(i) { L::get("ui.ptt.press_key") } else { self.config.keys[i].clone() };
                Self::binding_box(ui, &caption, box_w, true);
                let bind = style::grey(ui, L::get("x.bind"), 9., true).on_hover_text(L::get("ui.talk_route.bind_tip"));
                if bind.clicked() {
                    self.wheel.cancel();
                    self.binding = if self.binding == Some(i) { None } else { Some(i) };
                } else if bind.secondary_clicked() {
                    self.config.keys[i].clear();
                    self.binding = None;
                    changed = true;
                }
                let pad = self.wheel.caption(&self.config.wheel, i).unwrap_or_default();
                Self::binding_box(ui, &pad, box_w, false);
                let bind = style::grey(ui, L::get("x.bind"), 9., true).on_hover_text(L::get("ui.talk_route.bind_tip"));
                if bind.clicked() {
                    self.binding = None;
                }
                changed |= self.wheel.bind(&mut self.config.wheel, i, &bind);
                ui.end_row();
            }
        });
        self.wheel.footer(ui);
        ui.horizontal_wrapped(|ui| {
            ui.label(egui::RichText::new(L::get("x.voice_notes_header")).size(10.).color(style::TEAL));
            let caption = if self.binding == Some(4) {
                L::get("ui.ptt.press_key")
            } else {
                self.config.note_key.clone()
            };
            Self::binding_box(ui, &caption, box_w, true);
            let bind = style::grey(ui, L::get("x.bind"), 9., true)
                .on_hover_text(L::get("ui.talk_route.bind_tip"));
            if bind.clicked() {
                self.wheel.cancel();
                self.binding = (self.binding != Some(4)).then_some(4);
            } else if bind.secondary_clicked() {
                self.config.note_key.clear();
                self.binding = None;
                changed = true;
            }
            if !self.config.note_key.is_empty() {
                let destination = L::get(&format!("ui.talk_route.{}", ROUTES[self.config.route]));
                ui.label(egui::RichText::new(format!("→ {destination}")).size(10.));
            }
        });
        changed |= ui.checkbox(&mut self.config.note_use_ptt,
            egui::RichText::new(L::get("x.voice_notes_use_ptt")).size(10.)).changed();
        if self.wheel.capturing() {
            self.binding = None;
        }
        if changed {
            self.save(store);
        }
        self.capture_key(ui, store);
    }
    /// "Open voice notes" and how many there are (C# VoiceNoteCountText), then the last note and status.
    pub fn notes_ui(&mut self, ui: &mut egui::Ui, profile: &Path) {
        let directory = profile.join("VoiceNotes");
        if self.note_count.as_ref().is_none_or(|(_, at)| at.elapsed() > Duration::from_secs(2)) {
            let n = std::fs::read_dir(&directory)
                .into_iter()
                .flatten()
                .filter_map(Result::ok)
                .filter(|e| e.path().extension().is_some_and(|x| x == "wav"))
                .count();
            self.note_count = Some((n, std::time::Instant::now()));
        }
        ui.add_space(4.);
        ui.horizontal_wrapped(|ui| {
            if style::grey(ui, L::get("x.voice_notes_open"), 9., true).clicked() {
                let show = (|| {
                    std::fs::create_dir_all(&directory)?;
                    std::process::Command::new(if cfg!(windows) { "explorer.exe" } else { "xdg-open" }).arg(&directory).spawn()?;
                    Ok::<_, std::io::Error>(())
                })();
                if let Err(e) = show {
                    self.status = e.to_string();
                }
            }
            let n = self.note_count.as_ref().map_or(0, |c| c.0);
            ui.label(egui::RichText::new(L::get_args("ui.voicenote.count", &[n.into()])).size(9.).color(style::white(0x80)));
        });
        if let Some(p) = &self.last_note {
            style::text(ui, p.file_name().unwrap_or_default().to_string_lossy(), 9., 0x60);
        }
        if !self.status.is_empty() {
            style::colored(ui, self.status.clone(), 9., style::TEAL);
        }
    }
    /// While a Bind button waits: the next key pressed becomes the binding (Escape stops waiting).
    fn capture_key(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) {
        let mut changed = false;
        if let Some(index) = self.binding {
            let key = ui.input(|i| {
                i.events.iter().find_map(|e| match e {
                    egui::Event::Key {
                        key,
                        pressed: true,
                        repeat: false,
                        ..
                    } => Some(*key),
                    _ => None,
                })
            });
            if let Some(key) = key {
                if key == egui::Key::Escape {
                    self.binding = None;
                } else if let Some(name) = keys::name(key) {
                    if index == 4 {
                        self.config.note_key = name;
                    } else {
                        self.config.keys[index] = name;
                    }
                    self.binding = None;
                    self.await_release = true;
                    changed = true;
                }
            }
        }
        if changed {
            self.save(store);
        }
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn legacy_buttons_and_separate_note_key_follow_the_same_route() {
        let mut c: super::Config = serde_json::from_str(
            r#"{"keys":["V","F2","F3","Enter"],"route":3}"#,
        ).unwrap();
        assert_eq!(c.monitored_keys(), ["V","F2","F3",""]);
        let ptt = [true, false, false, false];
        let wheel = [true, false, false];
        let note = [false, false, false, true];
        assert!(c.pressed(ptt, [false;3], false)[0]);
        c.note_key = "F6".into();
        c.note_use_ptt = false;
        let c: super::Config = serde_json::from_str(&serde_json::to_string(&c).unwrap()).unwrap();
        assert_eq!(c.monitored_keys(), ["V","F2","F3","F6"]);
        assert_eq!(c.keys[3], "Enter");
        assert!(!c.pressed(ptt, wheel, false)[0]);
        assert!(c.pressed(note, [false;3], false)[0]);
        assert!(c.pressed(ptt, [false;3], true)[0]);
        assert!(c.pressed([false;4], wheel, true)[0]);
        assert_eq!(c.pressed([false,true,false,false],[false;3],false),[false,true,false]);
    }
    #[test]
    fn a_route_button_skips_disabled_destinations_and_wraps() {
        let mut c = super::Config::default();
        c.enabled = [true, false, true, false, false];
        c.cycle(1);
        assert_eq!(c.route, 0);
        c.cycle(-1);
        assert_eq!(c.route, 2);
        assert!(super::keys::codes("F24").is_some());
        assert!(super::keys::codes("F25").is_none());
    }
}
