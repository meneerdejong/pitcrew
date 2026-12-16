use super::super::season::{Snapshot, TRACKS};
use pitcrew_core::championship::{
    pending_championship_round::championship_round_sync as state, seed_data, vehicle_classes,
    PendingChampionshipRound, SeasonState,
};
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use serde_json::{json, Value};
use std::{
    collections::HashSet,
    path::Path,
    sync::atomic::{AtomicBool, Ordering},
};

const ROOT: &str = "/api/championship/secure/seasons";
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Status {
    Done,
    Local,
    Waiting,
    Incomplete(i32),
    Conflict(i32),
    Held(i32),
    Tie,
}
impl Status {
    pub fn message(self) -> String {
        let (key, round) = match self {
            Self::Done => ("ui.champ.sync.up_to_date", None),
            Self::Local => ("ui.champ.sync.local", None),
            Self::Waiting => ("ui.champ.sync.waiting", None),
            Self::Incomplete(r) => ("ui.champ.sync.review_incomplete", Some(r)),
            Self::Conflict(r) => ("ui.champ.sync.review_conflict", Some(r)),
            Self::Held(r) => ("ui.champ.sync.held", Some(r)),
            Self::Tie => ("ui.champ.sync.title_tie", None),
        };
        round.map_or_else(|| L::get(key), |r| L::get_args(key, &[r.into()]))
    }
}

fn registration(s: &SeasonState, language: &str, name: &str) -> Option<Value> {
    let class = vehicle_classes::find_by_file_name(&s.vehicle_class_name)?;
    if s.season_id.trim().is_empty()
        || s.current_round != 1
        || s.pending_rounds.iter().any(|r| r.season_id == s.season_id)
        || s.calendar.iter().any(|r| r.completed)
        || s.player.races != 0
        || s.player.championship_points != 0
        || s.drivers.iter().any(|d| d.championship_points() != 0)
    {
        return None;
    }
    // A JSON single in .NET has the shortest decimal that round-trips to f32.
    let single = |v: f32| serde_json::from_str::<Value>(&v.to_string()).unwrap_or(Value::Null);
    let mut drivers:Vec<_>=s.drivers.iter().map(|d|json!({"driver_ref":d.id().to_string(),"name":d.name(),"country":d.country(),
        "language":seed_data::language_of_country(Some(d.country())).unwrap_or(language),"points":0,"races":0,"wins":0,"podiums":0,"dnfs":0,
        "skill":single(d.race_skill()),"morale":single(d.current_morale()),"is_player":false})).collect();
    drivers.push(json!({"driver_ref":"player","name":name,"country":null,"points":0,"races":0,"wins":0,"podiums":0,"dnfs":0,"skill":single(s.player.rating),"morale":1,"is_player":true}));
    Some(
        json!({"external_ref":s.season_id,"name":class.display_name,"vehicle_class":class.file_name,"current_round":1,"total_rounds":s.calendar.len(),"difficulty_level":s.difficulty_level,"drivers":drivers}),
    )
}

fn complete(r: &PendingChampionshipRound, n: usize) -> bool {
    let mut pos: Vec<_> = r.results.iter().map(|p| p.position).collect();
    pos.sort_unstable();
    r.classification_complete
        && r.results.len() == n
        && r.results
            .iter()
            .filter(|p| p.driver_ref == "player")
            .count()
            == 1
        && r.results
            .iter()
            .map(|p| &p.driver_ref)
            .collect::<HashSet<_>>()
            .len()
            == n
        && r.results.iter().all(|p| p.points_awarded.is_some())
        && pos.into_iter().eq(1..=n as i32)
}
fn proven(r: &PendingChampionshipRound) -> bool {
    r.start_observation.as_ref().is_some_and(|o| {
        o.before_frame_complete
            && o.racing_frame_complete
            && o.same_mapped_field
            && o.matches_championship_field
    })
}
fn round_body(s: &SeasonState, r: &PendingChampionshipRound) -> Value {
    let mut results = r.results.clone();
    results.sort_by_key(|p| p.position);
    json!({"round_number":r.round_number,"expected_revision":r.round_number-1,"event_id":r.event_id,"track":r.track,
        "results":results.iter().map(|p|json!({"driver_ref":p.driver_ref,"name":if p.driver_ref=="player"{&s.server.player_name}else{&p.name},"finish_position":p.position,"dnf":p.dnf,"points_awarded":p.points_awarded})).collect::<Vec<_>>()})
}

pub(super) struct Sync<'a> {
    pub path: &'a Path,
    pub api: &'a PitCrewApiClient,
    pub owner: i32,
    pub season: &'a str,
    pub cancel: &'a AtomicBool,
    pub recording: &'a dyn Fn() -> bool,
    pub language: &'a str,
}
impl Sync<'_> {
    fn check(&self) -> Result<(), String> {
        if self.owner <= 0
            || self.cancel.load(Ordering::Acquire)
            || !self.api.is_logged_in()
            || self.api.user_id() != Some(self.owner)
            || !self.path.ends_with(
                Path::new("Users")
                    .join(self.owner.to_string())
                    .join("Championship"),
            )
        {
            return Err(L::get("ui.sync.cancelled"));
        }
        Ok(())
    }
    fn current(&self) -> Result<SeasonState, String> {
        self.check()?;
        Snapshot::current(self.path)?
            .filter(|s| s.active && s.state.season_id == self.season)
            .map(|s| s.state)
            .ok_or_else(|| L::get("ui.sync.cancelled"))
    }
    fn change(&self, apply: impl FnOnce(&mut Snapshot) -> bool) -> Result<(), String> {
        self.check()?;
        let edited = Snapshot::edit(self.path, self.season, |s| Ok(s.active && apply(s)))?;
        if edited {
            Ok(())
        } else {
            Err(L::get("ui.sync.cancelled"))
        }
    }
    fn post(&self, path: &str, data: &Value) -> Result<(i32, Value), String> {
        self.current()?;
        let (status, response) = self.api.post_json_with_status(path, data);
        self.check()?;
        Ok((status, response.unwrap_or(Value::Null)))
    }
    pub fn close(&self, round: i32) {
        if round <= 0 {
            return;
        }
        if let Ok(s) = self.current() {
            if s.server.protected && s.server_season_id > 0 {
                let _ = self.post(
                    &format!("{ROOT}/{}/rounds/{round}/close", s.server_season_id),
                    &json!({}),
                );
            }
        }
    }
    pub fn run(&self) -> Result<Status, String> {
        let mut s = self.current()?;
        if s.server_season_id <= 0 || !s.server.protected {
            if s.server.registration_json.is_empty() {
                let name = if s.player.name.trim().is_empty() || s.player.name == "Speler" {
                    self.api.username().unwrap_or_else(|| "Speler".into())
                } else {
                    s.player.name.clone()
                };
                let Some(body) = registration(&s, self.language, &name) else {
                    return Ok(Status::Local);
                };
                // Recheck freshness under the season write lock. Once serialized, every retry uses this ledger entry.
                self.change(|live| {
                    if !live.state.server.registration_json.is_empty() {
                        return true;
                    }
                    if live.state != s {
                        return false;
                    }
                    live.state.server.registration_json = body.to_string();
                    live.state.server.player_name = name;
                    true
                })?;
                s = self.current()?;
            }
            let body = serde_json::from_str(&s.server.registration_json)
                .map_err(|e: serde_json::Error| e.to_string())?;
            let (status, response) = self.post(ROOT, &body)?;
            let id = response["season_id"]
                .as_i64()
                .and_then(|i| i32::try_from(i).ok())
                .filter(|n| *n > 0);
            let Some(id) = id.filter(|_| matches!(status, 200 | 201)) else {
                return Ok(Status::Waiting);
            };
            self.change(|live| {
                if live.state.server_season_id > 0 && live.state.server_season_id != id {
                    return false;
                }
                live.state.server_season_id = id;
                live.state.server.protected = true;
                true
            })?;
            s = self.current()?;
        }
        let path = format!("{ROOT}/{}", s.server_season_id);
        let mut rounds: Vec<_> = s
            .pending_rounds
            .iter()
            .filter(|r| r.season_id == self.season)
            .collect();
        rounds.sort_by_key(|r| r.round_number);
        let mut held = None;
        for r in rounds {
            let mut sync = r.sync_state.as_str();
            if sync == state::REVIEW {
                return Ok(if r.review_reason == "incomplete" {
                    Status::Incomplete(r.round_number)
                } else {
                    Status::Conflict(r.round_number)
                });
            }
            if sync == state::WAITING {
                if r.event_id.is_empty() || !complete(r, s.drivers.len() + 1) {
                    return self.review(r, "incomplete");
                }
                let (code, body) = self.post(&format!("{path}/rounds"), &round_body(&s, r))?;
                if code == 400 || code == 409 && body["code"] == "incomplete" {
                    return self.review(r, "incomplete");
                }
                if matches!(code, 403 | 409) {
                    self.current()?;
                    let (status, official) =
                        self.api.get_json_with_status(&format!("{path}/status"));
                    self.check()?;
                    let Some(rows) = official
                        .as_ref()
                        .and_then(|v| v["rounds"].as_array())
                        .filter(|_| (200..300).contains(&status))
                    else {
                        return Ok(Status::Waiting);
                    };
                    if rows
                        .iter()
                        .find(|row| row["round_number"] == r.round_number)
                        .and_then(|row| row["event_id"].as_str())
                        != Some(r.event_id.as_str())
                    {
                        return self.review(r, "conflict");
                    }
                } else if !(200..300).contains(&code) {
                    return Ok(Status::Waiting);
                }
                self.mark(r, state::UPLOADED, "")?;
                sync = state::UPLOADED;
            }
            if !matches!(sync, state::UPLOADED | state::HELD) {
                return self.review(r, "conflict");
            }
            if !proven(r) {
                if sync != state::HELD {
                    self.mark(r, state::HELD, "")?;
                }
                held.get_or_insert(r.round_number);
                continue;
            }
            let (code, _) = self.post(
                &format!("{path}/rounds/{}/settle", r.round_number),
                &json!({"event_id":r.event_id}),
            )?;
            if matches!(code, 400 | 403 | 409) {
                return self.review(r, "conflict");
            }
            if !(200..300).contains(&code) {
                return Ok(Status::Waiting);
            }
            self.change(|live| {
                let Some(index) = live.state.pending_rounds.iter().position(|p| same(p, r)) else {
                    return false;
                };
                live.state.pending_rounds.remove(index);
                if r.local_session_id > 0 && !live.captured_sessions.contains(&r.local_session_id) {
                    live.captured_sessions.push(r.local_session_id);
                }
                true
            })?;
        }
        if let Some(number) = held {
            return Ok(Status::Held(number));
        }
        let latest = self.current()?;
        // A race may have finished while an earlier network request was in flight. Its result has priority over a title or a book.
        if latest
            .pending_rounds
            .iter()
            .any(|r| r.season_id == self.season)
        {
            return Ok(Status::Waiting);
        }
        self.books(&latest, &path)
    }
    fn mark(&self, r: &PendingChampionshipRound, state: &str, reason: &str) -> Result<(), String> {
        self.change(|live| {
            let Some(p) = live.state.pending_rounds.iter_mut().find(|p| same(p, r)) else {
                return false;
            };
            p.sync_state = state.into();
            p.review_reason = reason.into();
            true
        })
    }
    fn review(&self, r: &PendingChampionshipRound, reason: &str) -> Result<Status, String> {
        self.mark(r, state::REVIEW, reason)?;
        Ok(if reason == "incomplete" {
            Status::Incomplete(r.round_number)
        } else {
            Status::Conflict(r.round_number)
        })
    }
    fn books(&self, s: &SeasonState, path: &str) -> Result<Status, String> {
        if !s.calendar.is_empty() && s.calendar.iter().all(|r| r.completed) {
            if s.server.title_settled {
                return Ok(Status::Done);
            }
            let (code, body) = self.post(&format!("{path}/title-book/settle"), &json!({}))?;
            if (200..300).contains(&code) {
                self.change(|live| {
                    live.state.server.title_settled = true;
                    true
                })?;
                return Ok(Status::Done);
            }
            return Ok(if code == 409 && body["code"] == "title_tie" {
                Status::Tie
            } else {
                Status::Waiting
            });
        }
        let entrants:Vec<_>=s.drivers.iter().map(|d|json!({"driver_ref":d.id().to_string(),"skill":d.race_skill(),"volatility":d.volatility(),"reliability":d.vehicle_reliability()})).collect();
        let n = s.current_round;
        let key = s
            .calendar
            .iter()
            .find(|r| r.round_number == n && !r.track_key.trim().is_empty())
            .map(|r| r.track_key.as_str());
        let track = key.map(|k| TRACKS.find(Some(k)).map_or(k, |t| t.display.as_str()));
        for title in [false, true] {
            if (self.recording)() {
                return Ok(Status::Done);
            }
            let current = self.current()?;
            if current.current_round != n
                || current
                    .pending_rounds
                    .iter()
                    .any(|r| r.season_id == self.season)
            {
                return Ok(Status::Waiting);
            }
            let (saved, suffix, body) = if title {
                (
                    current.server.title_round,
                    "title-book".into(),
                    json!({"entrants":entrants}),
                )
            } else {
                (
                    current.server.book_round,
                    format!("rounds/{n}/book"),
                    json!({"entrants":entrants,"track":track}),
                )
            };
            if saved == n {
                continue;
            }
            let (code, reply) = self.post(&format!("{path}/{suffix}"), &body)?;
            if !(200..300).contains(&code) && reply["code"] != "book_closed" {
                return Ok(Status::Waiting);
            }
            self.change(|s| {
                if title {
                    s.state.server.title_round = n;
                } else {
                    s.state.server.book_round = n;
                }
                true
            })?;
        }
        Ok(Status::Done)
    }
}
fn same(a: &PendingChampionshipRound, b: &PendingChampionshipRound) -> bool {
    a.season_id == b.season_id && a.round_number == b.round_number && a.event_id == b.event_id
}
