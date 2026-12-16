//! DASH TAB 5, laid out as the C# Leaderboard tab (MainWindow.xaml "DASH TAB 5: Leaderboard",
//! MainWindow.LeaderboardModes.cs): the sub-tab bar, then one card with its coloured title, the filters and a line per
//! driver, the first three big and white.
use super::style::{self, white, PURPLE, RED, TEAL, YELLOW};
use eframe::egui::{self, Color32};
use pitcrew_services::{
    api::{wire::escape_data_string as escape, PitCrewApiClient},
    phrases::L,
};
use serde_json::Value;
use std::sync::{mpsc, Arc};

#[derive(Clone, Copy, Debug, PartialEq, Eq, Default)]
enum Board {
    #[default]
    Xp,
    Safety,
    Track,
    Quiz,
    Drift,
    Destruction,
    Rally,
    Server,
}
/// The sub-tab buttons (LbSubTabXp … LbSubTabServer).
const TABS: &[(Board, &str)] = &[
    (Board::Xp, ""),
    (Board::Safety, "x.safety_2"),
    (Board::Track, "x.laps_3"),
    (Board::Quiz, "x.quiz_2"),
    (Board::Drift, "x.lb_drift"),
    (Board::Destruction, "x.lb_destruction"),
    (Board::Rally, "x.lb_rally"),
    (Board::Server, "x.lb_server"),
];
#[derive(Clone, Default)]
struct Filter {
    label: String,
    track: String,
    variation: String,
    game: String,
    id: String,
}
fn track_path(f: &Filter, class: &str, car: &str) -> String {
    let mut path = format!(
        "/api/leaderboard/track/{}?variation={}",
        escape(&f.track),
        escape(&f.variation)
    );
    for (key, value) in [("game", f.game.as_str()), ("class", class), ("car", car)] {
        if !value.is_empty() {
            path.push_str(&format!("&{key}={}", escape(value)));
        }
    }
    path
}
fn number(v: &Value, key: &str) -> f64 {
    v[key]
        .as_f64()
        .or_else(|| v[key].as_str()?.parse().ok())
        .filter(|v| v.is_finite())
        .unwrap_or_default()
}
fn word(v: &Value, key: &str) -> String {
    match &v[key] {
        Value::String(s) => s.clone(),
        Value::Number(n) => n.to_string(),
        _ => String::new(),
    }
}
fn rows<'a>(v: &'a Value, key: &str) -> &'a [Value] {
    v[key].as_array().map(Vec::as_slice).unwrap_or_default()
}
/// BeamNG levels are called "west_coast_usa": readable for the list (TrackLabel).
fn track_label(track: &str, game: &str) -> String {
    if game.starts_with("BeamNG") && !track.contains(' ') {
        track
            .replace('_', " ")
            .split(' ')
            .map(|w| {
                let mut c = w.chars();
                c.next().map(|f| f.to_uppercase().collect::<String>() + &c.as_str().to_lowercase()).unwrap_or_default()
            })
            .collect::<Vec<_>>()
            .join(" ")
    } else {
        track.to_owned()
    }
}
/// 412.6 -> "6:52.6", with "+6.6" behind the leader (StageTime).
fn stage_time(seconds: f64, gap: f64) -> String {
    let m = (seconds / 60.) as i64;
    let time = format!("{m}:{:04.1}", seconds - m as f64 * 60.);
    if gap > 0. {
        format!("{time} (+{gap:.1})")
    } else {
        time
    }
}
/// 93412 ms -> "1:33.412" (LapTimeMs).
fn lap_time_ms(ms: f64) -> String {
    if ms <= 0. {
        return "-".into();
    }
    let m = (ms / 60000.) as i64;
    format!("{m}:{:06.3}", (ms - m as f64 * 60000.) / 1000.)
}
impl Board {
    fn kind(self) -> &'static str {
        match self {
            Self::Drift => "drift",
            Self::Destruction => "destruction",
            Self::Rally => "rally",
            _ => "",
        }
    }
    /// The card's title and its colour.
    fn title(self) -> (&'static str, Color32) {
        match self {
            Self::Xp => ("x.xp_ranking", TEAL),
            Self::Safety => ("x.safety_rating_2", RED),
            Self::Track => ("x.fastest_laps", YELLOW),
            Self::Quiz => ("x.quiz_scores", PURPLE),
            Self::Drift => ("x.lb_drift", TEAL),
            Self::Destruction => ("x.lb_destruction", TEAL),
            Self::Rally => ("x.lb_rally", TEAL),
            Self::Server => ("x.lb_server", TEAL),
        }
    }
    fn filters(self, api: &PitCrewApiClient) -> Option<Vec<Filter>> {
        let data = match self {
            Self::Track => api.get_all_tracks()?,
            Self::Drift | Self::Destruction => {
                api.get_json(&format!("/api/leaderboard/{}/tracks", self.kind()))?
            }
            Self::Rally => api.get_json("/api/leaderboard/rally/stages")?,
            Self::Server => api.get_json("/api/ams2/leaderboard")?,
            _ => return Some(Vec::new()),
        };
        let mut choices = Vec::new();
        if matches!(self, Self::Drift | Self::Destruction) {
            choices.push(Filter {
                label: L::get("ui.ai.all_tracks"),
                ..Default::default()
            });
        }
        for row in rows(
            &data,
            if self == Self::Rally {
                "stages"
            } else {
                "tracks"
            },
        ) {
            let track = word(row, "track_name");
            if track.is_empty() {
                continue;
            }
            let game = word(row, "game_name");
            let variation = word(row, "track_variation");
            let id = word(row, "track_id");
            let label = if self == Self::Track {
                let laps = number(row, "total_laps") as i32;
                if laps <= 0 {
                    continue;
                }
                let mut name = track.clone();
                if !variation.is_empty() {
                    name.push_str(&format!(" ({variation})"));
                }
                if !game.is_empty() {
                    name.push_str(&format!(" [{game}]"));
                }
                L::get_args("ui.leaderboard.name_laps", &[name.into(), laps.into()])
            } else if self == Self::Server {
                format!(
                    "{} ({})",
                    track.replace('_', " "),
                    L::get_args(
                        "ui.leaderboard.sessions_count",
                        &[(number(row, "sessions") as i32).into()]
                    )
                )
            } else {
                format!(
                    "{} · {} ({:.0})",
                    track_label(&track, &game),
                    game,
                    number(row, "drivers")
                )
            };
            choices.push(Filter {
                label,
                track,
                variation,
                game,
                id,
            });
        }
        if self == Self::Track {
            choices.sort_by_key(|f| f.label.to_lowercase());
        }
        Some(choices)
    }
}
/// A choice of the class or car list: what goes to the server, and what the list says ("GT3 (12 laps)").
#[derive(Clone, Default)]
struct Choice {
    tag: String,
    label: String,
}
#[derive(Clone, Default)]
struct Data {
    choices: Vec<Filter>,
    selected: usize,
    classes: Vec<Choice>,
    class: String,
    cars: Vec<Choice>,
    car: String,
    /// A line per driver and its rank (1-3 big and white; 0 for a note).
    lines: Vec<(String, usize)>,
    races: Vec<String>,
}
impl Data {
    fn fetch(
        &mut self,
        board: Board,
        api: &PitCrewApiClient,
        refresh_choices: bool,
        refresh_classes: bool,
        refresh_cars: bool,
    ) -> Option<()> {
        self.lines.clear();
        self.races.clear();
        if refresh_choices {
            self.choices = board.filters(api)?;
            self.selected = 0;
        }
        let filter = self.choices.get(self.selected);
        let reply = match board {
            Board::Xp => api.get_leaderboard_xp()?,
            Board::Safety => api.get_leaderboard_safety()?,
            Board::Quiz => api.get_quiz_leaderboard()?,
            Board::Track => {
                let Some(f) = filter else {
                    return Some(());
                };
                if refresh_classes {
                    // Another track: its classes, and the board opens on the one with the most drivers (listed first)
                    let data = api.get_json(&track_path(f, "", ""))?;
                    self.classes = rows(&data, "classes")
                        .iter()
                        .map(|r| (word(r, "car_class"), number(r, "laps") as i32))
                        .filter(|(c, _)| !c.is_empty())
                        .map(|(c, laps)| Choice {
                            label: L::get_args("ui.leaderboard.name_laps", &[c.replace('_', " ").into(), laps.into()]),
                            tag: c,
                        })
                        .collect();
                    self.class = self.classes.first().map(|c| c.tag.clone()).unwrap_or_default();
                }
                if refresh_cars {
                    self.car.clear();
                }
                let data = api.get_json(&track_path(f, &self.class, &self.car))?;
                if refresh_cars {
                    self.cars = rows(&data, "cars")
                        .iter()
                        .map(|r| (word(r, "car_name"), number(r, "laps") as i32))
                        .filter(|(c, _)| !c.is_empty())
                        .map(|(c, laps)| Choice {
                            label: L::get_args("ui.leaderboard.name_laps", &[c.clone().into(), laps.into()]),
                            tag: c,
                        })
                        .collect();
                }
                data
            }
            Board::Server => {
                let Some(f) = filter else {
                    return Some(());
                };
                let query = if f.id.is_empty() {
                    String::new()
                } else {
                    format!("?track_id={}", escape(&f.id))
                };
                api.get_json(&format!("/api/ams2/leaderboard{query}"))?
            }
            _ => {
                let Some(f) = filter else {
                    return Some(());
                };
                let query = if !f.track.is_empty() {
                    format!("?track={}&game={}", escape(&f.track), escape(&f.game))
                } else {
                    String::new()
                };
                api.get_json(&format!("/api/leaderboard/{}{query}", board.kind()))?
            }
        };
        let mut best = 0.;
        for (index, r) in rows(&reply, "leaderboard").iter().enumerate() {
            let name = match word(r, "username") {
                n if n.is_empty() => "?".to_owned(),
                n => n,
            };
            let rank = index + 1;
            let medal = match rank {
                1 => "🥇".into(),
                2 => "🥈".into(),
                3 => "🥉".into(),
                _ => format!("#{rank}"),
            };
            let num = |key| number(r, key);
            let line = match board {
                Board::Xp => {
                    let xp = num(if r.get("total_xp").is_some() { "total_xp" } else { "xp" }) as i64;
                    let level = word(r, "xp_level");
                    let level = if level.is_empty() { String::new() } else { format!(" ({level})") };
                    format!("{medal} {name} — {} XP{level}", style::n0(xp))
                }
                Board::Safety => format!(
                    "{medal} {name} — {:.2} SR ({})",
                    num("safety_rating"),
                    word(r, "safety_class")
                ),
                Board::Quiz => format!(
                    "{medal} {name} — {}",
                    L::get_args(
                        "ui.leaderboard.quiz_score",
                        &[
                            (num(if r.get("best_score").is_some() {
                                "best_score"
                            } else {
                                "total_score"
                            }) as i32)
                                .into(),
                            format!("{:.0}", num("average_score")).into(),
                            (num("countries_played") as i32).into()
                        ]
                    )
                ),
                Board::Track => {
                    let mut car = word(r, "car_name");
                    let class = word(r, "car_class");
                    if self.class.is_empty() && !class.is_empty() {
                        car.push_str(&format!(" ({})", class.replace('_', " ")));
                    }
                    let formatted = match word(r, "formatted") {
                        f if f.is_empty() => "—".to_owned(),
                        f => f,
                    };
                    L::get_args(
                        "ui.leaderboard.row",
                        &[
                            medal.into(),
                            name.into(),
                            car.into(),
                            formatted.into(),
                            (num("laps") as i32).into(),
                        ],
                    )
                }
                Board::Server => {
                    let mut driver = word(r, "name");
                    let alias = word(r, "pitcrew_name");
                    if !alias.is_empty() && alias != driver {
                        driver.push_str(&format!(" · {alias}"));
                    }
                    let millis = num("best_ms");
                    if index == 0 {
                        best = millis;
                    }
                    let gap = if index > 0 && best > 0. {
                        format!(" (+{:.3})", (millis - best) / 1000.)
                    } else {
                        String::new()
                    };
                    format!(
                        "{medal} {driver} — {}{gap}  · {}",
                        lap_time_ms(millis),
                        L::get_args(
                            "ui.leaderboard.name_laps",
                            &[word(r, "vehicle_name").into(), (num("laps") as i32).into()]
                        )
                    )
                }
                _ => {
                    let value = if board == Board::Rally {
                        let t = num("stage_time");
                        let gap = if index == 0 { 0. } else { t - best };
                        if index == 0 {
                            best = t;
                        }
                        stage_time(t, gap)
                    } else {
                        style::n0(num("total_points") as i64)
                    };
                    let car = word(r, "car_name");
                    let place = if filter.is_none_or(|f| f.track.is_empty()) {
                        format!(" · {}", track_label(&word(r, "track_name"), &word(r, "game_name")))
                    } else {
                        String::new()
                    };
                    format!("{medal} {name} — {value}  ({car}{place})")
                }
            };
            self.lines.push((line, rank));
        }
        if board == Board::Server {
            if let Some(data) = api.get_json("/api/ams2/races") {
                self.races = rows(&data, "races")
                    .iter()
                    .take(10)
                    .map(|r| {
                        let winner = word(r, "winner");
                        L::get_args(
                            "ui.leaderboard.server_race",
                            &[
                                style::date_time(&word(r, "started_at")).into(),
                                word(r, "track_name").replace('_', " ").into(),
                                (if winner.trim().is_empty() { "-".to_owned() } else { winner }).into(),
                                (number(r, "cars") as i32).into(),
                            ],
                        )
                    })
                    .collect();
            }
        }
        Some(())
    }
}
#[derive(Default)]
pub(super) struct Leaderboard {
    tab: Board,
    data: Data,
    request: Option<mpsc::Receiver<Option<Data>>>,
    language: String,
    failed: bool,
    loaded: bool,
}
/// A line of a board (AddLeaderboardLine): rank 1-3 13 bold white, the rest 11 #B0FFFFFF.
fn line(ui: &mut egui::Ui, text: &str, rank: usize) {
    ui.add_space(2.);
    if (1..=3).contains(&rank) {
        style::bold(ui, text, 13., Color32::WHITE);
    } else {
        style::label(ui, text, 11., white(0xB0));
    }
    ui.add_space(2.);
}
fn muted(ui: &mut egui::Ui, text: String) {
    style::label(ui, text, 11., white(0x60));
}
/// A ComboBox of the filter row.
fn combo(ui: &mut egui::Ui, id: &str, width: f32, enabled: bool, current: &str, add: impl FnOnce(&mut egui::Ui)) -> egui::Response {
    ui.add_enabled_ui(enabled, |ui| {
        egui::ComboBox::from_id_salt(id)
            .width(width)
            .selected_text(style::text(current, 11., Color32::WHITE))
            .show_ui(ui, add)
            .response
    })
    .inner
}
impl Leaderboard {
    fn load(&mut self, api: &Arc<PitCrewApiClient>, choices: bool, classes: bool, cars: bool) {
        let mut data = self.data.clone();
        let kind = self.tab;
        let api = api.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        self.request = Some(rx);
        self.failed = false;
        self.loaded = true;
        std::thread::spawn(move || {
            let ok = api.is_logged_in() && data.fetch(kind, &api, choices, classes, cars).is_some();
            let _ = tx.send(ok.then_some(data));
        });
    }
    pub(super) fn ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>) {
        if let Some(job) = &self.request {
            match job.try_recv() {
                Ok(Some(data)) => {
                    self.data = data;
                    self.request = None;
                }
                Ok(None) | Err(mpsc::TryRecvError::Disconnected) => {
                    self.request = None;
                    self.failed = true;
                }
                Err(mpsc::TryRecvError::Empty) => {
                    ui.ctx().request_repaint_after(std::time::Duration::from_millis(100));
                }
            }
        }
        let mut reload = None;
        egui::Frame::new().inner_margin(egui::Margin::same(15)).show(ui, |ui| {
            // SUB-TAB BAR
            let captions: Vec<(String, usize)> = TABS
                .iter()
                .map(|(board, key)| (if *board == Board::Xp { "⭐ XP".to_owned() } else { L::get(key) }, 0))
                .collect();
            let selected = TABS.iter().position(|(b, _)| *b == self.tab).unwrap_or(0);
            if let Some(i) = style::sub_tabs(ui, &captions, selected) {
                if self.request.is_none() {
                    // A click on a sub-tab loads it, also the one already shown
                    self.tab = TABS[i].0;
                    self.data = Data::default();
                    reload = Some((true, true, true));
                }
            }
            if self.language != L::lang() || (!self.loaded && api.is_logged_in()) {
                self.language = L::lang();
                if self.request.is_none() {
                    self.data = Data::default();
                    reload = Some((true, true, true));
                }
            }
            ui.add_space(10.);
            style::card(white(0x08), 8, 12, 12).show(ui, |ui| {
                ui.set_width(ui.available_width());
                let (title, color) = self.tab.title();
                style::bold(ui, L::get(title), 14., color);
                ui.add_space(10.);
                if !api.is_logged_in() {
                    muted(ui, L::get("ui.leaderboard.login_prompt"));
                    return;
                }
                let busy = self.request.is_some();
                self.filters(ui, busy, &mut reload);
                if busy {
                    muted(ui, L::get(if self.tab == Board::Track { "ui.leaderboard.loading" } else { "x.loading" }));
                    return;
                }
                if self.failed {
                    muted(ui, L::get(if self.tab == Board::Track && self.data.choices.is_empty() { "ui.leaderboard.no_circuits" } else { "ui.leaderboard.no_data" }));
                    return;
                }
                if self.tab == Board::Server {
                    style::label(ui, L::get("ui.leaderboard.server_intro"), 10., white(0x80));
                    ui.add_space(8.);
                    if self.data.choices.is_empty() {
                        line(ui, &L::get("ui.leaderboard.server_no_data"), 0);
                        return;
                    }
                }
                if self.tab == Board::Track && self.data.choices.is_empty() {
                    muted(ui, L::get("x.select_a_circuit"));
                    return;
                }
                if self.data.lines.is_empty() {
                    let key = match self.tab {
                        Board::Quiz => "ui.leaderboard.no_quiz_scores",
                        Board::Track | Board::Server => "ui.leaderboard.no_lap_times",
                        _ => "ui.leaderboard.no_data",
                    };
                    if matches!(self.tab, Board::Drift | Board::Destruction | Board::Rally | Board::Server) {
                        line(ui, &L::get(key), 0);
                    } else {
                        muted(ui, L::get(key));
                    }
                }
                for (text, rank) in &self.data.lines {
                    line(ui, text, *rank);
                }
                if !self.data.races.is_empty() {
                    ui.add_space(12.);
                    style::bold(ui, L::get("ui.leaderboard.server_recent"), 12., TEAL);
                    ui.add_space(4.);
                    for race in &self.data.races {
                        line(ui, race, 0);
                    }
                }
            });
        });
        if let Some((a, b, c)) = reload {
            self.load(api, a, b, c);
        }
    }

    /// The track, class and car lists of the fastest laps; the level or stage list of the drive modes and the server.
    fn filters(&mut self, ui: &mut egui::Ui, busy: bool, reload: &mut Option<(bool, bool, bool)>) {
        if self.data.choices.is_empty() {
            return;
        }
        let track = self.tab == Board::Track;
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = egui::vec2(10., 4.);
            let old = self.data.selected.min(self.data.choices.len() - 1);
            let current = self.data.choices[old].label.clone();
            let mut chosen = old;
            combo(ui, "leaderboard-track", if track { 240. } else { 280. }, !busy, &current, |ui| {
                for (i, f) in self.data.choices.iter().enumerate() {
                    ui.selectable_value(&mut chosen, i, &f.label);
                }
            });
            if chosen != old {
                self.data.selected = chosen;
                *reload = Some((false, true, true));
            }
            if track {
                for class in [true, false] {
                    let (value, options, all, width) = if class {
                        (&mut self.data.class, &self.data.classes, L::get("ui.leaderboard.all_classes"), 160.)
                    } else {
                        (&mut self.data.car, &self.data.cars, L::get("ui.leaderboard.all_cars"), 200.)
                    };
                    let old = value.clone();
                    let shown = options.iter().find(|c| c.tag == old).map_or(all.clone(), |c| c.label.clone());
                    combo(ui, if class { "leaderboard-class" } else { "leaderboard-car" }, width, !busy && !options.is_empty(), &shown, |ui| {
                        ui.selectable_value(value, String::new(), all);
                        for c in options {
                            ui.selectable_value(value, c.tag.clone(), &c.label);
                        }
                    });
                    if *value != old {
                        *reload = Some((false, false, class));
                    }
                }
            }
        });
        ui.add_space(10.);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn distinguishes_layouts_and_escapes_filters_as_in_the_desktop() {
        let f = Filter {
            track: "Spa".into(),
            game: "AC".into(),
            ..Default::default()
        };
        assert_eq!(
            track_path(&f, "GT/3", "GT 3"),
            "/api/leaderboard/track/Spa?variation=&game=AC&class=GT%2F3&car=GT%203"
        );
    }
    #[test]
    fn times_and_level_names_read_as_in_the_desktop() {
        assert_eq!(stage_time(412.6, 0.), "6:52.6");
        assert_eq!(stage_time(419.2, 6.6), "6:59.2 (+6.6)");
        assert_eq!(lap_time_ms(93412.), "1:33.412");
        assert_eq!(lap_time_ms(0.), "-");
        assert_eq!(track_label("west_coast_usa", "BeamNG.drive"), "West Coast Usa");
        assert_eq!(track_label("Spa", "AMS2"), "Spa");
    }
}
