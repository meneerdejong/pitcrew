//! TAB 6 Coaches (MainWindow.xaml "TAB 6: Coaches"): Jack, Carlo and Fred on or off, how often each speaks in practice,
//! qualifying, race and time trial, Jack's count-down, short explanations and cue shift, Carlo's spotter.
pub(crate) mod style;

use eframe::egui::{self, Color32, RichText};
use pitcrew_services::{engine::CoachingEngine, phrases::L, storage::LocalTelemetryStore};
use style::white;
const COACHES: [(&str, &str); 3] = [("Jack", "x.jack_driving_coach"), ("Carlo", "x.carlo_race_engineer_2"), ("Fred", "x.fred_commentator")];
/// The sessions with the short label the C# shows in front of each slider.
const SESSIONS: [(&str, &str); 4] = [("Practice", "P"), ("Qualify", "Q"), ("Race", "R"), ("TimeAttack", "TT")];
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Countdown { Jack, Beeps, Off }

impl Countdown {
    fn value(self) -> &'static str {
        match self { Self::Jack => "jack", Self::Beeps => "beeps", Self::Off => "off" }
    }
    fn label(self) -> String {
        L::get(match self {
            Self::Jack => "ui.coach.countdown_jack",
            Self::Beeps => "ui.coach.countdown_beeps",
            Self::Off => "ui.coach.countdown_off",
        })
    }
}
#[derive(Clone, PartialEq, Eq)]
pub struct CoachControls {
    enabled: [bool; 3],
    frequency: [[i32; 4]; 3],
    countdown: Countdown,
    brief: bool,
    cue_shift: i32,
    pub brake_trainer: bool,
    pub beep_volume: i32,
    spotter: bool,
    pub spotter_glow: bool,
}
impl Default for CoachControls {
    fn default() -> Self {
        Self { enabled: [true; 3], frequency: [[100; 4]; 3], countdown: Countdown::Jack, brief: false, cue_shift: 0,
            brake_trainer: false, beep_volume: 100, spotter: true, spotter_glow: true }
    }
}
impl CoachControls {
    fn freq_key(coach: usize, session: usize) -> String {
        format!("ui_{}_{}_freq", COACHES[coach].0.to_lowercase(), SESSIONS[session].0.to_lowercase())
    }
    fn bool_key(coach: usize) -> String {
        format!("ui_{}_enabled", COACHES[coach].0.to_lowercase())
    }
    pub fn load(store: &LocalTelemetryStore) -> Self {
        let get = |key: &str| store.get_coach_setting(key).ok().flatten();
        let flag = |key: &str, default: bool| get(key).and_then(|s| s.to_lowercase().parse().ok()).unwrap_or(default);
        let int = |key: &str, default: i32| get(key).and_then(|s| s.parse().ok()).unwrap_or(default);
        let mut settings = Self::default();
        for c in 0..COACHES.len() {
            settings.enabled[c] = flag(&Self::bool_key(c), true);
            for j in 0..SESSIONS.len() {
                settings.frequency[c][j] = int(&Self::freq_key(c, j), 100).clamp(0, 100);
            }
        }
        settings.brief = flag("ui_jack_brief", false);
        settings.cue_shift = int("ui_jack_cue_shift", 0).clamp(-300, 300);
        settings.brake_trainer = flag("ui_brake_trainer", false);
        settings.countdown = match get("ui_countdown").as_deref() {
            Some("beeps") => Countdown::Beeps,
            Some("off") => Countdown::Off,
            // Until Dec 15 the trainer's sound took priority over Jack's saved checkbox.
            None if settings.brake_trainer && flag("ui_brake_trainer_sound", true) => Countdown::Beeps,
            None if !flag("ui_jack_countdown", true) => Countdown::Off,
            _ => Countdown::Jack,
        };
        settings.beep_volume = int("ui_beep_volume", 100).clamp(10,200);
        settings.spotter = flag("ui_max_spotter", true);
        settings.spotter_glow = flag("ui_spotter_glow", settings.spotter);
        settings
    }
    pub fn beeps(&self) -> bool {
        self.countdown == Countdown::Beeps
    }
    pub fn apply(&self, engine: &mut CoachingEngine) {
        engine.set_jack_enabled(self.enabled[0]);
        engine.set_carlo_enabled(self.enabled[1]);
        engine.set_fred_enabled(self.enabled[2]);
        engine.set_corner_countdown_enabled(self.countdown == Countdown::Jack);
        engine.set_corner_brief_enabled(self.brief);
        engine.set_corner_cue_shift_ms(self.cue_shift);
        engine.set_brake_trainer_enabled(self.brake_trainer || self.beeps());
        engine.set_brake_trainer_sound(self.beeps());
        engine.set_spotter_enabled(self.spotter || self.spotter_glow);
        engine.set_spotter_spoken(self.spotter);
        for (c, (coach, _)) in COACHES.iter().enumerate() {
            for (j, (session, _)) in SESSIONS.iter().enumerate() {
                engine.set_session_frequency(coach, session, self.frequency[c][j]);
            }
        }
    }
    fn values(&self) -> Vec<(String, String)> {
        let flag = |v: bool| if v { "True".to_owned() } else { "False".to_owned() };
        let mut values = vec![
            ("ui_countdown".into(), self.countdown.value().into()),
            ("ui_jack_countdown".into(), flag(self.countdown == Countdown::Jack)),
            ("ui_jack_brief".into(), flag(self.brief)),
            ("ui_jack_cue_shift".into(), self.cue_shift.to_string()),
            ("ui_brake_trainer".into(), flag(self.brake_trainer)),
            ("ui_beep_volume".into(), self.beep_volume.to_string()),
            ("ui_max_spotter".into(), flag(self.spotter)),
            ("ui_spotter_glow".into(), flag(self.spotter_glow)),
        ];
        for c in 0..COACHES.len() {
            values.push((Self::bool_key(c), flag(self.enabled[c])));
            for j in 0..SESSIONS.len() {
                values.push((Self::freq_key(c, j), self.frequency[c][j].to_string()));
            }
        }
        values
    }
    /// A sub-option under a coach: indented 20, FontSize 10, #C0FFFFFF, wrapped.
    fn option(ui: &mut egui::Ui, value: &mut bool, key: &str, tip: &str) {
        ui.horizontal(|ui| {
            ui.add_space(20.);
            ui.vertical(|ui| {
                ui.checkbox(value, RichText::new(L::get(key)).size(10.).color(white(0xC0))).on_hover_text(L::get(tip));
            });
        });
    }
    fn countdown_ui(&mut self, ui: &mut egui::Ui) {
        ui.add_space(4.);
        ui.separator();
        ui.horizontal(|ui| {
            ui.add_space(20.);
            ui.vertical(|ui| {
                ui.horizontal_wrapped(|ui| {
                    style::text(ui, L::get("ui.coach.countdown"), 10., 0xC0);
                    style::combo("jack-countdown", self.countdown.label(), ui.available_width().clamp(65., 110.))
                        .show_ui(ui, |ui| {
                            for choice in [Countdown::Jack, Countdown::Beeps, Countdown::Off] {
                                ui.selectable_value(&mut self.countdown, choice, choice.label());
                            }
                        });
                }).response.on_hover_text(L::get("ui.coach.countdown_hint"));
                if self.beeps() {
                    let volume = self.beep_volume;
                    ui.scope(|ui| {
                        style::slider(ui, &L::get("ui.coach.beep_volume"), 78., &mut self.beep_volume, 10..=200, 10., format!("{volume}%"), 36.);
                    }).response.on_hover_text(L::get("ui.coach.beep_volume_hint"));
                }
                if self.countdown != Countdown::Off {
                    let shift = self.cue_shift;
                    ui.scope(|ui| {
                        style::slider(ui, &L::get("ui.coach.jack_cue_shift"), 78., &mut self.cue_shift, -300..=300, 50., format!("{shift} ms"), 48.);
                    }).response.on_hover_text(L::get("ui.coach.jack_cue_shift_hint"));
                }
            });
        });
        ui.add_space(4.);
    }

    /// One coach's card: the switch, then P/Q/R/TT sliders (22 wide label, 30 wide value) indented by 20.
    fn coach_card(&mut self, ui: &mut egui::Ui, c: usize) {
        style::card(ui, (10, 8), |ui| {
            ui.spacing_mut().item_spacing.y = 2.;
            ui.checkbox(&mut self.enabled[c], RichText::new(crate::resources::caption(ui, L::get(COACHES[c].1))).size(11.).color(Color32::WHITE));
            for (j, (_, short)) in SESSIONS.iter().enumerate() {
                ui.horizontal(|ui| {
                    ui.add_space(20.);
                    let value = self.frequency[c][j];
                    style::slider(ui, short, 22., &mut self.frequency[c][j], 0..=100, 10., format!("{value}%"), 30.);
                });
            }
            match c {
                0 => {
                    self.countdown_ui(ui);
                    Self::option(ui, &mut self.brake_trainer, "ui.coach.brake_trainer", "ui.coach.brake_trainer_hint");
                    Self::option(ui, &mut self.brief, "ui.coach.jack_brief", "ui.coach.jack_brief_hint");
                }
                1 => {
                    ui.add_space(4.);
                    ui.separator();
                    ui.horizontal(|ui| {
                        ui.add_space(20.);
                        style::text(ui, L::get("ui.coach.cars_around"), 10., 0x80);
                    });
                    Self::option(ui, &mut self.spotter, "x.carlo_spotter", "x.carlo_spotter_tip");
                    Self::option(ui, &mut self.spotter_glow, "x.carlo_spotter_glow", "x.carlo_spotter_glow_tip");
                }
                _ => {
                    ui.add_space(4.);
                    ui.horizontal(|ui| {
                        ui.add_space(20.);
                        ui.vertical(|ui| style::text(ui, crate::resources::caption(ui, L::get("x.commentary_hint")), 9., 0x80));
                    });
                }
            }
        });
    }
    /// The page: "CHARACTERS", then the three cards side by side. Every change saves itself (no Save button).
    pub fn ui(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) -> Result<bool, String> {
        let old = self.clone();
        style::header(ui, L::get("x.characters"));
        style::ruled_columns(ui, 3, false, |cols| {
            for (c, col) in cols.iter_mut().enumerate() {
                self.coach_card(col, c);
            }
        });
        self.save_changes(old, store)
    }

    fn save_changes(&mut self, old: Self, store: &LocalTelemetryStore) -> Result<bool, String> {
        if old == *self {
            return Ok(false);
        }
        let before = old.values();
        // Freeze inherited choices before changing the old flag they depended on.
        let countdown = old.countdown != self.countdown || old.brake_trainer != self.brake_trainer;
        let changed = self.values().into_iter().zip(&before)
            .filter_map(|(v, prev)| (v != *prev
                || countdown && matches!(v.0.as_str(), "ui_countdown" | "ui_jack_countdown")
                || v.0 == "ui_spotter_glow" && old.spotter != self.spotter).then_some(v))
            .collect::<Vec<_>>();
        let pairs = changed.iter().map(|(k, v)| (k.as_str(), v.as_str())).collect::<Vec<_>>();
        if let Err(e) = store.save_coach_settings_atomically(&pairs, false) {
            *self = old;
            return Err(e.to_string());
        }
        Ok(true)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn trainer_and_spotter_choices_survive_reopening_a_legacy_profile() {
        let dir = tempfile::tempdir().unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(dir.path().to_str()));
        let default = CoachControls::load(&store);
        assert!(!default.brake_trainer && default.countdown == Countdown::Jack);
        assert!(default.spotter && default.spotter_glow);

        store.save_coach_settings_atomically(&[("ui_max_spotter", "False")], false).unwrap();
        let mut settings = CoachControls::load(&store);
        assert!(!settings.spotter && !settings.spotter_glow);
        let old = settings.clone();
        settings.spotter = true;
        settings.brake_trainer = true;
        assert!(settings.save_changes(old, &store).unwrap());
        let old = CoachControls::load(&store);
        assert!(old.spotter && !old.spotter_glow && old.brake_trainer && old.countdown == Countdown::Jack);
        settings.spotter = false;
        settings.spotter_glow = true;
        assert!(settings.save_changes(old, &store).unwrap());
        assert!(CoachControls::load(&store) == settings);

        use std::sync::Arc;
        use pitcrew_core::championship::DotNetRandom;
        use pitcrew_services::phrases::ResponseManager;
        let store = Arc::new(store);
        let responses = Arc::new(ResponseManager::new(DotNetRandom::new(1)));
        let mut drive = crate::drive::Drive::new("Automobilista 2", &store, responses);
        for (calls, glow) in [(false, true), (true, false), (true, true), (false, false)] {
            settings.spotter = calls;
            settings.spotter_glow = glow;
            drive.set_coaches(&settings);
            assert_eq!(drive.engine().spotter_spoken(), calls);
            assert_eq!(drive.engine().spotter_enabled(), calls || glow);
        }
        for meter in [true, false] {
            for mode in [Countdown::Jack, Countdown::Off, Countdown::Beeps] {
                settings.brake_trainer = meter;
                settings.countdown = mode;
                drive.set_coaches(&settings);
                assert_eq!(drive.engine().corner_coach().unwrap().options.countdown_enabled, mode == Countdown::Jack);
            }
        }
    }

    #[test]
    fn old_trainer_sound_migrates_once_then_countdown_and_meter_are_independent() {
        let dir = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(dir.path().to_str()));
        db.save_coach_setting("ui_brake_trainer", "True").unwrap();
        let mut settings = CoachControls::load(&db);
        assert!(settings.beeps() && settings.brake_trainer);
        assert_eq!(settings.beep_volume,100);
        let old=settings.clone();
        settings.brake_trainer=false;
        settings.beep_volume=170;
        settings.save_changes(old,&db).unwrap();
        let saved=CoachControls::load(&db);
        assert!(settings==saved && saved.beeps() && !saved.brake_trainer);
        assert_eq!(db.get_coach_setting("ui_jack_countdown").unwrap().as_deref(),Some("False"));
        settings.countdown=Countdown::Off;
        settings.save_changes(saved,&db).unwrap();
        db.save_coach_setting("ui_beep_volume","900").unwrap();
        assert_eq!(CoachControls::load(&db).countdown,Countdown::Off);
        assert_eq!(CoachControls::load(&db).beep_volume,200);
        db.save_coach_setting("ui_beep_volume","-1").unwrap();
        assert_eq!(CoachControls::load(&db).beep_volume,10);
    }

    #[test]
    fn silent_legacy_trainer_preserves_jacks_own_switch() {
        let dir=tempfile::tempdir().unwrap();
        let db=LocalTelemetryStore::new();
        assert!(db.initialize(dir.path().to_str()));
        db.save_coach_settings_atomically(&[("ui_brake_trainer","True"),("ui_brake_trainer_sound","False"),("ui_jack_countdown","False")],false).unwrap();
        assert_eq!(CoachControls::load(&db).countdown,Countdown::Off);
        db.save_coach_setting("ui_jack_countdown","True").unwrap();
        assert_eq!(CoachControls::load(&db).countdown,Countdown::Jack);
    }
}
