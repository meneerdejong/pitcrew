//! Port of `CoachingEngine.Practice.cs`: how a session is practised, from the driving research.
//!
//!  - Short blocks: after 40 minutes of driving Jack suggests a break and a look at the replay.
//!  - Racing teaches more than solo laps: five clean laps in a row in practice is race-ready, and Jack says so.
//!  - The 90% stint: two spins or offs within three laps and Jack asks for three calm laps, then for building back up.
//!  - Ownership: after a race with an incident, Jack points at the lap to watch in the replay.
//!  - Setup as a coaching lever (Carlo): a calmer car after repeated spins in practice, a sharper one when the lap
//!    times have stood still for three sessions while you drive consistently.

use pitcrew_core::coaching::{RaceAwareness, SkillLadder};
use pitcrew_core::models::{PitMode, RaceState, SessionState, TelemetryData};
use pitcrew_core::setup::{Adjust, Axle, SetupParam, Symptom};

use super::core::safe_format;
use super::memory::setup_change;
use super::CoachingEngine;

const BLOCK_MINUTES: f64 = 40.0;
const RACE_READY_LAPS: i32 = 5;
const NINETY_INCIDENTS: usize = 2;
const NINETY_WINDOW_LAPS: i32 = 3;
const NINETY_CLEAN_LAPS: i32 = 3;
const CALMER_SPINS: i32 = 3;
const SHARPER_AFTER_LAPS: usize = 8;
/// At least this long after the off before the 90% line, so the off itself is named first (s).
const NINETY_AFTER_OFF_SECONDS: f64 = 15.0;
/// Once in six minutes is enough for "the lap times are coming down".
pub(super) const TREND_PRAISE_SECONDS: f64 = 360.0;
const CALM_HOLD_SECONDS: f64 = 150.0;
pub(super) const TIP_THEN_CALM_SECONDS: f64 = 30.0;
/// The 90% stint is asked for or running (at most this many laps): no new corner work meanwhile.
const CALM_STINT_MAX_LAPS: i32 = 4;
const CALM_STINT_MAX_SECONDS: f64 = 480.0;
/// How long a line that waits for a free moment stays worth saying (s).
const PENDING_SECONDS: f64 = 45.0;

impl CoachingEngine {
    /// `CalmStint`.
    pub(super) fn calm_stint(&self) -> bool {
        !self.ninety_asked_at.is_nan()
            || self.ninety_active
                && self.practice_laps - self.ninety_started_lap < CALM_STINT_MAX_LAPS
                && self.coach_now() - self.calm_asked_at < CALM_STINT_MAX_SECONDS
    }

    /// `HoldRaceTips`: Jack's race tips wait while he has asked for calm laps.
    pub(super) fn hold_race_tips(&self) -> bool {
        self.calm_stint() || self.coach_now() - self.calm_asked_at < CALM_HOLD_SECONDS
    }

    /// What the app knows of earlier sessions with this car on this track: the corner Jack worked on last time
    /// (checked first), and the best laps of the last practice sessions, newest first (for Carlo's plateau).
    pub fn set_practice_context(&mut self, last_focus_turn: Option<i32>, previous_bests: &[f32]) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.preferred_turn = last_focus_turn;
        }
        self.previous_bests = previous_bests.iter().copied().filter(|&b| b > 0.0).collect();
    }

    fn practice_session(&self) -> bool {
        matches!(
            self.session_type,
            SessionState::Practice | SessionState::Test | SessionState::TimeAttack | SessionState::Qualify
        )
    }

    /// Every tick: driving time, spins and offs.
    pub(super) fn update_practice(&mut self, t: &TelemetryData) {
        if self.drift_mode || self.rally_mode {
            return;
        }
        let now = self.coach_now();
        let driving = t.is_racing() && t.pit_mode == PitMode::None && t.speed > 5.0;
        if driving && !self.driven_tick.is_nan() {
            self.driven_seconds += (now - self.driven_tick).clamp(0.0, 0.5);
        }
        self.driven_tick = if driving { now } else { f64::NAN };

        if !self.block_said && self.practice_session() && self.driven_seconds >= BLOCK_MINUTES * 60.0 {
            self.block_said = self.say_jack("jack_block_break");
        }

        // A spin or an off, counted once (the car can stay off or keep turning for a while).
        let spinning = RaceAwareness::is_spinning(t);
        let incident = t.is_racing() && t.pit_mode == PitMode::None && (spinning || RaceAwareness::is_off(t));
        if incident && !self.incident_now && now - self.last_incident_at > 8.0 {
            self.last_incident_at = now;
            self.on_own_incident(t, spinning);
        }
        self.incident_now = incident;

        // Waiting lines: said at the first free moment, or not at all once the moment has passed.
        // The 90% stint waits for the next lap: said at the moment of the off it came before the off itself. On the
        // new lap, after the off has been named, it is the start of the calm stint.
        if !self.ninety_asked_at.is_nan() {
            // A whole lap without a moment to say it, or no lap finished in five minutes: no longer about that off
            if self.practice_laps > self.ninety_asked_lap + 1 || now - self.ninety_asked_at > 300.0 {
                self.ninety_asked_at = f64::NAN;
            } else if self.practice_laps > self.ninety_asked_lap
                && now - self.ninety_asked_at >= NINETY_AFTER_OFF_SECONDS
                && !self.incident_now
                && now - self.race_tip_at() >= TIP_THEN_CALM_SECONDS
                && self.say_jack("jack_ninety_percent")
            {
                self.calm_asked_at = now;
                self.ninety_started_lap = self.practice_laps;
                self.ninety_active = true;
                self.ninety_clean = 0;
                self.ninety_asked_at = f64::NAN;
            }
        }
        if !self.calmer_asked_at.is_nan() {
            if now - self.calmer_asked_at > PENDING_SECONDS {
                self.calmer_asked_at = f64::NAN;
            } else if self.say_carlo_setup(true) {
                self.calmer_said = true;
                self.calmer_asked_at = f64::NAN;
            }
        }
    }

    fn on_own_incident(&mut self, t: &TelemetryData, spin: bool) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.note_incident();
        }
        self.after_corner_coach();
        let lap = t.laps_completed;
        self.incident_laps.push(self.practice_laps);
        self.incident_this_lap = true;
        self.clean_streak = 0;
        self.ninety_clean = 0;
        if spin {
            self.spins_this_session += 1;
        }
        if self.session_type == SessionState::Race && self.ownership_lap.is_none() {
            self.ownership_lap = Some(lap + 1);
        }

        // Two within three laps: ask for a calm stint (not twice within ten laps).
        let recent = self.incident_laps.iter().filter(|&&l| l >= self.practice_laps - (NINETY_WINDOW_LAPS - 1)).count();
        // Only where there are laps to give away: practice, test, time trial (SessionPolicy).
        if self.drill_session()
            && !self.ninety_active
            && self.ninety_asked_at.is_nan()
            && recent >= NINETY_INCIDENTS
            && self.practice_laps - self.ninety_said_lap >= 10
        {
            self.ninety_asked_at = self.coach_now();
            self.ninety_asked_lap = self.practice_laps;
            self.ninety_said_lap = self.practice_laps;
        }

        // Spinning again and again in practice: a calmer car to learn on (Carlo, once).
        if !self.calmer_said && self.calmer_asked_at.is_nan() && self.practice_session() && self.spins_this_session >= CALMER_SPINS {
            self.calmer_asked_at = self.coach_now();
        }
    }

    /// From `on_lap_completed`: streaks, the calm stint and the plateau.
    pub(super) fn practice_lap_completed(&mut self, lap_time: f32, lap_number: i32, is_valid: bool) {
        self.practice_laps += 1;
        if self.drift_mode || self.rally_mode {
            return;
        }
        // LapsCompleted was lapNumber - 1 while the lap was driven
        let clean = is_valid && lap_time > 0.0 && !self.incident_this_lap && !self.off_track_laps.contains(&(lap_number - 1));
        self.incident_this_lap = false;

        if self.ninety_active {
            self.ninety_clean = if clean { self.ninety_clean + 1 } else { 0 };
            if self.ninety_clean >= NINETY_CLEAN_LAPS && self.say_jack("jack_ninety_done") {
                self.ninety_active = false;
            }
        }

        // A valid lap that is the best of the session: the calm stint asked for after the offs is no longer needed.
        if !self.ninety_asked_at.is_nan() && is_valid && lap_time > 0.0 && lap_time < self.session_best {
            self.ninety_asked_at = f64::NAN;
        }

        self.clean_streak = if clean { self.clean_streak + 1 } else { 0 };
        if !self.race_ready_said
            && self.clean_streak >= RACE_READY_LAPS
            && matches!(self.session_type, SessionState::Practice | SessionState::Test | SessionState::TimeAttack)
        {
            self.race_ready_said = self.say_jack("jack_race_ready");
        }

        if is_valid && lap_time > 0.0 {
            self.valid_laps.push(lap_time);
            self.session_best = self.session_best.min(lap_time);
        }
        if !self.sharper_said && self.practice_session() && self.valid_laps.len() >= SHARPER_AFTER_LAPS && self.plateau() {
            self.sharper_said = self.say_carlo_setup(false);
        }
    }

    /// The lap times have stood still: the last three sessions with this car here within 0.3 s of each other, this
    /// one no quicker than them, and the laps consistent (spread under half a second, no more than one spin).
    fn plateau(&self) -> bool {
        if self.previous_bests.len() < 3 || self.spins_this_session > 1 || self.session_best == f32::MAX {
            return false;
        }
        let last = &self.previous_bests[..3];
        let max = last.iter().copied().fold(f32::MIN, f32::max);
        let min = last.iter().copied().fold(f32::MAX, f32::min);
        if max - min > 0.3 {
            return false;
        }
        if self.session_best < min - 0.2 {
            return false; // still improving
        }
        let spread = SkillLadder::lap_spread(&self.valid_laps);
        !spread.is_nan() && spread < 0.5
    }

    /// Every tick, also after the flag: twenty seconds after you finish the ownership prompt.
    pub(super) fn check_race_finished(&mut self, t: &TelemetryData) {
        if self.session_type != SessionState::Race || self.drift_mode || self.rally_mode || t.race_state != RaceState::Finished {
            self.finished_at = f64::NAN;
            return;
        }
        if self.finished_at.is_nan() {
            self.finished_at = self.coach_now();
        } else if self.coach_now() - self.finished_at > 20.0 {
            self.race_finished_ownership();
        }
    }

    /// The race is over: one incident worth a look at the replay, as a question you can do something with.
    fn race_finished_ownership(&mut self) {
        let Some(lap) = self.ownership_lap.filter(|_| !self.ownership_said) else {
            return;
        };
        self.ownership_said = true;
        let msg = self.response("Jack", "jack_ownership");
        if msg.is_empty() {
            return;
        }
        let line = safe_format(&msg, &[lap.into()]).unwrap_or(msg);
        self.speak(&line, "Jack", "jack_ownership");
    }

    fn say_jack(&mut self, trigger: &str) -> bool {
        if !self.jack_enabled() || !self.can_speak(trigger) {
            return false;
        }
        let msg = self.response("Jack", trigger);
        !msg.is_empty() && self.speak(&msg, "Jack", trigger)
    }

    /// Carlo on the car as a training tool: one step, in the words of his setup advice, that this car can actually
    /// make. Calmer: a softer rear anti-roll bar, more rear wing or more traction control. Sharper: the other way.
    fn say_carlo_setup(&mut self, calmer: bool) -> bool {
        if !self.carlo_enabled() {
            return false;
        }
        let trigger = if calmer { "carlo_calmer_setup" } else { "carlo_sharper_setup" };
        if !self.can_speak(trigger) {
            return false;
        }
        let mut step = None;
        if let (Some(engineer), Some(_)) = (self.engineer.as_ref(), self.carlo_phrases.as_ref()) {
            if let Some(car) = engineer.car() {
                // The first step this car has that Carlo has not advised already in this session.
                let (soft, more) = if calmer { (Adjust::Down, Adjust::Up) } else { (Adjust::Up, Adjust::Down) };
                let steps = [
                    setup_change(SetupParam::AntiRollBar, Axle::Rear, soft, Symptom::ExitOversteer),
                    setup_change(SetupParam::RearWing, Axle::Rear, more, Symptom::ExitOversteer),
                    setup_change(SetupParam::TractionControl, Axle::Both, more, Symptom::ExitWheelspin),
                ];
                let has: Vec<_> = steps.into_iter().filter(|s| car.has(s.param)).collect();
                step = has.iter().find(|s| !engineer.has_advised(s.param, s.axle, s.direction)).cloned();
                // Everything this car can do that way has been said: nothing new to add
                if step.is_none() && !has.is_empty() {
                    return false;
                }
            }
        }
        let template = if step.is_some() { self.response("Carlo", trigger) } else { String::new() };
        let line = match (&step, &self.carlo_phrases) {
            (Some(step), Some(phrases)) if !template.is_empty() => {
                safe_format(&template, &[phrases.describe(step).into()]).unwrap_or(template)
            }
            _ => {
                let generic = self.response("Carlo", &format!("{trigger}_generic"));
                if generic.is_empty() {
                    return false;
                }
                generic
            }
        };
        self.speak(&line, "Carlo", trigger)
    }

    /// A new session: the practice counters start over (the context from the app comes in afterwards).
    pub(super) fn reset_practice(&mut self) {
        self.driven_seconds = 0.0;
        self.driven_tick = f64::NAN;
        self.block_said = false;
        self.clean_streak = 0;
        self.race_ready_said = false;
        self.incident_laps.clear();
        self.incident_this_lap = false;
        self.incident_now = false;
        self.last_incident_at = f64::NEG_INFINITY;
        self.spins_this_session = 0;
        self.ninety_active = false;
        self.ninety_asked_at = f64::NAN;
        self.calmer_asked_at = f64::NAN;
        self.calm_asked_at = f64::NEG_INFINITY;
        self.core().race_tip_at = f64::NEG_INFINITY;
        self.trend_praised_at = f64::NEG_INFINITY;
        self.practice_laps = 0;
        self.ninety_clean = 0;
        self.ninety_said_lap = -100;
        self.ownership_lap = None;
        self.ownership_said = false;
        self.calmer_said = false;
        self.sharper_said = false;
        self.previous_bests.clear();
        self.session_best = f32::MAX;
        self.valid_laps.clear();
        self.finished_at = f64::NAN;
    }
}
