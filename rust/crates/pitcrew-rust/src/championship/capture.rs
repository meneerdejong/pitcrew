//! AMS2 classifications from the recorder's fresh frames. All season changes
//! are made against the latest snapshot under the same per-profile file lock.
use super::season::{self, Snapshot, TRACKS};
use pitcrew_core::{
    championship::{
        ams2_verification, career, ChampionshipCapturedParticipant, ChampionshipEngine,
        ChampionshipRoundResult, ChampionshipSeasonSnapshot, ChampionshipStartObservation,
        ClassifiedCar, PendingChampionshipRound, RaceResult, RetiredRaceWatch, RoundTrackSource,
        SeasonState,
    },
    models::{GameState, RaceState, SessionState, TelemetryData},
};
use pitcrew_services::{phrases::L, storage::dotnet::new_guid_n};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashSet,
    path::{Path, PathBuf},
};

mod observation;

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub(super) struct Classification {
    pub season_id: String,
    pub round: i32,
    pub detected_track: String,
    pub track: String,
    pub variation: String,
    pub car_class: String,
    pub player: String,
    pub position: i32,
    pub player_out: bool,
    pub cars: Vec<ChampionshipCapturedParticipant>,
    pub local_session_id: i32,
    pub game: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    observation: Option<ChampionshipStartObservation>,
}

fn copy_season(s: &SeasonState) -> ChampionshipSeasonSnapshot {
    ChampionshipSeasonSnapshot {
        season_id: s.season_id.clone(),
        server_season_id: s.server_season_id,
        vehicle_class_name: s.vehicle_class_name.clone(),
        current_round: s.current_round,
        difficulty_level: s.difficulty_level,
        fixed_level: s.fixed_level,
        drivers: s.drivers.clone(),
        calendar: s.calendar.clone(),
        feed: s.feed.clone(),
        player: s.player.clone(),
    }
}

fn driver_ref(season: &SeasonState, name: &str, player: &str) -> Option<String> {
    let own = !player.is_empty() && name == player;
    let key = ChampionshipEngine::name_key(name);
    let mut same = season
        .drivers
        .iter()
        .filter(|d| ChampionshipEngine::name_key(d.name()) == key);
    match (own, same.next(), same.next()) {
        (true, None, _) => Some("player".into()),
        (false, Some(driver), None) => Some(driver.id().to_string()),
        _ => None,
    }
}

fn recognised_round(state: &SeasonState, track: &str, variation: &str) -> (i32, String) {
    let Some(found) = TRACKS.match_track(Some(track), Some(variation)) else {
        return (state.current_round, String::new());
    };
    if let Some(round) =
        ChampionshipEngine::round_on_track(&state.calendar, &found.key).filter(|r| !r.completed)
    {
        return (round.round_number, String::new());
    }
    let empty = state
        .calendar
        .iter()
        .any(|r| r.round_number == state.current_round && r.track_key.is_empty());
    (
        state.current_round,
        if empty {
            found.key.clone()
        } else {
            String::new()
        },
    )
}

enum Applied {
    Ignored,
    NoMatch(i32),
    Pending,
    Scored,
}

impl Classification {
    fn from_frame(frame: &TelemetryData, session: &Session, retired: bool) -> Self {
        Self {
            season_id: session.season_id.clone(),
            local_session_id: session.id,
            game: session.game.clone(),
            track: frame.track_name.clone(),
            variation: frame.track_variation.clone(),
            car_class: frame.car_class.clone(),
            player: frame.player_name.clone(),
            position: frame.position,
            player_out: retired,
            ..Default::default()
        }
    }

    fn set_order(&mut self, order: Vec<ClassifiedCar>) {
        self.cars = order
            .into_iter()
            .map(|p| ChampionshipCapturedParticipant {
                name: p.name,
                position: p.position,
                dnf: p.dnf,
                driver_ref: None,
            })
            .collect();
    }

    fn apply(mut self, season: &mut Snapshot, confirmed: bool) -> Applied {
        let state = &mut season.state;
        if state.season_id != self.season_id
            || (!confirmed && (!season.active || season.pending.is_some()))
            || self.local_session_id > 0
                && (state
                    .pending_rounds
                    .iter()
                    .any(|r| r.local_session_id == self.local_session_id)
                    || season.ignored_sessions.contains(&self.local_session_id) || season.captured_sessions.contains(&self.local_session_id))
        {
            return Applied::Ignored;
        }
        let mut engine = season.engine();
        if engine.is_finished() {
            return Applied::Ignored;
        }
        if !confirmed {
            (self.round, self.detected_track) =
                recognised_round(&season.state, &self.track, &self.variation);
        }
        let mut plan = engine
            .calendar
            .iter()
            .find(|r| r.round_number == self.round)
            .cloned();
        if !engine.calendar.is_empty() && plan.as_ref().is_none_or(|r| r.completed) {
            return Applied::Ignored;
        }
        if let Some(plan) = plan
            .as_mut()
            .filter(|r| r.track_key.is_empty() && !self.detected_track.is_empty())
        {
            plan.track_key.clone_from(&self.detected_track);
            plan.track_source = RoundTrackSource::Detected;
        }
        let order: Vec<_> = self
            .cars
            .iter()
            .map(|p| ClassifiedCar::new(&p.name, p.position, p.dnf))
            .collect();
        let results = engine.match_results(&order);
        if results.is_empty() {
            return Applied::NoMatch(self.round);
        }
        if !confirmed
            && !ams2_verification::verify(
                engine.vehicle_class_name(),
                plan.as_ref(),
                &self.car_class,
                &self.track,
                &self.variation,
            )
            .looks_ok()
        {
            season.pending = Some(self);
            return Applied::Pending;
        }
        let before = copy_season(&season.state);
        engine.align_to_round(self.round);
        if let (Some(proposed), Some(slot)) = (
            plan,
            engine
                .calendar
                .iter_mut()
                .find(|r| r.round_number == self.round),
        ) {
            *slot = proposed;
        }
        let position = order
            .iter()
            .find(|p| p.name == self.player)
            .map(|p| p.position)
            .filter(|p| *p > 0)
            .unwrap_or(self.position);
        engine.player.name.clone_from(&self.player);
        let player = (position > 0).then_some(RaceResult {
            driver_id: 0,
            finishing_position: position,
            dnf: self.player_out,
        });
        engine.process_race_results(&results, player.as_ref());

        for row in &mut self.cars {
            row.driver_ref = driver_ref(&season.state, &row.name, &self.player);
        }
        let mut output: Vec<_> = results
            .iter()
            .map(|r| {
                let previous = before
                    .drivers
                    .iter()
                    .find(|d| d.id() == r.driver_id)
                    .expect("matched roster driver");
                let current = engine
                    .drivers()
                    .iter()
                    .find(|d| d.id() == r.driver_id)
                    .expect("scored roster driver");
                let unique = results
                    .iter()
                    .filter(|other| other.driver_id == r.driver_id)
                    .count()
                    == 1;
                ChampionshipRoundResult {
                    driver_ref: r.driver_id.to_string(),
                    name: current.name().into(),
                    position: r.finishing_position,
                    dnf: r.dnf,
                    points_awarded: unique
                        .then(|| current.championship_points() - previous.championship_points()),
                }
            })
            .collect();
        if let Some(result) = player {
            output.push(ChampionshipRoundResult {
                driver_ref: "player".into(),
                name: self.player.clone(),
                position: result.finishing_position,
                dnf: result.dnf,
                points_awarded: Some(
                    engine.player.championship_points - before.player.championship_points,
                ),
            });
        }
        let complete = self
            .cars
            .iter()
            .filter(|p| p.driver_ref.as_deref() == Some("player"))
            .count()
            == 1
            && self
                .cars
                .iter()
                .all(|p| p.driver_ref.is_some() && p.position > 0)
            && self
                .cars
                .iter()
                .map(|p| &p.driver_ref)
                .collect::<HashSet<_>>()
                .len()
                == self.cars.len()
            && self
                .cars
                .iter()
                .map(|p| p.position)
                .collect::<HashSet<_>>()
                .len()
                == self.cars.len()
            && output.iter().all(|r| r.points_awarded.is_some());
        if let Some(career) = season.career.as_mut().filter(|c| {
            c.active
                && !c.completed
                && c.current_season_id == self.season_id
                && engine.is_finished()
        }) {
            career::close_season(career, &engine);
        }
        let state = &mut season.state;
        state.current_round = engine.current_round();
        state.drivers = engine.drivers().to_vec();
        state.calendar = engine.calendar;
        state.player = engine.player;
        state.feed = engine.feed;
        let observation = self.observation.take().filter(|o| self.same_context(o));
        if self.local_session_id>0 {season.captured_sessions.push(self.local_session_id);}
        state.pending_rounds.push(PendingChampionshipRound {
            season_id: self.season_id,
            round_number: self.round,
            local_session_id: self.local_session_id,
            game: self.game,
            track: self.track,
            variation: self.variation,
            player_name: self.player,
            event_id: new_guid_n(),
            before_result: Some(before),
            after_result: Some(copy_season(state)),
            start_observation: observation,
            classification_complete: complete,
            captured_order: self.cars,
            results: output,
            feed: state
                .feed
                .iter()
                .filter(|f| f.round_number == self.round)
                .cloned()
                .collect(),
            ..Default::default()
        });
        season.pending = None;
        Applied::Scored
    }

    fn same_context(&self, o: &ChampionshipStartObservation) -> bool {
        o.season_id == self.season_id
            && o.local_session_id == self.local_session_id
            && o.round_number == self.round
            && o.game == self.game
            && o.track == self.track
            && o.variation == self.variation
            && o.player_name == self.player
            && o.car_class == self.car_class
    }

    pub(super) fn confirm(&self, root: &Path, accept: bool) -> Result<bool, String> {
        let mut message = None;
        let saved = Snapshot::edit(root, &self.season_id, |state| {
            let Some(result) = state.pending.clone() else {
                return Ok(false);
            };
            if result.local_session_id != self.local_session_id || result.round != self.round {
                return Ok(false);
            }
            if accept {
                if matches!(result.apply(state, true), Applied::Scored) {
                    message = state.state.pending_rounds.last().map(round_done);
                    Ok(true)
                } else {
                    Ok(false)
                }
            } else {
                if result.local_session_id > 0 {
                    state.ignored_sessions.push(result.local_session_id);
                }
                state.pending = None;
                Ok(true)
            }
        })?;
        if let Some(message) = message {
            notify(root, &self.season_id, message);
        }
        Ok(saved)
    }
}

// The recorder and the championship card run on separate threads. Keep just
// the most recent session notice, scoped to its local profile and season.
struct Notice {
    root: PathBuf,
    season: String,
    message: String,
}
static NOTICE: std::sync::Mutex<Option<Notice>> = std::sync::Mutex::new(None);

fn notify(root: &Path, season: &str, message: String) {
    let mut slot = NOTICE
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner);
    *slot = Some(Notice {
        root: root.into(),
        season: season.into(),
        message,
    });
}

fn round_done(round: &PendingChampionshipRound) -> String {
    let winner = round
        .results
        .iter()
        .find(|r| r.position == 1 && !r.dnf)
        .map(|r| L::get_args("ui.champ.won_by", &[r.name.as_str().into()]))
        .unwrap_or_default();
    let drivers = round
        .results
        .iter()
        .filter(|r| r.driver_ref != "player")
        .count();
    L::get_args(
        "ui.champ.round_done",
        &[
            round.round_number.into(),
            drivers.into(),
            winner.into(),
            round.feed.len().into(),
            "".into(),
        ],
    )
}

// Write the two sets of matching keys alongside the exact season used for scoring.
// A failed diagnostic must not block a later, more complete finish frame.
fn no_match(root: &Path, round: i32, result: &Classification, state: &SeasonState) -> String {
    let mut text = format!(
        "{} {round}\n{} {}\n\nAMS2 ({})\n",
        L::get("x.round"),
        L::get("x.class_2"),
        state.vehicle_class_name,
        result.cars.len()
    );
    let line = |name: &str| format!("{:?} → {}\n", name, ChampionshipEngine::name_key(name));
    for car in &result.cars {
        text.push_str(&format!("  P{:3}  {}", car.position, line(&car.name)));
    }
    text.push_str(&format!(
        "\n{} ({})\n",
        L::get("ui.champ.field"),
        state.drivers.len()
    ));
    for d in &state.drivers {
        text.push_str(&format!("  #{:3}  {}", d.id(), line(d.name())));
    }
    let path = season::current_path(root).map(|p| p.with_file_name("champ_nomatch.txt"));
    if let Err(e) = path.and_then(|p| season::replace_file(&p, text.as_bytes())) {
        return L::get_args("ui.champ.export_failed", &[e.to_string().into()]);
    }
    L::get_args(
        "ui.champ.no_match",
        &[
            round.into(),
            result.cars.len().into(),
            state.drivers.len().into(),
        ],
    )
}

pub(super) fn session_notice(root: &Path, season: &str) -> Option<String> {
    let slot = NOTICE.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
    slot.as_ref().filter(|n| n.root == root && n.season == season)
        .map(|n| n.message.clone())
}

/// ChampNoteTrackFromGame: even a practice session can identify a missing
/// circuit. Do not assign points, overwrite a plan, or steal a later round.
fn note_circuit(root: &Path, snapshot: &mut Snapshot, frame: &TelemetryData) -> Result<Option<String>, String> {
    let state = &snapshot.state;
    let Some(round) = state.calendar.iter().find(|r| r.round_number == state.current_round && !r.completed) else {
        return Ok(None);
    };
    let class = &state.vehicle_class_name;
    let verification = ams2_verification::verify(class, Some(round), &frame.car_class, &frame.track_name, &frame.track_variation);
    if verification.class_match == ams2_verification::PlanMatch::Mismatch {
        let expected = pitcrew_core::championship::vehicle_classes::find_by_file_name(class)
            .map_or(class.as_str(), |c| c.display_name);
        return Ok(Some(L::get_args("ui.champ.class_mismatch", &[
            frame.car_class.as_str().into(), expected.into(), class.as_str().into(),
        ])));
    }
    if !round.track_key.is_empty() || round.track_source == RoundTrackSource::Chosen
        || state.server.protected {
        return Ok(None);
    }
    let (number, track) = recognised_round(state, &frame.track_name, &frame.track_variation);
    if number != round.round_number || track.is_empty() {
        return Ok(None);
    }
    let mut calendar = state.calendar.clone();
    let Some(draft) = calendar.iter_mut().find(|r| r.round_number == number) else {
        return Ok(None);
    };
    draft.track_key = track;
    draft.track_source = RoundTrackSource::Detected;
    let message = L::get_args("ui.champ.round_recognised", &[number.into(), draft.track_display().into()]);
    snapshot.update_calendar(root, &calendar)?;
    Ok(Some(message))
}

#[derive(Default)]
struct Session {
    id: i32,
    game: String,
    season_id: String,
    state: Option<SeasonState>,
    done: bool,
    noted: bool,
    no_match_reported: bool,
    watcher: RetiredRaceWatch,
    last: Option<Classification>,
    retry: Option<Classification>,
    observation: observation::Start,
}

pub struct RaceCapture {
    root: PathBuf,
    session: Session,
    revision: u64,
    started: Option<(String, i32)>,
}

impl RaceCapture {
    pub fn for_profile(profile: PathBuf) -> Self {
        Self {
            root: profile.join("Championship"),
            session: Session::default(),
            revision: 0,
            started: None,
        }
    }

    pub fn take_start(&mut self) -> Option<(String,i32)> { self.started.take() }

    /// The caller provides only fresh frames and the local recorder's session ID.
    pub fn frame(
        &mut self,
        game: &str,
        session_id: i32,
        frame: &TelemetryData,
    ) -> Result<(), String> {
        if self.session.id != session_id || self.session.game != game {
            self.stop()?;
            self.session = Session {
                id: session_id,
                game: game.into(),
                ..Default::default()
            };
            self.revision = 0;
        }
        if session_id <= 0
            || !(game.eq_ignore_ascii_case("AMS2")
                || game.to_ascii_lowercase().contains("automobilista"))
            || self.session.done
            || matches!(
                frame.game_state,
                GameState::IngameReplay | GameState::FrontEndReplay
            )
            || !matches!(frame.session_state, SessionState::Practice | SessionState::Qualify | SessionState::Test | SessionState::Race)
        {
            return Ok(());
        }
        let revision = season::revision();
        if self.revision != revision {
            let latest = Snapshot::current(&self.root)?;
            let session = &mut self.session;
            let mut active = latest
                .filter(|s| {
                    s.active
                        && s.pending.is_none()
                        && !s
                            .state
                            .pending_rounds
                            .iter()
                            .any(|p| p.local_session_id == session_id)
                        && !s.ignored_sessions.contains(&session_id) && !s.captured_sessions.contains(&session_id)
                });
            if !session.noted && !frame.viewing_other_car {
                if let Some(s) = &mut active {
                    if session.season_id.is_empty() || session.season_id == s.state.season_id {
                        if let Some(message) = note_circuit(&self.root, s, frame)? {
                            notify(&self.root, &s.state.season_id, message);
                        }
                    }
                }
                session.noted = true;
            }
            session.state = active.map(|s| s.state);
            // Do not move an underway or retired race into a replacement championship.
            if let Some(state) = session.state.as_ref() {
                if !session.season_id.is_empty() && session.season_id != state.season_id {
                    session.done = true;
                    return Ok(());
                }
                session.season_id.clone_from(&state.season_id);
            } else {
                session.watcher.reset();
                session.last = None;
                session.observation = Default::default();
            }
            self.revision = revision;
        }
        if frame.session_state != SessionState::Race {
            return Ok(());
        }
        if self.session.retry.is_some() {
            return self.commit();
        }
        let session = &mut self.session;
        let Some(state) = session.state.as_ref() else {
            return Ok(());
        };
        let had_start=session.observation.recorded.is_some();
        session.observation.observe(state, game, session_id, frame);
        if !had_start && state.server.protected && state.server_season_id>0 {
            if let Some(obs)=&session.observation.recorded { self.started=Some((state.season_id.clone(),obs.round_number)); }
        }
        let participants = &frame.participants;
        let active =
            |p: &&pitcrew_core::models::ParticipantData| p.is_active && !p.name.trim().is_empty();
        if !participants.iter().any(|p| active(&p)) {
            return Ok(());
        }
        let own_state = participants
            .iter()
            .filter(active)
            .find(|p| p.name == frame.player_name)
            .map_or(frame.race_state, |p| p.race_state);
        let retired = session
            .watcher
            .frame(participants, Some(&frame.player_name), own_state);
        if session.watcher.waiting() {
            session.last = Some(Classification::from_frame(frame, session, true));
        }
        let (order, was_out) = if let Some(order) = retired {
            (order, true)
        } else if !frame.viewing_other_car && frame.race_state == RaceState::Finished {
            (
                participants
                    .iter()
                    .filter(active)
                    .map(|p| {
                        ClassifiedCar::new(
                            &p.name,
                            p.race_position,
                            RetiredRaceWatch::is_out(p.race_state),
                        )
                    })
                    .collect(),
                false,
            )
        } else {
            return Ok(());
        };
        let mut result = Classification::from_frame(frame, session, was_out);
        result.observation = session.observation.recorded.clone();
        result.set_order(order);
        session.retry = Some(result);
        self.commit()
    }

    fn commit(&mut self) -> Result<(), String> {
        let Some(result) = self.session.retry.as_ref() else {
            return Ok(());
        };
        let mut message = None;
        let applied = Snapshot::edit(&self.root, &result.season_id, |s| {
            match result.clone().apply(s, false) {
                Applied::Scored => {
                    message = s.state.pending_rounds.last().map(round_done);
                    Ok(true)
                }
                Applied::Pending => Ok(true),
                Applied::NoMatch(round) if !self.session.no_match_reported => {
                    self.session.no_match_reported = true;
                    message = Some(no_match(&self.root, round, result, &s.state));
                    Ok(false)
                }
                _ => Ok(false),
            }
        })?;
        if let Some(message) = message {
            notify(&self.root, &result.season_id, message);
        }
        self.session.done = applied;
        self.session.retry = None;
        Ok(())
    }

    pub fn stop(&mut self) -> Result<(), String> {
        if !self.session.done {
            if let (Some(order), Some(mut result)) =
                (self.session.watcher.left(), self.session.last.take())
            {
                result.observation = self.session.observation.recorded.clone();
                result.set_order(order);
                self.session.retry = Some(result);
            }
            self.commit()?;
        }
        if self.session.id > 0 {
            let mut slot = NOTICE.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
            if slot.as_ref().is_some_and(|n| n.root == self.root) {
                *slot = None;
            }
        }
        self.session = Session::default();
        self.revision = 0;
        Ok(())
    }
}

#[cfg(test)]
pub(super) mod tests {
    use super::*;
    use pitcrew_core::{
        championship::{vehicle_classes, SeasonRound},
        models::ParticipantData,
    };

    pub(in crate::championship) fn fixture(profile: &Path) -> Snapshot {
        let calendar = ["Hockenheim_GP", "OultonPark_Classic"]
            .into_iter()
            .enumerate()
            .map(|(i, key)| SeasonRound::new(i as i32 + 1, key, RoundTrackSource::Chosen))
            .collect();
        let mut s = Snapshot::generate(
            *vehicle_classes::find_by_file_name("GT3_Gen2").unwrap(),
            2,
            5,
            calendar,
            "en",
            None,
        );
        s.active = true;
        s.activate(&profile.join("Championship")).unwrap();
        s
    }
    pub(in crate::championship) fn race(s: &Snapshot, track: &str, status: RaceState) -> TelemetryData {
        let names = [
            "Test racer",
            s.state.drivers[0].name(),
            s.state.drivers[1].name(),
        ];
        TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: status,
            track_name: track.into(),
            car_class: "GT3 Gen2".into(),
            player_name: names[0].into(),
            position: 1,
            num_participants: 3,
            participants: names
                .iter()
                .enumerate()
                .map(|(i, n)| ParticipantData {
                    is_active: true,
                    name: n.to_string(),
                    race_position: i as i32 + 1,
                    race_state: status,
                    ..Default::default()
                })
                .collect(),
            ..Default::default()
        }
    }
    fn loaded(profile: &Path) -> Snapshot {
        Snapshot::current(&profile.join("Championship"))
            .unwrap()
            .unwrap()
    }

    #[test]
    fn practice_recognises_an_empty_round_but_never_overwrites_a_chosen_or_later_race() {
        let profile = tempfile::tempdir().unwrap();
        let root = profile.path().join("Championship");
        let mut start = fixture(profile.path());
        let mut frame = race(&start, "OultonPark_Classic", RaceState::Racing);
        frame.session_state = SessionState::Practice;
        assert!(note_circuit(&root, &mut start, &frame).unwrap().is_none());
        let mut calendar = start.state.calendar.clone();
        calendar[0] = SeasonRound::new(1, "", RoundTrackSource::Unset);
        start.update_calendar(&root, &calendar).unwrap();
        assert!(note_circuit(&root, &mut start, &frame).unwrap().is_none());
        frame.track_name = "Hockenheim_GP".into();
        frame.car_class = "GT4".into();
        let warning = note_circuit(&root, &mut start, &frame).unwrap().unwrap();
        assert_eq!(warning, L::get_args("ui.champ.class_mismatch", &["GT4".into(), "GT3 Gen2".into(), "GT3_Gen2".into()]));
        assert!(loaded(profile.path()).state.calendar[0].track_key.is_empty());
        frame.car_class = "GT3 Gen2".into();
        let mut capture = RaceCapture::for_profile(profile.path().into());
        capture.frame("AC", 10, &frame).unwrap();
        assert!(loaded(profile.path()).state.calendar[0].track_key.is_empty());
        capture.frame("AMS2", 11, &frame).unwrap();
        let state = loaded(profile.path()).state;
        assert_eq!(state.calendar[0].track_source, RoundTrackSource::Detected);
        assert_eq!(state.calendar[0].track_key, "Hockenheim_GP");
        assert!(!state.calendar[0].completed);
        assert_eq!(state.current_round, 1);
        assert!(state.pending_rounds.is_empty());
    }

    #[test]
    fn failed_diagnostic_does_not_consume_the_finish_or_change_the_season() {
        let temp = tempfile::tempdir().unwrap();
        let start = fixture(temp.path());
        let file = season::current_path(&temp.path().join("Championship")).unwrap();
        std::fs::create_dir(file.with_file_name("champ_nomatch.txt")).unwrap();
        let finish = race(&start, "Hockenheim_GP", RaceState::Finished);
        let mut unknown = finish.clone();
        unknown.participants.truncate(1);
        let mut capture = RaceCapture::for_profile(temp.path().into());
        capture.frame("AMS2", 73, &unknown).unwrap();
        assert!(capture.session.no_match_reported);
        assert_eq!(loaded(temp.path()).state, start.state);
        capture.frame("AMS2", 73, &finish).unwrap();
        let saved = loaded(temp.path());
        assert_eq!(saved.state.player.championship_points, 25);
        assert_eq!(saved.state.pending_rounds.len(), 1);
    }

    #[test]
    fn only_a_fresh_race_with_the_right_field_counts_and_a_restart_cannot_award_it_twice() {
        let a = tempfile::tempdir().unwrap();
        let b = tempfile::tempdir().unwrap();
        let start = fixture(a.path());
        let other = fixture(b.path());
        let track = "OultonPark_Classic";
        let finish = race(&start, track, RaceState::Finished);
        let mut capture = RaceCapture::for_profile(a.path().into());
        capture.frame("AC", 44, &finish).unwrap();
        capture.frame("AMS2", 0, &finish).unwrap();
        capture
            .frame(
                "AMS2",
                44,
                &TelemetryData {
                    game_state: GameState::IngameReplay,
                    ..finish.clone()
                },
            )
            .unwrap();
        capture
            .frame(
                "AMS2",
                44,
                &TelemetryData {
                    session_state: SessionState::Practice,
                    ..finish.clone()
                },
            )
            .unwrap();
        capture
            .frame(
                "AMS2",
                44,
                &TelemetryData {
                    viewing_other_car: true,
                    ..finish.clone()
                },
            )
            .unwrap();
        let mut no_match = finish.clone();
        no_match.participants.truncate(1);
        capture.frame("AMS2", 44, &no_match).unwrap();
        let season = season::current_path(&a.path().join("Championship")).unwrap();
        let report = season.with_file_name("champ_nomatch.txt");
        let text = std::fs::read_to_string(&report).unwrap();
        assert!(text.contains("Test racer"));
        assert!(text.contains(start.state.drivers[0].name()));
        std::fs::write(&report, "marker").unwrap();
        capture.frame("AMS2", 44, &no_match).unwrap();
        assert_eq!(std::fs::read_to_string(&report).unwrap(), "marker");
        assert_eq!(loaded(a.path()).state, start.state);
        for phase in [
            RaceState::NotStarted,
            RaceState::Racing,
            RaceState::Finished,
        ] {
            capture
                .frame("AMS2", 44, &race(&start, track, phase))
                .unwrap();
        }
        let after = loaded(a.path());
        assert_eq!(after.state.current_round, 1);
        assert!(after.state.calendar[1].completed && !after.state.calendar[0].completed);
        assert_eq!(after.state.player.championship_points, 25);
        let record = &after.state.pending_rounds[0];
        assert_eq!(record.round_number, 2);
        assert_eq!(record.local_session_id, 44);
        assert!(record.classification_complete);
        assert!(
            record
                .start_observation
                .as_ref()
                .unwrap()
                .matches_championship_field
        );
        assert_eq!(record.results.len(), 3);
        assert_eq!(
            record
                .before_result
                .as_ref()
                .unwrap()
                .player
                .championship_points,
            0
        );
        assert_eq!(
            record
                .after_result
                .as_ref()
                .unwrap()
                .player
                .championship_points,
            25
        );
        capture.stop().unwrap();
        let mut restored = RaceCapture::for_profile(a.path().into());
        restored.frame("AMS2", 44, &finish).unwrap();
        assert_eq!(loaded(a.path()).state, after.state);
        assert_eq!(loaded(b.path()).state, other.state);
        let mut view = super::super::ChampionshipPage::for_profile(a.path().into());
        view.refresh();
        assert_eq!(view.saved.as_ref().unwrap().state, after.state);
        restored
            .frame(
                "AMS2",
                45,
                &race(&start, "Hockenheim_GP", RaceState::Finished),
            )
            .unwrap();
        view.refresh();
        assert_eq!(view.saved.unwrap().state.player.championship_points, 50);
    }

    #[test]
    fn a_mismatch_waits_on_disk_for_the_original_round_and_respects_both_decisions() {
        let profile = tempfile::tempdir().unwrap();
        let start = fixture(profile.path());
        let race = TelemetryData {
            car_class: "GT4".into(),
            ..race(&start, "OultonPark_Classic", RaceState::Finished)
        };
        let mut cap = RaceCapture::for_profile(profile.path().into());
        cap.frame("AMS2", 15, &race).unwrap();
        let held = loaded(profile.path());
        assert_eq!(held.state, start.state);
        let pending = held.pending.unwrap();
        assert_eq!(pending.round, 2);
        let dir = profile.path().join("Championship");
        pending.confirm(&dir, false).unwrap();
        let mut new = RaceCapture::for_profile(profile.path().into());
        new.frame("AMS2", 15, &race).unwrap();
        assert!(loaded(profile.path()).pending.is_none());
        new.frame("AMS2", 16, &race).unwrap();
        let pending = loaded(profile.path()).pending.unwrap();
        assert!(pending.confirm(&dir, true).unwrap());
        assert!(!pending.confirm(&dir, true).unwrap());
        let saved = loaded(profile.path());
        assert_eq!(saved.state.player.championship_points, 25);
        assert_eq!(saved.state.pending_rounds[0].local_session_id, 16);
        assert_eq!(saved.state.pending_rounds[0].round_number, 2);
        assert!(saved.state.pending_rounds[0].start_observation.is_none());
    }

    #[test]
    fn retirement_at_disconnect_keeps_the_last_order_and_closes_the_career_once() {
        let profile = tempfile::tempdir().unwrap();
        let mut s = Snapshot::career_season(None, "en").unwrap();
        s.state.calendar.truncate(1);
        s.state.calendar[0].track_key = "".into();
        s.activate(&profile.path().join("Championship")).unwrap();
        let mut frame = race(&s, "Hockenheim_GP", RaceState::Racing);
        frame.viewing_other_car = true;
        frame.participants[0].race_state = RaceState::Retired;
        frame.car_class = s.state.vehicle_class_name.clone();
        let mut cap = RaceCapture::for_profile(profile.path().into());
        cap.frame("Automobilista 2", 11, &frame).unwrap();
        assert!(loaded(profile.path()).state.pending_rounds.is_empty());
        cap.stop().unwrap();
        cap.stop().unwrap();
        let result = loaded(profile.path());
        assert_eq!(result.state.player.dnf_count, 1);
        assert_eq!(result.state.player.championship_points, 0);
        assert_eq!(result.state.pending_rounds.len(), 1);
        assert!(result.state.calendar[0].completed);
        assert_eq!(
            result.state.calendar[0].track_source,
            RoundTrackSource::Detected
        );
        assert_eq!(result.state.calendar[0].track_key, "Hockenheim_GP");
        assert_eq!(result.career.unwrap().history.len(), 1);
    }
}
