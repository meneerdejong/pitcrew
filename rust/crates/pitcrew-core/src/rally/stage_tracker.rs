//! Port of `Rally/RallyStageTracker.cs`.

use crate::models::VehicleDamage;
use crate::models::TelemetryData;

/// `MathF.Max`: a NaN on either side gives NaN (Rust's `f32::max` would drop it).
fn max(a: f32, b: f32) -> f32 {
    if a != b {
        if !a.is_nan() {
            return if b < a { a } else { b };
        }
        return a;
    }
    if b.is_sign_negative() {
        a
    } else {
        b
    }
}

/// How the car is doing, as the rally HUD shows it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Default)]
#[repr(i32)]
pub enum CarCondition {
    #[default]
    Good = 0,
    Damaged = 1,
    Critical = 2,
}

/// Where the worst damage is.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum ConditionArea {
    #[default]
    None,
    Body,
    Suspension,
    Tyre,
    Wheel,
    Engine,
}

/// One frame for the rally tracking. Games that time a stage themselves (DiRT Rally 2.0, Richard Burns Rally) give
/// time, distance and length; BeamNG does not (NaN), then the tracker times it itself: from driving off to standing
/// still.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RallyFrame {
    /// Seconds since the previous frame.
    pub dt: f32,
    pub speed_kmh: f32,
    /// Stage time according to the game (s), NaN when the game does not time a stage.
    pub stage_time: f32,
    /// Covered on the stage (m), NaN when unknown.
    pub stage_distance: f32,
    /// Length of the stage (m), NaN when unknown.
    pub stage_length: f32,
    /// The game says the stage has been driven to the end.
    pub game_finished: bool,
    /// The finish time according to the game (s), NaN when it is not there (yet).
    pub finish_time: f32,
    pub collision_magnitude: f32,
    pub condition: CarCondition,
    pub condition_area: ConditionArea,
    /// Times the game put the car back on the road this stage (BeamNG), otherwise 0.
    pub recoveries: i32,
}

/// The best earlier run on the same stage: split times per kilometre and the finish time.
#[derive(Debug, Clone, PartialEq)]
pub struct RallyReference {
    pub splits: Vec<f32>,
    pub finish_time: f32,
    pub length: f32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum StageState {
    #[default]
    Waiting,
    Running,
    Finished,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum RallyEventKind {
    StageStarted,
    /// Split time. Value = number (km), Delta = difference with the reference.
    Split,
    /// Stage over. Time = finish time, Value = distance (m).
    StageFinished,
    /// Started again before the finish. Value = distance (m).
    StageAbandoned,
    /// Blow. Value = how many this stage.
    Hit,
    /// The car is worse off. Value = the new [`CarCondition`].
    ConditionWorse,
    /// On the way again after an excursion (stood still in the middle of the stage). Value = seconds standing still.
    BackOnTheRoad,
    /// The game put the car back on the road (BeamNG). Value = times this stage.
    Recovered,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RallyEvent {
    pub kind: RallyEventKind,
    pub time: f32,
    pub value: f32,
    /// At a split: difference with the reference up to here (s, + = slower). NaN otherwise.
    pub delta: f32,
    /// At a split: difference on this kilometre alone (s, + = slower). NaN otherwise.
    pub sector_delta: f32,
}

impl RallyEvent {
    fn new(kind: RallyEventKind, time: f32, value: f32) -> Self {
        Self { kind, time, value, delta: f32::NAN, sector_delta: f32::NAN }
    }
}

/// Result of one stage.
#[derive(Debug, Clone, PartialEq)]
pub struct RallyStageStats {
    pub time: f32,
    pub distance: f32,
    pub length: f32,
    pub average_speed_kmh: f32,
    pub top_speed_kmh: f32,
    pub hits: i32,
    /// Excursions: stood still in the middle of the stage and went on.
    pub offs: i32,
    /// Times the game put the car back on the road (BeamNG).
    pub recoveries: i32,
    /// The stretch (kilometre, 1 = the first; the last stretch to the finish counts too) where most was lost against
    /// the reference, and how much (s, negative: gained everywhere). 0 / NaN without a reference.
    pub worst_sector_km: i32,
    pub worst_sector_loss: f32,
    pub worst_condition: CarCondition,
    pub splits: Vec<f32>,
    pub game_timed: bool,
    pub finished_by_game: bool,
    /// Difference with the best earlier run (s, + = slower), NaN without.
    pub delta_to_best: f32,
    /// Followed from the start. If not (the app joined halfway), the first split times are missing (NaN): the
    /// finish time is right, the split times are no reference.
    pub complete: bool,
}

impl Default for RallyStageStats {
    fn default() -> Self {
        Self {
            time: 0.0,
            distance: 0.0,
            length: f32::NAN,
            average_speed_kmh: 0.0,
            top_speed_kmh: 0.0,
            hits: 0,
            offs: 0,
            recoveries: 0,
            worst_sector_km: 0,
            worst_sector_loss: f32::NAN,
            worst_condition: CarCondition::Good,
            splits: Vec::new(),
            game_timed: false,
            finished_by_game: false,
            delta_to_best: f32::NAN,
            complete: true,
        }
    }
}

/// What the C# `Event` subscribers get: the tracker as it stands at the moment of the event, and the event. The
/// tracker is mutable so a subscriber can set [`RallyStageTracker::reference`] when a stage starts, as the app does.
pub type RallyEventHandler = Box<dyn FnMut(&mut RallyStageTracker, &RallyEvent)>;

/// Keeps track of a rally stage: time, distance, split times (every kilometre) with the difference to the best
/// earlier run on that stage, blows and the state of the car. Apart from game and HUD.
pub struct RallyStageTracker {
    /// A blow from this size (`last_collision_magnitude`) counts.
    pub collision_threshold: f32,
    pub reference: Option<RallyReference>,

    phase: StageState,
    game_timed: bool,
    time: f32,
    distance: f32,
    length: f32,
    last_split_delta: f32,
    live_delta: f32,
    condition: CarCondition,
    condition_area: ConditionArea,
    stats: RallyStageStats,
    /// Goes up every time the stage is cleared: the C# sees a new `Stats` object then.
    stage_generation: u64,
    handler: Option<RallyEventHandler>,

    splits: Vec<f32>,
    stopped_time: f32,
    /// Standing still in the middle of the stage (s), for the excursion.
    off_stopped: f32,
    // Put back by the game: the state of the counter (-1: none yet), and the stage time of the last time.
    recoveries: i32,
    recovered_at: f32,
    last_hit_time: f32,
    last_collision: f32,
    last_game_time: f32,
    last_speed: f32,
    // Just started: at the first frame look whether the stage was under way already (app started later, mode chosen
    // later). The kilometres that have passed then have no split time.
    check_late_start: bool,
    started_late: bool,
}

impl Default for RallyStageTracker {
    fn default() -> Self {
        Self {
            collision_threshold: 500.0,
            reference: None,
            phase: StageState::Waiting,
            game_timed: false,
            time: 0.0,
            distance: 0.0,
            length: f32::NAN,
            last_split_delta: f32::NAN,
            live_delta: f32::NAN,
            condition: CarCondition::Good,
            condition_area: ConditionArea::None,
            stats: RallyStageStats::default(),
            stage_generation: 0,
            handler: None,
            splits: Vec::new(),
            stopped_time: 0.0,
            off_stopped: 0.0,
            recoveries: -1,
            recovered_at: f32::NAN,
            last_hit_time: f32::NAN,
            last_collision: f32::NAN,
            last_game_time: f32::NAN,
            last_speed: f32::NAN,
            check_late_start: false,
            started_late: false,
        }
    }
}

impl RallyStageTracker {
    /// Every this many metres a split time.
    pub const SPLIT_DISTANCE: f32 = 1000.0;
    pub const LAUNCH_SPEED_KMH: f32 = 5.0;
    pub const STANDSTILL_KMH: f32 = 2.0;
    /// Self-timed (BeamNG): standing still this long after the finish is the end of the stage.
    pub const FINISH_STOP_SECONDS: f32 = 6.0;
    /// Self-timed: shorter than this is no stage, just a bit of driving.
    pub const MIN_STAGE_METERS: f32 = 300.0;

    /// Deceleration above which it is a blow (m/s2), also without a collision value: DiRT Rally 2.0 and Richard
    /// Burns Rally report no collisions. Braking never reaches 4.5 g.
    pub const IMPACT_DECELERATION: f32 = 45.0;
    const IMPACT_MIN_SPEED_KMH: f32 = 25.0;

    /// Standing still this long in the middle of the stage is an excursion (off the road, spun).
    pub const OFF_STOP_SECONDS: f32 = 3.0;
    const OFF_MIN_DISTANCE: f32 = 100.0;
    /// After being put back by the game, driving off again is no separate excursion.
    pub const AFTER_RECOVERY_SECONDS: f32 = 15.0;

    /// Not in the C#: no stage has this many kilometres. A distance that is infinite or absurd (a broken packet)
    /// would otherwise add split times until the memory is full.
    const MAX_SPLITS: usize = 10_000;

    pub fn new() -> Self {
        Self::default()
    }

    /// The one subscriber of the C# `Event`: called at the moment an event happens, with the tracker as it then is.
    /// `None` removes it.
    pub fn set_event_handler(&mut self, handler: Option<RallyEventHandler>) {
        self.handler = handler;
    }

    pub fn phase(&self) -> StageState {
        self.phase
    }
    /// Does the game time the stage itself?
    pub fn game_timed(&self) -> bool {
        self.game_timed
    }
    pub fn time(&self) -> f32 {
        self.time
    }
    pub fn distance(&self) -> f32 {
        self.distance
    }
    pub fn length(&self) -> f32 {
        self.length
    }
    /// Part of the stage that has been driven (0..1), NaN without a length.
    pub fn progress(&self) -> f32 {
        if self.length.is_nan() || self.length <= 0.0 {
            f32::NAN
        } else {
            (self.distance / self.length).clamp(0.0, 1.0)
        }
    }
    pub fn splits(&self) -> &[f32] {
        &self.splits
    }
    /// Difference at the last split time with the reference (s, + = slower), NaN without.
    pub fn last_split_delta(&self) -> f32 {
        self.last_split_delta
    }
    /// Difference now with the reference at the same distance (s), NaN without.
    pub fn live_delta(&self) -> f32 {
        self.live_delta
    }
    pub fn condition(&self) -> CarCondition {
        self.condition
    }
    pub fn condition_area(&self) -> ConditionArea {
        self.condition_area
    }
    pub fn stats(&self) -> &RallyStageStats {
        &self.stats
    }
    /// Stage time of the last blow (s), NaN without.
    pub fn last_hit_time(&self) -> f32 {
        self.last_hit_time
    }

    pub fn reset(&mut self) {
        self.phase = StageState::Waiting;
        self.game_timed = false;
        self.clear_stage();
        self.last_collision = f32::NAN;
        self.last_game_time = f32::NAN;
        self.last_speed = f32::NAN;
        self.condition = CarCondition::Good;
        self.condition_area = ConditionArea::None;
    }

    pub fn update(&mut self, f: RallyFrame) {
        // Written so that a NaN goes on, as the C# comparison lets it.
        if f.dt <= 0.0 || f.dt > 1.0 {
            return;
        }
        self.track_condition(&f);
        let mut hit = !self.last_collision.is_nan()
            && f.collision_magnitude >= self.collision_threshold
            && (f.collision_magnitude - self.last_collision).abs() > 0.001;
        self.last_collision = f.collision_magnitude;
        if !self.last_speed.is_nan()
            && self.last_speed >= Self::IMPACT_MIN_SPEED_KMH
            && (self.last_speed - f.speed_kmh) / 3.6 / f.dt > Self::IMPACT_DECELERATION
        {
            hit = true;
        }
        self.last_speed = f.speed_kmh;

        // A restart also puts the speed at zero in one frame: that is no blow on the new stage.
        let stage = self.stage_generation;
        if !f.stage_time.is_nan() {
            self.update_game_timed(&f);
        } else {
            self.update_self_timed(&f);
        }

        if self.phase == StageState::Running {
            if !f.stage_length.is_nan() && f.stage_length > 0.0 {
                self.length = f.stage_length;
            }
            // One blow often gives two frames with a big deceleration (30-09: 18.2 and 18.5 s): one blow.
            // Without an earlier blow the last hit time is NaN, and that is not "just now".
            let just_hit = self.time - self.last_hit_time < 1.0;
            if hit && stage == self.stage_generation && !just_hit {
                self.stats.hits += 1;
                self.last_hit_time = self.time;
                self.raise(RallyEvent::new(RallyEventKind::Hit, self.time, self.stats.hits as f32));
            }
            self.stats.top_speed_kmh = max(self.stats.top_speed_kmh, f.speed_kmh);
            self.track_recovery(&f);
            self.track_off(&f);
            self.track_splits();
            let reference = self.reference_time_at(self.distance);
            self.live_delta = if !reference.is_nan() { self.time - reference } else { f32::NAN };
        }
    }

    // ─── the game times ───────────────────────────────────────────────────

    fn update_game_timed(&mut self, f: &RallyFrame) {
        self.game_timed = true;
        let time = f.stage_time;
        let restarted = !self.last_game_time.is_nan() && time < self.last_game_time - 1.0;
        self.last_game_time = time;

        match self.phase {
            StageState::Waiting => {
                if time > 0.05 && !f.game_finished {
                    self.start_stage();
                }
            }
            StageState::Running => {
                // First the finish: DiRT Rally 2.0 puts the lap at 1 and the clock at 0 in the same packet, and
                // that was seen as a restart (30-09: every stage "abandoned" on the finish line).
                if f.game_finished {
                    // Some games only report the finish distance in this last packet; others reset it to zero.
                    // Keep the furthest valid measurement before sealing the result.
                    if f.stage_distance.is_finite() {
                        self.distance = max(self.distance, max(0.0, f.stage_distance));
                    }
                    let finish = if !f.finish_time.is_nan() && f.finish_time > 0.0 {
                        f.finish_time
                    } else if time < self.time {
                        self.time
                    } else {
                        time
                    };
                    self.finish_stage(finish, true);
                    return;
                }
                if restarted {
                    self.raise(RallyEvent::new(RallyEventKind::StageAbandoned, self.time, self.distance));
                    self.phase = StageState::Waiting;
                    self.clear_stage();
                    if time > 0.05 {
                        self.start_stage();
                    }
                }
            }
            StageState::Finished => {
                // Starting again (restart or next stage): the clock begins at zero again.
                if restarted || (!f.game_finished && time > 0.05 && time < self.time - 1.0) {
                    self.phase = StageState::Waiting;
                    self.clear_stage();
                    if time > 0.05 {
                        self.start_stage();
                    }
                }
            }
        }
        if self.phase == StageState::Running {
            self.time = time;
            if !f.stage_distance.is_nan() {
                self.distance = max(self.distance, max(0.0, f.stage_distance));
            } else {
                self.distance += f.speed_kmh / 3.6 * f.dt;
            }
            if self.check_late_start {
                self.check_late_start = false;
                let passed = (self.distance / Self::SPLIT_DISTANCE) as i32;
                if passed > 0 {
                    // Under way already: the kilometres that have passed get no (wrong) split time.
                    self.started_late = true;
                    for _ in 0..(passed as usize).min(Self::MAX_SPLITS) {
                        self.splits.push(f32::NAN);
                    }
                }
            }
        }
    }

    // ─── timing it ourselves (BeamNG) ─────────────────────────────────────

    fn update_self_timed(&mut self, f: &RallyFrame) {
        self.game_timed = false;
        match self.phase {
            StageState::Waiting | StageState::Finished => {
                if f.speed_kmh >= Self::LAUNCH_SPEED_KMH {
                    if self.phase == StageState::Finished {
                        self.clear_stage();
                    }
                    self.start_stage();
                }
            }
            StageState::Running => {
                self.time += f.dt;
                self.distance += f.speed_kmh / 3.6 * f.dt;
                if f.speed_kmh < Self::STANDSTILL_KMH {
                    self.stopped_time += f.dt;
                    if self.stopped_time >= Self::FINISH_STOP_SECONDS {
                        if self.distance >= Self::MIN_STAGE_METERS {
                            self.finish_stage(self.time - self.stopped_time, false);
                        } else {
                            // Drove a bit and stood still again: no stage.
                            self.phase = StageState::Waiting;
                            self.clear_stage();
                        }
                    }
                } else {
                    self.stopped_time = 0.0;
                }
            }
        }
    }

    // ─── stage ────────────────────────────────────────────────────────────

    fn start_stage(&mut self) {
        self.clear_stage();
        self.phase = StageState::Running;
        self.check_late_start = true;
        self.raise(RallyEvent::new(RallyEventKind::StageStarted, 0.0, 0.0));
    }

    fn finish_stage(&mut self, time: f32, by_game: bool) {
        self.phase = StageState::Finished;
        self.time = time;
        // The game says: here is the finish. Then what was driven is the stage. Assetto Corsa Rally gives the length
        // of the whole road (Obersteigen: 4.7 km driven, 9.5 km "length", 201 km/h on average).
        if by_game {
            if self.distance > 0.0 {
                self.length = self.distance;
            } else if !self.length.is_nan() {
                self.distance = self.length;
            }
        }
        self.stats.time = time;
        self.stats.distance = self.distance;
        self.stats.length = self.length;
        self.stats.average_speed_kmh = if time > 0.0 { self.distance / time * 3.6 } else { 0.0 };
        self.stats.splits = self.splits.clone();
        self.stats.game_timed = self.game_timed;
        self.stats.finished_by_game = by_game;
        self.stats.complete = !self.started_late;
        let reference = self.reference.as_ref().map_or(f32::NAN, |r| r.finish_time);
        self.stats.delta_to_best = if !reference.is_nan() && reference > 0.0 { time - reference } else { f32::NAN };
        // The last stretch (last split time to the finish) also counts for "where did the time go".
        let count = self.splits.len();
        if self.reference.as_ref().is_some_and(|r| r.splits.len() == count) && reference > 0.0 {
            let delta = self.sector_delta(count, time, reference);
            self.note_sector(count as i32 + 1, delta);
        }
        self.raise(RallyEvent::new(RallyEventKind::StageFinished, time, self.distance));
    }

    fn clear_stage(&mut self) {
        self.time = 0.0;
        self.distance = 0.0;
        self.length = f32::NAN;
        self.splits.clear();
        self.stopped_time = 0.0;
        self.off_stopped = 0.0;
        self.recoveries = -1; // the first state after a (re)start is the point of departure
        self.recovered_at = f32::NAN;
        self.last_hit_time = f32::NAN;
        self.last_split_delta = f32::NAN;
        self.live_delta = f32::NAN;
        self.check_late_start = false;
        self.started_late = false;
        self.stats = RallyStageStats::default();
        self.stage_generation += 1;
    }

    fn track_splits(&mut self) {
        while self.distance >= (self.splits.len() + 1) as f32 * Self::SPLIT_DISTANCE
            && (self.length.is_nan() || ((self.splits.len() + 1) as f32 * Self::SPLIT_DISTANCE) < self.length)
            && self.splits.len() < Self::MAX_SPLITS
        {
            self.splits.push(self.time);
            let index = self.splits.len() - 1;
            let reference_split = self.reference.as_ref().and_then(|r| r.splits.get(index).copied());
            let (delta, sector) = match reference_split {
                Some(reference) => (self.time - reference, self.sector_delta(index, self.time, reference)),
                None => (f32::NAN, f32::NAN),
            };
            self.last_split_delta = delta;
            self.note_sector(index as i32 + 1, sector);
            self.raise(RallyEvent {
                kind: RallyEventKind::Split,
                time: self.time,
                value: (index + 1) as f32,
                delta: self.last_split_delta,
                sector_delta: sector,
            });
        }
    }

    /// Time lost (+) or gained (-) on one stretch against the same stretch of the reference: from split time
    /// `index` - 1 to `index`. NaN when one of the starting points is unknown.
    fn sector_delta(&self, index: usize, time: f32, reference_time: f32) -> f32 {
        let Some(r) = self.reference.as_ref() else { return f32::NAN };
        let my_start = if index == 0 { 0.0 } else { self.splits[index - 1] };
        let ref_start = if index == 0 { 0.0 } else { r.splits[index - 1] };
        if my_start.is_nan() || ref_start.is_nan() || reference_time.is_nan() {
            return f32::NAN;
        }
        (time - my_start) - (reference_time - ref_start)
    }

    fn note_sector(&mut self, km: i32, delta: f32) {
        if delta.is_nan() {
            return;
        }
        if self.stats.worst_sector_loss.is_nan() || delta > self.stats.worst_sector_loss {
            self.stats.worst_sector_loss = delta;
            self.stats.worst_sector_km = km;
        }
    }

    /// The game put the car back on the road (BeamNG): an event of its own, with penalty time.
    fn track_recovery(&mut self, f: &RallyFrame) {
        if self.recoveries >= 0 && f.recoveries > self.recoveries {
            self.stats.recoveries += f.recoveries - self.recoveries;
            self.recovered_at = self.time;
            self.off_stopped = 0.0;
            self.raise(RallyEvent::new(RallyEventKind::Recovered, self.time, f.recoveries as f32));
        }
        self.recoveries = f.recoveries;
    }

    /// Standing still in the middle of the stage and off again: an excursion (off the road, spun).
    fn track_off(&mut self, f: &RallyFrame) {
        let progress = self.progress();
        let mid_stage = self.distance >= Self::OFF_MIN_DISTANCE && (progress.is_nan() || progress < 0.97);
        if f.speed_kmh < Self::STANDSTILL_KMH {
            if mid_stage {
                self.off_stopped += f.dt;
            }
            return;
        }
        if f.speed_kmh >= Self::LAUNCH_SPEED_KMH {
            let just_recovered =
                !self.recovered_at.is_nan() && self.time - self.recovered_at < Self::AFTER_RECOVERY_SECONDS;
            if self.off_stopped >= Self::OFF_STOP_SECONDS && !just_recovered {
                self.stats.offs += 1;
                self.raise(RallyEvent::new(RallyEventKind::BackOnTheRoad, self.time, self.off_stopped));
            }
            self.off_stopped = 0.0;
        }
    }

    /// The time of the reference at this distance, linear between the split times.
    fn reference_time_at(&self, distance: f32) -> f32 {
        let Some(r) = self.reference.as_ref() else { return f32::NAN };
        if r.splits.is_empty() && r.finish_time.is_nan() {
            return f32::NAN;
        }
        let (mut prev_dist, mut prev_time) = (0.0f32, 0.0f32);
        for (i, &split) in r.splits.iter().enumerate() {
            let d = (i + 1) as f32 * Self::SPLIT_DISTANCE;
            if distance <= d {
                return prev_time + (split - prev_time) * (distance - prev_dist) / (d - prev_dist);
            }
            prev_dist = d;
            prev_time = split;
        }
        if !r.finish_time.is_nan() && r.length > prev_dist && distance <= r.length {
            return prev_time + (r.finish_time - prev_time) * (distance - prev_dist) / (r.length - prev_dist);
        }
        f32::NAN
    }

    fn track_condition(&mut self, f: &RallyFrame) {
        if f.condition > self.condition
            || (f.condition == self.condition
                && f.condition_area != self.condition_area
                && f.condition != CarCondition::Good)
        {
            let worse = f.condition > self.condition;
            self.condition = f.condition;
            self.condition_area = f.condition_area;
            if worse {
                self.raise(RallyEvent::new(RallyEventKind::ConditionWorse, self.time, f.condition as i32 as f32));
            }
        } else if f.condition < self.condition {
            // Repaired (service or reset).
            self.condition = f.condition;
            self.condition_area = f.condition_area;
        }
        if self.condition > self.stats.worst_condition {
            self.stats.worst_condition = self.condition;
        }
    }

    /// The state of the car from what the game gives: damage per part (BeamNG), or the damage values of the
    /// telemetry (suspension, engine, aero).
    pub fn condition_of(t: &TelemetryData, d: Option<&VehicleDamage>) -> (CarCondition, ConditionArea) {
        let mut state = (CarCondition::Good, ConditionArea::None);
        let mut worse = |c: CarCondition, a: ConditionArea| {
            if c > state.0 {
                state = (c, a);
            }
        };

        if let Some(d) = d {
            if d.wheels_broken != 0 {
                worse(CarCondition::Critical, ConditionArea::Wheel);
            }
            if d.tyres_deflated != 0 {
                worse(CarCondition::Critical, ConditionArea::Tyre);
            }
            if d.alignment_damage >= 0.3 {
                worse(CarCondition::Critical, ConditionArea::Suspension);
            } else if d.alignment_damage >= 0.05 {
                worse(CarCondition::Damaged, ConditionArea::Suspension);
            }
            if d.destruction >= 0.3 {
                worse(CarCondition::Critical, ConditionArea::Body);
            } else if d.destruction >= 0.03 || d.parts_lost > 0 {
                worse(CarCondition::Damaged, ConditionArea::Body);
            }
        }
        // `Enumerable.Max` over floats: a NaN counts as smaller than every number.
        let mut suspension = f32::NAN;
        for &s in &t.suspension_damage {
            if suspension.is_nan() || s > suspension {
                suspension = s;
            }
        }
        if suspension >= 0.5 {
            worse(CarCondition::Critical, ConditionArea::Suspension);
        } else if suspension >= 0.1 {
            worse(CarCondition::Damaged, ConditionArea::Suspension);
        }
        if t.engine_damage >= 0.5 {
            worse(CarCondition::Critical, ConditionArea::Engine);
        } else if t.engine_damage >= 0.1 {
            worse(CarCondition::Damaged, ConditionArea::Engine);
        }
        if t.aero_damage >= 0.3 {
            worse(CarCondition::Damaged, ConditionArea::Body);
        }
        state
    }

    fn raise(&mut self, e: RallyEvent) {
        if let Some(mut handler) = self.handler.take() {
            handler(self, &e);
            // A subscriber that set another handler keeps it.
            if self.handler.is_none() {
                self.handler = Some(handler);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    //! The rally cases of `tools/modes-sim`.

    use super::*;
    use std::cell::RefCell;
    use std::rc::Rc;

    const DT: f32 = 0.05;
    const NAN: f32 = f32::NAN;

    type Events = Rc<RefCell<Vec<RallyEvent>>>;

    fn new_stage() -> (RallyStageTracker, Events) {
        let events: Events = Rc::new(RefCell::new(Vec::new()));
        let sink = events.clone();
        let mut tracker = RallyStageTracker::new();
        tracker.set_event_handler(Some(Box::new(move |_, e| sink.borrow_mut().push(*e))));
        (tracker, events)
    }

    fn count(events: &Events, kind: RallyEventKind) -> usize {
        events.borrow().iter().filter(|e| e.kind == kind).count()
    }

    fn of_kind(events: &Events, kind: RallyEventKind) -> Vec<RallyEvent> {
        events.borrow().iter().filter(|e| e.kind == kind).copied().collect()
    }

    /// A frame of a game that times the stage itself, with a car in good condition.
    fn timed(kmh: f32, stage_time: f32, distance: f32, length: f32, finished: bool, finish_time: f32) -> RallyFrame {
        RallyFrame {
            dt: DT,
            speed_kmh: kmh,
            stage_time,
            stage_distance: distance,
            stage_length: length,
            game_finished: finished,
            finish_time,
            collision_magnitude: 0.0,
            condition: CarCondition::Good,
            condition_area: ConditionArea::None,
            recoveries: 0,
        }
    }

    fn self_timed(tr: &mut RallyStageTracker, seconds: f32, kmh: f32, collision: f32, condition: CarCondition) {
        let mut t = 0.0f32;
        while t < seconds {
            tr.update(RallyFrame {
                collision_magnitude: collision,
                condition,
                ..timed(kmh, NAN, NAN, NAN, false, NAN)
            });
            t += DT;
        }
    }

    #[test]
    fn self_timed_stage_from_driving_off_to_standing_still() {
        // BeamNG: 3 s still, 125 s at 60 km/h (2083 m), 7 s still: one stage of about 125 s.
        let (mut tr, ev) = new_stage();
        self_timed(&mut tr, 3.0, 0.0, 0.0, CarCondition::Good);
        self_timed(&mut tr, 125.0, 60.0, 0.0, CarCondition::Good);
        self_timed(&mut tr, 7.0, 0.0, 0.0, CarCondition::Good);
        assert_eq!((tr.phase(), count(&ev, RallyEventKind::StageFinished)), (StageState::Finished, 1));
        let s = tr.stats();
        assert!((s.time - 125.0).abs() < 0.2 && (s.distance - 2083.0).abs() < 5.0, "{} s, {} m", s.time, s.distance);
        assert!(s.splits.len() == 2 && (s.splits[0] - 60.0).abs() < 0.2, "{:?}", s.splits);
        assert!((s.average_speed_kmh - 60.0).abs() < 0.5);
        assert!(!s.game_timed && !s.finished_by_game && s.complete && !tr.game_timed());
        assert!(s.length.is_nan() && s.delta_to_best.is_nan() && tr.progress().is_nan());
        assert_eq!(s.top_speed_kmh, 60.0);

        // A bit of driving (100 m) and standing still is no stage.
        let (mut tr, ev) = new_stage();
        self_timed(&mut tr, 6.0, 60.0, 0.0, CarCondition::Good);
        self_timed(&mut tr, 8.0, 0.0, 0.0, CarCondition::Good);
        assert_eq!((tr.phase(), count(&ev, RallyEventKind::StageFinished)), (StageState::Waiting, 0));
    }

    #[test]
    fn game_timed_stage_and_a_second_run_against_the_first() {
        let reference: Rc<RefCell<Option<RallyReference>>> = Rc::new(RefCell::new(None));
        for pace in [1.0f32, 0.95] {
            let events: Events = Rc::new(RefCell::new(Vec::new()));
            let (sink, best) = (events.clone(), reference.clone());
            let mut tr = RallyStageTracker::new();
            // As the app does: the reference is set when the stage starts.
            tr.set_event_handler(Some(Box::new(move |tracker, e| {
                sink.borrow_mut().push(*e);
                if e.kind == RallyEventKind::StageStarted {
                    tracker.reference = best.borrow().clone();
                }
            })));
            let length = 3000.0f32;
            let mut t = 0.0f32;
            while t < 2.0 {
                tr.update(timed(0.0, 0.0, -5.0, length, false, NAN));
                t += DT;
            }
            assert_eq!(tr.phase(), StageState::Waiting);
            let stage_time = 100.0 * pace;
            let mut t = 0.0f32;
            while t < stage_time {
                tr.update(timed(108.0, t, t / stage_time * length, length, false, NAN));
                t += DT;
            }
            tr.update(timed(50.0, stage_time + 0.05, length, length, true, stage_time));
            assert_eq!(tr.phase(), StageState::Finished);
            assert!((tr.stats().time - stage_time).abs() < 0.01);
            assert_eq!(tr.stats().splits.len(), 2, "split times at 1 and 2 km, not at the finish");
            assert!(tr.stats().game_timed && tr.stats().finished_by_game && tr.stats().complete);
            if reference.borrow().is_some() {
                let split = of_kind(&events, RallyEventKind::Split)[0];
                assert!(split.delta < -1.0 && tr.stats().delta_to_best < -4.0, "{split:?}");
                assert_eq!(split.value, 1.0);
            } else {
                let split = of_kind(&events, RallyEventKind::Split)[0];
                assert!(split.delta.is_nan() && split.sector_delta.is_nan() && tr.stats().delta_to_best.is_nan());
                assert_eq!(tr.stats().worst_sector_km, 0);
            }
            let next = RallyReference { splits: tr.stats().splits.clone(), finish_time: tr.stats().time, length };
            *reference.borrow_mut() = Some(next);
        }
    }

    #[test]
    fn a_restart_halfway_drops_the_old_stage_and_is_no_blow() {
        let (mut tr, ev) = new_stage();
        let mut t = 0.0f32;
        while t < 30.0 {
            tr.update(timed(100.0, t + 0.1, t * 25.0, 3000.0, false, NAN));
            t += DT;
        }
        let mut t = 0.0f32;
        while t < 5.0 {
            tr.update(timed(50.0, t + 0.1, t * 10.0, 3000.0, false, NAN));
            t += DT;
        }
        assert_eq!((count(&ev, RallyEventKind::StageAbandoned), count(&ev, RallyEventKind::StageStarted)), (1, 2));
        assert!(tr.time() < 6.0);
        assert_eq!((tr.stats().hits, count(&ev, RallyEventKind::Hit)), (0, 0));
    }

    #[test]
    fn blows_and_the_state_of_the_car() {
        let (mut tr, ev) = new_stage();
        self_timed(&mut tr, 10.0, 50.0, 0.0, CarCondition::Good);
        self_timed(&mut tr, 0.05, 50.0, 900.0, CarCondition::Good);
        self_timed(&mut tr, 5.0, 50.0, 900.0, CarCondition::Critical);
        assert_eq!((tr.stats().hits, count(&ev, RallyEventKind::Hit)), (1, 1));
        assert_eq!((tr.condition(), count(&ev, RallyEventKind::ConditionWorse)), (CarCondition::Critical, 1));
        assert_eq!(of_kind(&ev, RallyEventKind::ConditionWorse)[0].value, 2.0);
        assert_eq!(tr.stats().worst_condition, CarCondition::Critical);
        assert!(!tr.last_hit_time().is_nan());
    }

    #[test]
    fn condition_of_the_car_from_telemetry_and_damage_per_part() {
        let mut t = TelemetryData::default();
        t.suspension_damage[2] = 0.6;
        assert_eq!(RallyStageTracker::condition_of(&t, None), (CarCondition::Critical, ConditionArea::Suspension));
        let flat = VehicleDamage { destruction: 0.02, parts_damaged: 1, tyres_deflated: 1, ..Default::default() };
        assert_eq!(
            RallyStageTracker::condition_of(&TelemetryData::default(), Some(&flat)),
            (CarCondition::Critical, ConditionArea::Tyre)
        );
        assert_eq!(
            RallyStageTracker::condition_of(&TelemetryData::default(), None),
            (CarCondition::Good, ConditionArea::None)
        );
        // The first reason at the worst level stays: a wheel off goes before a flat tyre.
        let both = VehicleDamage { wheels_broken: 2, tyres_deflated: 1, destruction: 0.5, ..Default::default() };
        assert_eq!(
            RallyStageTracker::condition_of(&TelemetryData::default(), Some(&both)),
            (CarCondition::Critical, ConditionArea::Wheel)
        );
        let dented = VehicleDamage { parts_lost: 1, ..Default::default() };
        let engine = TelemetryData { engine_damage: 0.5, aero_damage: 0.4, ..Default::default() };
        assert_eq!(
            RallyStageTracker::condition_of(&TelemetryData::default(), Some(&dented)),
            (CarCondition::Damaged, ConditionArea::Body)
        );
        assert_eq!(RallyStageTracker::condition_of(&engine, Some(&dented)), (CarCondition::Critical, ConditionArea::Engine));
        let aero = TelemetryData { aero_damage: 0.3, ..Default::default() };
        assert_eq!(RallyStageTracker::condition_of(&aero, None), (CarCondition::Damaged, ConditionArea::Body));
    }

    #[test]
    fn a_blow_from_the_deceleration_alone_and_braking_is_none() {
        // DR2/RBR report no collisions: 100 -> 40 in one frame is a blow.
        let (mut tr, ev) = new_stage();
        let (mut t, mut d) = (0.1f32, 0.0f32);
        let mut frame = |tr: &mut RallyStageTracker, kmh: f32| {
            tr.update(timed(kmh, t, d, 5000.0, false, NAN));
            t += DT;
            d += kmh / 3.6 * DT;
        };
        for _ in 0..100 {
            frame(&mut tr, 100.0);
        }
        for i in 0..60 {
            frame(&mut tr, 100.0 - i as f32 * 100.0 / 60.0); // 3 s of braking to a standstill: about 9 m/s2
        }
        assert_eq!(tr.stats().hits, 0, "hard braking is no blow");
        for i in 0..100 {
            frame(&mut tr, (i as f32 * 2.0).min(100.0));
        }
        frame(&mut tr, 40.0);
        for _ in 0..20 {
            frame(&mut tr, 40.0);
        }
        assert_eq!((tr.stats().hits, count(&ev, RallyEventKind::Hit)), (1, 1));
    }

    #[test]
    fn joining_halfway_leaves_the_passed_kilometres_without_a_split_time() {
        let (mut tr, ev) = new_stage();
        let length = 5000.0f32;
        let mut t = 150.0f32;
        while t < 250.0 {
            tr.update(timed(90.0, t, 2500.0 + (t - 150.0) * 25.0, length, false, NAN));
            t += DT;
        }
        tr.update(timed(50.0, 250.05, length, length, true, 250.0));
        let s = tr.stats();
        assert!(tr.phase() == StageState::Finished && !s.complete && (s.time - 250.0).abs() < 0.01);
        assert_eq!(s.splits.len(), 4);
        assert!(s.splits[0].is_nan() && s.splits[1].is_nan() && (s.splits[2] - 170.0).abs() < 0.1, "{:?}", s.splits);
        assert_eq!(count(&ev, RallyEventKind::Split), 2, "only km 3 and 4 reported");
    }

    #[test]
    fn dirt_rally_finish_with_the_clock_at_zero_is_no_restart() {
        // In the same packet lap 1 and the clock at 0 (30-09). Without a finish time from the game the last clock
        // reading counts.
        for finish_from_game in [120.4f32, NAN] {
            let (mut tr, ev) = new_stage();
            let mut t = 0.1f32;
            while t < 120.4 {
                tr.update(timed(90.0, t, t * 25.0, 3010.0, false, NAN));
                t += DT;
            }
            tr.update(timed(90.0, 0.0, 3010.0, 3010.0, true, finish_from_game));
            tr.update(timed(80.0, 0.0, 3012.0, 3010.0, true, finish_from_game));
            assert_eq!((tr.phase(), count(&ev, RallyEventKind::StageAbandoned)), (StageState::Finished, 0));
            assert!((tr.stats().time - 120.4).abs() < 0.06, "{}", tr.stats().time);
            assert_eq!(count(&ev, RallyEventKind::StageFinished), 1);
        }
    }

    #[test]
    fn the_finish_packet_seals_the_furthest_valid_distance_once() {
        for final_distance in [1000.0f32, 0.0, NAN] {
            let (mut tr, _) = new_stage();
            tr.update(timed(90.0, 1.0, 10.0, 1000.0, false, NAN));
            tr.update(timed(90.0, 19.0, 950.0, 1000.0, false, NAN));
            tr.update(timed(90.0, 0.0, final_distance, 1000.0, true, 20.0));
            let expected = if final_distance == 1000.0 { 1000.0 } else { 950.0 };
            tr.update(timed(60.0, 0.0, 1100.0, 1000.0, true, 20.0));
            let s = tr.stats();
            assert_eq!((s.distance, s.length, s.time), (expected, expected, 20.0), "finish distance {final_distance}");
        }
    }

    #[test]
    fn at_the_games_finish_what_was_driven_is_the_stage() {
        // Assetto Corsa Rally gives the length of the whole road (9514 m), the stage is shorter (4726 m).
        let (mut tr, _) = new_stage();
        let mut t = 0.1f32;
        while t < 170.0 {
            tr.update(timed(100.0, t, t / 170.0 * 4726.0, 9514.0, false, NAN));
            t += DT;
        }
        assert!((tr.progress() - 4726.0 / 9514.0).abs() < 0.001);
        tr.update(timed(60.0, 170.0, 4726.0, 9514.0, true, 170.0));
        let s = tr.stats();
        assert!((s.length - 4726.0).abs() < 5.0 && (s.distance - 4726.0).abs() < 5.0 && s.average_speed_kmh < 105.0);
    }

    #[test]
    fn per_kilometre_against_the_best_run() {
        // Km 2 costs 5 s, the rest is equal; the last stretch counts too.
        let (mut tr, ev) = new_stage();
        tr.reference = Some(RallyReference { splits: vec![40.0, 70.0, 110.0], finish_time: 140.0, length: 3500.0 });
        // Speed per km so that the split times become 40, 75, 115 and the finish 145.
        let km_end = [40.0f32, 75.0, 115.0, 145.0];
        let (mut t, mut d) = (0.1f32, 0.0f32);
        tr.update(timed(0.0, 0.05, 0.0, 3500.0, false, NAN));
        for k in 0..4 {
            let start = if k == 0 { 0.0 } else { km_end[k - 1] };
            let meters = if k < 3 { 1000.0 } else { 500.0 };
            let v = meters / (km_end[k] - start);
            while t < km_end[k] {
                d += v * DT;
                tr.update(timed(v * 3.6, t, d, 3500.0, false, NAN));
                t += DT;
            }
        }
        tr.update(timed(50.0, 145.0, 3500.0, 3500.0, true, 145.0));
        let splits = of_kind(&ev, RallyEventKind::Split);
        assert_eq!(splits.len(), 3);
        assert!(splits[0].sector_delta.abs() < 0.2 && (splits[1].sector_delta - 5.0).abs() < 0.2, "{splits:?}");
        assert!(splits[2].sector_delta.abs() < 0.2 && (splits[2].delta - 5.0).abs() < 0.2, "{splits:?}");
        assert_eq!(tr.stats().worst_sector_km, 2);
        assert!((tr.stats().worst_sector_loss - 5.0).abs() < 0.2);
        assert_eq!(tr.stats().delta_to_best, 5.0);
        assert!((tr.last_split_delta() - 5.0).abs() < 0.2);
    }

    #[test]
    fn the_live_delta_is_the_reference_at_the_same_distance() {
        let (mut tr, ev) = new_stage();
        tr.reference = Some(RallyReference { splits: vec![40.0], finish_time: 70.0, length: 1500.0 });
        tr.update(timed(90.0, 1.0, 10.0, NAN, false, NAN));
        // Halfway the first kilometre the reference was at 20 s.
        tr.update(timed(90.0, 20.0, 500.0, NAN, false, NAN));
        assert_eq!(tr.live_delta(), 0.0);
        // Past the split: between 40 s at 1000 m and the finish, 70 s at 1500 m.
        tr.update(timed(90.0, 50.0, 1250.0, NAN, false, NAN));
        assert_eq!(tr.live_delta(), -5.0);
        let split = of_kind(&ev, RallyEventKind::Split)[0];
        assert_eq!((split.time, split.value, split.delta, split.sector_delta), (50.0, 1.0, 10.0, 10.0));
        assert_eq!(tr.last_split_delta(), 10.0);
        // Beyond the reference's stage there is nothing to compare with.
        tr.update(timed(90.0, 60.0, 1600.0, NAN, false, NAN));
        assert!(tr.live_delta().is_nan());
    }

    #[test]
    fn standing_still_in_the_middle_of_the_stage_is_an_excursion() {
        // 4 s still in the middle of the stage and on again. A short stop or the start does not count.
        let (mut tr, ev) = new_stage();
        let (mut t, mut d) = (0.1f32, 0.0f32);
        let mut drive = |tr: &mut RallyStageTracker, seconds: f32, kmh: f32| {
            let mut s = 0.0f32;
            while s < seconds {
                d += kmh / 3.6 * DT;
                tr.update(timed(kmh, t, d, 5000.0, false, NAN));
                t += DT;
                s += DT;
            }
        };
        drive(&mut tr, 4.0, 0.0); // at the start
        drive(&mut tr, 40.0, 90.0); // 1000 m
        drive(&mut tr, 1.0, 0.0); // still for a moment: no excursion
        drive(&mut tr, 5.0, 60.0);
        drive(&mut tr, 4.0, 0.0); // off the road
        drive(&mut tr, 5.0, 30.0);
        let offs = of_kind(&ev, RallyEventKind::BackOnTheRoad);
        assert_eq!((offs.len(), tr.stats().offs), (1, 1));
        assert!(offs[0].value >= 3.9, "{}", offs[0].value);
    }

    #[test]
    fn put_back_on_the_road_by_the_game_is_one_event_and_no_excursion() {
        let (mut tr, ev) = new_stage();
        let (mut t, mut d) = (0.1f32, 0.0f32);
        let drive = |tr: &mut RallyStageTracker, t: &mut f32, d: &mut f32, seconds: f32, kmh: f32, recoveries: i32| {
            let mut s = 0.0f32;
            while s < seconds {
                *d += kmh / 3.6 * DT;
                tr.update(RallyFrame { recoveries, ..timed(kmh, *t, *d, 5000.0, false, NAN) });
                *t += DT;
                s += DT;
            }
        };
        drive(&mut tr, &mut t, &mut d, 20.0, 90.0, 0); // 500 m
        drive(&mut tr, &mut t, &mut d, 3.0, 0.0, 0); // stuck in the ditch
        drive(&mut tr, &mut t, &mut d, 2.0, 0.0, 1); // the game puts it back (with penalty time)
        drive(&mut tr, &mut t, &mut d, 5.0, 40.0, 1);
        assert_eq!((count(&ev, RallyEventKind::Recovered), count(&ev, RallyEventKind::BackOnTheRoad)), (1, 0));
        assert_eq!(tr.stats().recoveries, 1);
        // Restart: the clock back to 0 with the old counter still in the packet for a moment.
        t = 0.1;
        d = 0.0;
        drive(&mut tr, &mut t, &mut d, 1.0, 30.0, 1);
        drive(&mut tr, &mut t, &mut d, 1.0, 30.0, 0);
        assert_eq!((count(&ev, RallyEventKind::Recovered), tr.stats().recoveries), (1, 0));
    }

    #[test]
    fn a_pause_is_skipped_and_reset_starts_clean() {
        let (mut tr, _) = new_stage();
        self_timed(&mut tr, 20.0, 60.0, 0.0, CarCondition::Damaged);
        let time = tr.time();
        tr.update(RallyFrame { dt: 0.0, ..timed(60.0, NAN, NAN, NAN, false, NAN) });
        tr.update(RallyFrame { dt: 1.5, ..timed(60.0, NAN, NAN, NAN, false, NAN) });
        assert_eq!(tr.time(), time);
        assert_eq!((tr.phase(), tr.condition()), (StageState::Running, CarCondition::Damaged));
        tr.collision_threshold = 300.0;
        tr.reset();
        assert_eq!((tr.phase(), tr.time(), tr.distance(), tr.condition()), (StageState::Waiting, 0.0, 0.0, CarCondition::Good));
        assert!(tr.splits().is_empty() && tr.length().is_nan() && tr.live_delta().is_nan());
        assert_eq!(tr.collision_threshold, 300.0);
    }

    #[test]
    fn a_distance_without_end_does_not_add_split_times_without_end() {
        let (mut tr, _) = new_stage();
        tr.update(timed(90.0, 1.0, 10.0, NAN, false, NAN));
        tr.update(timed(90.0, 1.05, f32::INFINITY, NAN, false, NAN));
        assert_eq!(tr.splits().len(), RallyStageTracker::MAX_SPLITS);
    }

    #[test]
    fn kinds_print_their_csharp_names() {
        assert_eq!(format!("{:?}", RallyEventKind::BackOnTheRoad), "BackOnTheRoad");
        assert_eq!(format!("{:?} {:?}", CarCondition::Critical, ConditionArea::Suspension), "Critical Suspension");
        assert_eq!(format!("{:?}", StageState::Finished), "Finished");
    }
}
