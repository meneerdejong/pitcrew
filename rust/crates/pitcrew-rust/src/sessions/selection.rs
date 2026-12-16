//! The track-and-car bar under the dashboard tabs (C# DashSelectionBar, MainWindow.xaml.cs DashTrackSelector_Changed,
//! CarsOnTrack, SelectDashboardSession, UpdateDashSelectionInfo, SelectLastDrivenTrack): which of your sessions Jack,
//! Carlo and Fred talk about. A track, then the cars driven on it (most laps first); the session shown is the one on that
//! track and car with the most laps, then the newest, unless a session was opened from the Overview.
use super::{track_name, LocalTelemetryStore, SessionInfo};
use eframe::egui::{self, Color32, RichText};
use pitcrew_core::setup::SetupCapabilityCar;
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use std::{
    collections::{HashMap, HashSet},
    sync::{mpsc, Arc},
};

fn canonical(game: &str) -> String {
    SetupCapabilityCar::from(game, "car", "class").map_or_else(|| game.trim().to_owned(), |g| g.game)
}

pub(crate) fn same_sim(a: &str, b: &str) -> bool {
    a.trim().is_empty() || b.trim().is_empty() || a.eq_ignore_ascii_case(b) || canonical(a).eq_ignore_ascii_case(&canonical(b))
}

pub(crate) fn online(api: &PitCrewApiClient) -> Option<i32> {
    api.user_id()
        .filter(|_| api.is_logged_in() && std::env::var_os("PITCREW_OFFLINE").is_none())
}

/// A session listed by the signed-in account that has no local index row yet.
/// Its id is a server id, never a SQLite id.
pub(super) struct CloudRow {
    pub session: SessionInfo,
    pub laps: i32,
}

fn session_rows(data: &serde_json::Value, user: i32) -> Vec<CloudRow> {
    use pitcrew_services::storage::dotnet::DateTime;
    let mut ids = HashSet::new();
    data.as_array()
        .into_iter()
        .flatten()
        .filter_map(|row| {
            if row["user_id"].as_i64().is_some_and(|id| id != i64::from(user)) {
                return None;
            }
            let id = i32::try_from(row["id"].as_i64()?).ok()?;
            if id <= 0 || !ids.insert(id) {
                return None;
            }
            let track = TrackItem::parse(row)?;
            let started_at = ["started_at", "created_at"]
                .iter()
                .find_map(|k| DateTime::try_parse(row[*k].as_str()?))?;
            let laps = ["total_laps", "lap_count"]
                .iter()
                .filter_map(|k| i32::try_from(row[*k].as_u64()?).ok())
                .find(|n| *n > 0)
                .unwrap_or_default();
            Some(CloudRow {
                session: SessionInfo {
                    id,
                    started_at,
                    track: track.track,
                    track_variation: track.variation,
                    game: track.game,
                    car: row["car_name"].as_str().unwrap_or_default().into(),
                    session_type: row["session_type"].as_str().unwrap_or_default().into(),
                    ..Default::default()
                },
                laps,
            })
        })
        .collect()
}

#[derive(Default)]
struct Directory {
    rows: Vec<CloudRow>,
    tracks: Vec<TrackItem>,
    combos: Vec<Combo>,
}

struct Combo {
    track: TrackItem,
    car: String,
    sessions: usize,
    laps: usize,
    latest: Option<i32>,
}

impl Directory {
    fn fetch(api: &PitCrewApiClient, user: i32) -> Self {
        if online(api) != Some(user) {
            return Self::default();
        }
        let own = api.get_track_car_combos().unwrap_or_default();
        if online(api) != Some(user) {
            return Self::default();
        }
        let all = api.get_all_tracks().unwrap_or_default();
        let mut directory = Self::parse(&own, &all);
        if online(api) == Some(user) {
            directory.rows = api
                .get_sessions_list()
                .as_ref()
                .map(|data| session_rows(data, user))
                .unwrap_or_default();
            directory
                .tracks
                .extend(directory.rows.iter().map(|r| TrackItem::of(&r.session)));
        }
        directory
    }

    fn parse(own: &serde_json::Value, all: &serde_json::Value) -> Self {
        let combos = own["combos"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|row| {
                let count = |key: &str| row[key].as_u64().unwrap_or_default() as usize;
                let car = row["car_name"].as_str()?.trim();
                if car.is_empty() {
                    return None;
                }
                Some(Combo {
                    track: TrackItem::parse(row)?,
                    car: car.into(),
                    sessions: count("session_count"),
                    laps: count("total_laps"),
                    latest: row["session_ids"]
                        .as_str()
                        .and_then(|s| s.split(',').next()?.trim().parse::<i32>().ok())
                        .filter(|n| *n > 0),
                })
            })
            .collect::<Vec<_>>();
        let mut tracks: Vec<_> = all["tracks"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(TrackItem::parse)
            .collect();
        tracks.extend(combos.iter().map(|c| c.track.clone()));
        Self {
            tracks,
            combos,
            rows: Vec::new(),
        }
    }
}

#[derive(Clone, PartialEq, Eq, Hash, Debug)]
pub(crate) struct TrackItem {
    pub track: String,
    pub variation: String,
    pub game: String,
}
impl TrackItem {
    fn parse(row: &serde_json::Value) -> Option<Self> {
        let track = row["track_name"].as_str()?.trim();
        if track.is_empty() {
            return None;
        }
        Some(TrackItem {
            track: track.to_owned(),
            variation: row["track_variation"].as_str().unwrap_or_default().into(),
            game: row["game_name"].as_str().unwrap_or_default().into(),
        })
    }

    fn matches(&self, other: &Self) -> bool {
        self.track == other.track && self.variation == other.variation && same_sim(&self.game, &other.game)
    }

    pub(crate) fn of(s: &SessionInfo) -> Self {
        Self {
            track: s.track.clone(),
            variation: s.track_variation.clone(),
            game: s.game.clone(),
        }
    }
    pub fn caption(&self) -> String {
        track_name::format(&self.track, &self.variation, &self.game)
    }
    pub(super) fn exact(&self, s: &SessionInfo) -> bool {
        s.track == self.track && s.track_variation == self.variation && same_sim(&s.game, &self.game)
    }
    fn loose(&self, s: &SessionInfo) -> bool {
        s.track == self.track && s.track_variation.is_empty() && same_sim(&s.game, &self.game)
    }
}

/// Laps per local session, counted once per refresh (the C# offline dashboard counts GetLapTimesForSession).
pub(super) fn lap_counts(store: &LocalTelemetryStore) -> HashMap<i32, i32> {
    let Ok(conn) = store.create_read_connection() else {
        return HashMap::new();
    };
    let Ok(mut q) = conn.prepare("SELECT session_id, COUNT(*) FROM lap_times GROUP BY session_id") else {
        return HashMap::new();
    };
    q.query_map([], |r| Ok((r.get::<_, i32>(0)?, r.get::<_, i32>(1)?)))
        .map(|rows| rows.flatten().collect())
        .unwrap_or_default()
}

/// The tracks in the picker, one per track, layout and game, sorted by their shown name.
pub(super) fn tracks(sessions: &[SessionInfo]) -> Vec<TrackItem> {
    let mut items: Vec<TrackItem> = Vec::new();
    for s in sessions.iter().filter(|s| !s.track.is_empty()) {
        let item = TrackItem::of(s);
        if !items.contains(&item) {
            items.push(item);
        }
    }
    items.sort_by_cached_key(TrackItem::caption);
    items
}

fn on_track<'a>(sessions: &'a [SessionInfo], item: &TrackItem) -> Vec<&'a SessionInfo> {
    let exact: Vec<_> = sessions.iter().filter(|s| item.exact(s)).collect();
    if exact.is_empty() {
        sessions.iter().filter(|s| item.loose(s)).collect()
    } else {
        exact
    }
}

/// The cars driven on the track, most laps first (equal laps: the one driven last first).
pub(super) fn cars_on_track(sessions: &[SessionInfo], laps: &HashMap<i32, i32>, item: &TrackItem) -> Vec<String> {
    let mut cars: Vec<(String, i64)> = Vec::new();
    for s in on_track(sessions, item).into_iter().filter(|s| !s.car.is_empty()) {
        let n = i64::from(laps.get(&s.id).copied().unwrap_or(0));
        match cars.iter_mut().find(|(c, _)| *c == s.car) {
            Some((_, total)) => *total += n,
            None => cars.push((s.car.clone(), n)),
        }
    }
    cars.sort_by(|a, b| b.1.cmp(&a.1));
    cars.into_iter().map(|(c, _)| c).collect()
}

/// The session the coach tabs show: on this track and car, most laps, then the newest.
pub(super) fn representative(
    sessions: &[SessionInfo],
    laps: &HashMap<i32, i32>,
    item: &TrackItem,
    car: &str,
) -> Option<i32> {
    let this_car = |s: &&SessionInfo| car.is_empty() || s.car == car;
    let mut matching: Vec<&SessionInfo> = sessions.iter().filter(|s| item.exact(s)).filter(this_car).collect();
    if matching.is_empty() {
        matching = sessions.iter().filter(|s| item.loose(s)).filter(this_car).collect();
    }
    matching.sort_by(|a, b| {
        let la = laps.get(&a.id).copied().unwrap_or(0);
        let lb = laps.get(&b.id).copied().unwrap_or(0);
        lb.cmp(&la).then_with(|| b.started_at.ticks.cmp(&a.started_at.ticks))
    });
    matching.first().map(|s| s.id)
}

#[derive(Default)]
pub(crate) struct Selection {
    pub track: Option<TrackItem>,
    pub car: Option<String>,
    pub laps: HashMap<i32, i32>,
    owner: Option<i32>,
    reload: bool,
    indexed: HashSet<i32>,
    selected_cloud: Option<i32>,
    pending: Option<mpsc::Receiver<Directory>>,
    shared: Directory,
    menu: Vec<TrackItem>,
}
impl Selection {
    pub fn invalidate(&mut self, store: &LocalTelemetryStore) {
        self.indexed = store.get_all_server_session_ids().unwrap_or_default();
        self.shared.rows.retain(|row| !self.indexed.contains(&row.session.id));
        // Keep the current selection on this account until the refresh completes.
        // Another account must never inherit its menu (handled in update_tracks).
        self.reload = true;
        self.menu.clear();
    }

    /// The community list also contains circuits that have never been driven on this PC.
    pub fn update_tracks(&mut self, ctx: &egui::Context, api: &Arc<PitCrewApiClient>, sessions: &[SessionInfo]) -> Option<Option<i32>> {
        let owner = online(api);
        let reset = self.owner != owner;
        if reset {
            self.owner = owner;
            self.pending = None;
            self.shared = Directory::default();
            self.selected_cloud = None;
            self.menu.clear();
        }
        if reset || self.reload {
            self.reload = false;
            if let Some(user) = owner {
                let (tx, rx) = mpsc::sync_channel(1);
                self.pending = Some(rx);
                let api = Arc::clone(api);
                let ctx = ctx.clone();
                std::thread::spawn(move || {
                    let _ = tx.send(Directory::fetch(&api, user));
                    ctx.request_repaint();
                });
            }
        }
        let mut changed = reset;
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(mut shared) => {
                    self.pending = None;
                    shared.rows.retain(|row| !self.indexed.contains(&row.session.id));
                    self.shared = shared;
                    changed = true;
                    self.menu.clear();
                }
                Err(mpsc::TryRecvError::Disconnected) => self.pending = None,
                Err(mpsc::TryRecvError::Empty) => (),
            }
        }
        if self.menu.is_empty() {
            // Keep the locally recorded game spelling for telemetry and shape queries.
            let mut seen = HashSet::new();
            self.menu = sessions
                .iter()
                .filter(|s| !s.track.is_empty())
                .map(TrackItem::of)
                .chain(self.shared.tracks.iter().cloned())
                .filter(|t| seen.insert((t.track.clone(), t.variation.clone(), canonical(&t.game).to_ascii_lowercase())))
                .collect();
            self.menu.sort_by_cached_key(|t| (t.caption(), t.game.clone()));
        }
        if changed {
            self.validate(sessions)
        } else {
            None
        }
    }

    fn cars(&self, sessions: &[SessionInfo], item: &TrackItem) -> Vec<String> {
        let mut cars = cars_on_track(sessions, &self.laps, item);
        for c in self.shared.combos.iter().filter(|c| item.matches(&c.track)) {
            if !cars.contains(&c.car) {
                cars.push(c.car.clone());
            }
        }
        for r in &self.shared.rows {
            if item.exact(&r.session) && !r.session.car.is_empty() && !cars.contains(&r.session.car) {
                cars.push(r.session.car.clone());
            }
        }
        cars
    }

    fn combo(&self) -> Option<&Combo> {
        let track = self.track.as_ref()?;
        let car = self.car.as_ref()?;
        self.shared.combos.iter().find(|c| track.matches(&c.track) && c.car == *car)
    }

    pub(super) fn summaries(&self) -> &[CloudRow] {
        &self.shared.rows
    }

    pub(super) fn open_cloud(&mut self, id: i32) -> bool {
        let Some(row) = self.shared.rows.iter().find(|r| r.session.id == id) else {
            return false;
        };
        self.track = Some(TrackItem::of(&row.session));
        self.car = (!row.session.car.is_empty()).then(|| row.session.car.clone());
        self.selected_cloud = Some(id);
        true
    }

    pub fn latest_server_session(&self) -> Option<i32> {
        self.shared
            .rows
            .iter()
            .filter(|row| self.matches(&row.session))
            .max_by_key(|r| (Some(r.session.id) == self.selected_cloud, r.laps, r.session.started_at.ticks))
            .map(|r| r.session.id)
            .or_else(|| self.combo()?.latest.filter(|id| !self.indexed.contains(id)))
    }

    /// The sessions on the chosen track and car (Carlo's and Fred's session list).
    pub fn matches(&self, s: &SessionInfo) -> bool {
        self.track.as_ref().is_none_or(|t| t.exact(s) || t.loose(s)) && self.car.as_ref().is_none_or(|c| *c == s.car)
    }

    /// Chooses a track and its car (the preferred one when it was driven there), and returns the session to show.
    pub fn choose_track(&mut self, sessions: &[SessionInfo], item: TrackItem, preferred_car: Option<&str>) -> Option<i32> {
        let cars = self.cars(sessions, &item);
        let car = preferred_car
            .filter(|c| cars.iter().any(|x| x == c))
            .map(str::to_owned)
            .or_else(|| cars.first().cloned());
        let id = representative(sessions, &self.laps, &item, car.as_deref().unwrap_or(""));
        self.track = Some(item);
        self.selected_cloud = None;
        self.car = car;
        id
    }

    /// A session clicked on the Overview: its track and car above, and that session, not the one with the most laps.
    pub fn open(&mut self, sessions: &[SessionInfo], session: &SessionInfo) -> Option<i32> {
        if session.track.is_empty() {
            return Some(session.id);
        }
        self.choose_track(sessions, TrackItem::of(session), Some(&session.car));
        Some(session.id)
    }

    /// After a refresh: keeps a track that still exists, otherwise opens on what was driven last. Returns the session to
    /// show when the choice changed.
    pub fn validate(&mut self, sessions: &[SessionInfo]) -> Option<Option<i32>> {
        let tracks = tracks(sessions);
        if let Some(track) = self.track.as_ref().filter(|t| tracks.contains(t) || self.shared.tracks.contains(t)) {
            let cars = self.cars(sessions, track);
            if self.car.as_ref().map_or(!cars.is_empty(), |c| !cars.contains(c)) {
                return Some(self.choose_track(sessions, track.clone(), None));
            }
            return None;
        }
        let Some(last) = sessions.iter().find(|s| !s.track.is_empty()) else {
            // The account's combos are newest first, useful on a second PC.
            if let Some(first) = self.shared.combos.first() {
                let (track, car) = (first.track.clone(), first.car.clone());
                return Some(self.choose_track(sessions, track, Some(&car)));
            }
            if let Some(first) = self.shared.rows.first() {
                let id = first.session.id;
                self.open_cloud(id);
                return Some(None);
            }
            self.track = None;
            self.car = None;
            return Some(None);
        };
        let item = TrackItem::of(last);
        let pick = if tracks.contains(&item) { item } else { tracks[0].clone() };
        Some(self.choose_track(sessions, pick, Some(&last.car)))
    }

    /// "3 sessions · 41 laps" for the chosen track and car.
    pub fn info(&self, sessions: &[SessionInfo]) -> String {
        let (Some(item), Some(car)) = (&self.track, self.car.as_deref().filter(|c| !c.is_empty())) else {
            return L::get("ui.dashboard.no_car");
        };
        let rows: Vec<_> = sessions.iter().filter(|s| item.exact(s) && s.car == car).collect();
        if rows.is_empty() {
            return self.combo().map_or_else(String::new, |c| {
                L::get_args("ui.dashboard.selection_info", &[c.sessions.into(), c.laps.into()])
            });
        }
        let laps: i32 = rows.iter().map(|s| self.laps.get(&s.id).copied().unwrap_or(0)).sum();
        L::get_args("ui.dashboard.selection_info", &[rows.len().into(), laps.into()])
    }

    /// The bar itself: 🏁 Track [picker 300]   🚗 Car [picker 260]   n sessions · m laps. Returns the session to show
    /// when the driver changed the track or the car.
    pub fn ui(&mut self, ui: &mut egui::Ui, sessions: &[SessionInfo]) -> Option<Option<i32>> {
        let mut changed = None;
        let dim = Color32::from_white_alpha(0x80);
        let label = |ui: &mut egui::Ui, icon: &str, key: &str| {
            ui.label(RichText::new(icon).size(12.));
            ui.label(RichText::new(L::get(key)).size(10.).strong().color(dim));
        };
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing.x = 6.;
            ui.scope(|ui| {
                label(ui, "🏁", "ui.dashboard.track_label");
                let current = self.track.as_ref().map(TrackItem::caption).unwrap_or_default();
                let mut picked = None;
                egui::ComboBox::from_id_salt("dash-track-selector")
                    .width(300.)
                    .selected_text(RichText::new(current).size(10.).color(Color32::WHITE))
                    .show_ui(ui, |ui| {
                        for t in &self.menu {
                            if ui
                                .selectable_label(self.track.as_ref().is_some_and(|selected| selected.matches(t)), t.caption())
                                .clicked()
                            {
                                picked = Some(t.clone());
                            }
                        }
                    })
                    .response
                    .on_hover_text(L::get("ui.dashboard.track_tip"));
                if let Some(item) = picked.filter(|p| self.track.as_ref() != Some(p)) {
                    changed = Some(self.choose_track(sessions, item, None));
                }
            });
            ui.add_space(18.);
            ui.scope(|ui| {
                label(ui, "🚗", "ui.dashboard.car_label");
                let cars = self.track.as_ref().map(|t| self.cars(sessions, t)).unwrap_or_default();
                let mut picked = None;
                ui.add_enabled_ui(!cars.is_empty(), |ui| {
                    egui::ComboBox::from_id_salt("dash-car-selector")
                        .width(260.)
                        .selected_text(RichText::new(self.car.clone().unwrap_or_default()).size(10.).color(Color32::WHITE))
                        .show_ui(ui, |ui| {
                            for c in &cars {
                                if ui.selectable_label(self.car.as_ref() == Some(c), c).clicked() {
                                    picked = Some(c.clone());
                                }
                            }
                        })
                        .response
                        .on_hover_text(L::get("ui.dashboard.car_tip"));
                });
                if let (Some(car), Some(track)) = (picked.filter(|c| self.car.as_ref() != Some(c)), self.track.clone()) {
                    changed = Some(representative(sessions, &self.laps, &track, &car));
                    self.selected_cloud = None;
                    self.car = Some(car);
                }
            });
            ui.add_space(10.);
            ui.label(RichText::new(self.info(sessions)).size(10.).color(dim));
        });
        changed
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_services::storage::dotnet::DateTime;
    fn row(id: i32, track: &str, car: &str, day: u32) -> SessionInfo {
        SessionInfo {
            id,
            track: track.into(),
            track_variation: "GP".into(),
            game: "Automobilista 2".into(),
            car: car.into(),
            started_at: DateTime::try_parse(&format!("2026-12-{day:02} 10:00:00")).unwrap(),
            ..Default::default()
        }
    }
    #[test]
    fn the_coach_tabs_show_the_session_with_most_laps_on_the_chosen_track_and_car() {
        // Newest first, as the store lists them.
        let sessions = vec![row(4, "Spa", "GT3", 9), row(3, "Monza", "F3", 8), row(2, "Spa", "GT3", 7), row(1, "Spa", "GT4", 6)];
        let mut sel = Selection {
            laps: HashMap::from([(4, 3), (3, 20), (2, 12), (1, 30)]),
            ..Default::default()
        };
        // Opens on what was driven last (Spa, GT3), with that car's session with most laps.
        assert_eq!(sel.validate(&sessions), Some(Some(2)));
        assert_eq!(sel.car.as_deref(), Some("GT3"));
        // The cars: most laps first (GT4 30 laps, GT3 15).
        assert_eq!(cars_on_track(&sessions, &sel.laps, sel.track.as_ref().unwrap()), ["GT4", "GT3"]);
        assert_eq!(representative(&sessions, &sel.laps, sel.track.as_ref().unwrap(), "GT4"), Some(1));
        // Another track: its first car.
        let monza = TrackItem::of(&sessions[1]);
        assert_eq!(sel.choose_track(&sessions, monza, None), Some(3));
        // A session opened on the Overview wins over the one with most laps.
        assert_eq!(sel.open(&sessions, &sessions[0]), Some(4));
        assert_eq!((sel.track.as_ref().unwrap().track.as_str(), sel.car.as_deref()), ("Spa", Some("GT3")));
        assert!(sel.matches(&sessions[2]) && !sel.matches(&sessions[3]));
        assert_eq!(sel.validate(&sessions), None);
    }
    #[test]
    fn cloud_selection_keeps_the_layout_and_car_and_drops_them_on_sign_out() {
        use crate::profile_sync::test_server::TestServer;
        let server = TestServer::start();
        let api = Arc::new(PitCrewApiClient::new());
        api.set_base_url(&server.url());
        server.push(200, r#"{"user_id":42,"username":"driver","token":"test-only"}"#);
        assert!(api.login("driver", "test", None).success);
        server.take();
        server.push(
            200,
            r#"{"combos":[{"track_name":"Spa","track_variation":"GP","car_name":"F3","game_name":"AMS2",
            "session_count":2,"total_laps":12,"session_ids":"95,63"}]}"#,
        );
        server.push(
            200,
            r#"{"tracks":[
            {"track_name":"Spa","track_variation":"GP","game_name":"Automobilista 2"},
            {"track_name":"Spa","track_variation":"Short","game_name":"AMS2"},
            {"track_name":"Spa","track_variation":"GP","game_name":"AC"},
            {"track_name":"   "}]}"#,
        );
        server.push(
            200,
            r#"[
            {"id":95,"user_id":42,"track_name":"Spa","track_variation":"GP","car_name":"F3","game_name":"AMS2",
             "total_laps":10,"created_at":"Tue, 15 Dec 2026 18:17:00 GMT"},
            {"id":63,"user_id":42,"track_name":"Spa","track_variation":"GP","car_name":"F3","game_name":"AMS2",
             "total_laps":0,"lap_count":2,"started_at":"2026-12-11T11:30:00Z"},
            {"id":97,"user_id":44,"track_name":"Spa","car_name":"F4","started_at":"2026-12-15T10:00:00Z"}
        ]"#,
        );
        let mut sel = Selection::default();
        let ctx = egui::Context::default();
        for _ in 0..250 {
            sel.update_tracks(&ctx, &api, &[]);
            if sel.pending.is_none() {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
        assert_eq!(sel.menu.len(), 3);
        assert_eq!(sel.car.as_deref(), Some("F3"));
        assert_eq!(sel.latest_server_session(), Some(95));
        assert_eq!(sel.summaries().len(), 2);
        assert_eq!(sel.summaries()[1].laps, 2);
        assert!(sel.open_cloud(63));
        assert_eq!(sel.latest_server_session(), Some(63));
        assert_eq!(
            sel.info(&[]),
            L::get_args("ui.dashboard.selection_info", &[2.into(), 12.into()])
        );
        let targets: Vec<_> = server.take().into_iter().map(|r| r.target).collect();
        assert_eq!(targets, ["/api/track-car-combos", "/api/all-tracks", "/api/sessions"]);
        let sessions = vec![row(2, "Spa", "GT3", 9)];
        let item = TrackItem::of(&sessions[0]);
        assert_eq!(sel.cars(&sessions, &item), ["GT3", "F3"]);
        for t in sel.menu.iter().filter(|t| !t.matches(&item)).cloned().collect::<Vec<_>>() {
            assert_eq!(sel.choose_track(&sessions, t, None), None);
            assert!(sel.car.is_none() && !sel.matches(&sessions[0]));
        }
        let guest = Arc::new(PitCrewApiClient::new());
        assert_eq!(sel.update_tracks(&ctx, &guest, &sessions), Some(Some(2)));
        assert_eq!(sel.menu, vec![item]);
        assert_eq!(sel.latest_server_session(), None);
        assert!(sel.shared.combos.is_empty());
    }

    #[test]
    fn no_sessions_means_no_track_and_no_car() {
        let mut sel = Selection::default();
        assert_eq!(sel.validate(&[]), Some(None));
        assert!(sel.track.is_none());
    }
}
