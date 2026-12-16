//! Port of `Strategy/RaceEngineer.cs`.
//!
//! Carlo as race engineer: setup, fuel and tactics.
//!
//! **Practice, qualifying, time trial.** Carlo quietly gathers the whole stint. Setup advice only makes sense when you
//! can do something with it, so he gives it at two moments: when you stand in the box or the garage, and about two
//! laps before the tank is empty - then he calls you in and already says what he wants to change. When a race is
//! planned, he also says in the box how much fuel it needs.
//!
//! **Race.** Before the start the plan: how many laps, how many litres a lap, enough on board or when we stop. On the
//! way he does the sum again every lap and calls the stop: "Box in lap 12. We need 28 litres and a fresh set of
//! softs", and in the lap itself "Box, box". Further: rain (in for rain tyres, with a splash of fuel), drying, saving
//! when it only just does not make it, covering an undercut of the car behind you, profiting when the car ahead goes
//! in, and a cheap stop under full course yellow.
//!
//! Carlo talks through [`EngineerOutput`]; when it really sounds (not through Jack's count-down) is up to the app.
//!
//! The C# file is one class; here it is split along its regions: this file (settings, session, estimates, every
//! sample), [`pits`], [`practice`], [`race`], [`tactics`] (weather, the other cars, full course yellow) and
//! [`publish`] (the screen and the AI chat). The C# takes its output in the constructor and so does this:
//! [`RaceEngineer::output`] gives it back. The event `MeasurementUpdated` is the stored handler
//! [`RaceEngineer::measurement_updated`].

mod pits;
mod practice;
mod publish;
mod race;
mod tactics;
#[cfg(test)]
mod tests;

use std::collections::{HashMap, VecDeque};

use super::engineer_sample::{EngineerSample, EngineerSession, PitPhase};
use super::engineer_values::{EngineerHistory, EngineerOutput, StrategySnapshot};
use super::race_plan::RacePlan;
use super::strategy_calculator::{StopReason, StrategyResult};
use super::tyre_compounds::{self, CompoundKind};
use super::maxf;
use crate::fuel_model::FuelModel;

/// `$"{x:F1}"` in Carlo's log lines: the exact value rounded, in the current culture (the app's language: "7,5" in
/// Dutch), as an interpolated string without a culture writes it in the C#.
fn fixed(x: f64, decimals: usize) -> String {
    crate::dotnet::current_culture::localize(&crate::dotnet::number::fixed(x, decimals))
}
use crate::setup::grip_envelope::GripEnvelope;
use crate::setup::setup_model::{Adjust, Axle, CarSetupProfile, SetupAdvice, SetupChange, SetupParam, Symptom};
use crate::setup::stint_data::StintData;

pub use tactics::{
    rain_limits_for, RainLimits, AMS2_RAIN, DEFAULT_RAIN, RAIN_DAMP, RAIN_DRY, RAIN_FRONT, RAIN_HEAVY, RAIN_RISING,
};

/// Setup advice over the stints. In the practice of 1 October (Spa) Carlo said "raise the rear ride height" five
/// times: after every stint again and at every pit stop, and nothing else. Now: every problem once with its first
/// solution; when it is still there a stint later, once a follow-up ("not in the car yet", or the next step).
#[derive(Debug, Clone)]
struct GivenAdvice {
    change: SetupChange,
    stint: i32,
    ride: f32,
    followed_up: bool,
}

/// `Enumerable.Average` over floats: summed as a double, the result back to a float.
fn average(values: impl Iterator<Item = f32>) -> f32 {
    let (mut sum, mut count) = (0.0f64, 0usize);
    for v in values {
        sum += f64::from(v);
        count += 1;
    }
    (sum / count as f64) as f32
}

/// The values sorted from low to high (`OrderBy(x => x).ToList()`).
fn sorted(values: impl Iterator<Item = f32>) -> Vec<f32> {
    let mut v: Vec<f32> = values.collect();
    v.sort_by(f32::total_cmp);
    v
}

pub struct RaceEngineer<O: EngineerOutput> {
    out: O,

    // ── Settings from outside ──
    plan: RacePlan,

    /// How far a tyre may wear before it has to come off (0..1).
    pub tyre_wear_limit: f32,

    car: Option<CarSetupProfile>,
    latest_advice: Option<SetupAdvice>,
    latest_snapshot: Option<StrategySnapshot>,

    /// Called when there is a new measurement that can be kept for a next session (the C# event
    /// `MeasurementUpdated`).
    pub measurement_updated: Option<Box<dyn FnMut(&EngineerHistory) + Send>>,

    // ── Session ──
    game: String,
    track: String,
    car_name: String,
    car_class: String,
    session: EngineerSession,
    history: Option<EngineerHistory>,
    session_start: f32,
    capacity: f32,
    last_fuel: f32,
    last_rain: f32,
    compound: CompoundKind,
    /// The kinds of tyre seen, in the order they were first seen (the C# `HashSet` gives them back that way).
    compounds_seen: Vec<CompoundKind>,

    fuel: FuelModel,
    stint: StintData,
    wear_per_lap: VecDeque<f32>,
    wear_lap_start: f32,
    lap_times: Vec<f32>,
    last_laps: i32,
    lap_dirty: bool,
    glitch_since: f32,

    // ── Pits ──
    pit: PitPhase,
    /// A stop is going on (`handle_pit`): from the pit entry until the pit state stayed off; whether the car stood
    /// still in it.
    in_stop: bool,
    stopped_in_stop: bool,
    pit_off_since: f32,
    pit_enter_time: f32,
    pit_enter_distance: f32,
    fuel_at_entry: f32,
    wear_at_entry: f32,
    penalty_at_entry: bool,
    pit_loss: f32,
    pit_loss_measured: bool,

    // ── Practice ──
    stint_advice_given: bool,
    advice_given_on_track: bool,
    two_lap_said: bool,
    run_dry_said: bool,
    race_fuel_said: bool,
    fuel_info_said: bool,
    /// Laps of the stint at the last advice on the track, and what it was (a second round only says what is new).
    advice_lap: i32,

    given: HashMap<(Symptom, Axle), GivenAdvice>,
    tried: Vec<(SetupParam, Axle)>,
    said_this_stint: Vec<SetupChange>,
    stint_no: i32,
    checks_said: bool,
    all_good_said: bool,

    // The grip of the stint his last setup advice came from: a later stint is held against it
    // (GripEnvelope::compare), so the driver hears whether the car has more grip, less, or the same as far as the laps
    // can tell (owner, 26 Oct 2026: grip is as important for the setup as for the driving).
    //
    // The C# keeps a reference to that stint's envelope, which goes on filling until the stint ends. Here
    // `grip_before_live` says the envelope is the running stint's own; it is copied when that stint ends.
    grip_before: Option<GripEnvelope>,
    grip_before_live: bool,
    grip_before_stint: i32,
    /// The advice touched the brakes (bias, pressure, ABS, engine braking): only then is the grip under braking held
    /// against the stint before. Otherwise it is mostly the driver: in the Laguna Seca practice of 22 October it rose
    /// 11% from the first stint to the second after an anti-roll bar step, which does not do that to braking.
    grip_braking: bool,

    /// One more at each exit from the pits.
    last_advised: Option<SetupChange>,
    advice_revision: u64,

    // Traffic at the pit exit. Per car the lap it is on, when it began and how long the last one took: its pace, to
    // predict where it will be when you come out of the pits. In the multiclass race of 1 October (Spa) Carlo called
    // the stop on the lap planned before the start, and the driver came out right behind GT3 cars, with an LMDh
    // closing in from behind.
    car_laps: HashMap<String, (i32, f32, f32)>,
    held_for_traffic: i32,
    /// Held once already for this stop: then it is called, whatever the traffic (reset when a stop is made).
    traffic_hold_used: bool,

    // ── Race ──
    race: Option<StrategyResult>,
    race_start: f32,
    pre_race_said: bool,
    push_said: bool,
    critical_said: bool,
    skip_stop_offered: bool,
    fcy_called: bool,
    /// The fuel range was said: in a race without a known length, once the consumption is measured.
    range_said: bool,
    announced_stop_lap: i32,
    box_now_lap: i32,
    last_save_lap: i32,
    last_in_car_lap: i32,
    forced_lap: i32,
    forced_reason: StopReason,
    forced_compound: CompoundKind,
    mandatory_done: i32,
    stops_passed: i32,

    /// The game clock of a timed race has been seen running, and the leader's lap that was running when it reached
    /// zero.
    clock_seen: bool,
    expiry_lap: i32,

    /// Where the leader was at each of the player's lap ends, to know the leader's pace: (time, progress).
    leader_trail: VecDeque<(f32, f32)>,

    // What Carlo last said about the next stop (None: no stop needed).
    spoken_known: bool,
    spoken_stop: Option<i32>,
    pending_stop: Option<i32>,
    pending_count: i32,

    staying_out: bool,

    // ── Weather ──
    rain_history: VecDeque<(f32, f32)>,
    rain_call_made: bool,
    dry_call_made: bool,
    forecast_warned: bool,
    /// The rain at Carlo's last call for wets, and how wet it must get before he calls again after the driver stayed
    /// out.
    rain_at_call: f32,
    rain_recall_above: f32,
    dry_from: f32,
    /// The lap from which a call for slicks may come again: the driver stayed out on wets, or came in and kept them.
    /// Without it the call came back every other lap: another player's drying Curitiba race (replayed 26 Oct 2026)
    /// had "it is drying out, next lap we box" and "box, box, fresh tyres" on 20 laps in a row.
    dry_recall_lap: i32,
    dry_calls_let_pass: i32,

    // ── Other cars ──
    car_in_pit: HashMap<String, bool>,
    car_before: HashMap<String, (i32, i32)>,
    last_rival_call: f32,
}

const DRY_RECALL_LAPS: i32 = 5;
const DRY_CALLS_MAX: i32 = 2;

/// A mandatory or tyre stop the driver passed is called once more on the next lap, and then no more: he is staying
/// out. Without this it came back on every lap to the flag (ACC at Spa, 11 November 2026: ten "box this lap" calls in
/// a twenty-minute race). Fuel that really runs short keeps its own calls (`critical_fuel`), and the weather its own
/// recalls.
const STOPS_PASSED_MOST: i32 = 2;

/// The pit state off this long before a stop is over (seconds).
const PIT_EXIT_SECONDS: f32 = 3.0;

impl<O: EngineerOutput> RaceEngineer<O> {
    pub fn new(output: O) -> Self {
        Self {
            out: output,
            plan: RacePlan::default(),
            tyre_wear_limit: 0.5,
            car: None,
            latest_advice: None,
            latest_snapshot: None,
            measurement_updated: None,
            game: String::new(),
            track: String::new(),
            car_name: String::new(),
            car_class: String::new(),
            session: EngineerSession::Other,
            history: None,
            session_start: f32::NAN,
            capacity: 0.0,
            last_fuel: 0.0,
            last_rain: 0.0,
            compound: CompoundKind::Unknown,
            compounds_seen: Vec::new(),
            fuel: FuelModel::new(),
            stint: StintData::new(),
            wear_per_lap: VecDeque::new(),
            wear_lap_start: f32::NAN,
            lap_times: Vec::new(),
            last_laps: -1,
            lap_dirty: true,
            glitch_since: f32::NAN,
            pit: PitPhase::None,
            in_stop: false,
            stopped_in_stop: false,
            pit_off_since: f32::NAN,
            pit_enter_time: f32::NAN,
            pit_enter_distance: 0.0,
            fuel_at_entry: 0.0,
            wear_at_entry: 0.0,
            penalty_at_entry: false,
            pit_loss: 25.0,
            pit_loss_measured: false,
            stint_advice_given: false,
            advice_given_on_track: false,
            two_lap_said: false,
            run_dry_said: false,
            race_fuel_said: false,
            fuel_info_said: false,
            advice_lap: 0,
            given: HashMap::new(),
            tried: Vec::new(),
            said_this_stint: Vec::new(),
            stint_no: 0,
            checks_said: false,
            all_good_said: false,
            grip_before: None,
            grip_before_live: false,
            grip_before_stint: -1,
            grip_braking: false,
            last_advised: None,
            advice_revision: 0,
            car_laps: HashMap::new(),
            held_for_traffic: -1,
            traffic_hold_used: false,
            race: None,
            race_start: f32::NAN,
            pre_race_said: false,
            push_said: false,
            critical_said: false,
            skip_stop_offered: false,
            fcy_called: false,
            range_said: false,
            announced_stop_lap: -1,
            box_now_lap: -1,
            last_save_lap: -99,
            last_in_car_lap: -99,
            forced_lap: 0,
            forced_reason: StopReason::None,
            forced_compound: CompoundKind::Unknown,
            mandatory_done: 0,
            stops_passed: 0,
            clock_seen: false,
            expiry_lap: 0,
            leader_trail: VecDeque::new(),
            spoken_known: false,
            spoken_stop: None,
            pending_stop: None,
            pending_count: 0,
            staying_out: false,
            rain_history: VecDeque::new(),
            rain_call_made: false,
            dry_call_made: false,
            forecast_warned: false,
            rain_at_call: 0.0,
            rain_recall_above: 0.0,
            dry_from: f32::NAN,
            dry_recall_lap: 0,
            dry_calls_let_pass: 0,
            car_in_pit: HashMap::new(),
            car_before: HashMap::new(),
            last_rival_call: -1000.0,
        }
    }

    /// Where Carlo talks to.
    pub fn output(&self) -> &O {
        &self.out
    }

    pub fn output_mut(&mut self) -> &mut O {
        &mut self.out
    }

    pub fn plan(&self) -> &RacePlan {
        &self.plan
    }

    /// The car's profile as set with [`set_car`](Self::set_car). The C# shares the object with its caller, and
    /// Carlo's advice changes it (a limit the driver told him is let go when he advises the other way): read it back
    /// here.
    pub fn car(&self) -> Option<&CarSetupProfile> {
        self.car.as_ref()
    }

    pub fn car_mut(&mut self) -> Option<&mut CarSetupProfile> {
        self.car.as_mut()
    }

    pub fn latest_advice(&self) -> Option<&SetupAdvice> {
        self.latest_advice.as_ref()
    }

    pub fn latest_snapshot(&self) -> Option<&StrategySnapshot> {
        self.latest_snapshot.as_ref()
    }

    /// One more at each exit from the pits.
    pub fn stint_number(&self) -> i32 {
        self.stint_no
    }

    /// The advice can have the same values twice. This identifies a newly spoken change.
    pub fn advice_revision(&self) -> u64 {
        self.advice_revision
    }

    /// The last setup step Carlo advised in this session (for his memory of it next time), or `None`.
    pub fn last_advised(&self) -> Option<&SetupChange> {
        self.last_advised.as_ref()
    }

    /// Has Carlo advised this change in this session, for whatever reason?
    pub fn has_advised(&self, param: SetupParam, axle: Axle, direction: Adjust) -> bool {
        self.given.values().any(|g| g.change.param == param && g.change.axle == axle && g.change.direction == direction)
    }

    pub fn set_plan(&mut self, plan: &RacePlan) {
        self.plan = plan.clone();
        self.race_fuel_said = false;
        // A stop Carlo was holding on to (a mandatory or tyre stop that was passed, called again on the next lap)
        // belongs to the plan as it was: the driver has just told him how the race is ("there is no pit stop in this
        // race"). A stop forced for the weather stays; that is not the plan's.
        if !self.forced_reason.has(StopReason::Weather) {
            self.forced_lap = 0;
            self.forced_reason = StopReason::None;
            self.forced_compound = CompoundKind::Unknown;
            self.announced_stop_lap = -1;
            self.box_now_lap = -1;
        }
        self.stops_passed = 0;
        if self.session == EngineerSession::Race {
            self.race = None;
        }
        self.publish(None);
    }

    pub fn set_history(&mut self, history: Option<EngineerHistory>) {
        self.history = history;
        self.publish(None);
    }

    pub fn set_car(&mut self, car: CarSetupProfile) {
        self.car = Some(car);
    }

    pub fn start_session(&mut self, game: &str, track: &str, car: &str, car_class: &str, session: EngineerSession) {
        self.game = game.to_owned();
        self.track = track.to_owned();
        self.car_name = car.to_owned();
        self.car_class = car_class.to_owned();
        self.session = session;
        self.session_start = f32::NAN;
        self.capacity = 0.0;
        self.last_fuel = 0.0;
        self.last_rain = 0.0;
        self.compound = CompoundKind::Unknown;
        self.compounds_seen.clear();
        self.fuel.reset();
        self.stint = StintData::new();
        self.wear_per_lap.clear();
        self.wear_lap_start = f32::NAN;
        self.lap_times.clear();
        self.last_laps = -1;
        self.lap_dirty = true;
        self.pit = PitPhase::None;
        self.pit_enter_time = f32::NAN;
        self.in_stop = false;
        self.stopped_in_stop = false;
        self.pit_off_since = f32::NAN;
        self.stint_advice_given = false;
        self.advice_given_on_track = false;
        self.two_lap_said = false;
        self.run_dry_said = false;
        self.race_fuel_said = false;
        self.fuel_info_said = false;
        self.advice_lap = 0;
        self.given.clear();
        self.tried.clear();
        self.said_this_stint.clear();
        self.last_advised = None;
        self.car_laps.clear();
        self.held_for_traffic = -1;
        self.traffic_hold_used = false;
        self.stint_no = 0;
        self.checks_said = false;
        self.all_good_said = false;
        self.grip_before = None;
        self.grip_before_live = false;
        self.grip_before_stint = -1;
        self.grip_braking = false;
        self.latest_advice = None;
        self.reset_race();
        self.rain_history.clear();
        self.rain_call_made = false;
        self.dry_call_made = false;
        self.forecast_warned = false;
        self.dry_from = f32::NAN;
        self.rain_at_call = 0.0;
        self.rain_recall_above = 0.0;
        self.dry_recall_lap = 0;
        self.dry_calls_let_pass = 0;
        self.car_in_pit.clear();
        self.car_before.clear();
        self.last_rival_call = -1000.0;
        let text = format!(
            "Carlo: sessie {:?} - {} / {} / {} ({}). Plan: {}",
            session,
            game,
            track,
            car,
            car_class,
            self.plan.describe()
        );
        self.out.log(&text);
    }

    fn reset_race(&mut self) {
        self.race = None;
        self.race_start = f32::NAN;
        self.pre_race_said = false;
        self.push_said = false;
        self.critical_said = false;
        self.skip_stop_offered = false;
        self.fcy_called = false;
        self.range_said = false;
        self.announced_stop_lap = -1;
        self.box_now_lap = -1;
        self.staying_out = false;
        self.spoken_known = false;
        self.spoken_stop = None;
        self.pending_stop = None;
        self.pending_count = 0;
        self.last_save_lap = -99;
        self.last_in_car_lap = -99;
        self.forced_lap = 0;
        self.forced_reason = StopReason::None;
        self.forced_compound = CompoundKind::Unknown;
        self.stops_passed = 0;
        self.mandatory_done = 0;
        self.clock_seen = false;
        self.expiry_lap = 0;
        self.leader_trail.clear();
    }

    fn race_like(&self) -> bool {
        matches!(self.session, EngineerSession::Race | EngineerSession::Formation)
    }

    fn practice_like(&self) -> bool {
        matches!(self.session, EngineerSession::Practice | EngineerSession::Qualify | EngineerSession::TimeTrial)
    }

    // ═══════════════════════════════════════════════════════════════
    // Estimates
    // ═══════════════════════════════════════════════════════════════

    /// Litres per lap for the race: measured, otherwise from before (converted to the race setting).
    pub fn litres_per_lap(&self) -> f32 {
        if self.plan.fuel_multiplier <= 0.0 {
            return 0.0;
        }
        // In the race it counts how you drive now (saving fuel works through at once); for the plan of the race an
        // ordinary lap.
        if self.fuel.has_estimate() {
            return if self.race_like() { self.fuel.litres_per_lap() } else { self.fuel.median_litres_per_lap() };
        }
        if let Some(h) = self.history.as_ref().filter(|h| h.litres_per_lap > 0.0) {
            return h.litres_per_lap * self.plan.fuel_multiplier / maxf(h.fuel_multiplier, 0.1);
        }
        0.0
    }

    pub fn fuel_source(&self) -> String {
        if self.plan.fuel_multiplier <= 0.0 {
            "brandstofverbruik staat uit".to_owned()
        } else if self.fuel.has_estimate() {
            "gemeten deze sessie".to_owned()
        } else if let Some(h) = self.history.as_ref().filter(|h| h.litres_per_lap > 0.0) {
            h.source.clone()
        } else {
            "nog niet gemeten".to_owned()
        }
    }

    pub fn avg_lap_time(&self) -> f32 {
        if !self.lap_times.is_empty() {
            let from = self.lap_times.len().saturating_sub(5);
            let recent = sorted(self.lap_times[from..].iter().copied());
            return recent[recent.len() / 2];
        }
        self.history.as_ref().map_or(0.0, |h| h.avg_lap_time)
    }

    pub fn tyre_wear_per_lap(&self) -> f32 {
        if self.plan.tyre_wear_multiplier <= 0.0 {
            return 0.0;
        }
        // The first laps wear more (running in, cold tyres); only from three laps on and with the median is it a
        // measure for the stint.
        if self.wear_per_lap.len() >= 3 {
            let sorted = sorted(self.wear_per_lap.iter().copied());
            return sorted[sorted.len() / 2];
        }
        if let Some(h) = self.history.as_ref().filter(|h| h.tyre_wear_per_lap > 0.0) {
            return h.tyre_wear_per_lap * self.plan.tyre_wear_multiplier / maxf(h.tyre_multiplier, 0.1);
        }
        0.0
    }

    // ═══════════════════════════════════════════════════════════════
    // Every moment of measurement
    // ═══════════════════════════════════════════════════════════════

    pub fn update(&mut self, s: &EngineerSample) {
        if self.session_start.is_nan() {
            self.session_start = s.time;
        }

        // The session can change without a new start (warm-up lap → race).
        if s.session != self.session && s.session != EngineerSession::Other {
            let was_race = self.race_like();
            self.session = s.session;
            if self.race_like() && !was_race {
                self.reset_race();
                // The brief comes nine seconds after the race session begins, not nine seconds after the practice
                // before it.
                self.session_start = s.time;
            }
        }

        // Hitches in the telemetry (a restart, loading): the tank reads zero for a moment or the lap counter jumps
        // back. That is no empty tank. When it lasts (a few seconds), it is a real restart.
        let glitch =
            (s.fuel_litres < 0.05 && self.last_fuel > 2.0) || (self.last_laps > 0 && s.laps_completed < self.last_laps);
        if glitch {
            if self.glitch_since.is_nan() {
                self.glitch_since = s.time;
            }
            if s.time - self.glitch_since < 3.0 {
                return;
            }
            self.out.log("Carlo: telemetrie begint opnieuw - sessie herstart");
            // What was measured is still true for this car on this track: a practice that turns into the race must
            // not start the race without numbers ("no fuel data yet" with six laps behind us, the second real drive).
            if self.fuel.has_estimate() && self.plan.fuel_multiplier > 0.0 {
                self.history = Some(self.measured());
            }
            let (game, track, car, car_class) =
                (self.game.clone(), self.track.clone(), self.car_name.clone(), self.car_class.clone());
            self.start_session(&game, &track, &car, &car_class, self.session);
        }
        self.glitch_since = f32::NAN;

        if s.fuel_capacity > 0.0 {
            self.capacity = s.fuel_capacity;
        }
        let kind = tyre_compounds::classify(&s.compound);
        if kind != CompoundKind::Unknown {
            self.compound = kind;
            if !self.compounds_seen.contains(&kind) {
                self.compounds_seen.push(kind);
            }
        }

        self.handle_pit(s);

        if s.in_car && s.pit == PitPhase::None {
            self.stint.add(s);
        }
        if s.in_car {
            self.fuel.update_in_pit_lane(s.fuel_litres, s.laps_completed, s.last_lap_time, s.pit != PitPhase::None);
            self.track_laps(s);
        }
        self.last_fuel = s.fuel_litres;
        self.last_rain = s.rain;

        // Before the start the plan does not depend on what the tank holds, and the driver is usually in the menus:
        // exactly when the numbers can still be entered. Waiting for the car to be on the track meant hearing them at
        // the lights.
        if self.race_like() && !s.race_started && !self.pre_race_said && s.time - self.session_start > 9.0 {
            self.pre_race_brief(s);
        }

        if !s.in_car {
            return;
        }
        if self.practice_like() {
            // Setup advice on the track is for a practice run. In qualifying nobody changes the car between two
            // flying laps on Carlo's word over the radio: there the advice waits for the box (practice_pit_advice).
            if self.session != EngineerSession::Qualify {
                self.practice_advice_on_track(s);
            }
            self.practice_tick(s);
        } else if self.race_like() {
            self.race_tick(s);
        }
    }

    /// Lap times and tyre wear per lap; laps through the pits do not count.
    fn track_laps(&mut self, s: &EngineerSample) {
        if s.pit != PitPhase::None {
            self.lap_dirty = true;
        }
        let wear = s.worst_tyre_wear();
        if !self.wear_lap_start.is_nan() && wear < self.wear_lap_start - 0.02 {
            // New tyres.
            self.wear_per_lap.clear();
            self.wear_lap_start = wear;
        }

        if self.last_laps < 0 {
            self.last_laps = s.laps_completed;
            self.wear_lap_start = wear;
            return;
        }
        if s.laps_completed <= self.last_laps {
            return;
        }

        let clean = !self.lap_dirty && s.laps_completed == self.last_laps + 1;
        let first_race_lap = self.race_like() && s.laps_completed == 1;
        if clean && !first_race_lap && s.last_lap_time > 20.0 {
            self.lap_times.push(s.last_lap_time);
        }
        if clean && !self.wear_lap_start.is_nan() {
            let d = wear - self.wear_lap_start;
            // A jump in the wear (damage, a change in the box the game only reports later) is no ordinary lap.
            let known = sorted(self.wear_per_lap.iter().copied());
            let outlier = known.len() >= 2 && d > 3.0 * known[known.len() / 2];
            if d > 0.00005 && d < 0.2 && !outlier {
                self.wear_per_lap.push_back(d);
                while self.wear_per_lap.len() > 5 {
                    self.wear_per_lap.pop_front();
                }
            }
        }
        self.wear_lap_start = wear;
        self.lap_dirty = s.pit != PitPhase::None;
        self.last_laps = s.laps_completed;

        self.on_lap_completed(s);
    }

    fn on_lap_completed(&mut self, s: &EngineerSample) {
        if self.fuel.has_estimate() && self.plan.fuel_multiplier > 0.0 {
            let measured = self.measured();
            if let Some(handler) = self.measurement_updated.as_mut() {
                handler(&measured);
            }
        }

        if self.race_like() && s.race_started {
            self.race_lap(s);
        }
        self.publish(Some(s));
    }

    fn measured(&self) -> EngineerHistory {
        EngineerHistory {
            litres_per_lap: self.fuel.median_litres_per_lap(),
            fuel_multiplier: self.plan.fuel_multiplier,
            avg_lap_time: self.avg_lap_time(),
            best_lap_time: self.best_lap_time(),
            tyre_wear_per_lap: if self.wear_per_lap.is_empty() { 0.0 } else { average(self.wear_per_lap.iter().copied()) },
            tyre_multiplier: self.plan.tyre_wear_multiplier,
            source: String::new(), // the app says "earlier this weekend" in the chosen language
        }
    }
}
