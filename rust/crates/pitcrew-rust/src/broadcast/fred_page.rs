//! Fred & Ed's page as the C# "DASH TAB 3": the sub-tabs Reports and Real races. Reports: the race report of the
//! session picked (the six session tiles, the four rating tiles and the lap times, LoadFredDataAsync). Real races:
//! a series and a season, the races of it, and a race's results with Fred & Ed's text (LoadFredRealRacesTabAsync,
//! OpenRealRaceReportAsync).
use crate::engineering::style::{self, Card, GOLD, RED, TEAL};
use eframe::egui::{self, Color32, RichText};
use pitcrew_services::{
    api::{dto::DriverRatings, PitCrewApiClient, SetupCapabilityAuth},
    phrases::L,
    storage::{dotnet::DateTime, telemetry_models::SyncLapTime},
};
use serde_json::Value;
use std::{
    collections::HashMap,
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc, Arc,
    },
    thread,
};

#[derive(Clone, Copy, PartialEq, Eq, Default)]
pub enum FredTab {
    #[default]
    Reports,
    RealRaces,
}

/// The FredSubTab header bar. Returns the sub-tab shown.
pub(super) fn sub_tabs(ui: &mut egui::Ui, tab: &mut FredTab) {
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = 4.;
        if style::sub_tab(ui, &L::get("x.reports"), *tab == FredTab::Reports) {
            *tab = FredTab::Reports;
        }
        if style::sub_tab(ui, &L::get("x.real_races"), *tab == FredTab::RealRaces) {
            *tab = FredTab::RealRaces;
        }
    });
    ui.add_space(10.);
}

// ── Reports ──

#[derive(Default)]
struct Online {
    ratings: Option<DriverRatings>,
    crashes: Option<i32>,
    commentary: Option<String>,
}

fn crash_count(response: &Value) -> Option<i32> {
    let wrapper = response.get("analysis")?;
    let details = wrapper.get("analysis_json").filter(|v| v.is_object()).unwrap_or(wrapper);
    let count = details["safety_metrics"].get("crash_count").or_else(|| details.get("crash_count"))?;
    let n: i32 = match count {
        Value::Number(n) => n.as_i64()?.try_into().ok()?,
        Value::String(n) => n.trim().parse().ok()?,
        _ => return None,
    };
    (n >= 0).then_some(n)
}

fn load_online(api: &PitCrewApiClient, auth: &Arc<SetupCapabilityAuth>, server: i32, lang: &str, cancel: &AtomicBool) -> Online {
    let active = || !cancel.load(Ordering::Acquire)
        && std::env::var_os("PITCREW_OFFLINE").is_none()
        && api.capability_auth().is_some_and(|a| Arc::ptr_eq(&a, auth));
    let mut report = Online::default();
    if server > 0 && active() {
        report.commentary = api.fred_advice_as(auth, server, lang)
            .map(|v| s(&v, "advice")).filter(|v| !v.trim().is_empty() && v.trim() != "—");
    }
    if server > 0 && active() {
        report.crashes = api.session_analysis_as(auth, server).as_ref().and_then(crash_count);
    }
    if active() {
        report.ratings = api.ratings_as(auth);
    }
    report
}

#[derive(Default)]
pub(super) struct Reports {
    key: Option<(i32, i32, String)>,
    profile: std::sync::Weak<SetupCapabilityAuth>,
    pending: Option<mpsc::Receiver<Online>>,
    cancel: Arc<AtomicBool>,
    online: Online,
}

impl Drop for Reports {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}

impl Reports {
    pub(super) fn clear(&mut self) {
        if self.key.is_some() {
            *self = Self::default();
        }
    }

    fn update(&mut self, ui: &egui::Ui, api: &Arc<PitCrewApiClient>, local: i32, server: i32) {
        let auth = api.capability_auth().filter(|_| std::env::var_os("PITCREW_OFFLINE").is_none());
        let profile = auth.as_ref().map(Arc::downgrade).unwrap_or_default();
        let key = (local, server, L::lang());
        if self.key.as_ref() != Some(&key) || !self.profile.ptr_eq(&profile) {
            *self = Self::default();
            self.profile = profile;
            if let Some(auth) = auth {
                let (tx, rx) = mpsc::sync_channel(1);
                let (api, cancel, lang) = (api.clone(), self.cancel.clone(), key.2.clone());
                thread::spawn(move || {
                    let _ = tx.send(load_online(&api, &auth, server, &lang, &cancel));
                });
                self.pending = Some(rx);
            }
            self.key = Some(key);
        }
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(report) => {
                    self.online = report;
                    self.pending = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => self.pending = None,
                Err(mpsc::TryRecvError::Empty) => ui.ctx().request_repaint_after(std::time::Duration::from_millis(200)),
            }
        }
    }

    /// Show local timing and commentary without waiting for the network.
    pub(super) fn ui(
        &mut self,
        ui: &mut egui::Ui,
        sessions: &mut crate::sessions::Sessions,
        api: &Arc<PitCrewApiClient>,
    ) {
        let Some(r) = sessions.fred_data() else {
            self.clear();
            return;
        };
        let id = r.session.id;
        self.update(ui, api, id, r.server);
        let crashes = self.online.crashes.or(r.crashes);
        let best_lap = r.laps.iter().filter(|l| l.valid && l.lap_time > 0.)
            .map(|l| l.lap_time).reduce(f32::min).unwrap_or_default();
        ui.add_space(10.);
        ui.label(style::text(L::get("x.fred_ed_race_report"), 12., RED).strong());
        ui.add_space(10.);
        let dash = || "—".to_string();
        let big = |s: String, c: Color32| RichText::new(s).size(18.).strong().color(c);
        let tiles = [
            ("x.circuit", RichText::new(if r.session.track.is_empty() { dash() } else { r.session.track.clone() }).size(14.).strong().color(Color32::WHITE)),
            ("x.car", RichText::new(if r.session.car.is_empty() { dash() } else { r.session.car.clone() }).size(14.).strong().color(Color32::WHITE)),
            ("x.laps", big(r.laps.len().to_string(), TEAL)),
            ("x.duration", big(duration_text(r.minutes), Color32::WHITE)),
            ("x.best_lap_2", big(format_lap_time(best_lap), TEAL)),
            ("x.crashes", big(crashes.map_or_else(dash, |c| c.to_string()), style::CORAL)),
        ];
        for row in tiles.chunks(3) {
            ui.columns(3, |columns| {
                for (column, (key, value)) in columns.iter_mut().zip(row) {
                    style::tile(column, style::white(0x15), &L::get(key), 9., value.clone());
                }
            });
            ui.add_space(6.);
        }
        ui.add_space(6.);
        let rating = self.online.ratings.as_ref();
        let ratings = [
            ("x.safety_rating", big(rating.map_or_else(dash, |x| format!("{:.1}", x.safety_rating).replace('.', L::culture().decimal)), TEAL)),
            ("x.class", big(rating.map_or_else(dash, |x| x.safety_class.clone()), GOLD)),
            ("x.total_xp", big(rating.map_or_else(dash, |x| format_number(x.total_xp)), Color32::WHITE)),
            ("x.level", big(rating.map_or_else(dash, |x| x.xp_level.clone()), GOLD)),
        ];
        ui.columns(4, |columns| {
            for (column, (key, value)) in columns.iter_mut().zip(ratings) {
                style::tile(column, style::white(0x15), &L::get(key), 9., value);
            }
        });
        ui.add_space(12.);
        lap_table(ui, r.laps);
        ui.add_space(10.);
        ui.label(style::text(L::get("x.fred_ed_s_commentary"), 10., GOLD).strong());
        ui.add_space(6.);
        if let Some(text) = &self.online.commentary {
            dialogue(ui, text, true);
        } else {
            // Do not pay for a second AI report while the official one is loading.
            let use_ai = self.pending.is_none() && std::env::var_os("PITCREW_OFFLINE").is_none();
            sessions.fred_commentary(ui, id, use_ai);
        }
    }
}

/// FredLapTimesPanel: lap, time, valid, delta to the best valid lap; the best in teal, invalid laps grey and struck.
pub(super) fn lap_table(ui: &mut egui::Ui, laps: &[SyncLapTime]) {
    if laps.is_empty() {
        return;
    }
    ui.label(style::text(L::get("x.lap_times"), 10., style::PALE).strong());
    ui.add_space(6.);
    let widths = [50., 110., 55., 90.];
    let row = |ui: &mut egui::Ui, cells: [RichText; 4]| {
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 0.;
            for (w, cell) in widths.iter().zip(cells) {
                ui.allocate_ui_with_layout(
                    egui::vec2(*w, 15.),
                    egui::Layout::left_to_right(egui::Align::Center),
                    |ui| {
                        ui.set_width(*w);
                        ui.add(egui::Label::new(cell).truncate());
                    },
                );
            }
        });
    };
    let head = |key: &str| style::text(L::get(key), 9., style::white(0x60)).strong();
    row(ui, [head("x.lap"), head("x.time"), head("x.valid"), head("x.delta_2")]);
    ui.add_space(4.);
    for line in lap_rows(laps) {
        let fg = if line.best {
            TEAL
        } else if !line.valid {
            style::GREY
        } else {
            Color32::WHITE
        };
        let weight = |t: RichText| if line.best { t.strong() } else { t };
        let mut time = weight(style::text(line.time, 10., fg));
        if !line.valid {
            time = time.strikethrough();
        }
        row(
            ui,
            [
                weight(style::text(line.lap.to_string(), 10., fg)),
                time,
                style::text(if line.valid { "✓" } else { "✗" }, 10., if line.valid { TEAL } else { RED }),
                style::text(line.delta, 10., line.delta_colour),
            ],
        );
    }
}

struct LapRow {
    lap: i32,
    time: String,
    valid: bool,
    best: bool,
    delta: String,
    delta_colour: Color32,
}

/// The rows of the lap table as LoadFredDataAsync builds them.
fn lap_rows(laps: &[SyncLapTime]) -> Vec<LapRow> {
    let best = laps
        .iter()
        .filter(|l| l.lap_time > 0. && l.valid)
        .map(|l| l.lap_time)
        .fold(f32::MAX, f32::min);
    laps.iter()
        .map(|l| {
            let known = best < f32::MAX;
            let is_best = l.valid && l.lap_time > 0. && known && (l.lap_time - best).abs() < 0.001;
            let delta = if l.lap_time > 0. && known { l.lap_time - best } else { 0. };
            LapRow {
                lap: l.lap_number,
                time: format_lap_time(l.lap_time),
                valid: l.valid,
                best: is_best,
                delta: if is_best {
                    L::get("ui.circuit.best_marker")
                } else if delta > 0. {
                    format!("+{delta:.3}")
                } else {
                    "—".into()
                },
                delta_colour: if is_best {
                    TEAL
                } else if delta > 0. {
                    RED
                } else {
                    style::GREY
                },
            }
        })
        .collect()
}

/// FormatLapTime: "1:42.317", under a minute "58.004", "—" for nothing or more than ten minutes.
pub(crate) fn format_lap_time(seconds: f32) -> String {
    if !(seconds > 0. && seconds <= 600.) {
        return "—".into();
    }
    let ms = (f64::from(seconds) * 1000.).round() as i64;
    let (minutes, secs, millis) = (ms / 60_000, (ms / 1000) % 60, ms % 1000);
    if minutes > 0 {
        format!("{minutes}:{secs:02}.{millis:03}")
    } else {
        format!("{secs}.{millis:03}")
    }
}

/// FormatNumber: 1.2K, 3.4M.
pub(crate) fn format_number(n: i32) -> String {
    if n >= 1_000_000 {
        format!("{:.1}M", f64::from(n) / 1_000_000.)
    } else if n >= 1_000 {
        format!("{:.1}K", f64::from(n) / 1_000.)
    } else {
        n.to_string()
    }
}

/// The duration tile: "1h 12m", under an hour "42m 7s"; "—" when unknown.
pub(crate) fn duration_text(minutes: f32) -> String {
    if !(minutes > 0.) {
        return "—".into();
    }
    let total = (f64::from(minutes) * 60.).round() as i64;
    let (h, m, s) = (total / 3600, (total / 60) % 60, total % 60);
    if h >= 1 {
        format!("{h}h {m}m")
    } else {
        format!("{m}m {s}s")
    }
}

/// Fred & Ed's text in blocks: Ed's paragraphs blue, Fred's yellow (RenderFredEdDialogue).
pub(crate) fn dialogue(ui: &mut egui::Ui, text: &str, ed_with_space: bool) {
    for para in text.split("\n\n").map(str::trim).filter(|p| !p.is_empty()) {
        let lower = para.to_lowercase();
        let ed = lower.starts_with("ed:") || (ed_with_space && lower.starts_with("ed "));
        let colour = if ed { style::ED_BLUE } else { GOLD };
        Card::new()
            .fill(style::alpha(colour, 0x0F))
            .bar(colour)
            .radius(6)
            .padding(12, 8)
            .below(6.)
            .show(ui, |ui| {
                style::wrap(ui, para, 11., Color32::from_rgb(0xDD, 0xDD, 0xDD));
            });
    }
}

// ── Real races ──

/// RaceSeries: key, label, emoji, first season.
const SERIES: [(&str, &str, &str, i32); 6] = [
    ("f1", "Formula 1", "\u{1F3CE}\u{FE0F}", 2005),
    ("motogp", "MotoGP", "\u{1F3CD}\u{FE0F}", 2024),
    ("formula_e", "Formula E", "\u{26A1}", 2024),
    ("indycar", "IndyCar", "\u{1F1FA}\u{1F1F8}", 2024),
    ("wec", "WEC", "\u{1F3C1}", 2024),
    ("nascar", "NASCAR", "\u{1F985}", 2024),
];

fn current_year() -> i32 {
    DateTime::utc_now().to_seconds_text()[..4].parse().unwrap_or(2026)
}

pub(super) struct RealRaces {
    selected: Option<String>,
    language: String,
    profile: std::sync::Weak<SetupCapabilityAuth>,
    series: &'static str,
    season: i32,
    cache: HashMap<String, Option<Value>>,
    list_job: Option<(String, mpsc::Receiver<Option<Value>>)>,
    report: Option<Value>,
    report_job: Option<mpsc::Receiver<Option<Value>>>,
    cancel: Arc<AtomicBool>,
}
impl Default for RealRaces {
    fn default() -> Self {
        Self {
            series: "f1",
            season: current_year(),
            selected: None,
            language: String::new(),
            profile: Default::default(),
            cache: HashMap::new(),
            list_job: None,
            report: None,
            report_job: None,
            cancel: Arc::default(),
        }
    }
}
impl Drop for RealRaces {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}

pub(super) fn s(v: &Value, key: &str) -> String {
    match &v[key] {
        Value::String(t) => t.clone(),
        Value::Number(n) => n.to_string(),
        _ => String::new(),
    }
}
pub(super) fn int(v: &Value, key: &str) -> i64 {
    match &v[key] {
        Value::Number(n) => n.as_i64().or_else(|| n.as_f64().map(|f| f as i64)).unwrap_or(0),
        Value::String(t) => t.trim().parse().unwrap_or(0),
        _ => 0,
    }
}

fn race_points(row: &Value) -> String {
    let points = s(row, "points");
    if points.parse::<f64>() == Ok(0.) { String::new() } else { points }
}

impl RealRaces {
    pub(super) fn cancel_pending(&mut self) {
        self.cancel.store(true, Ordering::Release);
        self.cancel = Arc::default();
        self.selected = None;
        self.report = None;
        self.report_job = None;
        self.list_job = None;
    }


    pub(super) fn ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>) {
        let profile = api.capability_auth().as_ref().map(Arc::downgrade).unwrap_or_default();
        let language = L::lang();
        let offline = std::env::var_os("PITCREW_OFFLINE").is_some();
        if self.language != language || !self.profile.ptr_eq(&profile)
            || (offline && (self.selected.is_some() || self.list_job.is_some() || !self.cache.is_empty())) {
            let reopen = self.selected.take().filter(|_| self.profile.ptr_eq(&profile) && !offline);
            self.cancel_pending();
            self.cache.clear();
            self.profile = profile;
            self.language = language;
            if let Some(id) = reopen {
                self.open(api, id);
            }
        }
        self.poll(ui);
        ui.label(style::text(L::get("x.real_races_fred_ed_s_analysis"), 12., GOLD).strong());
        ui.add_space(8.);
        let (mut series, mut season) = (self.series, self.season);
        ui.horizontal(|ui| {
            let label = |key: &str| {
                SERIES
                    .iter()
                    .find(|x| x.0 == key)
                    .map_or_else(String::new, |x| format!("{} {}", x.2, x.1))
            };
            egui::ComboBox::from_id_salt("FredRaceSeriesCombo")
                .width(160.)
                .selected_text(style::text(label(series), 10., Color32::WHITE))
                .show_ui(ui, |ui| {
                    for x in SERIES {
                        ui.selectable_value(&mut series, x.0, label(x.0));
                    }
                });
            ui.add_space(8.);
            let from = SERIES.iter().find(|x| x.0 == series).map_or(2005, |x| x.3);
            let to = current_year().max(from);
            if series != self.series {
                season = to;
            }
            egui::ComboBox::from_id_salt("FredRaceSeasonCombo")
                .width(80.)
                .selected_text(style::text(season.to_string(), 10., Color32::WHITE))
                .show_ui(ui, |ui| {
                    for y in (from..=to).rev() {
                        ui.selectable_value(&mut season, y, y.to_string());
                    }
                });
        });
        ui.add_space(10.);
        if (series, season) != (self.series, self.season) {
            self.series = series;
            self.season = season;
            self.cancel_pending();
            self.cache.retain(|_, races| races.is_some());
        }
        if offline {
            race_list(ui, None);
            return;
        }
        if self.selected.is_some() {
            if style::link(ui, &L::get("ui.races.back_to_races"), TEAL) {
                self.cancel_pending();
                return;
            }
            ui.add_space(8.);
            if let Some(report) = &self.report {
                race_report(ui, report);
            } else if self.report_job.is_some() {
                ui.label(L::get("ui.dashboard.loading"));
                ui.spinner();
            } else {
                race_list(ui, None);
            }
            return;
        }
        let key = format!("{}_{}", self.series, self.season);
        match self.cache.get(&key) {
            Some(races) => {
                if let Some(id) = race_list(ui, races.as_ref()) {
                    self.open(api, id);
                }
            }
            None => {
                if self.list_job.as_ref().is_none_or(|(k, _)| *k != key) {
                    let (tx, rx) = mpsc::sync_channel(1);
                    let (api, cancel, series, season) = (api.clone(), self.cancel.clone(), self.series, self.season);
                    let profile = self.profile.upgrade();
                    thread::spawn(move || {
                        if cancel.load(Ordering::Acquire) { return; }
                        let races = api
                            .real_races_as(profile.as_deref(), series, season)
                            .and_then(|v| v.get("races").cloned());
                        let _ = tx.send(races);
                    });
                    self.list_job = Some((key, rx));
                }
                ui.spinner();
            }
        }
    }

    fn poll(&mut self, ui: &egui::Ui) {
        if let Some((key, rx)) = &self.list_job {
            match rx.try_recv() {
                Ok(races) => {
                    // Nothing (no connection, not logged in) shows "no races" until another series or season is
                    // picked, instead of asking the server every frame.
                    self.cache.insert(key.clone(), races);
                    self.list_job = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => self.list_job = None,
                Err(mpsc::TryRecvError::Empty) => ui.ctx().request_repaint_after(std::time::Duration::from_millis(200)),
            }
        }
        if let Some(rx) = &self.report_job {
            match rx.try_recv() {
                Ok(report) => {
                    self.report = report;
                    self.report_job = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => self.report_job = None,
                Err(mpsc::TryRecvError::Empty) => ui.ctx().request_repaint_after(std::time::Duration::from_millis(200)),
            }
        }
    }

    fn open(&mut self, api: &Arc<PitCrewApiClient>, race_id: String) {
        let (tx, rx) = mpsc::sync_channel(1);
        let (api, cancel, lang) = (api.clone(), self.cancel.clone(), L::lang());
        self.selected = Some(race_id.clone());
        let profile = self.profile.upgrade();
        thread::spawn(move || {
            if cancel.load(Ordering::Acquire) { return; }
            let report = api
                .real_race_report_as(profile.as_deref(), &race_id, &lang)
                .filter(Value::is_object)
                .map(|v| match v.get("report") {
                    Some(inner) if inner.is_object() => inner.clone(),
                    _ => v,
                });
            let _ = tx.send(report);
        });
        self.report_job = Some(rx);
    }
}

/// FredRacesList: a card per race (upcoming ones with a teal bar), the winner in yellow. Returns the race clicked.
fn race_list(ui: &mut egui::Ui, races: Option<&Value>) -> Option<String> {
    let Some(list) = races.and_then(Value::as_array).filter(|rows| !rows.is_empty()) else {
        ui.add_space(8.);
        ui.label(style::text(L::get("ui.races.no_races"), 11., style::white(0x80)));
        return None;
    };
    let mut clicked = None;
    for race in list {
        let upcoming = s(race, "status") == "upcoming";
        let mut card = Card::new().fill(style::white(0x10)).radius(6).padding(12, 8).below(4.);
        if upcoming {
            card = card.bar(TEAL).bar_width(2.);
        }
        let response = card.show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(style::text(s(race, "race_name"), 12., Color32::WHITE).strong());
                let winner = s(race, "winner");
                if !winner.is_empty() && winner != "—" {
                    ui.label(style::text(format!("  🏆 {winner}"), 10., GOLD));
                }
            });
            ui.label(style::text(
                format!("{} — {}", s(race, "circuit_name"), s(race, "date")),
                9.,
                style::white(0x80),
            ));
            ui.min_rect()
        });
        let rect = response.expand2(egui::vec2(12., 8.));
        if ui
            .interact(rect, ui.id().with(("real-race", s(race, "race_id"))), egui::Sense::click())
            .on_hover_cursor(egui::CursorIcon::PointingHand)
            .clicked()
        {
            clicked = Some(s(race, "race_id"));
        }
    }
    clicked
}

/// FredRaceDetailPanel: the race, its results table and Fred & Ed's text, with the AI note under it.
fn race_report(ui: &mut egui::Ui, report: &Value) {
    let upcoming = s(report, "status") == "upcoming";
    ui.label(
        style::text(
            format!("{} {}", if upcoming { "📅" } else { "🏁" }, s(report, "race_name")),
            16.,
            if upcoming { TEAL } else { GOLD },
        )
        .strong(),
    );
    ui.add_space(4.);
    ui.label(style::text(s(report, "circuit_name"), 11., style::white(0x80)));
    ui.add_space(12.);
    if let Some(results) = report["results"].as_array().filter(|_| !upcoming) {
        ui.label(style::text(L::get("ui.races.results_header"), 10., style::PALE).strong());
        ui.add_space(6.);
        let widths = [35., 150., 120., 80.];
        let row = |ui: &mut egui::Ui, cells: [RichText; 4]| {
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 0.;
                for (w, cell) in widths.iter().zip(cells) {
                    ui.allocate_ui_with_layout(
                        egui::vec2(*w, 15.),
                        egui::Layout::left_to_right(egui::Align::Center),
                        |ui| {
                            ui.set_width(*w);
                            ui.add(egui::Label::new(cell).truncate());
                        },
                    );
                }
            });
        };
        let head = |key: &str| style::text(L::get(key), 9., style::white(0x60)).strong();
        row(
            ui,
            [head("ui.races.col_pos"), head("ui.races.col_driver"), head("ui.races.col_team"), head("ui.races.col_points")],
        );
        ui.add_space(4.);
        for r in results {
            let pos = s(r, "position");
            let first = pos == "1";
            let fg = if first { GOLD } else { Color32::WHITE };
            let weight = |t: RichText| if first { t.strong() } else { t };
            row(
                ui,
                [
                    weight(style::text(pos.to_string(), 10., fg)),
                    weight(style::text(s(r, "driver"), 10., fg)),
                    style::text(s(r, "constructor"), 10., style::white(0x80)),
                    style::text(race_points(r), 10., fg),
                ],
            );
        }
    }
    let commentary = s(report, "fred_commentary");
    if !commentary.is_empty() && commentary != "—" {
        ui.add_space(12.);
        let key = if upcoming { "ui.races.preview_header" } else { "ui.races.commentary_header" };
        ui.label(style::text(L::get(key), 10., GOLD).strong());
        ui.add_space(6.);
        dialogue(ui, &commentary, false);
    }
    ui.add_space(8.);
    ui.add(egui::Label::new(style::text(L::get("ui.races.ai_disclaimer"), 9., style::white(0x60)).italics()).wrap());
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn report_figures_are_written_as_the_csharp_tab() {
        assert_eq!(format_lap_time(102.317), "1:42.317");
        assert_eq!(format_lap_time(58.004), "58.004");
        assert_eq!(format_lap_time(0.), "—");
        assert_eq!(format_lap_time(700.), "—");
        assert_eq!(format_number(950), "950");
        assert_eq!(format_number(12_345), "12.3K");
        assert_eq!(format_number(2_500_000), "2.5M");
        assert_eq!(duration_text(42. + 7. / 60.), "42m 7s");
        assert_eq!(duration_text(72.), "1h 12m");
        assert_eq!(duration_text(0.), "—");
    }

    #[test]
    fn lap_rows_mark_the_best_valid_lap_and_deltas() {
        crate::resources::initialize_tool_language("en");
        let lap = |n, t, valid| SyncLapTime { lap_number: n, lap_time: t, valid, ..Default::default() };
        let rows = lap_rows(&[lap(1, 91.5, true), lap(2, 90.0, false), lap(3, 90.25, true)]);
        assert!(!rows[1].best, "an invalid lap is never the best");
        assert!(rows[2].best);
        assert_eq!(rows[0].delta, "+1.250");
        assert_eq!(rows[1].delta, "—");
        assert_eq!(rows[2].delta, L::get("ui.circuit.best_marker"));
    }

    #[test]
    fn report_uses_the_opened_profile_server_id_and_language_and_stops_on_cancel() {
        use crate::profile_sync::test_server::TestServer;
        let dir = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let account = crate::account::Account::load(dir.path());
        let api = &account.api;
        api.set_base_url(&server.url());
        server.push(200, r#"{"user_id":42,"username":"driver","token":"test-only"}"#);
        assert!(api.login("driver", "test", None).success);
        server.take();
        let auth = api.capability_auth().unwrap();
        server.push(200, r#"{"advice":"Ed: Checking in."}"#);
        server.push(200, r#"{"analysis":{"analysis_json":{"safety_metrics":{"crash_count":2}}}}"#);
        server.push(200, r#"{"success":true,"ratings":{"safety_rating":3.4,"total_xp":144}}"#);
        let cancel = AtomicBool::new(false);
        let online = load_online(api, &auth, 91, "nl", &cancel);
        if std::env::var_os("PITCREW_OFFLINE").is_some() {
            assert!(server.take().is_empty());
            return;
        }
        assert_eq!(online.commentary.as_deref(), Some("Ed: Checking in."));
        assert_eq!(online.crashes, Some(2));
        assert_eq!(online.ratings.unwrap().total_xp, 144);
        let paths: Vec<_> = server.take().into_iter().map(|r| r.target).collect();
        assert_eq!(paths, ["/api/coach/Fred/91?lang=nl", "/api/analysis/91", "/api/ratings"]);
        cancel.store(true, Ordering::Release);
        load_online(api, &auth, 92, "en", &cancel);
        assert!(server.take().is_empty());
        api.logout();
        server.take();
        load_online(api, &auth, 91, "nl", &AtomicBool::new(false));
        assert!(server.take().is_empty());
    }

    #[test]
    fn absent_or_invalid_crash_data_preserves_local_count() {
        use serde_json::json;
        assert_eq!(crash_count(&json!({"analysis":{"crash_count":"0"}})), Some(0));
        assert_eq!(crash_count(&json!({"analysis":{"analysis_json":{"crash_count":4}}})), Some(4));
        assert_eq!(crash_count(&json!({"analysis":{"crash_count":-1}})), None);
        assert_eq!(crash_count(&json!({})), None);
    }

    #[test]
    fn race_values_are_read_as_text_or_numbers() {
        let v = serde_json::json!({"position": 1, "points": "25", "driver": "A"});
        assert_eq!(s(&v, "position"), "1");
        assert_eq!(race_points(&v), "25");
        assert_eq!(race_points(&serde_json::json!({"points": 12.5})), "12.5");
        assert_eq!(race_points(&serde_json::json!({"points": "0"})), "");
        assert_eq!(s(&v, "driver"), "A");
        assert_eq!(s(&v, "missing"), "");
    }
}
