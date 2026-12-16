//! Port of `Coaching/CornerRun.cs`.

use std::fmt;
use std::sync::{Arc, Mutex};

use super::corner_diagnosis::PressureBand;
use super::session_trace::{SessionTrace, TraceWindow};
use super::shared::CornerPass;
use super::track_corner_map::{TrackCornerMap, TrackTurn};

/// A value of a [`CornerRun`] that the coach still changes after the run is shared between his lists (the C# run is
/// one object in several lists): whether it counts and why not, the pressure band of a best pass, the piece of trace.
pub struct Slot<T>(Mutex<T>);

impl<T: Clone> Slot<T> {
    pub fn new(value: T) -> Self {
        Slot(Mutex::new(value))
    }

    pub fn get(&self) -> T {
        self.0.lock().unwrap_or_else(|e| e.into_inner()).clone()
    }

    pub fn set(&self, value: T) {
        *self.0.lock().unwrap_or_else(|e| e.into_inner()) = value;
    }
}

impl<T: Clone> Clone for Slot<T> {
    fn clone(&self) -> Self {
        Slot::new(self.get())
    }
}

impl<T: Clone + Default> Default for Slot<T> {
    fn default() -> Self {
        Slot::new(T::default())
    }
}

impl<T: Clone + fmt::Debug> fmt::Debug for Slot<T> {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.get().fmt(f)
    }
}

impl<T: Clone> From<T> for Slot<T> {
    fn from(value: T) -> Self {
        Slot::new(value)
    }
}

/// One pass of one corner: how long the stretch took and what the driver did - where he braked and how hard, where he
/// turned in, how fast he went through the apex, when he was back on the throttle.
///
/// All places are distances in the lap (metres from the line), so two passes of the same corner can be compared
/// directly.
#[derive(Debug, Clone)]
pub struct CornerRun {
    pub turn_number: i32,
    /// Which lap of the session trace (for the order).
    pub lap: i32,
    pub source: String,
    pub valid: Slot<bool>,
    /// Why not valid: "pit", "limits" (the lap became invalid here), "short", "off" (on the grass or gravel), "wide"
    /// (four wheels over the edge of the track), "yellow" (a yellow flag), "traffic" (a car in the way that cost time,
    /// see [`in_traffic`](Self::in_traffic); the coach sets that, the measurement does not).
    pub invalid_reason: Slot<Option<String>>,

    /// Where the game took the lap (m along the lap), for [`invalid_reason`](Self::invalid_reason) "limits"; else
    /// `None`.
    pub limits_at: Option<f32>,

    /// A car within about a second, or alongside. It only does not count when it cost time (the coach compares with
    /// the best pass): voice notes 15 October, "most of the times the traffic did not hinder my time or line".
    pub in_traffic: bool,

    /// A car close in front somewhere in the run (its tow, its braking point): a run like that is counted, but it is
    /// not made the best to measure against.
    pub towed: bool,

    pub segment_time: f32,

    /// Time from the start of the stretch to just after the corner (where the exit speed is measured).
    pub corner_time: f32,
    /// Time from the start of the stretch to the slowest point (the approach and the turning in).
    pub entry_time: f32,
    /// The straight after it, to the stretch of the next corner.
    pub straight_length: f32,
    /// Time over the first part of that straight (to 250 m after the exit).
    pub exit_time: f32,

    pub brake_point: Option<f32>,
    pub peak_brake: f32,

    /// On the best pass of a corner: the brake pressures of the passes about as fast as it
    /// (CornerCoach.ConfirmedBest), so Jack's pressure target is what the quick passes have in common, not what one
    /// of them happened to use. `None`: one quick pass only, the best's own pressure counts.
    pub pressure: Slot<Option<PressureBand>>,
    pub brake_release: Option<f32>,
    pub lift_point: Option<f32>,
    pub min_throttle: f32,
    pub turn_in: Option<f32>,
    pub apex_point: f32,
    /// m/s.
    pub min_speed: f32,
    pub throttle_on: Option<f32>,
    pub full_throttle: Option<f32>,
    /// On the throttle and well off it again: too early or too much.
    pub throttle_lifted: bool,
    /// m/s, at the brake point or the start of the corner.
    pub entry_speed: f32,
    /// m/s, 40 m after the corner.
    pub exit_speed: f32,
    pub apex_gear: i32,

    /// The piece of trace from the approach to the end of the stretch, for the line.
    pub window: Slot<Option<Arc<TraceWindow>>>,

    // ── Grip: what the tyres held, from the car's own accelerations (the g-g diagram), in m/s². NaN when the game
    //    gives no accelerations (or only zeros). Compared with the best pass of the same corner, so banking and
    //    downforce cancel out. ──
    /// Hardest deceleration under braking (positive), NaN without braking.
    pub peak_decel: f32,
    /// The least total grip (braking and cornering together) between the hardest braking and the slowest point: where
    /// the driver lets go of the brake before the car is turning, the car coasts and this drops. Measured on recorded
    /// laps (26 October 2026): of everything in the g-g diagram this follows the corner time most closely.
    pub transition_grip: f32,
    /// Cornering force at the slowest point.
    pub apex_lat: f32,
    /// The radius of the arc at the slowest point (v²/a, metres): the line. A tighter arc at the same grip is a
    /// slower corner.
    pub apex_radius: f32,
    /// Average total grip from the slowest point to the exit while on the throttle: how much of the exit the tyres
    /// were used for.
    pub exit_grip: f32,

    // ── Against the car itself (CarLimit, LimitUse): the most that was asked of the tyres in this pass, and at what
    //    speed, so it can be held against what the car holds at that speed. ──
    /// The hardest cornering anywhere in the corner (over 10 m, so a kerb is no peak), NaN without accelerations.
    /// Where the game gives the vertical acceleration it is the hardest for the load the tyres carried there: in a
    /// compression or on a banking the same cornering force is less of what the car holds, over a crest more.
    pub peak_lat: f32,
    /// The speed (m/s) at [`peak_lat`](Self::peak_lat).
    pub peak_lat_speed: f32,
    /// The vertical acceleration (m/s², up, without gravity) at [`peak_lat`](Self::peak_lat); 0 when the game gives
    /// none.
    pub peak_lat_vert: f32,
    /// The speed (m/s) at [`peak_decel`](Self::peak_decel).
    pub peak_decel_speed: f32,
}

impl Default for CornerRun {
    fn default() -> Self {
        Self {
            turn_number: 0,
            lap: 0,
            source: "session".to_string(),
            valid: Slot::new(false),
            invalid_reason: Slot::new(None),
            limits_at: None,
            in_traffic: false,
            towed: false,
            segment_time: 0.0,
            corner_time: 0.0,
            entry_time: 0.0,
            straight_length: 0.0,
            exit_time: 0.0,
            brake_point: None,
            peak_brake: 0.0,
            pressure: Slot::new(None),
            brake_release: None,
            lift_point: None,
            min_throttle: 0.0,
            turn_in: None,
            apex_point: 0.0,
            min_speed: 0.0,
            throttle_on: None,
            full_throttle: None,
            throttle_lifted: false,
            entry_speed: 0.0,
            exit_speed: 0.0,
            apex_gear: 0,
            window: Slot::new(None),
            peak_decel: f32::NAN,
            transition_grip: f32::NAN,
            apex_lat: f32::NAN,
            apex_radius: f32::NAN,
            exit_grip: f32::NAN,
            peak_lat: f32::NAN,
            peak_lat_speed: f32::NAN,
            peak_lat_vert: 0.0,
            peak_decel_speed: f32::NAN,
        }
    }
}

impl CornerRun {
    pub fn valid(&self) -> bool {
        self.valid.get()
    }

    pub fn invalid_reason(&self) -> Option<String> {
        self.invalid_reason.get()
    }

    /// Is this the reason the run does not count?
    pub fn reason_is(&self, reason: &str) -> bool {
        self.invalid_reason.0.lock().unwrap_or_else(|e| e.into_inner()).as_deref() == Some(reason)
    }

    pub fn set_invalid_reason(&self, reason: Option<&str>) {
        self.invalid_reason.set(reason.map(str::to_string));
    }

    pub fn window(&self) -> Option<Arc<TraceWindow>> {
        self.window.get()
    }

    pub fn pressure(&self) -> Option<PressureBand> {
        self.pressure.get()
    }

    /// Time from the slowest point to just after the corner (coming out of the corner itself).
    pub fn corner_exit_time(&self) -> f32 {
        0.0f32.max(self.corner_time - self.entry_time)
    }

    /// How much time was lost on the first part of the straight after the exit against `best`.
    pub fn straight_loss(&self, best: &CornerRun) -> f32 {
        if self.straight_length >= 80.0 && best.straight_length >= 80.0 {
            0.0f32.max(self.exit_time - best.exit_time)
        } else {
            0.0
        }
    }

    /// The time the driver has in his own hands: the corner, and the first stretch of straight after it. That is
    /// where a bad exit costs - most of the loss from a lower exit speed falls in the first few hundred metres, for
    /// the slower car pulls harder. The rest of a long straight does not count: there someone else's slipstream
    /// decides too.
    pub fn tech_time(&self) -> f32 {
        self.corner_time + self.exit_time
    }

    pub fn braked(&self) -> bool {
        self.brake_point.is_some()
    }

    pub fn min_speed_kph(&self) -> f32 {
        self.min_speed * 3.6
    }
}

impl CornerPass for CornerRun {
    fn turn_number(&self) -> i32 {
        self.turn_number
    }
    fn lap(&self) -> i32 {
        self.lap
    }
    fn valid(&self) -> bool {
        self.valid.get()
    }
    fn in_traffic(&self) -> bool {
        self.in_traffic
    }
    fn brake_point(&self) -> Option<f32> {
        self.brake_point
    }
    fn lift_point(&self) -> Option<f32> {
        self.lift_point
    }
    fn throttle_on(&self) -> Option<f32> {
        self.throttle_on
    }
    fn min_speed(&self) -> f32 {
        self.min_speed
    }
    fn entry_speed(&self) -> f32 {
        self.entry_speed
    }
    fn exit_speed(&self) -> f32 {
        self.exit_speed
    }
    fn tech_time(&self) -> f32 {
        CornerRun::tech_time(self)
    }
    fn peak_lat(&self) -> f32 {
        self.peak_lat
    }
    fn peak_lat_speed(&self) -> f32 {
        self.peak_lat_speed
    }
    fn peak_lat_vert(&self) -> f32 {
        self.peak_lat_vert
    }
    fn peak_decel(&self) -> f32 {
        self.peak_decel
    }
    fn peak_decel_speed(&self) -> f32 {
        self.peak_decel_speed
    }
}

/// The coach keeps his runs shared (`Arc`): the knowledge layer reads them as they are.
impl CornerPass for Arc<CornerRun> {
    fn turn_number(&self) -> i32 {
        self.turn_number
    }
    fn lap(&self) -> i32 {
        self.lap
    }
    fn valid(&self) -> bool {
        self.valid.get()
    }
    fn in_traffic(&self) -> bool {
        self.in_traffic
    }
    fn brake_point(&self) -> Option<f32> {
        self.brake_point
    }
    fn lift_point(&self) -> Option<f32> {
        self.lift_point
    }
    fn throttle_on(&self) -> Option<f32> {
        self.throttle_on
    }
    fn min_speed(&self) -> f32 {
        self.min_speed
    }
    fn entry_speed(&self) -> f32 {
        self.entry_speed
    }
    fn exit_speed(&self) -> f32 {
        self.exit_speed
    }
    fn tech_time(&self) -> f32 {
        CornerRun::tech_time(self)
    }
    fn peak_lat(&self) -> f32 {
        self.peak_lat
    }
    fn peak_lat_speed(&self) -> f32 {
        self.peak_lat_speed
    }
    fn peak_lat_vert(&self) -> f32 {
        self.peak_lat_vert
    }
    fn peak_decel(&self) -> f32 {
        self.peak_decel
    }
    fn peak_decel_speed(&self) -> f32 {
        self.peak_decel_speed
    }
}

/// Where the corner lies in lap k, unrolled. Lap k is the lap the apex lies in.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Placement {
    pub seg_start: f32,
    pub start: f32,
    pub apex: f32,
    pub end: f32,
    pub seg_end: f32,
    pub approach_start: f32,
    /// Where an off starts to count for this corner: after the previous corner's exit (its `EXIT_WIDE`), so running
    /// wide out of one corner is not also an off in the next. At Laguna Seca (21 October) an off at the exit of turn
    /// 10 was "Turn 10 again" from the off call and "Turn 11 has caught you out twice now" from the corner coach.
    pub off_start: f32,
}

/// Measures a pass of a corner on the session trace.
pub struct CornerMeasure;

// When something counts as braking, throttle, turning in - chosen on real recordings.
const BRAKE_ON: f32 = 0.10;
const BRAKE_OFF: f32 = 0.05;
const LIFT_BELOW: f32 = 0.85;
const THROTTLE_PICKUP: f32 = 0.20;
const FULL_THROTTLE_AT: f32 = 0.95;
const THROTTLE_DROP_FOR_LIFT: f32 = 0.25;
const TURN_IN_SHARE_OF_PEAK: f32 = 0.35;
const TURN_IN_MIN_STEER: f32 = 0.03;

/// This much approach before the brake point is searched at most.
const MAX_APPROACH: f32 = 300.0;

/// This far after the end of the corner the exit speed is measured.
const EXIT_PROBE: f32 = 40.0;

/// This far after the exit the straight counts for what the corner costs.
const EXIT_STRETCH: f32 = 250.0;

/// This far after the end of the corner leaving the track still belongs to the corner (too wide on the exit).
const EXIT_WIDE: f32 = 80.0;

/// This many grid points (2 m) beside the track before it counts: 10 metres.
const MIN_OFF_POINTS: i32 = 5;

/// More than this (m/s², 6 g) is a crash or a broken frame, not grip.
const MAX_ACCEL: f32 = 60.0;
/// Below this much cornering (m/s²) there is no arc to speak of.
const MIN_CORNERING: f32 = 2.0;
/// A run whose accelerations never reach this (m/s²) has none: AC on some cars writes zeros.
const NO_ACCEL: f32 = 3.0;

/// The vertical acceleration counts between a crest that takes half the weight off and a compression that adds as
/// much again.
const MIN_VERT: f32 = -5.0;
const MAX_VERT: f32 = 10.0;

const GRAVITY: f32 = 9.81;

struct Grip {
    peak_decel: f32,
    transition: f32,
    apex_lat: f32,
    exit: f32,
    peak_lat: f32,
    peak_lat_speed: f32,
    peak_lat_vert: f32,
    peak_decel_speed: f32,
}

impl CornerMeasure {
    /// Where `turn` lies in lap `lap` (the turn as it is on the map: found by its number).
    pub fn place(map: &TrackCornerMap, turn: &TrackTurn, lap: i32) -> Placement {
        let index = map.index_of_number(turn.number).unwrap_or(0);
        let l = map.track_length;
        let apex_u = lap as f32 * l + turn.apex;
        let near = |d: f32| {
            let mut u = lap as f32 * l + d;
            // (two laps at most either way: the places of a turn lie within a lap of its apex)
            let mut guard = 0;
            while u - apex_u > l / 2.0 && guard < 8 {
                u -= l;
                guard += 1;
            }
            while apex_u - u > l / 2.0 && guard < 16 {
                u += l;
                guard += 1;
            }
            u
        };

        let seg_start = near(turn.segment_start);
        let start = near(turn.start);
        let end = near(turn.end);
        let mut seg_end = seg_start + map.forward(turn.segment_start, map.segment_end(index));
        if seg_end <= end {
            seg_end = end + EXIT_PROBE;
        }

        let prev = &map.turns[map.previous_index(index)];
        let prev_end = start - map.forward(prev.end, turn.start);
        let mut approach = prev_end.max(seg_start.min(start) - MAX_APPROACH);
        approach = approach.min(seg_start);
        let off_start = approach.max(prev_end + EXIT_WIDE).min(start);
        Placement { seg_start, start, apex: apex_u, end, seg_end, approach_start: approach, off_start }
    }

    /// Measures corner `turn` in lap `lap`. `None` when that piece of trace is not (wholly) there.
    pub fn measure(trace: &SessionTrace, map: &TrackCornerMap, turn: &TrackTurn, lap: i32, source: &str) -> Option<CornerRun> {
        let p = Self::place(map, turn, lap);
        let window_end = p.seg_end.max(p.end + EXIT_PROBE);
        let w = trace.try_get_window(p.approach_start, window_end)?;
        Some(Self::measure_window(Arc::new(w), map, turn, &p, lap, source))
    }

    pub fn measure_window(
        window: Arc<TraceWindow>,
        map: &TrackCornerMap,
        turn: &TrackTurn,
        p: &Placement,
        lap: i32,
        source: &str,
    ) -> CornerRun {
        let w = &*window;
        let i_approach = w.index_at(p.approach_start);
        let i_seg_start = w.index_at(p.seg_start);
        let i_start = w.index_at(p.start);
        let i_apex = w.index_at(p.apex);
        let i_end = w.index_at(p.end);
        let i_seg_end = w.index_at(p.seg_end);
        let _ = i_seg_start;
        let d = |i: usize| map.normalize(w.u_at(i));

        let segment_time = w.time_at(p.seg_end) - w.time_at(p.seg_start);

        // Valid: not in the pits, and the lap did not become invalid in this piece (track limit).
        let mut invalid: Option<&'static str> = if segment_time > 0.2 { None } else { Some("short") };
        let mut limits_at: Option<f32> = None;
        for i in i_approach..=i_seg_end {
            if invalid.is_some() {
                break;
            }
            if w.flags[i] & SessionTrace::FLAG_IN_PIT != 0 {
                invalid = Some("pit");
            } else if i > i_approach
                && w.flags[i] & SessionTrace::FLAG_INVALIDATED != 0
                && w.flags[i - 1] & SessionTrace::FLAG_INVALIDATED == 0
            {
                invalid = Some("limits");
                limits_at = Some(d(i));
            }
        }
        // Off the track (grass, gravel), all four wheels over the edge (a cut through the run-off that the game let
        // go), or a yellow flag: not a way through this corner to learn from or to measure against. Up to a little
        // past the exit, where running wide on the way out ends.
        // At least 10 metres of it: one frame on the paint is no cut.
        let i_off_end = w.index_at((p.end + EXIT_WIDE).min(p.seg_end));
        let i_off_start = i_approach.max(w.index_at(p.off_start));
        let (mut off_points, mut wide_points) = (0, 0);
        for i in i_off_start..=i_off_end {
            let f = w.flags[i];
            if f & SessionTrace::FLAG_OFF_TRACK != 0 {
                off_points += 1;
            }
            if f & SessionTrace::FLAG_WIDE != 0 {
                wide_points += 1;
            }
        }
        if invalid.is_none() && off_points >= MIN_OFF_POINTS {
            invalid = Some("off");
        } else if invalid.is_none() && wide_points >= MIN_OFF_POINTS {
            invalid = Some("wide");
        }
        for i in i_approach..=i_off_end {
            if invalid.is_some() {
                break;
            }
            if w.flags[i] & SessionTrace::FLAG_YELLOW != 0 {
                invalid = Some("yellow");
            }
        }
        // A car within about a second (a slower class you are lapping, a faster one lapping you, a battle): the line
        // and the braking may have been partly the other car's. Whether it was, the coach decides against the best
        // run (CornerCoach.AddRun): a car nearby that cost nothing is no reason to throw the corner away.
        let (mut in_traffic, mut towed) = (false, false);
        for i in i_approach..=i_seg_end {
            in_traffic |= w.flags[i] & SessionTrace::FLAG_TRAFFIC != 0;
            towed |= w.flags[i] & SessionTrace::FLAG_TOW != 0;
        }
        let valid = invalid.is_none();

        // ── Braking: a new brake point, not the braking that runs on from the corner before ──
        let mut brake: Option<usize> = None;
        let mut released = w.brake[i_approach] < BRAKE_OFF;
        for i in i_approach..=i_end {
            if !released {
                released = w.brake[i] < BRAKE_OFF;
                continue;
            }
            if w.brake[i] >= BRAKE_ON && average(&w.brake, i, 4) >= BRAKE_ON {
                brake = Some(i);
                break;
            }
        }

        let mut peak = 0.0f32;
        let mut release: Option<usize> = None;
        if let Some(b) = brake {
            for i in b..=i_end {
                peak = peak.max(w.brake[i]);
                if w.brake[i] < BRAKE_OFF && i + 1 < w.count() && w.brake[i + 1] < BRAKE_OFF {
                    release = Some(i);
                    break;
                }
            }
        }

        // ── Off the throttle (for corners without braking): only after (nearly) full throttle first ──
        let mut lift: Option<usize> = None;
        let mut min_throttle = 1.0f32;
        let mut min_throttle_at = i_apex;
        let mut saw_full = false;
        let lift_from = i_approach.max(i_start.saturating_sub(50));
        for i in lift_from..=i_apex {
            if w.throttle[i] < min_throttle {
                min_throttle = w.throttle[i];
                min_throttle_at = i;
            }
            if w.throttle[i] >= 0.90 {
                saw_full = true;
            } else if saw_full && lift.is_none() && w.throttle[i] < LIFT_BELOW {
                lift = Some(i);
            }
        }
        if brake.is_some() {
            min_throttle = 0.0;
        }

        // ── Turning in: the wheel goes the way of this corner, above a third of what it asks ──
        // Only that way counts, and the way comes from the wheel itself (every game has its own sign). In a chicane
        // you are still steering the other way at the start of the second part; with the size of the steering alone
        // that was already "turned in" (Les Combes, Spa, 1 October: "8 metres early on the turn-in" in the middle of
        // the chicane was the steering of the first part, sixty metres earlier).
        let mut steer_sum = 0.0f32;
        for i in i_start..=i_end {
            steer_sum += w.steering[i];
        }
        let dir = if steer_sum >= 0.0 { 1.0f32 } else { -1.0 };
        let mut steer_peak = 0.0f32;
        for i in i_start..=i_end {
            steer_peak = steer_peak.max(w.steering[i] * dir);
        }
        let steer_threshold = TURN_IN_MIN_STEER.max(steer_peak * TURN_IN_SHARE_OF_PEAK);
        let mut turn_in: Option<usize> = None;
        let turn_in_from = i_approach.max(i_start.saturating_sub(30));
        // The moment the wheel goes over the threshold. Is it above it already (still steering out of a corner the
        // same way), then only the time after a moment below it counts.
        let mut below = false;
        for i in turn_in_from..=i_apex {
            let over = w.steering[i] * dir >= steer_threshold;
            if over && below {
                turn_in = Some(i);
                break;
            }
            if !over {
                below = true;
            }
        }

        // ── Apex: lowest speed in the corner ──
        let mut apex = i_apex;
        if brake.is_some() || lift.is_some() || min_throttle < 0.60 {
            apex = i_start;
            for i in i_start..=i_end {
                if w.speed[i] < w.speed[apex] {
                    apex = i;
                }
            }
        }

        // ── Throttle: the first real throttle after the braking, after the lift, or after the lowest point when the
        //    corner is linked to the one before ──
        let (mut throttle_on, mut full_throttle): (Option<usize>, Option<usize>) = (None, None);
        let mut lifted = false;
        let off_throttle = brake.is_some() || lift.is_some() || min_throttle < 0.60;
        if off_throttle {
            let mut from = if brake.is_some() { release.unwrap_or(i_start) } else { min_throttle_at };
            from = from.max(turn_in.unwrap_or(from));
            for i in from..=i_seg_end {
                if w.throttle[i] >= THROTTLE_PICKUP && w.brake[i] < BRAKE_OFF && average(&w.throttle, i, 3) >= THROTTLE_PICKUP {
                    throttle_on = Some(i);
                    break;
                }
            }

            if let Some(on) = throttle_on {
                let mut max = 0.0f32;
                for i in on..=i_seg_end {
                    max = max.max(w.throttle[i]);
                    if w.throttle[i] >= FULL_THROTTLE_AT {
                        full_throttle = Some(i);
                        break;
                    }
                    if max - w.throttle[i] >= THROTTLE_DROP_FOR_LIFT {
                        lifted = true;
                    }
                }
            }
        }

        let exit_u = (p.end + EXIT_PROBE).min(p.seg_end);
        let exit_idx = (w.count() - 1).min(w.index_at(exit_u));
        let grip = measure_grip(w, brake, apex, exit_idx, i_approach.max(i_start.saturating_sub(10)));
        let entry_idx = brake.unwrap_or(i_approach.max(i_start.saturating_sub(10)));
        let apex_u = w.start_u + apex as f32 * SessionTrace::STEP;
        let entry_time = 0.0f32.max(w.time_at(apex_u) - w.time_at(p.seg_start));
        let corner_time = w.time_at(exit_u) - w.time_at(p.seg_start);
        let exit_end_u = (exit_u + EXIT_STRETCH).min(p.seg_end);
        let exit_time = w.time_at(exit_end_u) - w.time_at(exit_u);

        CornerRun {
            turn_number: turn.number,
            lap,
            source: source.to_string(),
            valid: Slot::new(valid),
            invalid_reason: Slot::new(invalid.map(str::to_string)),
            limits_at,
            in_traffic,
            towed,
            segment_time,
            corner_time,
            entry_time,
            straight_length: 0.0f32.max(p.seg_end - exit_u),
            exit_time,
            brake_point: brake.map(d),
            peak_brake: peak,
            pressure: Slot::new(None),
            brake_release: release.map(d),
            lift_point: if brake.is_none() { lift.map(d) } else { None },
            min_throttle,
            turn_in: turn_in.map(d),
            apex_point: d(apex),
            min_speed: w.speed[apex],
            throttle_on: throttle_on.map(d),
            full_throttle: full_throttle.map(d),
            throttle_lifted: lifted,
            entry_speed: w.speed[entry_idx],
            exit_speed: w.speed[exit_idx],
            apex_gear: w.gear[apex],
            window: Slot::new(Some(Arc::clone(&window))),
            peak_decel: grip.peak_decel,
            transition_grip: grip.transition,
            apex_lat: grip.apex_lat,
            apex_radius: if grip.apex_lat >= MIN_CORNERING { w.speed[apex] * w.speed[apex] / grip.apex_lat } else { f32::NAN },
            exit_grip: grip.exit,
            peak_lat: grip.peak_lat,
            peak_lat_speed: grip.peak_lat_speed,
            peak_lat_vert: grip.peak_lat_vert,
            peak_decel_speed: grip.peak_decel_speed,
        }
    }
}

fn measure_grip(w: &TraceWindow, brake: Option<usize>, apex: usize, exit_idx: usize, from: usize) -> Grip {
    let none = Grip {
        peak_decel: f32::NAN,
        transition: f32::NAN,
        apex_lat: f32::NAN,
        exit: f32::NAN,
        peak_lat: f32::NAN,
        peak_lat_speed: f32::NAN,
        peak_lat_vert: 0.0,
        peak_decel_speed: f32::NAN,
    };
    let last = (w.count() - 1).min(exit_idx);
    // Over 10 metres (five points of the 2 m grid): a kerb is one jolt, not grip.
    let lat = |i: usize| smooth(&w.lat_accel, i, true);
    let lon = |i: usize| smooth(&w.lon_accel, i, false);
    let total = |i: usize| {
        let (la, lo) = (lat(i), lon(i));
        if !la.is_nan() && !lo.is_nan() {
            (la * la + lo * lo).sqrt()
        } else {
            f32::NAN
        }
    };

    let mut most = 0.0f32;
    for i in from..=last {
        let t = total(i);
        if !t.is_nan() {
            most = most.max(t);
        }
    }
    if most < NO_ACCEL {
        return none;
    }

    let (mut peak_decel, mut transition, mut peak_decel_speed) = (f32::NAN, f32::NAN, f32::NAN);
    if let Some(b) = brake.filter(|&b| b < apex) {
        let mut peak_at = b;
        let mut peak = f32::MIN;
        for i in b..=apex {
            let lo = lon(i);
            if !lo.is_nan() && lo > peak {
                peak = lo;
                peak_at = i;
            }
        }
        if peak > 0.0 {
            peak_decel = peak;
            peak_decel_speed = w.speed[peak_at];
        }
        let mut least = f32::MAX;
        for i in peak_at..=apex {
            let t = total(i);
            if !t.is_nan() {
                least = least.min(t);
            }
        }
        if least < f32::MAX && apex - peak_at >= 2 {
            transition = least;
        }
    }

    let apex_lat = lat(apex);

    let mut sum = 0.0f32;
    let mut n = 0;
    for i in apex..=last {
        if w.throttle[i] < THROTTLE_PICKUP || w.brake[i] >= BRAKE_OFF {
            continue;
        }
        let t = total(i);
        if !t.is_nan() {
            sum += t;
            n += 1;
        }
    }
    // The hardest cornering of the whole pass: in a chicane or a long corner that is not at the slowest point.
    // Hardest for the load on the tyres: the cornering force over the weight they carried there (gravity and the
    // vertical acceleration).
    let (mut peak_lat, mut peak_lat_speed, mut peak_lat_vert, mut peak_share) = (f32::NAN, f32::NAN, 0.0f32, f32::MIN);
    for i in from..=last {
        let la = lat(i);
        if la.is_nan() {
            continue;
        }
        let up = vert(w, i);
        let share = la / (GRAVITY + up);
        if share > peak_share {
            peak_share = share;
            peak_lat = la;
            peak_lat_speed = w.speed[i];
            peak_lat_vert = up;
        }
    }

    Grip {
        peak_decel,
        transition,
        apex_lat,
        exit: if n >= 3 { sum / n as f32 } else { f32::NAN },
        peak_lat,
        peak_lat_speed,
        peak_lat_vert,
        peak_decel_speed,
    }
}

/// The vertical acceleration around a point (over 10 m), within `MIN_VERT`..`MAX_VERT`; 0 when not given.
fn vert(w: &TraceWindow, at: usize) -> f32 {
    let mut sum = 0.0f32;
    let mut n = 0;
    for i in at.saturating_sub(2)..=(w.count() - 1).min(at + 2) {
        let v = w.vert_accel[i];
        if v.is_nan() || v.abs() > MAX_ACCEL {
            continue;
        }
        sum += v;
        n += 1;
    }
    if n >= 3 {
        (sum / n as f32).clamp(MIN_VERT, MAX_VERT)
    } else {
        0.0
    }
}

fn smooth(values: &[f32], at: usize, abs: bool) -> f32 {
    let mut sum = 0.0f32;
    let mut n = 0;
    for i in at.saturating_sub(2)..=(values.len() - 1).min(at + 2) {
        let v = values[i];
        if v.is_nan() || v.abs() > MAX_ACCEL {
            continue;
        }
        sum += if abs { v.abs() } else { v };
        n += 1;
    }
    if n >= 3 {
        sum / n as f32
    } else {
        f32::NAN
    }
}

fn average(values: &[f32], from: usize, count: usize) -> f32 {
    let mut sum = 0.0f32;
    let mut n = 0;
    for v in &values[from..values.len().min(from + count)] {
        sum += v;
        n += 1;
    }
    if n == 0 {
        0.0
    } else {
        sum / n as f32
    }
}

#[cfg(test)]
pub(crate) mod testing {
    //! The made-up corner of the C# `tools/grip-test`: one corner on a 3 km lap, braking from 60 m/s at 380 m, apex
    //! at 560 m, exit at 620 m, the next corner far away.
    use super::*;

    pub fn turn() -> TrackTurn {
        TrackTurn {
            number: 1,
            segment_start: 400.0,
            start: 500.0,
            apex: 560.0,
            end: 620.0,
            left: true,
            angle_deg: 90.0,
            braked: true,
            ..Default::default()
        }
    }

    pub fn map() -> TrackCornerMap {
        let next = TrackTurn {
            number: 2,
            segment_start: 1400.0,
            start: 1500.0,
            apex: 1560.0,
            end: 1620.0,
            left: false,
            angle_deg: 90.0,
            braked: true,
            ..Default::default()
        };
        TrackCornerMap { track_length: 3000.0, turns: vec![turn(), next], ..Default::default() }
    }

    #[derive(Clone, Copy)]
    pub struct PassSpec {
        pub apex_speed: f32,
        pub apex_lat: f32,
        pub coast: bool,
        pub no_accel: bool,
        pub zeros: bool,
        pub exit_scale: f32,
        pub brake_at: f32,
    }

    impl PassSpec {
        pub fn new(apex_speed: f32, apex_lat: f32) -> Self {
            Self { apex_speed, apex_lat, coast: false, no_accel: false, zeros: false, exit_scale: 1.0, brake_at: 380.0 }
        }
    }

    /// The pass: decel 15 m/s² from the brake point; between 480 and the apex the brake bleeds off while the
    /// cornering builds (or, coasting, the brake is off at 480 and the cornering only starts at 520); on the throttle
    /// from the apex.
    pub fn pass(spec: PassSpec) -> CornerRun {
        let (map, turn) = (map(), turn());
        let place = CornerMeasure::place(&map, &turn, 0);
        let (from, to) = (place.approach_start, place.seg_end + 2.0);
        let count = ((to - from) / SessionTrace::STEP) as usize + 1;
        let mut w = TraceWindow::new(from, count);
        let mut time = 0.0f32;
        let PassSpec { apex_speed, apex_lat, coast, no_accel, zeros, exit_scale, brake_at } = spec;
        for i in 0..count {
            let u = w.u_at(i);
            let (mut lat, mut lon, mut brake, mut throttle) = (0.0f32, 0.0f32, 0.0f32, 1.0f32);
            let speed;
            if u < brake_at {
                speed = 60.0;
            } else if u < 560.0 {
                // speed falls linearly in distance from 60 to the apex speed
                speed = 60.0 + (apex_speed - 60.0) * (u - brake_at) / (560.0 - brake_at);
                throttle = 0.0;
                let (blend_from, lat_from) = (480.0f32, if coast { 520.0f32 } else { 480.0 });
                lon = if u < blend_from {
                    15.0
                } else if coast {
                    0.0
                } else {
                    15.0 * (560.0 - u) / 80.0
                };
                brake = if lon > 0.5 { 0.15f32.max(lon / 15.0) } else { 0.0 };
                lat = if u < lat_from { 0.0 } else { apex_lat * (u - lat_from) / (560.0 - lat_from) };
            } else if u < 660.0 {
                speed = apex_speed + (u - 560.0) * 0.15 * exit_scale;
                lat = apex_lat * (660.0 - u) / 100.0 * exit_scale;
                lon = -6.0 * exit_scale;
                throttle = 1.0;
            } else {
                speed = 60.0f32.min(apex_speed + 15.0 * exit_scale + (u - 660.0) * 0.05 * exit_scale);
                lon = -4.0;
            }
            let steer = lat / 18.0 * 0.3;
            w.speed[i] = speed;
            w.throttle[i] = throttle;
            w.brake[i] = brake;
            w.steering[i] = steer;
            w.gear[i] = 3;
            if !no_accel {
                w.lat_accel[i] = if zeros { 0.0 } else { lat };
                w.lon_accel[i] = if zeros { 0.0 } else { lon };
            }
            w.time[i] = time;
            time += SessionTrace::STEP / speed;
        }
        CornerMeasure::measure_window(Arc::new(w), &map, &turn, &place, 0, "test")
    }
}

#[cfg(test)]
mod tests {
    use super::testing::*;
    use super::*;
    use crate::coaching::session_trace::CoachSample;

    fn near(v: f32, target: f32, tol: f32) -> bool {
        !v.is_nan() && (v - target).abs() <= tol
    }

    #[test]
    fn the_corner_is_placed_in_its_lap_with_its_approach() {
        let (map, turn) = (map(), turn());
        let p = CornerMeasure::place(&map, &turn, 0);
        assert_eq!((p.seg_start, p.start, p.apex, p.end), (400.0, 500.0, 560.0, 620.0));
        // The stretch runs to the start of the next corner's
        assert_eq!(p.seg_end, 1400.0);
        // 300 m of approach at most before the stretch
        assert_eq!(p.approach_start, 100.0);
        assert_eq!(p.off_start, 100.0);
        let second = CornerMeasure::place(&map, &map.turns[1], 2);
        assert_eq!((second.seg_start, second.apex), (7400.0, 7560.0));
        // across the line to the first corner's stretch
        assert_eq!(second.seg_end, 7400.0 + 2000.0);
    }

    #[test]
    fn the_grip_test_pass_is_measured_as_the_csharp_tool_expects() {
        let blend = pass(PassSpec::new(25.0, 18.0));
        assert!(blend.valid() && blend.invalid_reason().is_none());
        assert_eq!(blend.source, "test");
        assert_eq!(blend.brake_point, Some(380.0));
        assert!(blend.braked() && blend.lift_point.is_none());
        assert_eq!(blend.peak_brake, 1.0);
        assert_eq!(blend.min_throttle, 0.0);
        assert_eq!(blend.apex_gear, 3);
        assert!(near(blend.min_speed, 25.0, 0.5), "{}", blend.min_speed);
        assert!(near(blend.apex_point, 560.0, 2.0), "{}", blend.apex_point);
        assert_eq!(blend.entry_speed, 60.0);
        assert!(near(blend.throttle_on.unwrap(), 560.0, 2.0));
        assert!(!blend.throttle_lifted);
        assert!(blend.straight_length >= 700.0);
        assert!(blend.window().is_some());

        assert!(near(blend.peak_decel, 15.0, 0.5), "peak braking is the 15 m/s² of the pass: {}", blend.peak_decel);
        assert!(near(blend.transition_grip, 11.5, 1.5), "blending keeps the grip up: {}", blend.transition_grip);
        assert!(near(blend.apex_lat, 18.0, 1.2), "cornering at the slowest point: {}", blend.apex_lat);
        assert!(near(blend.apex_radius, 25.0 * 25.0 / 18.0, 3.0), "v²/a: {}", blend.apex_radius);
        assert!(blend.exit_grip > 8.0, "the exit uses grip on the throttle: {}", blend.exit_grip);
        assert!(blend.entry_time > 0.0 && blend.corner_exit_time() > 0.0);
        assert!(near(blend.entry_time + blend.corner_exit_time(), blend.corner_time, 0.001));
        assert_eq!(blend.tech_time(), blend.corner_time + blend.exit_time);
        assert_eq!(blend.min_speed_kph(), blend.min_speed * 3.6);
        assert!(blend.peak_lat >= blend.apex_lat - 1.5 && blend.peak_lat_vert == 0.0);

        let coast = pass(PassSpec { coast: true, ..PassSpec::new(25.0, 18.0) });
        assert!(coast.transition_grip < 4.0, "coasting drops the grip to almost nothing: {}", coast.transition_grip);

        let none = pass(PassSpec { no_accel: true, ..PassSpec::new(25.0, 18.0) });
        let zero = pass(PassSpec { zeros: true, ..PassSpec::new(25.0, 18.0) });
        assert!(
            none.peak_decel.is_nan()
                && none.transition_grip.is_nan()
                && none.apex_lat.is_nan()
                && none.apex_radius.is_nan()
                && none.exit_grip.is_nan(),
            "a game without accelerations gives no grip measures"
        );
        assert!(zero.apex_lat.is_nan() && zero.transition_grip.is_nan(), "zeros count as none (AC on some cars)");

        let late = pass(PassSpec { exit_scale: 0.7, brake_at: 396.0, ..PassSpec::new(25.0, 18.0) });
        assert!(late.straight_loss(&blend) >= 0.06, "{}", late.straight_loss(&blend));
    }

    /// A lap of 3 km at 60 m/s with one braked corner at 500..620 m, through the session trace.
    fn lap_samples(lap_flags: impl Fn(f32) -> (bool, bool, bool, bool)) -> Vec<CoachSample> {
        let mut out = Vec::new();
        let mut time = 0.0f32;
        let mut d = 0.0f32;
        while d < 3000.0 {
            let (speed, brake, throttle, steer) = if (380.0..560.0).contains(&d) {
                (60.0 + (25.0 - 60.0) * (d - 380.0) / 180.0, 0.8, 0.0, if d >= 500.0 { 0.3 } else { 0.0 })
            } else if (560.0..660.0).contains(&d) {
                (25.0 + (d - 560.0) * 0.2, 0.0, 1.0, if d < 620.0 { 0.3 } else { 0.0 })
            } else if (660.0..900.0).contains(&d) {
                ((45.0 + (d - 660.0) * 0.1).min(60.0), 0.0, 1.0, 0.0)
            } else {
                (60.0, 0.0, 1.0, 0.0)
            };
            let (off, wide, yellow, invalid) = lap_flags(d);
            out.push(CoachSample {
                off_track: off,
                wide,
                yellow,
                lap_invalidated: invalid,
                ..CoachSample::new(d, time, speed, throttle, brake, steer, 3, 0.0, 0.0, false, false)
            });
            time += 1.0 / speed;
            d += 1.0;
        }
        out
    }

    fn measured(flags: impl Fn(f32) -> (bool, bool, bool, bool) + Copy) -> CornerRun {
        let (map, turn) = (map(), turn());
        let mut trace = SessionTrace::new(3000.0);
        for _ in 0..2 {
            for s in lap_samples(flags) {
                trace.add(&s);
            }
        }
        CornerMeasure::measure(&trace, &map, &turn, 0, "session").expect("the corner is in the trace")
    }

    #[test]
    fn a_pass_does_not_count_off_the_track_wide_under_yellow_or_over_the_limits() {
        let clean = measured(|_| (false, false, false, false));
        assert!(clean.valid(), "{:?}", clean.invalid_reason());
        assert!(near(clean.brake_point.unwrap(), 380.0, 2.0));
        assert!(near(clean.turn_in.unwrap(), 500.0, 2.0), "{:?}", clean.turn_in);
        assert!(near(clean.brake_release.unwrap(), 560.0, 2.0));

        let off = measured(|d| ((600.0..640.0).contains(&d), false, false, false));
        assert!(!off.valid() && off.reason_is("off"));
        let paint = measured(|d| ((600.0..606.0).contains(&d), false, false, false));
        assert!(paint.valid(), "under ten metres is no cut");
        let wide = measured(|d| (false, (600.0..640.0).contains(&d), false, false));
        assert!(wide.reason_is("wide"));
        let far = measured(|d| ((760.0..800.0).contains(&d), false, false, false));
        assert!(far.valid(), "more than 80 m past the exit is not this corner's");
        let yellow = measured(|d| (false, false, (450.0..470.0).contains(&d), false));
        assert!(yellow.reason_is("yellow"));
        let limits = measured(|d| (false, false, false, d >= 590.0));
        assert!(limits.reason_is("limits"));
        assert!(near(limits.limits_at.unwrap(), 590.0, 2.0), "{:?}", limits.limits_at);
        assert!(!limits.valid());
    }

    #[test]
    fn a_run_is_shared_and_still_changed_by_the_coach() {
        let run = Arc::new(pass(PassSpec::new(25.0, 18.0)));
        let other = Arc::clone(&run);
        other.valid.set(false);
        other.set_invalid_reason(Some("traffic"));
        other.window.set(None);
        assert!(!run.valid() && run.reason_is("traffic") && run.window().is_none());
        let fresh = CornerRun::default();
        assert_eq!(fresh.source, "session");
        assert!(!fresh.valid() && fresh.peak_decel.is_nan() && fresh.peak_lat_vert == 0.0);
        assert!(!CornerPass::braked(&run) || run.brake_point.is_some());
    }
}
