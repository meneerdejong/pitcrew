mod capture;
mod dedicated;
mod game_grid;
mod local;
pub(crate) mod look;
mod online;
mod season;
pub use capture::RaceCapture;

use eframe::egui::{self, Color32};
use look::{muted, white, RED, TEAL, YELLOW};
use pitcrew_core::championship::{
    career, seed_data, vehicle_classes, DotNetRandom, RoundTrackSource, SeasonRound,
};
use pitcrew_services::phrases::L;
use season::{Snapshot, LIVERIES, TRACKS};
use std::{path::PathBuf, sync::LazyLock};

pub(crate) fn plan_revision()->u64{season::revision()}
/// Carlo can only use an AMS2 calendar entry for the track in the game.
/// A missing track match must leave the driver's manual plan in place.
pub(crate) fn plan_round(
    profile: &std::path::Path,
    track: &str,
    variation: &str,
) -> Result<Option<(String, SeasonRound)>, String> {
    let Some(t) = TRACKS.match_track(Some(track), Some(variation)) else { return Ok(None) };
    let Some(s) = Snapshot::current(&profile.join("Championship"))?.filter(|s| s.active) else {
        return Ok(None);
    };
    let engine = s.engine();
    if engine.is_finished() {
        return Ok(None);
    }
    Ok(pitcrew_core::championship::ChampionshipEngine::round_on_track(&engine.calendar, &t.key)
        .cloned()
        .map(|r| (s.state.season_id, r)))
}

/// The weather words the calendar stores (in Dutch, as the C# files do) and how the grid shows them (ChampWordConverter).
const WEATHER: [(&str, &str); 4] = [
    ("Droog", "x.dry"),
    ("Nat", "x.wet"),
    ("Regen verwacht", "x.rain_expected"),
    ("Droogt op", "x.drying"),
];
fn weather_word(stored: &str) -> String {
    WEATHER
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(stored))
        .map_or_else(|| stored.to_owned(), |(_, key)| L::get(key))
}
fn source_word(source: RoundTrackSource) -> String {
    match source {
        RoundTrackSource::Chosen => L::get("ui.champ.src_chosen"),
        RoundTrackSource::Detected => L::get("ui.champ.src_detected"),
        RoundTrackSource::Random => L::get("ui.champ.src_random"),
        RoundTrackSource::Unset => String::new(),
    }
}
/// The circuit list of the calendar, by name (C# ChampTracks).
static SORTED_TRACKS: LazyLock<Vec<(String, String)>> = LazyLock::new(|| {
    let mut tracks: Vec<_> = TRACKS.all().iter().map(|t| (t.key.clone(), t.display.clone())).collect();
    tracks.sort_by_key(|(_, display)| display.to_lowercase());
    tracks
});
/// The class list, by name (C# ChampClassCombo): indexes into `vehicle_classes::ALL`.
static SORTED_CLASSES: LazyLock<Vec<usize>> = LazyLock::new(|| {
    let mut classes: Vec<usize> = (0..vehicle_classes::ALL.len()).collect();
    classes.sort_by_key(|i| vehicle_classes::ALL[*i].display_name.to_lowercase());
    classes
});
/// The starting grid of the seed data: thirty drivers (C# SeedFieldSize).
fn seed_field_size() -> usize {
    seed_data::get_initial_drivers(Some("nl")).len().max(2)
}
fn empty_calendar(rounds: usize) -> Vec<SeasonRound> {
    (1..=rounds as i32).map(|n| SeasonRound::new(n, "", RoundTrackSource::Unset)).collect()
}

/// A question the C# asked in a MessageBox, asked here under the career box.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Confirm {
    ReplaceWithCareer,
    GenerateField,
    StopCareer,
}

pub struct ChampionshipPage {
    grid:game_grid::GameGrid,
    recording:bool,
    dedicated:dedicated::Dedicated,
    online:online::Online,
    tree: online::Tree,
    /// The builder instead of the standings (C# ShowChampBuilder).
    builder: bool,
    local_round: Option<i32>,
    class: usize,
    count: usize,
    level: i32,
    rounds: usize,
    drivers_text: String,
    rounds_text: String,
    calendar: Vec<SeasonRound>,
    saved: Option<Snapshot>,
    profile: Option<PathBuf>,
    seen_revision: u64,
    message: Option<String>,
    confirm: Option<Confirm>,
}

impl Default for ChampionshipPage {
    fn default() -> Self {
        Self {
            grid:Default::default(),
            recording:false,
            dedicated:Default::default(),
            online:Default::default(),
            tree: Default::default(),
            builder: false,
            local_round: None,
            class: SORTED_CLASSES.first().copied().unwrap_or(0),
            count: 24,
            level: 5,
            rounds: 10,
            drivers_text: "24".into(),
            rounds_text: "10".into(),
            calendar: empty_calendar(10),
            saved: None,
            profile: None,
            seen_revision: 0,
            message: None,
            confirm: None,
        }
    }
}

impl ChampionshipPage {
    pub fn for_profile(profile: PathBuf) -> Self {
        Self {
            profile: Some(profile),
            ..Self::default()
        }
    }

    fn root(&self) -> Result<PathBuf, String> {
        Ok(match self.profile.as_ref() {
            Some(path) => path.clone(),
            None => crate::resources::data_root()?,
        }
        .join("Championship"))
    }

    fn refresh(&mut self) {
        let version = season::revision();
        if self.seen_revision == version {
            return;
        }
        self.seen_revision = version;
        match self.root().and_then(|r| Snapshot::current(&r)) {
            Ok(Some(s)) => self.select(s),
            Ok(None) => self.saved = None,
            Err(e) => self.message = Some(e),
        }
    }

    fn select(&mut self, next: Snapshot) {
        if self.saved.as_ref().is_none_or(|s| s.state.season_id != next.state.season_id)
            || !next.state.calendar.iter().any(|r| self.local_round == Some(r.round_number))
        {
            self.local_round = None;
        }
        if next.pending.is_some() {
            self.builder = true;
        }
        self.confirm = None;
        self.class = vehicle_classes::ALL
            .iter()
            .position(|c| c.file_name == next.state.vehicle_class_name)
            .unwrap_or(self.class);
        self.count = next.state.drivers.len().clamp(1, 30);
        self.level = next.state.difficulty_level.clamp(1, 10);
        self.rounds = next.state.calendar.len().max(1);
        self.drivers_text = self.count.to_string();
        self.rounds_text = self.rounds.to_string();
        self.calendar = next.state.calendar.clone();
        self.saved = Some(next);
    }

    /// Makes `next` the championship of this profile and says what happened.
    fn keep(&mut self, next: Result<Snapshot, String>, said: impl FnOnce(&Snapshot) -> String) {
        match next.and_then(|s| {
            s.activate(&self.root()?)?;
            Ok(s)
        }) {
            Ok(s) => {
                self.message = Some(said(&s));
                self.select(s);
            }
            Err(e) => self.message = Some(e),
        }
    }

    /// What the status line says when nothing happened yet (C# InitChampionshipTab).
    fn default_status(&self) -> String {
        let Some(s) = &self.saved else {
            return L::get(if TRACKS.all().is_empty() { "ui.champ.catalogue_empty" } else { "ui.champ.pick_class_hint" });
        };
        let engine = s.engine();
        if engine.is_finished() {
            if let Some(champion) = local::standings(&s.state).first() {
                return L::get_args(
                    "ui.champ.season_finished",
                    &[s.state.calendar.len().into(), champion.display().into(), champion.points.into()],
                );
            }
        }
        let done = s.state.calendar.iter().filter(|r| r.completed).count();
        L::get_args(
            "ui.champ.restored",
            &[s.state.drivers.len().into(), done.into(), s.state.calendar.len().into()],
        )
    }

    // ─── header ───────────────────────────────────────────────────────────

    fn header(&mut self, ui: &mut egui::Ui) {
        ui.horizontal(|ui| {
            ui.vertical(|ui| {
                ui.spacing_mut().item_spacing.y = 0.;
                look::bold(ui, L::get("x.championship"), 14., YELLOW);
                look::label(ui, L::get("x.standings_results_and_the_story_of_your"), 10., white(0x60));
            });
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Min), |ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                if self.builder {
                    if look::tinted(ui, L::get("ui.champ.standings"), YELLOW, true).clicked() {
                        self.builder = false;
                    }
                } else {
                    if look::red(ui, L::get("x.refresh_2"), true).clicked() {
                        self.tree.refresh();
                        self.seen_revision = 0;
                        self.refresh();
                    }
                    if look::tinted(ui, L::get("ui.champ.setup"), YELLOW, true).clicked() {
                        self.builder = true;
                    }
                }
            });
        });
        ui.add_space(10.);
    }

    /// A result whose car or circuit does not fit the round waits for a decision (the C# class-mismatch note, but here the
    /// round is only counted when you say so).
    fn pending_ui(&mut self, ui: &mut egui::Ui) {
        let root = self.root();
        let Some(s) = &self.saved else { return };
        let Some(result) = s.pending.as_ref() else { return };
        let expected = s
            .state
            .calendar
            .iter()
            .find(|r| r.round_number == result.round)
            .and_then(|r| TRACKS.find(Some(&r.track_key)))
            .map_or("—", |t| &t.display);
        let class = vehicle_classes::find_by_file_name(&s.state.vehicle_class_name)
            .map_or(s.state.vehicle_class_name.as_str(), |c| c.display_name);
        let mut decided = None;
        look::card(look::alpha(YELLOW, 0x10), 8, 10, 8).show(ui, |ui| {
            ui.set_width(ui.available_width());
            look::label(
                ui,
                L::get_args(
                    "ui.linux.result_mismatch",
                    &[result.car_class.as_str().into(), result.track.as_str().into(), class.into(), expected.into()],
                ),
                11.,
                YELLOW,
            );
            ui.add_space(6.);
            ui.add_enabled_ui(!self.recording, |ui| {
                ui.horizontal(|ui| {
                    if look::tinted(ui, L::get("ui.linux.continue"), YELLOW, true).clicked() {
                        decided = Some(true);
                    }
                    if look::button(ui, L::get("x.cancel"), 11., Color32::TRANSPARENT, white(0x80), (8., 6.), true).clicked() {
                        decided = Some(false);
                    }
                });
            });
        });
        if let Some(accept) = decided {
            if let Err(e) = root.and_then(|r| result.confirm(&r, accept)) {
                self.message = Some(e);
            }
        }
        ui.add_space(10.);
    }

    // ─── standings (C# ChampStandingsPanel) ───────────────────────────────

    fn standings(&mut self, ui: &mut egui::Ui, api: &std::sync::Arc<pitcrew_services::api::PitCrewApiClient>) {
        let mut online = api.is_logged_in() && std::env::var_os("PITCREW_OFFLINE").is_none();
        ui.horizontal_top(|ui| {
            ui.spacing_mut().item_spacing.x = 0.;
            let left = 300f32.min(ui.available_width() * 0.45);
            ui.allocate_ui_with_layout(egui::vec2(left, 0.), egui::Layout::top_down(egui::Align::Min), |ui| {
                look::card(white(0x08), 8, 12, 12).show(ui, |ui| {
                    ui.set_width(left - 24.);
                    look::bold(ui, L::get("x.championships"), 12., TEAL);
                    ui.add_space(8.);
                    if online {
                        self.tree.tree_ui(ui, api, self.saved.as_ref());
                        // Keep the profile readable while the server is empty or unavailable.
                        online = self.tree.has_seasons() || self.saved.is_none();
                    }
                    if !online {
                        local::tree(ui, self.saved.as_ref(), &mut self.local_round);
                    }
                });
            });
            ui.add_space(8.);
            let width = ui.available_width();
            ui.allocate_ui_with_layout(egui::vec2(width, 0.), egui::Layout::top_down(egui::Align::Min), |ui| {
                look::card(white(0x08), 8, 12, 12).show(ui, |ui| {
                    ui.set_width(width - 24.);
                    if online {
                        self.tree.detail_ui(ui, api);
                    } else {
                        local::details(ui, self.saved.as_ref(), self.local_round);
                    }
                });
            });
        });
    }

    // ─── builder (C# ChampBuilderPanel) ───────────────────────────────────

    fn career_ui(&mut self, ui: &mut egui::Ui) {
        let saved = self.saved.as_ref();
        let c = saved.and_then(|s| s.career.as_ref()).filter(|c| c.active);
        let ladder = career::ladder();
        let mut enabled = true;
        let (status, button) = match (c, saved) {
            (None, _) | (_, None) => (L::get("x.career_intro"), "x.career_start"),
            (Some(c), Some(s)) => {
                let step = c.step.clamp(0, ladder.len() as i32 - 1) as usize;
                let name = L::get(&format!("ui.career.step.{}", ladder[step].key));
                let running = c.current_season_id == s.state.season_id
                    && !c.current_season_id.is_empty()
                    && !s.state.calendar.is_empty()
                    && !s.engine().is_finished();
                if c.completed {
                    (L::get_args("ui.career.completed", &[c.season.into()]), "x.career_start")
                } else if running {
                    enabled = false;
                    let class = vehicle_classes::find_by_file_name(&s.state.vehicle_class_name)
                        .map_or(s.state.vehicle_class_name.as_str(), |c| c.display_name);
                    let total = s.state.calendar.len() as i32;
                    (
                        L::get_args(
                            "ui.career.status",
                            &[
                                (step + 1).into(),
                                ladder.len().into(),
                                name.into(),
                                c.season.into(),
                                class.into(),
                                s.state.current_round.min(total).into(),
                                total.into(),
                                career::player_position(&s.engine()).into(),
                                career::promotion_places().into(),
                            ],
                        ),
                        "x.career_next",
                    )
                } else if let Some(last) = c.history.last() {
                    (
                        L::get_args(
                            if last.promoted { "ui.career.promoted" } else { "ui.career.stayed" },
                            &[last.position.into(), name.into(), (step + 1).into(), ladder.len().into()],
                        ),
                        "x.career_next",
                    )
                } else {
                    (
                        L::get_args("ui.career.ready", &[(step + 1).into(), ladder.len().into(), name.into()]),
                        "x.career_next",
                    )
                }
            }
        };
        let active = c.is_some();
        let mut start = false;
        let mut stop = false;
        look::card(look::alpha(YELLOW, 0x10), 8, 10, 8).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal(|ui| {
                let buttons = 260f32.min(ui.available_width() * 0.4);
                ui.allocate_ui_with_layout(
                    egui::vec2(ui.available_width() - buttons, 0.),
                    egui::Layout::top_down(egui::Align::Min),
                    |ui| {
                        ui.spacing_mut().item_spacing.y = 0.;
                        look::bold(ui, L::get("x.career"), 12., YELLOW);
                        look::label(ui, status, 10., white(0xC0));
                    },
                );
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if active {
                        stop = look::button(ui, L::get("x.career_stop"), 10., Color32::TRANSPARENT, white(0x80), (8., 6.), true)
                            .clicked();
                    }
                    start = look::button(ui, L::get(button), 11., look::alpha(YELLOW, 0x30), YELLOW, (12., 6.), enabled)
                        .clicked();
                });
            });
            if !matches!(self.confirm, Some(Confirm::GenerateField)) {
                self.confirm_ui(ui, None);
            }
        });
        if stop {
            self.confirm = Some(Confirm::StopCareer);
        }
        if start {
            // Starting a career replaces a championship that is still running (C# CareerSeason_Click asks first).
            let replaces = self.saved.as_ref().is_some_and(|s| {
                let career_season = s.career.as_ref().is_some_and(|c| {
                    c.active && !c.completed && !c.current_season_id.is_empty() && c.current_season_id == s.state.season_id
                });
                let new_career = s.career.as_ref().is_none_or(|c| !c.active || c.completed);
                new_career && !career_season && !s.engine().is_finished()
            });
            if replaces {
                self.confirm = Some(Confirm::ReplaceWithCareer);
            } else {
                self.start_career();
            }
        }
    }
    fn confirm_ui(&mut self, ui: &mut egui::Ui, player: Option<String>) {
        if let Some(question) = self.confirm {
            ui.add_space(6.);
            look::label(
                ui,
                L::get(match question {
                    Confirm::ReplaceWithCareer | Confirm::GenerateField => "ui.career.replace_championship",
                    Confirm::StopCareer => "ui.career.stop_confirm",
                }),
                10.,
                YELLOW,
            );
            ui.horizontal(|ui| {
                if look::tinted(ui, L::get("ui.linux.continue"), YELLOW, true).clicked() {
                    self.confirm = None;
                    match question {
                        Confirm::ReplaceWithCareer => self.start_career(),
                        Confirm::StopCareer => self.stop_career(),
                        Confirm::GenerateField => self.generate(player),
                    }
                }
                if look::button(ui, L::get("x.cancel"), 11., Color32::TRANSPARENT, white(0x80), (8., 6.), true).clicked() {
                    self.confirm = None;
                }
            });
        }
    }
    fn start_career(&mut self) {
        let next = Snapshot::career_season(self.saved.as_ref(), &L::lang());
        self.keep(next, |s| {
            let Some(c) = &s.career else { return String::new() };
            let ladder = career::ladder();
            let step = c.step.clamp(0, ladder.len() as i32 - 1) as usize;
            let class = vehicle_classes::find_by_file_name(&s.state.vehicle_class_name)
                .map_or(s.state.vehicle_class_name.as_str(), |c| c.display_name);
            let tracks = s.state.calendar.iter().map(|r| r.track_display()).collect::<Vec<_>>().join(", ");
            L::get_args(
                "ui.career.season_started",
                &[
                    c.season.into(),
                    L::get(&format!("ui.career.step.{}", ladder[step].key)).into(),
                    class.into(),
                    s.state.calendar.len().into(),
                    s.state.drivers.len().into(),
                    s.state.difficulty_level.into(),
                    tracks.into(),
                ],
            )
        });
    }
    fn stop_career(&mut self) {
        let Some(s) = &self.saved else { return };
        let result = self.root().and_then(|r| {
            Snapshot::edit(&r, &s.state.season_id, |state| {
                let Some(c) = state.career.as_mut().filter(|c| c.active) else { return Ok(false) };
                c.active = false;
                Ok(true)
            })
        });
        if let Err(e) = result {
            self.message = Some(e);
        }
    }

    fn driver_count(&self) -> usize {
        self.drivers_text.trim().parse::<usize>().unwrap_or(24).clamp(1, seed_field_size())
    }
    /// Next to the driver box: where the limit is (C# UpdateDriverCountHint).
    fn driver_hint(&self) -> String {
        let class = vehicle_classes::ALL[self.class];
        let liveries = LIVERIES.get_liveries(class.file_name).len();
        if liveries == 0 {
            return L::get_args("ui.champ.drivers_max", &[seed_field_size().into()]);
        }
        if self.driver_count() > liveries {
            L::get_args("ui.champ.class_has_cars", &[class.display_name.into(), liveries.into()])
        } else {
            L::get_args("ui.champ.drivers_max", &[seed_field_size().min(liveries).into()])
        }
    }

    /// Class, level, AI drivers and the buttons that make, write and start the championship.
    fn setup_row(&mut self, ui: &mut egui::Ui, api: &std::sync::Arc<pitcrew_services::api::PitCrewApiClient>) {
        let caption = |ui: &mut egui::Ui, key: &str| {
            ui.add(egui::Label::new(look::text(L::get(key), 11., white(0xA0))).selectable(false));
        };
        look::card(white(0x08), 8, 12, 12).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal_wrapped(|ui| {
                caption(ui, "x.class_2");
                egui::ComboBox::from_id_salt("champ-class")
                    .width(240.)
                    .selected_text(look::text(vehicle_classes::ALL[self.class].display_name, 11., Color32::WHITE))
                    .show_ui(ui, |ui| {
                        for i in SORTED_CLASSES.iter() {
                            ui.selectable_value(&mut self.class, *i, vehicle_classes::ALL[*i].display_name);
                        }
                    });
                ui.add_space(12.);
                caption(ui, "x.level_2");
                ui.scope(|ui| {
                    ui.spacing_mut().slider_width = 150.;
                    ui.add(egui::Slider::new(&mut self.level, 1..=10).show_value(false));
                });
                ui.add_sized(
                    [26., 18.],
                    egui::Label::new(look::text(self.level.to_string(), 12., TEAL).strong()).selectable(false),
                );
            });
            ui.add_space(6.);
            ui.horizontal_wrapped(|ui| {
                caption(ui, "x.ai_drivers");
                if look::text_box(ui, &mut self.drivers_text, 60.).changed() {
                    self.count = self.driver_count();
                }
                ui.add(egui::Label::new(look::text(self.driver_hint(), 10., muted())).selectable(false));
                ui.add_space(12.);
                ui.spacing_mut().item_spacing.x = 6.;
                if look::red(ui, L::get("x.generate_field"), true).clicked() {
                    if self.saved.as_ref().is_some_and(|s| s.state.calendar.iter().any(|r| !r.completed)) {
                        self.confirm = Some(Confirm::GenerateField);
                    } else {
                        self.generate(api.username());
                    }
                }
                if look::tinted(ui, L::get("x.to_game_folder"), TEAL, true).clicked() {
                    self.message = Some(self.grid.export_to_game(self.saved.as_ref()));
                }
                let can_start = self
                    .saved
                    .as_ref()
                    .is_none_or(|s| s.state.calendar.is_empty() || s.state.current_round <= s.state.calendar.len() as i32);
                let active = self.saved.as_ref().is_some_and(|s| s.active);
                let start = L::get(if active { "ui.voicelab.stop" } else { "x.start_championship" });
                if look::tinted(ui, start, YELLOW, can_start).clicked() {
                    self.toggle_active();
                }
                self.online.sync_button(ui, api, self.saved.as_ref());
                if look::button(ui, "📂 championship.json", 11., white(0x18), white(0xA0), (12., 6.), true).clicked() {
                    if let Some(path) = rfd::FileDialog::new().add_filter("championship.json", &["json"]).pick_file() {
                        self.keep(Snapshot::from_files(&path), |s| {
                            let completed = s.state.calendar.iter().filter(|r| r.completed).count();
                            L::get_args(
                                "ui.champ.restored",
                                &[s.state.drivers.len().into(), completed.into(), s.state.calendar.len().into()],
                            )
                        });
                    }
                }
            });
            if self.confirm == Some(Confirm::GenerateField) {
                self.confirm_ui(ui, api.username());
            }
        });
    }
    fn generate(&mut self, player: Option<String>) {
        let count = self.driver_count();
        let mut calendar = self.calendar.clone();
        for (i, r) in calendar.iter_mut().enumerate() {
            r.round_number = i as i32 + 1;
            r.completed = false;
        }
        let prior = self.saved.as_ref().and_then(|s| s.career.clone());
        let level = self.level;
        let rounds = calendar.len();
        let planned = calendar.iter().filter(|r| !r.track_key.trim().is_empty()).count();
        let mut next = Snapshot::generate(vehicle_classes::ALL[self.class], count, level, calendar, &L::lang(), prior);
        next.state.player.name = player.unwrap_or_default();
        self.keep(Ok(next), |s| {
            L::get_args(
                if planned < rounds { "ui.champ.generated_pending" } else { "ui.champ.generated_ready" },
                &[s.state.drivers.len().into(), level.into(), rounds.into(), planned.into()],
            )
        });
    }
    /// Start: the championship counts the rounds you drive (and goes to the server when logged in); Stop pauses that.
    fn toggle_active(&mut self) {
        let root = self.root();
        let Some(s) = &self.saved else {
            self.message = Some(L::get("ui.champ.generate_first"));
            return;
        };
        let active = s.active;
        if let Err(e) = root.and_then(|r| {
            Snapshot::edit(&r, &s.state.season_id, |state| {
                if state.active != active {
                    return Ok(false);
                }
                state.active = !active;
                Ok(true)
            })
        }) {
            self.message = Some(e);
        }
    }

    // A race may have been driven out of order. Never truncate a completed round.
    fn apply_round_count(&mut self) -> bool {
        let minimum = self.calendar.iter().rposition(|r| r.completed).map_or(1, |i| i + 1);
        let requested = self.rounds_text.trim().parse::<usize>().ok()
            .filter(|n| (1..=50).contains(n)).unwrap_or(self.rounds).max(minimum);
        self.rounds_text = requested.to_string();
        if requested == self.rounds {
            return false;
        }
        self.rounds = requested;
        self.calendar.truncate(requested);
        while self.calendar.len() < requested {
            self.calendar.push(SeasonRound::new(self.calendar.len() as i32 + 1, "", RoundTrackSource::Unset));
        }
        true
    }

    /// The calendar: which circuit, how long, what Carlo has to know about the race, which sessions.
    fn calendar_ui(&mut self, ui: &mut egui::Ui) {
        let mut edited = false;
        look::card(white(0x08), 8, 8, 8).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal(|ui| {
                ui.add_space(4.);
                look::bold(ui, L::get("x.calendar"), 12., TEAL);
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    // Wait for enter/blur to avoid cutting a calendar back to one while entering "15".
                    if look::text_box(ui, &mut self.rounds_text, 48.).lost_focus() {
                        edited |= self.apply_round_count();
                    }
                    ui.add(egui::Label::new(look::text(L::get("x.races"), 11., white(0xA0))).selectable(false));
                });
            });
            ui.add_space(6.);
            let grid = look::Grid {
                widths: vec![
                    Some(52.), None, Some(58.), Some(50.), Some(50.), Some(50.), Some(46.), Some(100.), Some(46.),
                    Some(34.), Some(34.), Some(34.), Some(80.),
                ],
                height: 22.,
            };
            let tip = |key: &str| Some(L::get(key));
            grid.table(
                ui,
                "champ-calendar",
                180.,
                &[
                    (L::get("x.round"), None),
                    (L::get("x.circuit_2"), None),
                    (L::get("x.laps_5"), None),
                    (L::get("x.min"), tip("x.timed_race_number_of_minutes_0_by_laps")),
                    (L::get("x.fu"), tip("x.fuel_consumption_0_off_1_normal_2_double")),
                    (L::get("x.ty"), tip("x.tyre_wear_0_off_1_normal_3_three_times_a")),
                    (L::get("x.stops"), tip("x.mandatory_pit_stops")),
                    (L::get("x.weather"), None),
                    (L::get("x.lap_4"), tip("x.around_which_lap_the_weather_changes_0_u")),
                    (L::get("x.pr"), None),
                    (L::get("x.q"), None),
                    (L::get("x.r"), None),
                    (L::get("x.source"), None),
                ],
                |ui| {
                    ui.style_mut().override_text_style = None;
                    for (index, round) in self.calendar.iter_mut().enumerate() {
                        edited |= Self::calendar_row(ui, &grid, index, round);
                    }
                },
            );
            ui.add_space(8.);
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                if look::button(ui, L::get("x.fill_randomly"), 11., look::alpha(TEAL, 0x18), TEAL, (10., 5.), true).clicked() {
                    edited |= self.fill_randomly();
                }
                if look::button(ui, L::get("x.clear"), 11., white(0x18), white(0xA0), (10., 5.), true).clicked() {
                    for round in self.calendar.iter_mut().filter(|r| !r.completed) {
                        round.track_key.clear();
                        round.track_source = RoundTrackSource::Unset;
                    }
                    self.message = Some(L::get("ui.champ.cleared"));
                    edited = true;
                }
            });
            ui.add_space(10.);
            let round = if let Some(season) = &self.saved {
                season
                    .state
                    .calendar
                    .iter()
                    .find(|r| r.round_number == season.state.current_round)
                    .or_else(|| season.state.calendar.first())
                    .map(|r| {
                        dedicated::Round::from_calendar(
                            r,
                            &season.state.vehicle_class_name,
                            season.state.drivers.len(),
                            season.state.difficulty_level,
                        )
                    })
            } else {
                self.calendar.first().map(|r| {
                    dedicated::Round::from_calendar(r, vehicle_classes::ALL[self.class].file_name, self.count, self.level)
                })
            };
            self.dedicated.ui(ui, round);
        });
        if edited {
            let location = self.root();
            if let Some(season) = self
                .saved
                .as_mut()
                .filter(|s| s.state.vehicle_class_name == vehicle_classes::ALL[self.class].file_name)
            {
                if let Err(e) = location.and_then(|root| season.update_calendar(&root, &self.calendar)) {
                    self.message = Some(e);
                }
                self.calendar = season.state.calendar.clone();
                self.rounds = self.calendar.len().max(1);
                self.rounds_text = self.rounds.to_string();
            }
        }
    }
    /// One round of the calendar; true when something in it changed.
    fn calendar_row(ui: &mut egui::Ui, grid: &look::Grid, index: usize, round: &mut SeasonRound) -> bool {
        let before = round.clone();
        let completed = round.completed;
        let cell = white(0xD0);
        grid.row(ui, look::Grid::stripe(index), |ui, column| {
            if completed {
                ui.disable();
            }
            let n = round.round_number;
            match column {
                0 => {
                    ui.add(egui::Label::new(look::text(if completed { format!("{n} ✓") } else { n.to_string() }, 11., cell)).selectable(false));
                }
                1 => {
                    let current = TRACKS.find(Some(&round.track_key)).map_or(String::new(), |t| t.display.clone());
                    egui::ComboBox::from_id_salt(("champ-track", n))
                        .width(ui.available_width() - 2.)
                        .truncate()
                        .selected_text(look::text(current, 11., cell))
                        .show_ui(ui, |ui| {
                            for (key, display) in SORTED_TRACKS.iter() {
                                if ui.selectable_label(round.track_key == *key, display).clicked() && round.track_key != *key {
                                    round.track_key.clone_from(key);
                                    round.track_source = RoundTrackSource::Chosen;
                                }
                            }
                        });
                }
                2 => {
                    let mut laps = round.laps();
                    if ui.add(egui::DragValue::new(&mut laps).range(0..=999)).changed() {
                        round.set_laps(laps);
                    }
                }
                3 => {
                    let mut minutes = round.race_minutes();
                    if ui.add(egui::DragValue::new(&mut minutes).range(0..=1440)).changed() {
                        round.set_race_minutes(minutes);
                    }
                }
                4 => {
                    let mut v = round.fuel_multiplier();
                    if ui.add(egui::DragValue::new(&mut v).range(0.0..=100.0).speed(0.1)).changed() {
                        round.set_fuel_multiplier(v);
                    }
                }
                5 => {
                    let mut v = round.tyre_wear_multiplier();
                    if ui.add(egui::DragValue::new(&mut v).range(0.0..=100.0).speed(0.1)).changed() {
                        round.set_tyre_wear_multiplier(v);
                    }
                }
                6 => {
                    let mut stops = round.mandatory_stops();
                    if ui.add(egui::DragValue::new(&mut stops).range(0..=5)).changed() {
                        round.set_mandatory_stops(stops);
                    }
                }
                7 => {
                    egui::ComboBox::from_id_salt(("round-weather", n))
                        .width(ui.available_width() - 2.)
                        .truncate()
                        .selected_text(look::text(weather_word(&round.weather), 10., cell))
                        .show_ui(ui, |ui| {
                            for (value, key) in WEATHER {
                                ui.selectable_value(&mut round.weather, value.to_owned(), L::get(key));
                            }
                        });
                }
                8 => {
                    let mut change = round.weather_change_lap();
                    if ui.add(egui::DragValue::new(&mut change).range(0..=999)).changed() {
                        round.set_weather_change_lap(change);
                    }
                }
                9 => {
                    ui.checkbox(&mut round.has_practice, "").on_hover_text(L::get("x.free_practice"));
                }
                10 => {
                    ui.checkbox(&mut round.has_qualifying, "").on_hover_text(L::get("x.qualifying"));
                }
                11 => {
                    ui.checkbox(&mut round.has_race, "").on_hover_text(L::get("x.race"));
                }
                _ => {
                    ui.add(egui::Label::new(look::text(source_word(round.track_source), 11., cell)).truncate().selectable(false));
                }
            }
        });
        before != *round
    }
    /// Fills only the empty rounds: a chosen or recognised circuit stays (C# ChampFillCalendar_Click).
    fn fill_randomly(&mut self) -> bool {
        let shuffled = season::shuffled_calendar(TRACKS.all().len(), &mut DotNetRandom::from_clock());
        let occupied: std::collections::HashSet<_> = self
            .calendar
            .iter()
            .filter(|r| !r.track_key.trim().is_empty())
            .map(|r| r.track_key.to_lowercase())
            .collect();
        let pool: Vec<_> = shuffled
            .into_iter()
            .filter(|r| !occupied.contains(&r.track_key.to_lowercase()))
            .collect();
        if pool.is_empty() {
            self.message = Some(L::get("ui.champ.no_tracks"));
            return false;
        }
        let mut filled = 0;
        for r in self.calendar.iter_mut().filter(|r| !r.completed && r.track_key.trim().is_empty()) {
            r.track_key = pool[filled % pool.len()].track_key.clone();
            r.track_source = RoundTrackSource::Random;
            filled += 1;
        }
        self.message = Some(if filled > 0 {
            L::get_args("ui.champ.filled", &[filled.into()])
        } else {
            L::get("ui.champ.all_set")
        });
        filled > 0
    }

    /// The field: the AI drivers and their skills (C# ChampDriverGrid).
    fn field_ui(&mut self, ui: &mut egui::Ui) {
        look::card(white(0x08), 8, 8, 8).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal(|ui| {
                ui.add_space(4.);
                look::bold(
                    ui,
                    L::get_args("ui.champ.field_header", &[vehicle_classes::ALL[self.class].display_name.into()]),
                    12.,
                    TEAL,
                );
            });
            ui.add_space(6.);
            let grid = look::Grid {
                widths: vec![None, Some(60.), Some(80.), Some(90.), Some(80.), Some(90.), Some(110.)],
                height: 20.,
            };
            let drivers = self.saved.as_ref().map(|s| s.state.drivers.as_slice()).unwrap_or_default();
            grid.table(
                ui,
                "champ-field",
                160.,
                &["x.driver", "x.country", "x.race", "x.qualifying", "x.aggression", "x.consistency_2", "x.reliability"]
                    .map(|k| (L::get(k), None)),
                |ui| {
                    if drivers.is_empty() {
                        ui.set_min_height(160.);
                    }
                    for (index, d) in drivers.iter().enumerate() {
                        let cells = [
                            d.name().to_owned(),
                            d.country().to_owned(),
                            look::number(f64::from(d.race_skill()), "N4"),
                            look::number(f64::from(d.qualifying_skill()), "N4"),
                            look::number(f64::from(d.aggression()), "N4"),
                            look::number(f64::from(d.consistency()), "N4"),
                            look::number(f64::from(d.vehicle_reliability()), "N4"),
                        ];
                        grid.row(ui, look::Grid::stripe(index), |ui, column| {
                            ui.add(
                                egui::Label::new(look::text(cells[column].clone(), 11., white(0xD0)))
                                    .truncate()
                                    .selectable(false),
                            );
                        });
                    }
                },
            );
        });
    }

    fn builder_ui(&mut self, ui: &mut egui::Ui, api: &std::sync::Arc<pitcrew_services::api::PitCrewApiClient>) {
        let recording = self.recording;
        ui.add_enabled_ui(!recording, |ui| {
            // Intro: the AC grid, the career
            look::label(ui, L::get("x.build_the_ai_field_write_custom_ai_drive"), 10., white(0x80));
            ui.add_space(8.);
            look::card(look::alpha(RED, 0x10), 8, 10, 8).show(ui, |ui| {
                ui.set_width(ui.available_width());
                look::bold(ui, L::get("ui.ac_ai.title"), 12., RED);
                ui.add_space(6.);
                self.grid.ac_ui(ui, self.saved.as_ref(), self.count, self.level, recording);
            });
            ui.add_space(8.);
            let pending = self.saved.as_ref().is_some_and(|s| s.pending.is_some());
            ui.add_enabled_ui(!pending, |ui| {
                self.career_ui(ui);
                ui.add_space(12.);
                self.setup_row(ui, api);
                ui.add_space(10.);
                self.calendar_ui(ui);
            });
            ui.add_space(8.);
            self.field_ui(ui);
        });
        if let Some(m) = self.grid.message.take() {
            self.message = Some(m);
        }
        ui.add_space(8.);
        let status = self.message.clone().unwrap_or_else(|| self.default_status());
        ui.horizontal(|ui| {
            ui.add_space(2.);
            look::label(ui, status, 10., white(0x80));
        });
        if let Some(server) = self.online.status() {
            ui.horizontal(|ui| {
                ui.add_space(2.);
                look::label(ui, server, 10., white(0x80));
            });
        }
        ui.add_space(8.);
        egui::CollapsingHeader::new(look::text("Automobilista 2", 11., white(0xA0)))
            .id_salt("champ-ams2-more")
            .show(ui, |ui| self.grid.ams2_ui(ui, self.saved.as_ref(), recording));
    }

    pub fn tick_online(&mut self, api:&std::sync::Arc<pitcrew_services::api::PitCrewApiClient>,recording:impl Fn()->bool+Send+Sync+'static){
        self.recording=recording();
        if let Ok(path)=self.root(){self.grid.tick(&path,api,self.recording);self.online.tick(path,api,recording);}
    }
    pub fn suspend_online(&mut self)->bool { self.grid.suspend() & self.online.suspend() }
    pub fn race_started(&mut self,start:(String,i32)){self.online.race_started(start);}

    /// DASH TAB 6: the header with Set up / Standings / Refresh, then the standings tree or the builder.
    pub fn ui(&mut self, ui: &mut egui::Ui, api:&std::sync::Arc<pitcrew_services::api::PitCrewApiClient>) {
        self.refresh();
        egui::Frame::new().inner_margin(egui::Margin::same(15)).show(ui, |ui| {
            ui.set_width(ui.available_width());
            self.header(ui);
            if let (Ok(root), Some(season)) = (self.root(), self.saved.as_ref().filter(|s| s.active)) {
                if let Some(message) = capture::session_notice(&root, &season.state.season_id) {
                    ui.add(egui::Label::new(look::text(message, 11., YELLOW)).wrap());
                    ui.add_space(6.);
                }
            }
            self.pending_ui(ui);
            if self.builder {
                self.builder_ui(ui, api);
            } else {
                self.standings(ui, api);
            }
        });
    }
}

#[cfg(test)]
mod layout_tests {
    use super::*;

    #[test]
    fn fifty_calendar_rows_keep_their_width_and_scroll_with_the_header() {
        for width in [1060., 530.] {
            let ctx = egui::Context::default();
            let mut page = ChampionshipPage::default();
            page.rounds_text = "50".into();
            assert!(page.apply_round_count());
            let longest = SORTED_TRACKS.iter().max_by_key(|(_, label)| label.len()).unwrap();
            for entry in &mut page.calendar {
                entry.track_key.clone_from(&longest.0);
                entry.set_race_minutes(1440);
                entry.set_fuel_multiplier(100.);
                entry.weather = "Regen verwacht".to_owned();
            }
            let mut draw = |events| {
                let input = egui::RawInput {
                    screen_rect: Some(egui::Rect::from_min_size(egui::Pos2::ZERO, egui::vec2(width, 720.))),
                    events,
                    ..Default::default()
                };
                let out = ctx.run(input, |ctx| {
                    egui::CentralPanel::default().show(ctx, |ui| page.calendar_ui(ui));
                });
                let rows: Vec<_> = out.shapes.iter().filter_map(|s| match &s.shape {
                    egui::Shape::Rect(r) if r.rect.height() == 22. && r.rect.width() > 500.
                        && [white(0x18), look::Grid::stripe(0), look::Grid::stripe(1)].contains(&r.fill) =>
                            Some(r.rect),
                    _ => None,
                }).collect();
                assert_eq!(rows.len(), 51);
                let header = rows[0];
                assert!(rows.iter().all(|r| r.x_range() == header.x_range()));
                // Verify a real numeric input after the flexible Circuit column.
                let starts: Vec<_> = out.shapes.iter().filter_map(|s| match &s.shape {
                    egui::Shape::Text(t) if t.galley.text() == "1440" => Some(t.pos.x),
                    _ => None,
                }).collect();
                assert!(starts.len() > 2);
                assert!(starts.iter().all(|x| (x - starts[0]).abs() < 0.1));
                header
            };
            let header = draw(vec![]);
            if width > 1000. {
                assert!(header.right() <= width);
            } else {
                assert!(header.right() > width);
                draw(vec![
                    egui::Event::PointerMoved(egui::pos2(200., 150.)),
                    egui::Event::MouseWheel {
                        unit: egui::MouseWheelUnit::Point,
                        delta: egui::vec2(-1000., 0.),
                        modifiers: egui::Modifiers::NONE,
                    },
                ]);
                assert!(draw(vec![]).left() < header.left());
            }
        }
    }
}
