//! Port of `CoachingEngine.CornerCoach.cs`: Jack as corner coach and race coach (`CornerCoach` and `RaceTactics`),
//! hung on the telemetry and the other coaches.
//!
//! What Jack does depends on the session, and that can change during a weekend without a new session starting:
//! practice, qualifying and time trial are technique (count-down, corners), the race is tactics and encouragement.
//! The mode is therefore brought up to date every frame.
//!
//! The C# hooks the corner coach's events and the voice's callbacks to the engine itself. Here the voice's callbacks
//! read the engine's [`Core`](super::core), and the coach's events are taken after every call into it
//! (`after_corner_coach`).

use std::collections::HashMap;
use std::sync::{Arc, Mutex, PoisonError};

use pitcrew_core::coaching::{
    CoachMode, CoachSample, CombinedLap, CornerCoach, CornerCoachEvent, CornerRun, FieldLap, GridLap, IdealLap, RaceCar, RaceTactics,
    SpeechTopics, SpotterCalls, TrackCornerMap, TrackSurface, TrackTurn, TrackVerdicts,
};
use pitcrew_core::models::{FlagColour, ParticipantData, PitMode, RaceState, SessionState, TelemetryData};

use crate::phrases::{Background, CornerCoachPhrases, CornerCoachVoice};

use super::core::{lock, EngineEvent};
use super::stand_ins::CuePlayer;
use super::CoachingEngine;

/// How long the corner coach may be quiet (traffic, offs) before Jack's general tips come back.
const CORNER_COACH_QUIET_SECONDS: f64 = 120.0;
/// A race tip is left out this soon after a line of Jack or Carlo.
const TIP_AFTER_LINE_SECONDS: f64 = 6.0;
/// How close (s) another car has to be before a corner run no longer counts as yours.
const TRAFFIC_SECONDS: f32 = 1.0;
/// A car within this many metres, ahead or behind, is alongside: side by side, the line is not yours.
const ALONGSIDE_METERS: f32 = 10.0;
/// Nearer than this (s at your speed, ahead or behind) a car's braking and line are yours, whatever the speeds.
const CLOSE_SECONDS: f32 = 0.35;
/// A car ahead you would reach within this (s, at the speed you close on it) is in your way.
const REACH_SECONDS: f32 = 2.0;
/// In a race, a car behind that would reach you within this (s) has you defending.
const REACHED_SECONDS: f32 = 1.5;
/// A car that gets away from you faster than this (m/s, about 7 km/h) is not traffic.
const PULLING_AWAY_MS: f32 = 2.0;
/// Level with you but this much faster or slower (m/s, about 18 km/h): going by, not side by side.
const ALONGSIDE_SPEED_MS: f32 = 5.0;

/// `CornerModeFor`.
pub(super) fn corner_mode_for(state: SessionState) -> CoachMode {
    match state {
        SessionState::Practice | SessionState::Test | SessionState::Qualify | SessionState::TimeAttack => CoachMode::Technique,
        SessionState::Race | SessionState::FormationLap => CoachMode::Race,
        _ => CoachMode::Off,
    }
}

/// `TurnAt`: the corner the car is in or nearest to (within 150 m), on a settled corner map.
pub(super) fn turn_in(map: Option<&Arc<TrackCornerMap>>, lap_distance: f32) -> Option<&TrackTurn> {
    let map = map.filter(|m| !m.provisional)?;
    let mut best: Option<&TrackTurn> = None;
    let mut best_gap = f32::MAX;
    for turn in &map.turns {
        let span = map.forward(turn.start, turn.end);
        let into = map.forward(turn.start, lap_distance);
        let gap = if into <= span { 0.0 } else { map.forward(turn.end, lap_distance).min(map.forward(lap_distance, turn.start)) };
        if gap < best_gap {
            best_gap = gap;
            best = Some(turn);
        }
    }
    best.filter(|_| best_gap <= 150.0)
}

/// `CornerNameAt`: the corner at this distance from the line, as Jack names it, or `None` without a settled map.
pub(super) fn corner_name_in(map: Option<&Arc<TrackCornerMap>>, lap_distance: f32) -> Option<String> {
    turn_in(map, lap_distance).map(CornerCoachPhrases::short_name)
}

/// `GetCornerName`: the corner at a place in the lap, for Fred's commentary. No map: no corner name.
pub(super) fn fred_corner_name(map: Option<&Arc<TrackCornerMap>>, lap_distance: f32) -> String {
    let Some(map) = map else {
        return String::new();
    };
    for turn in &map.turns {
        let into = map.forward(turn.start - 50.0, lap_distance);
        if into <= map.forward(turn.start - 50.0, turn.end + 50.0) {
            return CornerCoachPhrases::short_name(turn);
        }
    }
    String::new()
}

/// By name or by position: LMU's player name comes from the profile and need not match the name on the car, and
/// taking yourself for traffic would switch Jack's corner judgement off for good.
pub(super) fn is_player(p: &ParticipantData, t: &TelemetryData) -> bool {
    (!t.player_name.is_empty() && p.name == t.player_name) || (t.position > 0 && p.race_position == t.position)
}

/// A time trial is driven alone: another car in the list is a ghost.
pub(super) fn ghosts_only(t: &TelemetryData) -> bool {
    t.session_state == SessionState::TimeAttack
}

impl CoachingEngine {
    pub fn corner_coach(&self) -> Option<&CornerCoach<CornerCoachVoice>> {
        self.corner_coach.as_ref()
    }

    /// Count-down to brake point, turn-in and throttle (practice, qualifying, time trial).
    pub fn corner_countdown_enabled(&self) -> bool {
        self.brake.countdown_wanted
    }

    pub fn set_corner_countdown_enabled(&mut self, value: bool) {
        self.brake.countdown_wanted = value;
        self.apply_jack_countdown();
    }

    /// Jack keeps his explanations short: the corner and the one thing, no background.
    pub fn corner_brief_enabled(&self) -> bool {
        self.corner_coach.as_ref().is_some_and(|c| c.options.brief)
    }

    pub fn set_corner_brief_enabled(&mut self, value: bool) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.options.brief = value;
        }
    }

    /// The count-down earlier (positive) or later, in milliseconds. Between -300 and 300.
    pub fn corner_cue_shift_ms(&self) -> i32 {
        (self.corner_coach.as_ref().map_or(0.0, |c| c.options.cue_shift) * 1000.0).round_ties_even() as i32
    }

    pub fn set_corner_cue_shift_ms(&mut self, value: i32) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.options.cue_shift = value.clamp(-300, 300) as f32 / 1000.0;
        }
    }

    /// Once at start-up: the corner coach with its voice (the speech service, and the cue player for the count-down).
    pub fn init_corner_coach<C: CuePlayer + 'static>(&mut self, phrases: Arc<CornerCoachPhrases>, cues: Arc<C>) {
        self.init_corner_coach_with(phrases, cues, Background::threads());
    }

    /// As [`Self::init_corner_coach`], with how the voice does its background work (the tests do it at once).
    pub fn init_corner_coach_with<C: CuePlayer + 'static>(&mut self, phrases: Arc<CornerCoachPhrases>, cues: Arc<C>, background: Background) {
        let speech: Arc<dyn crate::phrases::CoachSpeech> = self.tts.clone();
        let playback: Arc<dyn crate::phrases::CuePlayback> = cues.clone();
        let mut voice = CornerCoachVoice::with_background(speech, playback, phrases, background);
        let core = self.core.clone();
        voice.muted = Some(Box::new(move |key| lock(&core).is_muted(key)));
        let core = self.core.clone();
        voice.show = Some(Box::new(move |text| lock(&core).coach_message(text, "Jack")));
        let core = self.core.clone();
        voice.can_talk = Some(Box::new(move || lock(&core).jack_can_talk()));
        let core = self.core.clone();
        voice.map_ready_handler =
            Some(Box::new(move |map| lock(&core).emit(EngineEvent::CornerMapReady(Arc::new(map.clone())))));
        let core = self.core.clone();
        voice.spotter_busy = Some(Box::new(move || lock(&core).spotter_holding()));
        let core = self.core.clone();
        voice.claim_pit =
            Some(Box::new(move |name| lock(&core).claim_topic(&SpeechTopics::pit_in(name), "Jack", SpeechTopics::TOPIC_SECONDS)));
        // A race tip straight after another line of Jack or Carlo made one long speech of two instructions. It is
        // left out then; the next one comes in its own time. Fred does not count: he talks in every quiet moment.
        let core = self.core.clone();
        voice.hold_tips = Some(Box::new(move || {
            let core = lock(&core);
            core.hold_race_tips || core.speech_now() - core.last_instruction_at < TIP_AFTER_LINE_SECONDS
        }));
        let core = self.core.clone();
        voice.tip_said = Some(Box::new(move || {
            let mut core = lock(&core);
            core.race_tip_at = core.coach_now();
        }));
        let core = self.core.clone();
        voice.clock = Box::new(move || lock(&core).speech_now());
        let core = self.core.clone();
        voice.log_sink = Some(Box::new(move |line| lock(&core).sync_log(line.to_string())));

        let spotter_cues: Arc<dyn CuePlayer> = cues;
        *self.spotter_cues_share.borrow_mut() = Some(spotter_cues.clone());
        self.spotter_cues = Some(spotter_cues);
        let mut coach = CornerCoach::new(voice);
        // Calm laps asked, or the proef of the week running in its corner (CoachingEngine.Experiment)
        let core = self.core.clone();
        coach.hold_new_work = Some(Box::new(move || lock(&core).hold_new_work));
        self.corner_coach = Some(coach);
        self.apply_jack_countdown();

        let mut tactics = RaceTactics::new();
        let why = self.why_lost.clone();
        tactics.why_passed = Some(Box::new(move |names| {
            // ParticipantTracker.WhyLostPlaces, on what the tracker said of each car before this update
            let why = why.lock().unwrap_or_else(PoisonError::into_inner);
            let mut result: Option<String> = None;
            for name in names {
                let reason = why.get(name).cloned().flatten();
                if matches!(reason.as_deref(), Some("pit" | "contact" | "incident" | "slow")) {
                    return reason;
                }
                if result.is_none() {
                    result = reason;
                }
            }
            result
        }));
        let core = self.core.clone();
        tactics.hold_tips = Some(Box::new(move || lock(&core).hold_race_tips));
        let core = self.core.clone();
        tactics.faster_behind_by_spotter = Some(Box::new(move || {
            let core = lock(&core);
            core.spotter_enabled && core.spotter_spoken && core.tts_enabled && core.spotter_calls.has_flag(SpotterCalls::FasterBehind)
        }));
        self.race_tactics = Some(tactics);
        self.core().has_corner_voice = true;
        self.sync();
    }

    /// What the coaches' callbacks read of the engine, brought up to date: the count-down window, the map, and
    /// whether Jack holds his tips and his new corner work.
    pub(super) fn sync(&mut self) {
        let calm = self.calm_stint();
        let hold_tips = self.hold_race_tips();
        let experiment = self.experiment_holds();
        let cue = self.corner_coach.as_ref().is_some_and(|c| c.cue_window_active());
        let map = self.corner_coach.as_ref().and_then(|c| c.map().cloned());
        *self.map_share.lock().unwrap_or_else(PoisonError::into_inner) = map;
        let alongside = self.spotter.alongside();
        let calls = self.spotter.enabled;
        let silences = self.replay_watching() || self.replay_viewing_override;
        let mut core = self.core();
        core.cue_window_active = cue;
        core.hold_race_tips = hold_tips;
        core.hold_new_work = calm || experiment;
        core.spotter_alongside = alongside;
        core.spotter_calls = calls;
        core.replay_silences = silences;
    }

    /// After every call into the corner coach: its events (the C# handlers of `LapSpoiled`, `RunMeasured`,
    /// `FocusChosen` and `Incident`), then what the callbacks read.
    pub(super) fn after_corner_coach(&mut self) {
        let events = self.corner_coach.as_mut().map(|c| c.take_events()).unwrap_or_default();
        for event in events {
            match event {
                // The coach measures a corner a little after it, sometimes after the line: count back from its own
                // lap to the game's.
                CornerCoachEvent::LapSpoiled(trace_lap) => {
                    let lap_index = self.corner_coach.as_ref().and_then(|c| c.trace()).map(|t| t.lap_index());
                    if let (Some(lt), Some(lap_index)) = (self.latest_telemetry.as_ref(), lap_index) {
                        self.off_track_laps.insert(lt.laps_completed - (lap_index - trace_lap));
                    }
                }
                CornerCoachEvent::FocusEvidence(focus)=>{
                    let reference=if focus.rival.is_some(){"the fastest driver"}else if focus.from_history{"own best (earlier session)"}else{"own best"};
                    self.core().awareness(format!("Jack focus T{} (said as {}) {:?}: {:.2} s at stake against {reference}, {}/{} clean passes",focus.turn,focus.label,focus.kind,focus.loss,focus.clean,focus.passes));
                    self.jack_evidence.focus(focus);
                }
                CornerCoachEvent::RunMeasured { run, counted } => {
                    self.jack_evidence.measured(run.turn_number,counted,run.valid(),run.tech_time());
                    self.on_experiment_run(&run, counted);
                    if counted { self.setup_test_pass(&run); }
                }
                CornerCoachEvent::FocusChosen { turn, kind, rung } => {
                    self.core().emit(EngineEvent::CoachFocus { turn, kind, rung });
                }
                CornerCoachEvent::Incident(_) => {
                    if let (Some(tactics), Some(coach)) = (self.race_tactics.as_mut(), self.corner_coach.as_mut()) {
                        tactics.on_incident(coach);
                    }
                }
            }
        }
        self.sync();
    }

    /// Jack is working corner by corner (practice, qualifying, a map of the track): then the general tips that name
    /// no corner stay silent. Only while it gets to teach, though: after [`CORNER_COACH_QUIET_SECONDS`] without a
    /// corner line (and from the start of a session until its first one) they are allowed again.
    pub(super) fn corner_coach_teaching(&self) -> bool {
        let Some(coach) = self.corner_coach.as_ref() else {
            return false;
        };
        coach.mode() == CoachMode::Technique
            && coach.map().is_some_and(|m| !m.provisional)
            && self.speech_now() - coach.output().last_line() < CORNER_COACH_QUIET_SECONDS
    }

    /// From `on_session_start`: the trace starts at once, the map and the history follow.
    pub(super) fn start_corner_coach(&mut self, t: &TelemetryData) {
        let drift = self.drift_mode;
        let Some(coach) = self.corner_coach.as_mut() else {
            return;
        };
        self.race_start_seen = false;
        self.off_track_laps.clear();
        coach.qualifying = t.session_state == SessionState::Qualify;
        // The track, so a provisional corner map carries over to the next session of the weekend
        let mode = if drift { CoachMode::Off } else { corner_mode_for(t.session_state) };
        coach.start_session(t.track_length, None, mode, Some(&format!("{}|{}", t.track_name, t.track_variation)));
        if let Some(tactics) = self.race_tactics.as_mut() {
            tactics.start_session((t.laps_in_event > 0).then_some(t.laps_in_event as i32));
            tactics.set_player(&t.player_name);
        }
        coach.output().prepare_cues();
        self.after_corner_coach();
    }

    /// The saved corner map and your best passes from earlier sessions.
    pub fn apply_corner_data(&mut self, map: Option<TrackCornerMap>, history: Vec<CornerRun>) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_map_and_history(map, history);
            self.after_corner_coach();
        }
    }

    /// The conditions changed (wet/dry): Jack forgets his bests, the app loads those of the new conditions.
    pub fn reset_corner_bests(&mut self) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.reset_bests();
            self.after_corner_coach();
        }
    }

    /// Wet or dry for Jack's best runs: this session's runs of the other conditions are put aside, not lost.
    pub fn set_corner_wet(&mut self, wet: bool) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.switch_conditions(wet);
            self.after_corner_coach();
        }
    }

    /// The lap Jack compares your corners with: the fastest lap on record here, or with `group` the reference lap of
    /// the fast group from the archive.
    pub fn set_corner_rival(&mut self, name: &str, lap_time: f32, lap: &[CoachSample], own: bool, group: bool) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_rival(name, lap_time, lap, own, group);
            // The car's own lap belongs to the reference lap it was worked out on: another lap to compare with, and
            // it goes
            if !group {
                coach.set_car_lap(None);
            }
            self.after_corner_coach();
        }
    }

    /// The lap this car's measured limits allow on this track, read beside the reference lap; `None` for none.
    pub fn set_corner_car_lap(&mut self, lap: Option<IdealLap>) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_car_lap(lap);
        }
    }

    /// The lap made of every driver's fastest corners with this car on this track; `None` for none.
    pub fn set_corner_field_lap(&mut self, lap: Option<FieldLap>) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_field_lap(lap);
        }
    }

    /// Where this game takes the lap on this track and layout; `None` for nothing known.
    pub fn set_corner_track_verdicts(&mut self, verdicts: Option<TrackVerdicts>) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_track_verdicts(verdicts);
        }
    }

    /// The laps of the earlier sessions with this car here, on the ten-metre grid.
    pub fn add_corner_history_laps(&mut self, laps: Vec<GridLap>) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.add_history_laps(laps);
        }
    }

    /// The driver's own best corners as one lap (this session and the earlier ones, or only today's), or `None`.
    pub fn own_combined_lap(&mut self, today_only: bool) -> Option<Arc<CombinedLap>> {
        self.corner_coach.as_mut().and_then(|c| c.own_combined(today_only))
    }

    /// What the tracker says of each car's lost place, for Jack's race tactics (see `init_corner_coach_with`).
    fn note_why_lost(&mut self, t: &TelemetryData) {
        let Some(tracker) = self.participant_tracker.as_ref() else {
            return;
        };
        let mut why = self.why_lost.lock().unwrap_or_else(PoisonError::into_inner);
        for p in &t.participants {
            if p.is_active && !p.name.is_empty() && !why.contains_key(&p.name) && why.len() < 512 {
                why.insert(p.name.clone(), None);
            }
        }
        for (name, reason) in why.iter_mut() {
            *reason = tracker.why_lost_place(name);
        }
    }

    /// Every frame, before the other coaches.
    pub(super) fn update_corner_coach(&mut self, t: &TelemetryData) {
        if self.corner_coach.is_none() {
            return;
        }
        let mode = if self.drift_mode || !self.jack_enabled() { CoachMode::Off } else { corner_mode_for(t.session_state) };
        let now64 = self.coach_now();
        let now32 = self.core().coach_now_f32();
        self.sync();
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_mode(mode);
        }
        if mode == CoachMode::Off {
            self.after_corner_coach();
            return;
        }

        let in_pit = t.pit_mode != PitMode::None;
        // A yellow for the player's own spin or stop is no "yellow, not counted" corner: it is his incident
        let yellow =
            matches!(t.highest_flag, FlagColour::Yellow | FlagColour::DoubleYellow) && !self.awareness.own_incident_now(now64);
        // What the wheels are on (only AMS2 gives that). On a rally stage gravel is the road.
        let off = !self.rally_mode && TrackSurface::is_off(&t.terrain);
        let wide = !self.rally_mode && TrackSurface::is_wide(&t.terrain);
        if off {
            self.off_track_laps.insert(t.laps_completed);
        }

        let mut sample = CoachSample::new(
            t.lap_distance,
            t.current_lap_time,
            t.speed,
            t.throttle,
            t.brake,
            t.steering,
            t.gear,
            t.world_position[0],
            t.world_position[2],
            t.lap_invalidated,
            in_pit,
        );
        sample.traffic = Self::traffic_near(t);
        sample.off_track = off;
        sample.wide = wide;
        sample.traffic_ahead = Self::traffic_ahead(t);
        // the g the tyres hold: AMS2's local axes, z positive braking; up through the car, without gravity
        sample.lat_accel = t.local_acceleration[0];
        sample.lon_accel = t.local_acceleration[2];
        sample.vert_accel = t.local_acceleration[1];
        if let Some(coach) = self.corner_coach.as_mut() {
            if mode == CoachMode::Technique {
                coach.set_session_clock(t.session_time_remaining);
            }
            coach.update(&sample, yellow, Some(now32));
        }
        self.after_corner_coach();

        if mode != CoachMode::Race || self.race_tactics.is_none() {
            return;
        }
        self.note_why_lost(t);
        let race_session = matches!(self.session_type, SessionState::Race | SessionState::FormationLap);
        let (Some(tactics), Some(coach)) = (self.race_tactics.as_mut(), self.corner_coach.as_mut()) else {
            return;
        };
        if t.session_state == SessionState::FormationLap {
            tactics.on_formation_lap(coach);
        }
        // Only in the race session itself: AC EVO goes from the warm-up straight to the grid, and in the moment
        // before the app starts the race session Jack said his start line, then once more in the race
        else if !self.race_start_seen && t.race_state == RaceState::NotStarted && race_session {
            self.race_start_seen = true;
            tactics.on_race_start(coach);
        }

        self.race_cars.clear();
        for p in &t.participants {
            if !p.is_active || p.name.is_empty() {
                continue;
            }
            self.race_cars.push(RaceCar::new(
                &p.name,
                p.race_position,
                p.current_lap_distance,
                p.pit_mode != PitMode::None,
                is_player(p, t),
                &p.car_class,
            ));
        }
        if let Some(latest) = coach.trace().map(|trace| trace.latest_time()) {
            tactics.update(
                coach,
                latest,
                t.position,
                &self.race_cars,
                matches!(t.highest_flag, FlagColour::Yellow | FlagColour::DoubleYellow),
            );
        }
        self.after_corner_coach();
    }

    /// The corner map when it is settled (not provisional).
    pub(super) fn settled_map(&self) -> Option<Arc<TrackCornerMap>> {
        self.corner_coach.as_ref().and_then(|c| c.map()).filter(|m| !m.provisional).cloned()
    }

    /// `CornerNameAt`: for Carlo, where the car touches the ground. Within the corner or up to 150 m from it.
    pub(crate) fn corner_name_at(&self, lap_distance: f32) -> Option<String> {
        corner_name_in(self.corner_coach.as_ref().and_then(|c| c.map()), lap_distance)
    }

    /// `TurnAt`.
    pub(crate) fn turn_at(&self, lap_distance: f32) -> Option<TrackTurn> {
        turn_in(self.corner_coach.as_ref().and_then(|c| c.map()), lap_distance).cloned()
    }

    /// Is another car in your way? Then Jack does not judge the corner: you were lapping a slower class, being
    /// lapped, or fighting for a position.
    ///
    /// In your way is a car within about a second in front of you, or alongside. A car behind counts only in a race,
    /// where you may be defending your line. Where the game gives the others' speeds, by the speed you close on each
    /// other: a car following or followed at the same speed a second apart takes nothing from your line.
    pub fn traffic_near(t: &TelemetryData) -> bool {
        let length = t.track_length;
        if length < 500.0 || t.participants.len() < 2 || ghosts_only(t) {
            return false;
        }
        let reach = (t.speed * TRAFFIC_SECONDS).max(20.0);
        let race = t.session_state == SessionState::Race;
        for p in &t.participants {
            if !p.is_active || p.pit_mode != PitMode::None || is_player(p, t) {
                continue;
            }
            let mut d = p.current_lap_distance - t.lap_distance;
            if d > length / 2.0 {
                d -= length;
            } else if d < -length / 2.0 {
                d += length;
            }
            // How fast it closes in (m/s, + = coming closer). Unknown when the game gives no speed for other cars:
            // then every car within reach counts, as before.
            let speed_known = p.speed > 0.5 || t.speed < 5.0;
            // Alongside is side by side: a car you fly past is not in your way.
            if d.abs() < ALONGSIDE_METERS && (!speed_known || (t.speed - p.speed).abs() < ALONGSIDE_SPEED_MS) {
                return true;
            }
            let closing = if d >= 0.0 { t.speed - p.speed } else { p.speed - t.speed };
            // A car that pulls away in front, or drops back behind, is not in your way.
            if speed_known && closing < -PULLING_AWAY_MS {
                continue;
            }
            if d < 0.0 && !race {
                continue;
            }
            let gap = d.abs();
            if !speed_known {
                if gap < reach {
                    return true;
                }
                continue;
            }
            if gap < ALONGSIDE_METERS.max(t.speed * CLOSE_SECONDS) {
                return true;
            }
            if closing > 0.5 && gap / closing < (if d >= 0.0 { REACH_SECONDS } else { REACHED_SECONDS }) && gap < reach * 2.5 {
                return true;
            }
        }
        false
    }

    /// `GhostsOnly`.
    pub fn ghosts_only(t: &TelemetryData) -> bool {
        ghosts_only(t)
    }

    /// A car in front, close enough that you brake where it brakes: then Jack does not count you down to the brake
    /// point of your best run. Only in front: a car behind does not move your brake point.
    pub fn traffic_ahead(t: &TelemetryData) -> bool {
        let length = t.track_length;
        if length < 500.0 || t.participants.len() < 2 {
            return false;
        }
        let reach = (t.speed * 1.5).max(30.0);
        for p in &t.participants {
            if !p.is_active || p.pit_mode != PitMode::None || is_player(p, t) {
                continue;
            }
            let mut d = p.current_lap_distance - t.lap_distance;
            if d > length / 2.0 {
                d -= length;
            } else if d < -length / 2.0 {
                d += length;
            }
            if d > 0.0 && d < reach {
                return true;
            }
        }
        false
    }

    /// From `on_lap_completed`.
    pub(super) fn corner_coach_lap_completed(&mut self, lap_time: f32, best_lap_time: f32, is_valid: bool, lap_number: i32) {
        let Some(coach) = self.corner_coach.as_mut() else {
            return;
        };
        let pb = is_valid && (lap_time <= best_lap_time || best_lap_time <= 0.0);
        coach.on_lap_time(lap_time, is_valid, pb);
        if let Some(tactics) = self.race_tactics.as_mut() {
            tactics.on_lap_completed(coach, lap_time, is_valid, lap_number);
        }
        self.after_corner_coach();
    }
}

/// What the tracker said of each car's lost place, by name (see `note_why_lost`).
pub(super) type WhyLost = Arc<Mutex<HashMap<String, Option<String>>>>;
