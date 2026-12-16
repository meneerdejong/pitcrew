//! The Standings view of the championship tab (C# ChampTree and ChampFieldPanel in MainWindow.Betting.cs): the official,
//! read-only seasons as a tree on the left (season, its story, its rounds, the laps of a driven round) and on the right
//! what is selected there. A branch fetches its data when it opens; the right side reads the same data.
use super::Snapshot;
use crate::championship::look::{self, line, muted, normal, PURPLE, TEAL, YELLOW};
use eframe::egui;
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use serde_json::Value;
use std::{
    collections::HashMap,
    sync::Arc,
    thread::{self, JoinHandle},
    time::Duration,
};

const SEASONS: &str = "/api/championship/seasons";
#[derive(Clone, Debug, Hash, PartialEq, Eq)]
enum Branch {
    Seasons,
    Season(i32),
    Feed(i32, String),
    Laps(i32, i32),
}
enum Data {
    Rows(Vec<Value>),
    Season {
        info: Value,
        standings: Vec<Value>,
        results: Vec<Value>,
    },
    Laps(Vec<Value>, String),
}
type Reply = Result<Data, String>;

/// What is selected in the tree; the right side decides on it (the C# Tag records).
#[derive(Clone, Debug, PartialEq, Eq)]
enum Node {
    Season(i32),
    Feed(i32),
    Round { season: i32, round: i32, raced: bool, track: String },
    Lap { season: i32, round: i32, lap: i32 },
}

fn string(v: &Value, key: &str) -> String {
    match &v[key] {
        Value::String(s) => s.clone(),
        Value::Number(n) => n.to_string(),
        _ => String::new(),
    }
}
fn number(v: &Value, key: &str) -> i32 {
    number_or(v, key, 0)
}
fn number_or(v: &Value, key: &str, fallback: i32) -> i32 {
    let s = string(v, key);
    s.parse()
        .ok()
        .or_else(|| s.parse::<f64>().ok().filter(|f| f.is_finite()).map(|f| f as i32))
        .unwrap_or(fallback)
}
fn yes(v: &Value) -> bool {
    v == true || v == 1 || v == "1" || v == "ja" || v == "true"
}
fn items(v: &Value, key: &str, message: &str) -> Result<Vec<Value>, String> {
    v[key].as_array().cloned().ok_or_else(|| L::get(message))
}
fn fetch(api: &PitCrewApiClient, branch: &Branch) -> Reply {
    let get = |url: &str, key: &str| {
        let (code, data) = api.get_json_with_status(url);
        data.filter(|_| (200..300).contains(&code))
            .ok_or_else(|| L::get(key))
    };
    match branch {
        Branch::Seasons => {
            let key = "ui.bet.champs_failed";
            Ok(Data::Rows(items(&get(SEASONS, key)?, "seasons", key)?))
        }
        Branch::Season(id) => {
            let key = "ui.bet.standings_failed";
            let response = get(&format!("{SEASONS}/{id}"), key)?;
            let info = response["season"]
                .as_object()
                .cloned()
                .map(Value::Object)
                .ok_or_else(|| L::get(key))?;
            let results = items(
                &get(&format!("{SEASONS}/{id}/rounds"), "ui.bet.no_answer")?,
                "results",
                "ui.bet.no_result",
            )?;
            Ok(Data::Season {
                info,
                standings: items(&response, "standings", key)?,
                results,
            })
        }
        Branch::Feed(id, driver) => {
            let key = "ui.bet.story_failed";
            let query = if driver.is_empty() {
                String::new()
            } else {
                format!(
                    "?{}",
                    url::form_urlencoded::Serializer::new(String::new())
                        .append_pair("driver_ref", driver)
                        .finish()
                )
            };
            Ok(Data::Rows(items(
                &get(&format!("{SEASONS}/{id}/feed{query}"), key)?,
                "feed",
                key,
            )?))
        }
        Branch::Laps(id, n) => {
            let key = "ui.bet.no_answer";
            let data = get(&format!("{SEASONS}/{id}/rounds/{n}/laps"), key)?;
            Ok(Data::Laps(
                items(&data, "laps", key)?,
                data["reason"]
                    .as_str()
                    .map_or_else(|| L::get("ui.bet.no_laps_stored"), str::to_owned),
            ))
        }
    }
}

/// The rounds of a season in the tree: what is driven with its winner, what is still to come. The circuits still to
/// come are not on the server, so they come from this computer's calendar, and only when this is its own season.
struct RoundRow {
    n: i32,
    track: String,
    winner: Option<String>,
}
fn rounds(info: &Value, results: &[Value], local: Option<&Snapshot>) -> Vec<RoundRow> {
    let our = local.filter(|s| !s.state.season_id.is_empty() && info["external_ref"] == s.state.season_id);
    let mut total = number(info, "total_rounds");
    if total <= 0 {
        total = our
            .map_or(0, |s| s.state.calendar.len() as i32)
            .max(results.iter().map(|r| number(r, "round_number")).max().unwrap_or(0));
    }
    (1..=total.min(500))
        .map(|n| {
            let mut rows: Vec<_> = results.iter().filter(|r| number(r, "round_number") == n).collect();
            rows.sort_by_key(|r| number_or(r, "finish_position", i32::MAX));
            let planned = our.and_then(|s| {
                s.state
                    .calendar
                    .iter()
                    .find(|r| r.round_number == n && !r.track_key.trim().is_empty())
            });
            let track = rows
                .iter()
                .map(|r| string(r, "track"))
                .find(|s| !s.is_empty())
                .or_else(|| planned.map(|r| r.track_display()))
                .unwrap_or_default();
            RoundRow {
                n,
                track,
                winner: rows.first().map(|r| string(r, "name")),
            }
        })
        .collect()
}

#[derive(Default)]
pub(in crate::championship) struct Tree {
    cache: HashMap<Branch, Result<Arc<Data>, String>>,
    job: Option<JoinHandle<(Branch, Reply)>>,
    filter: HashMap<i32, String>,
    selected: Option<Node>,
}
impl Tree {
    /// The Refresh button: the tree is read again from the top, nothing is selected.
    pub fn refresh(&mut self) {
        self.cache.clear();
        self.selected = None;
    }
    pub fn has_seasons(&self) -> bool {
        matches!(self.cache.get(&Branch::Seasons), Some(Ok(data))
            if matches!(data.as_ref(), Data::Rows(rows) if rows.iter().any(|s| number(s, "id") > 0)))
    }
    fn poll(&mut self) {
        if self.job.as_ref().is_some_and(|j| j.is_finished()) {
            if let Ok((key, value)) = self.job.take().unwrap().join() {
                self.cache.insert(key, value.map(Arc::new));
            }
        }
    }
    /// The data of a branch, or "Loading..." / why it failed in its place.
    fn request(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, branch: Branch) -> Option<Arc<Data>> {
        match self.cache.get(&branch) {
            Some(Ok(data)) => Some(data.clone()),
            Some(Err(e)) => {
                line(ui, e.clone(), muted(), 11., false);
                None
            }
            None => {
                if self.job.is_none() {
                    let api = api.clone();
                    self.job = Some(thread::spawn(move || {
                        let data = fetch(&api, &branch);
                        (branch, data)
                    }));
                }
                line(ui, L::get("x.loading"), muted(), 11., false);
                ui.ctx().request_repaint_after(Duration::from_millis(150));
                None
            }
        }
    }

    /// A branch that opens (a season, a driven round): its header selects it, its body is filled when it opens.
    fn branch(
        &mut self,
        ui: &mut egui::Ui,
        header: egui::RichText,
        node: Node,
        salt: impl std::hash::Hash,
        body: impl FnOnce(&mut Self, &mut egui::Ui),
    ) {
        let selected = self.selected.as_ref() == Some(&node);
        let slot = ui.painter().add(egui::Shape::Noop);
        let response = egui::CollapsingHeader::new(header)
            .id_salt(salt)
            .show(ui, |ui| body(self, ui));
        let rect = response.header_response.rect;
        if response.header_response.clicked() {
            self.selected = Some(node);
        } else if selected {
            ui.painter().set(slot, egui::Shape::rect_filled(rect, 2., look::alpha(TEAL, 0x40)));
        }
    }
    /// A leaf of the tree (the story, a round still to drive, a lap).
    fn leaf(&mut self, ui: &mut egui::Ui, text: String, color: egui::Color32, node: Node) {
        let selected = self.selected.as_ref() == Some(&node);
        let t = look::text(text, 11., if selected { egui::Color32::WHITE } else { color }).monospace();
        let r = ui
            .scope(|ui| {
                ui.visuals_mut().selection.bg_fill = look::alpha(TEAL, 0x40);
                ui.add(egui::Button::new(t).frame(false).selected(selected).truncate())
            })
            .inner;
        if r.clicked() {
            self.selected = Some(node);
        }
    }

    /// The left side: the seasons, under each its story and its rounds, under a driven round its laps.
    pub fn tree_ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, local: Option<&Snapshot>) {
        self.poll();
        let Some(data) = self.request(ui, api, Branch::Seasons) else {
            return;
        };
        let Data::Rows(seasons) = &*data else { return };
        let seasons: Vec<_> = seasons.iter().filter(|s| number(s, "id") > 0).collect();
        if seasons.is_empty() {
            line(ui, L::get("ui.bet.none_yet"), muted(), 11., false);
            return;
        }
        ui.style_mut().wrap_mode = Some(egui::TextWrapMode::Truncate);
        for season in seasons {
            let id = number(season, "id");
            let n = number(season, "current_round");
            let total = number(season, "total_rounds");
            let progress = if total > 0 {
                L::get_args("ui.bet.round_of", &[n.into(), total.into()])
            } else {
                L::get_args("ui.bet.round_n", &[n.into()])
            };
            let mut name = string(season, "name");
            if name.is_empty() {
                name = L::get("ui.bet.championship");
            }
            let header = look::text(format!("\u{1F3C6}  {name}   ({progress})"), 11., YELLOW).monospace().strong();
            self.branch(ui, header, Node::Season(id), ("champ-season", id), |tree, ui| {
                tree.season_children(ui, api, local, id)
            });
        }
    }
    fn season_children(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, local: Option<&Snapshot>, id: i32) {
        let Some(data) = self.request(ui, api, Branch::Season(id)) else {
            return;
        };
        let Data::Season { info, results, .. } = &*data else { return };
        self.leaf(ui, format!("\u{1F4F0}  {}", L::get("ui.bet.season_story")), TEAL, Node::Feed(id));
        for r in rounds(info, results, local) {
            if let Some(winner) = &r.winner {
                let circuit = if r.track.is_empty() { L::get("ui.bet.unknown_circuit") } else { r.track.clone() };
                let mut head = format!("R{}  {}", r.n, look::trim(&circuit, 22));
                head += &if winner.is_empty() { "  ✓".to_owned() } else { format!("  ✓ {}", look::trim(winner, 18)) };
                let node = Node::Round { season: id, round: r.n, raced: true, track: r.track.clone() };
                let header = look::text(head, 11., normal()).monospace();
                let n = r.n;
                self.branch(ui, header, node, ("champ-round", id, n), |tree, ui| tree.laps(ui, api, id, n));
            } else {
                let circuit = if r.track.is_empty() { L::get("ui.bet.not_planned") } else { r.track.clone() };
                let head = format!("R{}  {}{}", r.n, look::trim(&circuit, 22), L::get("ui.bet.still_to_drive"));
                self.leaf(ui, head, muted(), Node::Round { season: id, round: r.n, raced: false, track: r.track });
            }
        }
    }
    /// The laps driven in a race; the fastest gets a star.
    fn laps(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, id: i32, n: i32) {
        let Some(data) = self.request(ui, api, Branch::Laps(id, n)) else {
            return;
        };
        let Data::Laps(rows, note) = &*data else { return };
        if rows.is_empty() {
            line(ui, note.clone(), muted(), 11., false);
        }
        let time = |r: &Value| {
            string(r, "lap_time")
                .parse::<f64>()
                .ok()
                .filter(|v| v.is_finite() && *v > 0.)
        };
        let best = rows.iter().filter_map(time).min_by(f64::total_cmp);
        for row in rows {
            let lap = number(row, "lap_number");
            let t = time(row);
            let invalid = matches!(&row["valid"], Value::Bool(false))
                || matches!(string(row, "valid").as_str(), "0" | "nee" | "false");
            let is_best = t.is_some() && t == best;
            let clock = t.map_or_else(|| "—".to_owned(), pitcrew_core::timing::format_lap_time);
            let mut head = format!(
                "{} {}",
                look::left(&L::get_args("ui.bet.lap_n", &[lap.into()]), 9),
                look::right(&clock, 10)
            );
            if is_best {
                head += "  ★";
            } else if invalid {
                head += &format!("  {}", L::get("ui.bet.invalid_lap"));
            }
            let color = if is_best { PURPLE } else if invalid { muted() } else { normal() };
            self.leaf(ui, head, color, Node::Lap { season: id, round: n, lap });
        }
    }

    /// The right side's title: season, class and progress, then what part of it is shown.
    fn title(info: Option<&Value>, suffix: String, fallback: String) -> String {
        let Some(season) = info else { return fallback };
        let or = |key: &str, other: &str| {
            let s = string(season, key);
            if s.is_empty() {
                L::get(other)
            } else {
                s
            }
        };
        let total = number(season, "total_rounds");
        let mut title = format!("{}  —  {}", or("name", "ui.bet.championship"), or("vehicle_class", "ui.bet.unknown_class"));
        if total > 0 {
            title += &format!(
                "  ({})",
                L::get_args("ui.bet.round_of", &[number(season, "current_round").into(), total.into()])
            );
        }
        title + &suffix
    }

    /// The right side: what is selected in the tree.
    pub fn detail_ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>) {
        self.poll();
        let heading = |ui: &mut egui::Ui, s: String| {
            look::bold(ui, s, 12., YELLOW);
            ui.add_space(8.);
        };
        let Some(node) = self.selected.clone() else {
            heading(ui, L::get("x.select_a_championship"));
            line(ui, L::get("x.nothing_selected_yet"), muted(), 11., false);
            return;
        };
        let season = match &node {
            Node::Season(id) | Node::Feed(id) => *id,
            Node::Round { season, .. } | Node::Lap { season, .. } => *season,
        };
        let data = match self.cache.get(&Branch::Season(season)) {
            Some(Ok(d)) => Some(d.clone()),
            _ => None,
        };
        let (info, standings, results) = match data.as_deref() {
            Some(Data::Season { info, standings, results }) => (Some(info), standings.as_slice(), results.as_slice()),
            _ => (None, &[][..], &[][..]),
        };
        match node {
            Node::Season(_) => {
                heading(ui, Self::title(info, String::new(), L::get("x.select_a_championship")));
                if data.is_none() {
                    self.request(ui, api, Branch::Season(season));
                    return;
                }
                line(ui, L::get("ui.bet.standings_header"), YELLOW, 10., true);
                line(
                    ui,
                    format!(
                        "{}{}{}{}{}{}{}",
                        look::left(&L::get("ui.bet.col_pos"), 4),
                        look::left(&L::get("ui.bet.col_driver"), 22),
                        look::right(&L::get("ui.bet.col_races"), 6),
                        look::right(&L::get("ui.bet.col_wins"), 6),
                        look::right(&L::get("ui.bet.col_podiums"), 6),
                        look::right(&L::get("ui.bet.col_dnf"), 5),
                        look::right(&L::get("ui.bet.col_points"), 8)
                    ),
                    muted(),
                    10.,
                    true,
                );
                for d in standings {
                    let player = yes(&d["is_player"]);
                    line(
                        ui,
                        format!(
                            "{}{}{}{}{}{}{}",
                            look::left(&number(d, "position").to_string(), 4),
                            look::left(&look::trim(&string(d, "name"), 21), 22),
                            look::right(&number(d, "races").to_string(), 6),
                            look::right(&number(d, "wins").to_string(), 6),
                            look::right(&number(d, "podiums").to_string(), 6),
                            look::right(&number(d, "dnfs").to_string(), 5),
                            look::right(&number(d, "points").to_string(), 8)
                        ),
                        if player { YELLOW } else { normal() },
                        11.,
                        player,
                    );
                }
            }
            Node::Feed(_) => {
                let story = L::get("ui.bet.season_story");
                heading(ui, Self::title(info, format!("  —  {story}"), story));
                self.story(ui, api, season, standings);
            }
            Node::Round { round, raced, track, .. } => {
                Self::round(ui, info, results, round, raced, &track);
                if data.is_none() && raced {
                    self.request(ui, api, Branch::Season(season));
                }
            }
            Node::Lap { round, .. } => {
                Self::round(ui, info, results, round, true, "");
                if data.is_none() {
                    self.request(ui, api, Branch::Season(season));
                }
            }
        }
    }
    /// The result of one race, or what is still to come there.
    fn round(ui: &mut egui::Ui, info: Option<&Value>, results: &[Value], n: i32, raced: bool, track: &str) {
        let title = Self::title(
            info,
            format!("  —  {}", L::get_args("ui.bet.round_n", &[n.into()])),
            L::get_args("ui.bet.round_title", &[n.into()]),
        );
        look::bold(ui, title, 12., YELLOW);
        ui.add_space(8.);
        if !raced {
            let at = if track.is_empty() { L::get("ui.bet.unplanned_circuit") } else { track.to_owned() };
            line(ui, L::get_args("ui.bet.round_todo", &[n.into()]), TEAL, 12., true);
            line(ui, L::get_args("ui.bet.on_programme", &[at.into()]), muted(), 11., false);
            line(ui, L::get("ui.bet.drive_it"), muted(), 11., false);
            return;
        }
        if info.is_none() {
            return;
        }
        let mut rows: Vec<_> = results.iter().filter(|r| number(r, "round_number") == n).collect();
        if rows.is_empty() {
            line(ui, L::get("ui.bet.no_result"), muted(), 11., false);
            return;
        }
        rows.sort_by_key(|r| (yes(&r["dnf"]), number_or(r, "finish_position", i32::MAX)));
        let circuit = rows
            .iter()
            .map(|r| string(r, "track"))
            .find(|s| !s.is_empty())
            .unwrap_or_else(|| track.to_owned());
        let mut head = L::get_args("ui.bet.result_header", &[n.into()]);
        if !circuit.is_empty() {
            head += &format!(" — {}", circuit.to_uppercase());
        }
        line(ui, head, YELLOW, 10., true);
        line(
            ui,
            format!(
                "{}{}{}",
                look::left(&L::get("ui.bet.col_pos"), 5),
                look::left(&L::get("ui.bet.col_driver"), 24),
                look::right(&L::get("ui.bet.col_points"), 8)
            ),
            muted(),
            10.,
            true,
        );
        for r in rows {
            let dnf = yes(&r["dnf"]);
            let pos = number(r, "finish_position");
            let prefix = if dnf {
                "DNF  ".to_owned()
            } else if pos > 0 {
                look::left(&pos.to_string(), 5)
            } else {
                "—    ".to_owned()
            };
            line(
                ui,
                format!(
                    "{prefix}{}{}",
                    look::left(&look::trim(&string(r, "name"), 23), 24),
                    look::right(&number(r, "points_awarded").to_string(), 8)
                ),
                if dnf { muted() } else { normal() },
                11.,
                false,
            );
        }
    }
    /// The season's story, newest first: what every AI driver and the player said after each race; one driver's with a pick.
    fn story(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, id: i32, rows: &[Value]) {
        let driver = self.filter.entry(id).or_default();
        let all = L::get("ui.bet.story_all_drivers");
        let current = rows
            .iter()
            .find(|r| !driver.is_empty() && r["driver_ref"] == *driver)
            .map_or_else(|| all.clone(), |r| string(r, "name"));
        egui::ComboBox::from_id_salt(("story-driver", id))
            .width(220.)
            .selected_text(look::text(current, 11., egui::Color32::WHITE))
            .show_ui(ui, |ui| {
                ui.selectable_value(driver, String::new(), all);
                for row in rows {
                    let reference = string(row, "driver_ref");
                    if !reference.is_empty() {
                        let mut name = string(row, "name");
                        if name.is_empty() {
                            name.clone_from(&reference);
                        }
                        ui.selectable_value(driver, reference, name);
                    }
                }
            });
        ui.add_space(10.);
        let branch = Branch::Feed(id, driver.clone());
        let Some(data) = self.request(ui, api, branch) else {
            return;
        };
        let Data::Rows(entries) = &*data else { return };
        if entries.is_empty() {
            line(ui, L::get("ui.bet.story_empty"), muted(), 11., false);
        }
        let mut last = None;
        for entry in entries {
            let n = number(entry, "round_number");
            if last != Some(n) {
                line(ui, L::get_args("ui.bet.round_n", &[n.into()]), YELLOW, 10., true);
                last = Some(n);
            }
            let mut name = string(entry, "driver_name");
            if name.is_empty() {
                name = "?".into();
            }
            ui.add(egui::Label::new(look::text(name, 12., TEAL).strong()).selectable(false));
            look::label(ui, string(entry, "body"), 12., normal());
            ui.add_space(6.);
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    #[test]
    fn tree_reads_official_standings_results_laps_and_filtered_story_using_get() {
        let server = TestServer::start();
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        server.push(200, r#"{"seasons":[]}"#);
        assert!(matches!(fetch(&api,&Branch::Seasons),Ok(Data::Rows(s)) if s.is_empty()));
        server.push(503, "{}");
        assert!(fetch(&api, &Branch::Seasons).is_err());
        server.push(200,r#"{"season":{"external_ref":"abc","total_rounds":"12"},"standings":[{"position":1,"name":"A","driver_ref":"a + b","is_player":1}]}"#);
        server.push(200,r#"{"results":[{"round_number":"2","track":"Spa","dnf":false,"finish_position":1,"points_awarded":25}]}"#);
        let Data::Season {
            info,
            standings,
            results,
        } = fetch(&api, &Branch::Season(9)).unwrap()
        else {
            panic!()
        };
        assert_eq!(number(&info, "total_rounds"), 12);
        assert!(yes(&standings[0]["is_player"]));
        assert!(!yes(&results[0]["dnf"]));
        let rows = rounds(&info, &results, None);
        assert_eq!(rows.len(), 12);
        assert_eq!(rows[1].track, "Spa");
        assert!(rows[1].winner.is_some() && rows[0].winner.is_none());
        server.push(
            200,
            r#"{"feed":[{"driver_name":"A","body":"Spa!","round_number":2}]}"#,
        );
        assert!(
            matches!(fetch(&api,&Branch::Feed(9,string(&standings[0],"driver_ref"))),Ok(Data::Rows(r)) if r[0]["body"]=="Spa!")
        );
        server.push(200, r#"{"laps":[],"reason":"Archived"}"#);
        assert!(
            matches!(fetch(&api,&Branch::Laps(9,2)),Ok(Data::Laps(r,s)) if r.is_empty() && s=="Archived")
        );
        let seen = server.take();
        assert!(seen.iter().all(|r| r.method == "GET"));
        assert_eq!(
            seen.iter().map(|r| r.target.as_str()).collect::<Vec<_>>(),
            [
                "/api/championship/seasons",
                "/api/championship/seasons",
                "/api/championship/seasons/9",
                "/api/championship/seasons/9/rounds",
                "/api/championship/seasons/9/feed?driver_ref=a+%2B+b",
                "/api/championship/seasons/9/rounds/2/laps"
            ]
        );
    }
}
