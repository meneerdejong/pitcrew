//! Jack's shared circuit catalogue. Local and server session numbers are separate
//! namespaces. In particular a rival's session number may match our local id.
use super::{Lap, LapKey, LocalLapPositionPoint, LocalTelemetryStore, Reference, SyncLapTime};
use crate::sessions::selection::{online, same_sim, TrackItem};
use eframe::egui;
use pitcrew_core::{coaching::track_corner_map::DrawnCorner, timing::format_lap_time};
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use serde_json::Value;
use std::{
    collections::HashSet,
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc, Arc,
    },
};

#[derive(Clone, Debug, PartialEq, Eq)]
pub(super) struct Scope {
    pub track: TrackItem,
    pub car: String,
    pub kind: String,
    pub owner: Option<i32>,
    pub session: i32,
    pub cloud: Option<i32>,
}

#[derive(Clone)]
pub(super) struct Access {
    api: Arc<PitCrewApiClient>,
    owner: i32,
    cancelled: Arc<AtomicBool>,
}
impl Access {
    fn active(&self) -> bool {
        !self.cancelled.load(Ordering::Relaxed) && online(&self.api) == Some(self.owner)
    }
}

struct Row {
    key: LapKey,
    car: String,
    kind: String,
    user: String,
}
impl Row {
    fn caption(&self) -> String {
        [
            format_lap_time(self.key.seconds()),
            self.car.clone(),
            session_type(&self.kind),
            self.user.clone(),
        ]
        .into_iter()
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join(" · ")
    }
}
struct Record {
    key: LapKey,
    caption_key: &'static str,
    user: String,
    lap: Arc<Lap>,
}

#[derive(Default)]
pub(super) struct Preview {
    pub points: Vec<[f64; 2]>,
    pub corners: Vec<DrawnCorner>,
    pub own: bool,
    pub length: f32,
}

enum Message {
    Rows(Vec<Row>),
    Record(Record),
    Preview(Preview),
}

#[derive(Default)]
pub(super) struct Catalogue {
    pub scope: Option<Scope>,
    pub access: Option<Access>,
    pending: Option<mpsc::Receiver<Message>>,
    rows: Vec<Row>,
    records: Vec<Record>,
    preview: Preview,
    tried_local: bool,
}
impl Drop for Catalogue {
    fn drop(&mut self) {
        if let Some(access) = &self.access {
            access.cancelled.store(true, Ordering::Relaxed);
        }
    }
}

fn positive(v: &Value) -> Option<i32> {
    i32::try_from(v.as_i64()?).ok().filter(|n| *n > 0)
}
fn seconds(row: &Value) -> Option<f32> {
    let v = row["lap_time"]
        .as_f64()
        .map(|t| t as f32)
        .filter(|t| *t > 0.)
        .or_else(|| {
            let formatted = row["formatted"].as_str()?;
            match formatted.split_once(':') {
                Some((min, sec)) => Some(min.parse::<u32>().ok()? as f32 * 60. + sec.parse::<f32>().ok()?),
                None => formatted.parse().ok(),
            }
        })?;
    (v.is_finite() && v > 0.).then_some(v)
}
fn text<'a>(v: &'a Value, key: &str) -> &'a str {
    v[key].as_str().unwrap_or_default()
}

fn matches_track(v: &Value, t: &TrackItem) -> bool {
    same_sim(text(v, "game"), &t.game)
        && v["track_variation"]
            .as_str()
            .is_none_or(|s| t.variation.eq_ignore_ascii_case(s))
        && v["track_name"].as_str().is_none_or(|s| t.track.eq_ignore_ascii_case(s))
}

fn rows(v: &Value, t: &TrackItem) -> Vec<Row> {
    let mut seen = HashSet::new();
    v["laps"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|row| {
            if !matches_track(row, t) || row["valid"].as_bool() == Some(false) {
                return None;
            }
            let key = LapKey::server(row)?;
            if !seen.insert((key.session, key.lap)) {
                return None;
            }
            Some(Row {
                key,
                car: text(row, "car").to_owned(),
                kind: text(row, "session_type").to_owned(),
                user: text(row, "username").to_owned(),
            })
        })
        .collect()
}

fn positions(doc: &Value, key: LapKey) -> Option<Lap> {
    if doc["no_data"].as_bool() == Some(true) || doc["success"].as_bool() == Some(false) {
        return None;
    }
    if doc
        .get("session_id")
        .is_some_and(|id| positive(id) != Some(key.session))
        || doc
            .get("lap")
            .or_else(|| doc.get("lap_number"))
            .is_some_and(|n| positive(n) != Some(key.lap))
    {
        return None;
    }
    let raw = doc["points"]
        .as_array()?
        .iter()
        .filter_map(|p| {
            let val = |k: &str| p[k].as_f64().unwrap_or(0.);
            Some(LocalLapPositionPoint {
                dist: p["dist"].as_f64()?,
                x: p["x"].as_f64()?,
                z: p["z"].as_f64()?,
                // The wire uses km/h, the local reader uses m/s.
                speed: val("speed") / 3.6,
                throttle: val("t"),
                brake: val("b"),
                steering: val("s"),
                gear: p["g"].as_i64().and_then(|v| i32::try_from(v).ok()).unwrap_or_default(),
                clutch: val("c"),
                tyre_temps: serde_json::from_value(p["tt"].clone()).ok(),
                brake_temps: serde_json::from_value(p["bt"].clone()).ok(),
            })
        })
        .collect();
    let time = seconds(doc).map(f64::from).unwrap_or_else(|| key.seconds());
    let lap = Lap::from_positions(raw, time);
    (lap.points.len() >= 10).then_some(lap)
}

impl LapKey {
    fn server(row: &Value) -> Option<Self> {
        Some(Self {
            session: positive(&row["session_id"])?,
            lap: positive(row.get("lap_number").or_else(|| row.get("lap"))?)?,
            seconds_bits: seconds(row)?.to_bits(),
            remote: true,
        })
    }
    pub(super) fn load(self, store: &LocalTelemetryStore, access: Option<&Access>) -> Lap {
        let local = if self.remote {
            store.local_session_id_for_server(self.session)
        } else {
            Some(self.session)
        };
        if let Some(id) = local {
            let lap = Lap::from_positions(
                store.get_lap_positions_local(id, self.lap, Some(self.seconds())),
                self.seconds(),
            );
            if lap.points.len() >= 10 || access.is_none() {
                return lap;
            }
        }
        let Some(access) = access.filter(|a| a.active()) else {
            return Lap::default();
        };
        let id = if self.remote {
            self.session
        } else {
            store.get_server_session_id(self.session).unwrap_or_default()
        };
        if id <= 0 {
            return Lap::default();
        }
        access
            .api
            .get_lap_positions(id, &self.lap.to_string())
            .and_then(|v| {
                positions(
                    &v,
                    Self {
                        session: id,
                        remote: true,
                        ..self
                    },
                )
            })
            .unwrap_or_default()
    }
}

fn shape(v: &Value, t: &TrackItem) -> Option<Preview> {
    let shape = &v["shape"];
    // The shape endpoint explicitly falls back to a track-wide outline.
    // It may be previewed, but has no verified corners for this layout.
    let generic = shape["track_variation"].as_str() == Some("") && !t.variation.is_empty();
    let mut requested = t.clone();
    if generic {
        requested.variation.clear();
    }
    if !matches_track(shape, &requested) {
        return None;
    }
    let points: Vec<_> = shape["centerline"]
        .as_array()?
        .iter()
        .filter_map(|pt| Some([pt["x"].as_f64()?, pt["z"].as_f64()?]))
        .collect();
    if points.len() < 10 {
        return None;
    }
    let length = shape["track_length_m"].as_f64().unwrap_or_default() as f32;
    let corners = shape["corners"]
        .as_array()
        .filter(|_| !generic)
        .into_iter()
        .flatten()
        .enumerate()
        .filter_map(|(i, c)| {
            let start = c["start_m"].as_f64()? as f32;
            let end = c["end_m"].as_f64()? as f32;
            if !(length.is_finite() && length > 0. && (0.0..=length).contains(&start) && (0.0..=length).contains(&end))
            {
                return None;
            }
            let apex = (start + (end - start).rem_euclid(length) * 0.5).rem_euclid(length);
            Some(DrawnCorner {
                label: positive(&c["number"]).unwrap_or(i as i32 + 1),
                name: text(c, "name").to_owned(),
                start,
                apex,
                end,
            })
        })
        .collect();
    Some(Preview {
        points,
        corners,
        own: false,
        length,
    })
}

fn fetch(scope: &Scope, access: &Access, send: impl Fn(Message) -> bool) {
    let track = &scope.track;
    let car = (!scope.car.is_empty()).then_some(scope.car.as_str());
    let api = &access.api;
    if !access.active() {
        return;
    }
    if let Some(server) = scope.cloud {
        if let Some(v) = api.get_lap_positions(server, "best") {
            if let Some(key) = LapKey::server(&v).filter(|k| k.session == server && matches_track(&v, track)) {
                if let Some(lap) = positions(&v, key) {
                    if !send(Message::Record(Record {
                        key,
                        caption_key: "ui.circuit.best_lap_option",
                        user: String::new(),
                        lap: Arc::new(lap),
                    })) {
                        return;
                    }
                }
            }
        }
        if !access.active() {
            return;
        }
    }
    if let Some(list) = api.get_track_laps(&track.track, Some(&track.variation), car) {
        if !send(Message::Rows(rows(&list, track))) {
            return;
        }
    }
    let mut seen = HashSet::new();
    for (caption_key, model, other) in [
        ("ui.circuit.fastest_track", None, false),
        ("ui.circuit.fastest_car", car, false),
        ("ui.circuit.fastest_other", car, true),
    ] {
        if !access.active() {
            return;
        }
        if caption_key != "ui.circuit.fastest_track" && car.is_none() {
            break;
        }
        let Some(v) = api.get_global_fastest_lap(
            &track.track,
            model,
            Some(&track.game),
            Some(&track.variation),
            other,
            None,
        ) else {
            continue;
        };
        if !matches_track(&v, track) || other && positive(&v["user_id"]) == Some(access.owner) {
            continue;
        }
        let Some(key) = LapKey::server(&v) else {
            continue;
        };
        if seen.contains(&(key.session, key.lap)) {
            continue;
        }
        let Some(lap) = positions(&v, key) else {
            continue;
        };
        seen.insert((key.session, key.lap));
        if !send(Message::Record(Record {
            key,
            caption_key,
            user: text(&v, "username").to_owned(),
            lap: Arc::new(lap),
        })) {
            return;
        }
    }
    let mut games = vec![track.game.as_str()];
    if track.game.to_ascii_lowercase().contains("automobilista") {
        games.push("ams2");
    }
    for game in games {
        if !access.active() {
            return;
        }
        if let Some(preview) = api
            .get_track_shape(&track.track, Some(&track.variation), Some(game))
            .as_ref()
            .and_then(|v| shape(v, track))
        {
            send(Message::Preview(preview));
            break;
        }
    }
}

fn session_type(kind: &str) -> String {
    match kind.to_ascii_lowercase().as_str() {
        "practice" => L::get("ui.circuit.type_practice"),
        "qualify" | "qualifying" => L::get("ui.circuit.type_qualifying"),
        "race" => L::get("ui.circuit.type_race"),
        "time_trial" => "TT".into(),
        "hotlap" => L::get("ui.circuit.type_hotlap"),
        "test" => L::get("ui.circuit.type_test"),
        _ => kind.chars().take(8).collect(),
    }
}

pub(super) struct Choice {
    pub key: LapKey,
    pub label: String,
    pub pinned: bool,
    same_car: bool,
    fields: [String; 3],
    valid: bool,
}

/// Jack's lap list puts the selected car first. The star belongs to the first
/// valid time in this order even when that lap is hidden from the second picker.
pub(super) struct Columns {
    car: usize,
    kind: usize,
    best: Option<LapKey>,
}
impl Columns {
    pub fn new(choices: &[Choice]) -> Self {
        let width = |i: usize| choices.iter().map(|c| c.fields[i].chars().count()).max().unwrap_or_default();
        Self {
            car: width(0).clamp(6, 20),
            kind: width(1).clamp(4, 12),
            best: choices.iter().find(|c| !c.pinned && c.valid).map(|c| c.key),
        }
    }

    fn cells(&self, time: &str, car: &str, kind: &str, player: &str) -> String {
        let (a, b) = (self.car, self.kind);
        format!("{time:<10} {car:<a$.a$} {kind:<b$.b$} {player:.12}")
    }

    pub fn header(&self) -> String {
        self.cells(&L::get("ui.circuit.col_time"), &L::get("ui.circuit.col_car"),
            &L::get("ui.circuit.col_type"), &L::get("ui.circuit.col_player"))
    }

    pub fn row(&self, choice: &Choice) -> String {
        let [car, kind, player] = &choice.fields;
        let cells = self.cells(&format_lap_time(choice.key.seconds()), car, kind, player);
        let marker = if self.best == Some(choice.key) { " ★" } else { "" };
        format!("{cells}  #{}{marker}", choice.key.lap)
    }
}

impl Catalogue {
    pub(super) fn start(ctx: &egui::Context, api: &Arc<PitCrewApiClient>, scope: Scope) -> Self {
        let mut this = Self::default();
        this.scope = Some(scope.clone());
        if let Some(owner) = scope.owner {
            let access = Access {
                api: api.clone(),
                owner,
                cancelled: Arc::default(),
            };
            this.access = Some(access.clone());
            let (tx, rx) = mpsc::channel();
            this.pending = Some(rx);
            let ctx = ctx.clone();
            std::thread::spawn(move || {
                fetch(&scope, &access, |msg| {
                    let sent = tx.send(msg).is_ok();
                    ctx.request_repaint();
                    sent
                });
                drop(tx);
                ctx.request_repaint();
            });
        }
        this
    }

    pub(super) fn poll(&mut self) {
        if let Some(rx) = &self.pending {
            loop {
                match rx.try_recv() {
                    Ok(Message::Rows(rows)) => self.rows = rows,
                    Ok(Message::Record(record)) => self.records.push(record),
                    Ok(Message::Preview(preview)) => self.preview = preview,
                    Err(mpsc::TryRecvError::Disconnected) => {
                        self.pending = None;
                        break;
                    }
                    Err(mpsc::TryRecvError::Empty) => break,
                }
            }
        }
    }

    pub(super) fn loading(&self) -> bool {
        self.pending.is_some()
    }

    // Prefer the official corner map. Fall back to the shared shape only at the
    // right lap length, in particular when there is no local session to analyse.
    pub(super) fn corners(&self, lap: &Lap) -> Vec<DrawnCorner> {
        let len = f64::from(self.preview.length);
        if len > 0. && lap.points.last().is_some_and(|p| (p.d - len).abs() <= 0.05 * len) {
            self.preview.corners.clone()
        } else {
            Vec::new()
        }
    }

    pub(super) fn preview(&mut self, ui: &mut egui::Ui, store: &Arc<LocalTelemetryStore>) {
        if self.preview.points.is_empty() {
            if let Some(scope) = &self.scope {
                if !self.loading() && !self.tried_local {
                    self.tried_local = true;
                    let track = scope.track.clone();
                    let store = Arc::clone(store);
                    let ctx = ui.ctx().clone();
                    let (tx, rx) = mpsc::channel();
                    self.pending = Some(rx);
                    std::thread::spawn(move || {
                        if let Some(line) = store.load_driven_track_shape(&track.game, &track.track, &track.variation) {
                            let preview = Preview {
                                points: line.points.iter().map(|p| [p.x, p.z]).collect(),
                                length: line.track_length as f32,
                                own: true,
                                corners: vec![],
                            };
                            let _ = tx.send(Message::Preview(preview));
                        }
                        drop(tx);
                        ctx.request_repaint();
                    });
                }
            }
            super::status(
                ui,
                &L::get(if self.loading() {
                    "ui.circuit.loading"
                } else {
                    "ui.circuit.no_position_data"
                }),
            );
            return;
        }

        // A shape has no clock or pedal inputs. Keep it separate from the traces.
        let points = &self.preview.points;
        let [x0, x1, z0, z1] = points.iter().fold(
            [f64::INFINITY, f64::NEG_INFINITY, f64::INFINITY, f64::NEG_INFINITY],
            |[x0, x1, z0, z1], &[x, z]| [x0.min(x), x1.max(x), z0.min(z), z1.max(z)],
        );
        let (r, _) = ui.allocate_exact_size(egui::vec2(ui.available_width(), 240.), egui::Sense::hover());
        let bounds = r.shrink(8.);
        let scale =
            (f64::from(bounds.width()) / (x1 - x0).max(0.01)).min(f64::from(bounds.height()) / (z1 - z0).max(0.01));
        let stride = points.len().div_ceil(3000).max(1);
        let line = points
            .iter()
            .step_by(stride)
            .chain(points.last())
            .map(|&[x, z]| {
                r.center()
                    + egui::vec2(
                        ((x - (x0 + x1) * 0.5) * scale) as f32,
                        (((z0 + z1) * 0.5 - z) * scale) as f32,
                    )
            })
            .collect();
        ui.painter_at(r)
            .add(egui::Shape::line(line, egui::Stroke::new(2_f32, super::style::TEAL)));
        let caption = if self.preview.own {
            L::get("ui.circuit.driven_track_preview")
        } else if self.preview.corners.is_empty() {
            L::get("ui.circuit.shape_loaded")
        } else {
            L::get_args("ui.circuit.shape_loaded_corners", &[self.preview.corners.len().into()])
        };
        ui.vertical_centered(|ui| super::status(ui, &caption));
    }

    pub(super) fn best(&self) -> Option<LapKey> {
        self.records
            .iter()
            .find(|r| r.caption_key == "ui.circuit.best_lap_option")
            .map(|r| r.key)
    }

    pub(super) fn pinned(&self, key: LapKey) -> Option<Arc<Lap>> {
        self.records.iter().find(|r| r.key == key).map(|r| r.lap.clone())
    }

    pub(super) fn caption(&self, key: LapKey, refs: &[Reference]) -> String {
        if key.remote {
            if let Some(rec) = self.records.iter().find(|r| r.key == key) {
                if rec.caption_key == "ui.circuit.best_lap_option" {
                    return format!("{} · {}", L::get(rec.caption_key), key.label());
                }
                return L::get_args(
                    rec.caption_key,
                    &[rec.user.as_str().into(), format_lap_time(key.seconds()).into()],
                );
            }
            if let Some(row) = self.rows.iter().find(|r| r.key == key) {
                return row.caption();
            }
        } else if let Some(r) = refs
            .iter()
            .find(|r| r.session == key.session && r.lap.lap_number == key.lap)
        {
            return format!("{} · {}", key.label(), r.caption);
        }
        key.label()
    }

    pub(super) fn choices(
        &self,
        session: i32,
        server_id: i32,
        laps: &[SyncLapTime],
        refs: &[Reference],
        current: &Lap,
    ) -> Vec<Choice> {
        let car = self.scope.as_ref().map_or("", |s| &s.car);
        let mut seen = HashSet::new();
        let mut out = Vec::new();
        for r in &self.records {
            if seen.insert((r.key.session, r.key.lap))
                && (current.points.len() < 10 || super::same_layout(current, &r.lap))
            {
                out.push(Choice {
                    key: r.key,
                    label: self.caption(r.key, refs),
                    pinned: true,
                    fields: Default::default(),
                    valid: true,
                    same_car: false,
                });
            }
        }
        let pinned = out.len();
        for l in laps {
            let key = LapKey::new(session, l);
            if server_id > 0 {
                seen.insert((server_id, key.lap));
            }
            out.push(Choice {
                key,
                label: [key.label(), car.to_owned(), L::get("ui.circuit.player_me")]
                    .into_iter()
                    .filter(|s| !s.is_empty())
                    .collect::<Vec<_>>()
                    .join(" · "),
                pinned: false,
                same_car: true,
                fields: [car.to_owned(), self.scope.as_ref().map(|s| session_type(&s.kind)).unwrap_or_default(), L::get("ui.circuit.player_me")],
                valid: l.valid && key.seconds().is_finite() && key.seconds() > 0.,
            });
        }
        for r in refs {
            let key = LapKey::new(r.session, &r.lap);
            if r.server_id > 0 {
                seen.insert((r.server_id, key.lap));
            }
            out.push(Choice {
                key,
                label: format!("{} · {} · {}", key.label(), r.caption, L::get("ui.circuit.player_me")),
                pinned: false,
                fields: [r.car.clone(), session_type(&r.kind), L::get("ui.circuit.player_me")],
                valid: r.lap.valid && key.seconds().is_finite() && key.seconds() > 0.,
                same_car: r.car.eq_ignore_ascii_case(car),
            });
        }
        for r in &self.rows {
            if seen.insert((r.key.session, r.key.lap)) {
                out.push(Choice {
                    key: r.key,
                    label: r.caption(),
                    pinned: false,
                    fields: [r.car.clone(), session_type(&r.kind), r.user.clone()],
                    valid: r.key.seconds().is_finite() && r.key.seconds() > 0.,
                    same_car: r.car.eq_ignore_ascii_case(car),
                });
            }
        }
        out[pinned..].sort_by(|a, b| {
            b.same_car
                .cmp(&a.same_car)
                .then_with(|| a.key.seconds().total_cmp(&b.key.seconds()))
        });
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    use serde_json::json;
    use std::{thread, time::Duration};

    fn track() -> TrackItem {
        TrackItem {
            track: "Spa".into(),
            game: "AMS2".into(),
            variation: "GP".into(),
        }
    }

    fn trace(session: i32, user: i32, speed: f64) -> Value {
        let points: Vec<_> = (0..=48)
            .map(|i| {
                let angle = f64::from(i) * std::f64::consts::TAU / 48.;
                json!({"dist":i*20,"x":angle.cos()*150.,"z":angle.sin()*150.,
                "speed":speed,"t":0.65,"b":0.15,"c":0.3,"s":-0.1,"g":4,
                "tt":[[55,58,60],[55,58,60],[55,58,60],[55,58,60]],"bt":[150,160,170,180]})
            })
            .collect();
        json!({"success":true,"session_id":session,"user_id":user,"lap_number":2,
            "lap_time":48.,"track_name":"Spa","username":"Racer","points":points})
    }

    fn finish(cat: &mut Catalogue) {
        for _ in 0..250 {
            cat.poll();
            if !cat.loading() {
                return;
            }
            thread::sleep(Duration::from_millis(10));
        }
        panic!("no dashboard response from the local test server");
    }

    #[test]
    fn both_pickers_combine_local_laps_and_server_results_without_mixing_layouts() {
        crate::resources::initialize_tool_language("en");
        let server = TestServer::start();
        let api = Arc::new(PitCrewApiClient::new());
        api.set_base_url(&server.url());
        server.push(200, r#"{"user_id":42,"username":"driver","token":"test-only"}"#);
        assert!(api.login("driver", "test", None).success);
        server.take();
        let scope = Scope {
            track: track(),
            car: "GT3".into(),
            kind: "qualifying".into(),
            owner: Some(42),
            session: 1,
            cloud: None,
        };
        server.push(200, &json!({"laps":[
            {"session_id":1,"lap_number":2,"lap_time":48.,"game":"Automobilista 2","track_variation":"GP","car":"GT3","username":"Alex","session_type":"practice"},
            {"session_id":1,"lap_number":2,"lap_time":48.},
            {"session_id":2,"lap_number":2,"lap_time":39.,"game":"AMS2","car":"F1"},
            {"session_id":3,"lap_number":2,"lap_time":39.,"game":"AC"},
            {"session_id":4,"lap_number":2,"lap_time":39.,"game":"AMS2","track_variation":"Club"},
            {"session_id":5,"lap_number":2,"lap_time":39.,"valid":false},
            {"session_id":6,"lap_number":2,"lap_time":39.,"track_name":"Monza"},
            {"session_id":7,"lap_number":2,"lap_time":39.,"game":"AMS2"},
            {"session_id":9,"lap_number":2,"formatted":"0:45.830","game":"AMS2","car":"GT3"}
        ]}).to_string());
        let fastest = trace(7, 42, 110.);
        server.push(200, &fastest.to_string());
        server.push(200, &fastest.to_string());
        server.push(200, &trace(8, 3, 102.).to_string());
        server.push(
            200,
            &json!({"shape":{"centerline":fastest["points"], "track_length_m":960.,
            "corners":[{"name":"La Source", "start_m":940., "end_m":40.}]}})
            .to_string(),
        );
        let ctx = egui::Context::default();
        let mut cat = Catalogue::start(&ctx, &api, scope);
        finish(&mut cat);
        let calls: Vec<_> = server.take().into_iter().map(|r| r.target).collect();
        assert_eq!(
            calls,
            [
                "/api/track-laps?track=Spa&variation=GP&car=GT3",
                "/api/track/Spa/fastest-lap?variation=GP&game=AMS2",
                "/api/track/Spa/fastest-lap?variation=GP&car=GT3&game=AMS2",
                "/api/track/Spa/fastest-lap?variation=GP&car=GT3&game=AMS2&others=1",
                "/api/tracks/Spa/shape?variation=GP&game=AMS2"
            ]
        );
        assert_eq!(cat.records.len(), 2);
        assert_eq!(cat.records[1].caption_key, "ui.circuit.fastest_other");
        let mut local = SyncLapTime::default();
        local.lap_number = 2;
        local.lap_time = 45.830;
        local.valid = true;
        let choices = cat.choices(1, 9, &[local], &[], &Lap::default());
        let order: Vec<_> = choices
            .iter()
            .map(|c| (c.key.session, c.pinned, c.key.remote))
            .collect();
        assert_eq!(
            order,
            [
                (7, true, true),
                (8, true, true),
                (1, false, false),
                (1, false, true),
                (2, false, true)
            ]
        );
        assert!(choices[3].label.contains("Alex"));
        let columns = Columns::new(&choices);
        assert!(columns.header().contains(&L::get("ui.circuit.col_player")));
        assert!(columns.row(&choices[2]).ends_with("#2 ★"));
        assert!(columns.row(&choices[3]).contains("Alex"));
        assert!(!columns.row(&choices[3]).contains('★'));
        assert!(columns.cells("", "長い車の名前", "タイム", "名前").contains("長い車"));
        let lap = cat.pinned(choices[0].key).unwrap();
        let turns = cat.corners(&lap);
        assert_eq!(turns[0].name, "La Source");
        assert_eq!(turns[0].apex, 10.);
        cat.preview.length = 1230.;
        assert!(cat.corners(&lap).is_empty());

        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(dir.path().to_str()));
        let mut response = trace(1, 65, 72.);
        response["lap"] = response.as_object_mut().unwrap().remove("lap_number").unwrap();
        server.push(200, &response.to_string());
        let key = choices[3].key;
        let fetched = key.load(&store, cat.access.as_ref());
        assert_eq!(server.take()[0].target, "/api/telemetry/1/lap/2/positions");
        let p = fetched.points[4];
        assert_eq!(
            (p.speed, p.throttle, p.brake, p.clutch, p.steer, p.gear),
            (72., 65., 15., 30., -10., 4)
        );
        assert_eq!(p.tyres.unwrap()[1][2], 60.);
        assert_eq!(p.brakes.unwrap()[3], 180.);
        assert_eq!(fetched.points.last().unwrap().time, 48.);
        response["lap"] = json!(9);
        assert!(positions(&response, key).is_none());
        let access = cat.access.clone();
        drop(cat);
        assert!(key.load(&store, access.as_ref()).points.is_empty());
        assert!(server.take().is_empty());
    }

    #[test]
    fn fallback_map_never_supplies_corners_for_a_different_layout() {
        let mut wire = json!({"shape":{
            "track_name":"Spa","track_variation":"","track_length_m":960.,
            "centerline":trace(11,42,108.)["points"],
            "corners":[{"name":"La Source", "start_m":940., "end_m":40.}]
        }});
        let preview = shape(&wire, &track()).unwrap();
        assert!(!preview.points.is_empty() && preview.corners.is_empty());
        wire["shape"]["track_variation"] = json!("Club");
        assert!(shape(&wire, &track()).is_none());
    }

    #[test]
    fn opening_an_owned_cloud_session_draws_its_best_lap_without_a_local_copy() {
        let server = TestServer::start();
        let api = Arc::new(PitCrewApiClient::new());
        api.set_base_url(&server.url());
        server.push(200, r#"{"user_id":42,"username":"driver","token":"test-only"}"#);
        assert!(api.login("driver", "test", None).success);
        server.take();
        let mut response = trace(95, 42, 72.);
        response["lap"] = response.as_object_mut().unwrap().remove("lap_number").unwrap();
        server.push(200, &response.to_string());
        server.push(200, r#"{"laps":[]}"#);
        for _ in 0..3 {
            server.push(200, r#"{"no_data":true}"#);
        }
        server.push(200, r#"{"shape":null}"#);
        let ctx = egui::Context::default();
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(dir.path().to_str()));
        let mut view = super::super::LapView::default();
        for _ in 0..250 {
            let _ = ctx.run(Default::default(), |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| {
                    view.circuit(ui, &store, &api, &track(), "GT3", "", 0, 95, &[], &[], &[], &mut None, None);
                });
            });
            if !view.catalogue.loading() && !view.traces[0].points.is_empty() {
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(view.chosen[0].unwrap().session, 95);
        assert_eq!(view.traces[0].points[3].speed, 72.);
        let calls = server.take();
        assert_eq!(calls[0].target, "/api/telemetry/95/lap/best/positions");
        assert_eq!(calls.len(), 6);
        let guest = Arc::new(PitCrewApiClient::new());
        let _ = ctx.run(Default::default(), |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| {
                view.circuit(ui, &store, &guest, &track(), "", "", 0, 0, &[], &[], &[], &mut None, None);
            });
        });
        assert!(view.traces[0].points.is_empty() && view.catalogue.best().is_none());
    }

    #[test]
    fn an_unvisited_track_can_show_a_map_and_two_other_drivers_without_an_own_lap() {
        let ctx = egui::Context::default();
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(dir.path().to_str()));
        let mut view = super::super::LapView::default();
        for session in [12, 13] {
            let doc = trace(session, 77, 85.);
            let key = LapKey::server(&doc).unwrap();
            let lap = Arc::new(positions(&doc, key).unwrap());
            view.catalogue.records.push(Record {
                key,
                user: "Racer".into(),
                caption_key: "ui.circuit.fastest_track",
                lap,
            });
            view.catalogue.preview = shape(&json!({"shape":{"centerline":doc["points"]}}), &track()).unwrap();
        }
        let draw = |view: &mut super::super::LapView| {
            ctx.run(Default::default(), |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| view.ui(ui, &store, 0, &[]));
            })
        };
        let result = draw(&mut view);
        assert!(result
            .shapes
            .iter()
            .any(|s| matches!(&s.shape, egui::Shape::Path(path) if path.points.len()>=40)));
        assert!(view.traces.iter().all(|l| l.points.is_empty()));
        let keys = [Some(view.catalogue.records[0].key), Some(view.catalogue.records[1].key)];
        view.chosen = keys;
        for _ in 0..100 {
            draw(&mut view);
            if view.loaded == keys {
                break;
            }
            thread::sleep(Duration::from_millis(5));
        }
        assert!(view.chosen == keys && view.loaded == keys);
        assert!(view.traces.iter().all(|l| l.points.len() >= 40));
    }
}
