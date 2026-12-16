//! Port of `Coaching/CarPower.cs`.

use std::collections::{BTreeMap, HashMap};
use std::fmt;

use super::car_limits::LimitConfidence;

/// The engine of one car in one game, measured: what it delivers at the wheels at every engine speed, per kilogram,
/// from the full-throttle frames of every PitCrew driver who drove it (Server/tools/archive/car_power.py, run by the
/// night). No game file is read for it. Where the game gives the engine torque in its telemetry (Automobilista 2) the
/// shape of the curve is the game's own; the measurement was checked against that: over 151 gear pairs the shift
/// point it gives is a median 25 rpm from the one the game's torque gives (11 November 2026).
///
/// Where to shift up follows from the curve and the gear ratios alone. At the same road speed the air is the same in
/// both gears, so staying in the gear pays for as long as the engine gives more power at this engine speed than at
/// the one it would drop to ([`shift_rpm`](Self::shift_rpm)). Most engines pull to the limiter in the low gears; some
/// are past their best well before it, and almost every driver holds those too long.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CarPower {
    /// The curve, rising engine speed: (rpm, W/kg at the wheels).
    pub curve: Vec<(f32, f32)>,
    /// The curve is measured up to here: the limiter, or as far as anyone held full throttle.
    pub rpm_to: f32,
    pub peak_rpm: f32,
    pub peak_wkg: f32,
    /// The curve's shape is the game's own engine torque (the measurement only set its level).
    pub from_game: bool,
    pub sessions: i32,
    pub confidence: LimitConfidence,
    /// Engine speed per road speed (rpm per m/s) in each gear: the median over the sessions measured. A car with
    /// ratios in its setup differs from this; the app prefers what it sees in the session itself ([`DrivenRatios`]).
    pub gears: BTreeMap<i32, f32>,
    /// The night's own shift points with those ratios (gear left, rpm): only the gears to shift before the top.
    pub night_shift: BTreeMap<i32, i32>,
}

impl CarPower {
    /// The same numbers as car_power.py: the search step, and how far under the top of the measurement a shift point
    /// counts as "before the limiter".
    pub const SHIFT_STEP: f32 = 25.0;
    pub const EARLY_BY: f32 = 0.015;
    pub const EARLY_BY_RPM: f32 = 100.0;

    /// The power at this engine speed (W/kg): straight between the points, flat outside them.
    pub fn at(&self, rpm: f32) -> f32 {
        let curve = &self.curve;
        if curve.is_empty() {
            return f32::NAN;
        }
        if rpm <= curve[0].0 {
            return curve[0].1;
        }
        for i in 1..curve.len() {
            if rpm > curve[i].0 {
                continue;
            }
            let (r0, p0) = curve[i - 1];
            let (r1, p1) = curve[i];
            return if r1 > r0 { p0 + (p1 - p0) * (rpm - r0) / (r1 - r0) } else { p1 };
        }
        curve[curve.len() - 1].1
    }

    /// The engine speed to shift up at when the next gear drops the engine to `ratio` of its speed (0.78 for a wide
    /// step, 0.9 for a close one), or `None` when the engine is still worth more in this gear at the top of what was
    /// measured: take it to the limiter.
    pub fn shift_rpm(&self, ratio: f32) -> Option<f32> {
        if self.curve.len() < 6 || !(ratio > 0.5 && ratio < 0.98) {
            return None;
        }
        let mut rpm = self.rpm_to;
        // A step of 25 rpm from any real engine speed is a few hundred rounds; the bound only stops a number from a
        // broken file that 25 can no longer be taken off.
        for _ in 0..1_000_000 {
            if !(rpm * ratio > self.curve[0].0) {
                break;
            }
            if self.at(rpm) < self.at(rpm * ratio) {
                rpm -= Self::SHIFT_STEP;
                continue;
            }
            return if rpm >= self.rpm_to - Self::EARLY_BY_RPM.max(Self::EARLY_BY * self.rpm_to) { None } else { Some(rpm) };
        }
        None
    }

    /// What the engine gives at this engine speed against what it would give in the next gear at the same road speed,
    /// as a share: +0.08 is 8% more in this gear (stay), -0.08 is 8% less (the shift is overdue). NaN without a curve.
    pub fn edge(&self, rpm: f32, ratio: f32) -> f32 {
        let (here, next) = (self.at(rpm), self.at(rpm * ratio));
        if next > 0.0 {
            here / next - 1.0
        } else {
            f32::NAN
        }
    }
}

impl fmt::Display for CarPower {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "peak {} W/kg at {} rpm, measured to {}, {}, {} sessions, {:?}",
            // The custom format "0" of the C#: seven digits, a five going up
            crate::dotnet::number::custom_f32(self.peak_wkg, 1, 0, 0),
            crate::dotnet::number::custom_f32(self.peak_rpm, 1, 0, 0),
            crate::dotnet::number::custom_f32(self.rpm_to, 1, 0, 0),
            if self.from_game { "the game's torque" } else { "measured" },
            self.sessions,
            self.confidence
        )
    }
}

/// The gear ratios as the session shows them: per gear the engine speed per road speed (rpm per m/s), the median of
/// the frames in which the car is driven in that gear. From second gear up (first is the clutch and wheelspin), as the
/// night's measurement. A setup with another final drive or other ratios is seen within a few seconds per gear.
#[derive(Debug, Clone, Default)]
pub struct DrivenRatios {
    gears: HashMap<i32, Ring>,
}

#[derive(Debug, Clone)]
struct Ring {
    values: Vec<f32>,
    count: usize,
    next: usize,
    since_median: usize,
    median: f32,
}

impl DrivenRatios {
    pub const MIN_SAMPLES: usize = 40;
    const KEEP: usize = 160;
    const MIN_GEAR: i32 = 2;
    const MEDIAN_EVERY: usize = 20;
    const MIN_SPEED: f32 = 12.0;
    const MIN_RPM: f32 = 500.0;

    pub fn new() -> Self {
        Self::default()
    }

    pub fn reset(&mut self) {
        self.gears.clear();
    }

    /// One telemetry frame. Only frames under drive count: throttle open, no brake, at speed.
    pub fn add(&mut self, gear: i32, rpm: f32, speed: f32, throttle: f32, brake: f32) {
        if gear < Self::MIN_GEAR || speed < Self::MIN_SPEED || rpm < Self::MIN_RPM || throttle < 0.5 || brake > 0.02 {
            return;
        }
        let ratio = rpm / speed;
        if !ratio.is_finite() || ratio <= 0.0 {
            return;
        }
        let ring = self.gears.entry(gear).or_insert_with(|| Ring {
            values: vec![0.0; Self::KEEP],
            count: 0,
            next: 0,
            since_median: 0,
            median: f32::NAN,
        });
        ring.values[ring.next] = ratio;
        ring.next = (ring.next + 1) % Self::KEEP;
        if ring.count < Self::KEEP {
            ring.count += 1;
        }
        ring.since_median += 1;
        if ring.since_median >= Self::MEDIAN_EVERY || (ring.count == Self::MIN_SAMPLES && ring.median.is_nan()) {
            ring.since_median = 0;
            let mut sorted = ring.values[..ring.count].to_vec();
            sorted.sort_by(f32::total_cmp);
            ring.median = sorted[sorted.len() / 2];
        }
    }

    /// Engine speed per road speed in this gear (rpm per m/s), or `None` while too few frames were seen.
    pub fn of(&self, gear: i32) -> Option<f32> {
        self.gears.get(&gear).filter(|r| r.count >= Self::MIN_SAMPLES && !r.median.is_nan()).map(|r| r.median)
    }
}

/// Where the driver shifts up: the engine speed on the last frame before the next gear, when the throttle had been
/// held (0.4 s at 95% or more, no brake). A frame or two of neutral between the gears, as some games show, is looked
/// through.
#[derive(Debug, Clone)]
pub struct ShiftWatch {
    shifts: Vec<(i32, f32)>,
    full_since: f32,
    gear: i32,
    rpm: f32,
    held: bool,
    through_neutral: Option<(i32, f32, f32)>,
}

impl Default for ShiftWatch {
    fn default() -> Self {
        Self::new()
    }
}

impl ShiftWatch {
    const HELD_SECONDS: f32 = 0.4;
    const FULL_FROM: f32 = 0.95;
    const MIN_SPEED: f32 = 12.0;
    const NEUTRAL_FOR: f32 = 0.5;
    const MOST: usize = 400;

    pub fn new() -> Self {
        Self { shifts: Vec::new(), full_since: f32::NAN, gear: 0, rpm: 0.0, held: false, through_neutral: None }
    }

    /// The shifts seen: (the gear left, the engine speed it was left at).
    pub fn shifts(&self) -> &[(i32, f32)] {
        &self.shifts
    }

    pub fn reset(&mut self) {
        self.shifts.clear();
        self.full_since = f32::NAN;
        self.gear = 0;
        self.held = false;
        self.through_neutral = None;
    }

    /// One telemetry frame; `time` in seconds on any steady clock.
    pub fn add(&mut self, time: f32, gear: i32, rpm: f32, speed: f32, throttle: f32, brake: f32) {
        if gear != self.gear && self.gear >= 2 {
            if gear == self.gear + 1 && self.held {
                self.note(self.gear, self.rpm);
            } else if gear == 0 && self.held {
                self.through_neutral = Some((self.gear, self.rpm, time));
            }
        } else if gear != self.gear && self.gear == 0 {
            if let Some((left_gear, left_rpm, left_at)) = self.through_neutral {
                if gear == left_gear + 1 && time - left_at <= Self::NEUTRAL_FOR {
                    self.note(left_gear, left_rpm);
                }
                self.through_neutral = None;
            }
        }

        let full = throttle >= Self::FULL_FROM && brake < 0.02;
        if !full {
            self.full_since = f32::NAN;
        } else if self.full_since.is_nan() {
            self.full_since = time;
        }
        self.held = full && time - self.full_since >= Self::HELD_SECONDS && speed > Self::MIN_SPEED && rpm > 500.0;
        self.gear = gear;
        self.rpm = rpm;
    }

    fn note(&mut self, gear: i32, rpm: f32) {
        if self.shifts.len() >= Self::MOST {
            self.shifts.remove(0);
        }
        self.shifts.push((gear, rpm));
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum ShiftVerdictKind {
    #[default]
    None,
    Late,
    Early,
}

/// The driver's shifting against the engine.
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct ShiftVerdict {
    pub kind: ShiftVerdictKind,
    /// The gear the example is from (the one with the most shifts among those that are off).
    pub gear: i32,
    /// Where that gear is best left; for a gear that goes to the limiter, just under the top of the measurement.
    pub best_rpm: f32,
    /// Where the driver leaves it (the median).
    pub driven_rpm: f32,
    /// What it gives away at the moment of the shift, as a share of the power (0.08 = 8%).
    pub cost: f32,
    pub shifts: i32,
}

/// The driver's shifting held against the engine: does he hold the gears too long (the next gear would have given
/// more for a while already), or shift too early (the gear still had more to give)? Judged in power, not in rpm: on a
/// flat stretch of the curve 300 rpm either way costs nothing and is not worth a word.
pub struct ShiftAdvice;

impl ShiftAdvice {
    /// A gear counts from this many shifts, the session from this many in all.
    pub const MIN_SHIFTS_GEAR: usize = 3;
    pub const MIN_SHIFTS: usize = 8;
    /// From this share of the power given away at the shift it is worth saying.
    pub const WORTH_SAYING: f32 = 0.04;
    /// And only when the shift is this far from the point (rpm, or this share of it when that is more). On a peaky
    /// engine 150 rpm past the point already reads as 4% at that instant, but it lasts a tenth of a second: a few
    /// thousandths per shift. 500 rpm late costs ten times that on every straight.
    pub const WORTH_RPM: f32 = 200.0;
    pub const WORTH_SHARE: f32 = 0.03;
    /// Nobody is told to hold a gear past this share of the game's own maximum engine speed (where the HUD's light
    /// comes on anyway).
    pub const NEVER_PAST: f32 = 0.97;

    /// `ratio`: for a gear, what the next gear drops the engine speed to (0.8), or `None` when not known.
    /// `max_rpm`: the game's own maximum engine speed for the car, 0 when it gives none.
    pub fn judge(
        power: &CarPower,
        ratio: impl Fn(i32) -> Option<f32>,
        shifts: &[(i32, f32)],
        max_rpm: f32,
    ) -> ShiftVerdict {
        if shifts.len() < Self::MIN_SHIFTS || power.curve.len() < 6 {
            return ShiftVerdict::default();
        }
        let (mut late, mut early) = (ShiftVerdict::default(), ShiftVerdict::default());
        // The gears in the order they were first shifted from
        let mut gears: Vec<i32> = Vec::new();
        for &(gear, _) in shifts {
            if !gears.contains(&gear) {
                gears.push(gear);
            }
        }
        for gear in gears {
            let mut rpms: Vec<f32> = shifts.iter().filter(|s| s.0 == gear).map(|s| s.1).collect();
            rpms.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
            if rpms.len() < Self::MIN_SHIFTS_GEAR {
                continue;
            }
            let Some(r) = ratio(gear) else { continue };
            if !(r > 0.5 && r < 0.98) {
                continue;
            }
            let driven = rpms[rpms.len() / 2];
            let best = power.shift_rpm(r);
            // A gear that goes to the limiter: "best" is the top of what was measured, less the margin a driver needs
            let mut target =
                best.unwrap_or(power.rpm_to - CarPower::EARLY_BY_RPM.max(CarPower::EARLY_BY * power.rpm_to));
            if max_rpm > 0.0 {
                target = target.min(Self::NEVER_PAST * max_rpm);
            }
            let edge = power.edge(driven.min(power.rpm_to), r);
            if edge.is_nan() {
                continue;
            }
            let far = Self::WORTH_RPM.max(Self::WORTH_SHARE * target);
            let count = rpms.len() as i32;
            match best {
                Some(b) if driven - b >= far && -edge >= Self::WORTH_SAYING => {
                    if count > late.shifts {
                        late = ShiftVerdict {
                            kind: ShiftVerdictKind::Late,
                            gear,
                            best_rpm: b,
                            driven_rpm: driven,
                            cost: -edge,
                            shifts: count,
                        };
                    }
                }
                _ => {
                    if target - driven >= far && edge >= Self::WORTH_SAYING && count > early.shifts {
                        early = ShiftVerdict {
                            kind: ShiftVerdictKind::Early,
                            gear,
                            best_rpm: target,
                            driven_rpm: driven,
                            cost: edge,
                            shifts: count,
                        };
                    }
                }
            }
        }
        // Late in one gear and early in another is a driver shifting on his own marker, not a habit to name
        if late.kind != ShiftVerdictKind::None && early.kind != ShiftVerdictKind::None {
            return ShiftVerdict::default();
        }
        if late.kind != ShiftVerdictKind::None {
            late
        } else {
            early
        }
    }
}

/// What Carlo says when asked where to shift, worked out from the engine and the ratios: every gear to the limiter,
/// one engine speed for all, the low gears to the limiter and the high ones earlier, or a spread.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum ShiftPlanKind {
    #[default]
    Unknown,
    Limiter,
    One,
    FromGear,
    Spread,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub struct ShiftPlan {
    pub kind: ShiftPlanKind,
    /// For [`ShiftPlanKind::FromGear`]: the first gear to leave before the limiter.
    pub from_gear: i32,
    /// The engine speed to shift at (for a spread: in the lowest gear that has one).
    pub rpm: i32,
    /// For a spread: in the highest gear that has one.
    pub rpm_high: i32,
}

impl ShiftPlan {
    /// Shift points this close together are said as one number.
    pub const SAME_WITHIN: f32 = 200.0;

    pub fn new(kind: ShiftPlanKind, from_gear: i32, rpm: i32, rpm_high: i32) -> Self {
        Self { kind, from_gear, rpm, rpm_high }
    }

    /// `points`: per gear left (rising), the engine speed to shift at, or `None` for "to the limiter".
    pub fn from(points: &[(i32, Option<f32>)]) -> ShiftPlan {
        if points.is_empty() {
            return ShiftPlan::default();
        }
        let early: Vec<(i32, f32)> = points.iter().filter_map(|&(gear, rpm)| rpm.map(|r| (gear, r))).collect();
        if early.is_empty() {
            return ShiftPlan::new(ShiftPlanKind::Limiter, 0, 0, 0);
        }
        let low = early.iter().map(|p| p.1).fold(f32::INFINITY, f32::min);
        let high = early.iter().map(|p| p.1).fold(f32::NEG_INFINITY, f32::max);
        // The one number for several gears: the middle one, the lower of the two for an even count (too early costs
        // less than too late on an engine that is falling away)
        let mut sorted: Vec<f32> = early.iter().map(|p| p.1).collect();
        sorted.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let middle = Self::hundred(sorted[(early.len() - 1) / 2]);
        let low_gears_to_limiter = points[0].1.is_none();
        // The gears that have a point are the top ones, with the lower ones going to the limiter: "from fourth up"
        if low_gears_to_limiter && points.iter().skip_while(|p| p.1.is_none()).all(|p| p.1.is_some()) {
            return ShiftPlan::new(ShiftPlanKind::FromGear, early[0].0, middle, 0);
        }
        if high - low <= Self::SAME_WITHIN || early.len() == 1 {
            return ShiftPlan::new(ShiftPlanKind::One, 0, middle, 0);
        }
        ShiftPlan::new(ShiftPlanKind::Spread, 0, Self::hundred(early[0].1), Self::hundred(early[early.len() - 1].1))
    }

    /// An engine speed as it is said: to the hundred.
    pub fn hundred(rpm: f32) -> i32 {
        ((rpm / 100.0).round() * 100.0) as i32
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::coaching::car_limits::CarLimits;

    // tools/limit-test: a made-up engine that peaks at 6000 (200 W/kg, 150 left at 7500) and one that gains to the top
    const ENGINE_SET: &str = r#"
{"version":1,"generated":"2026-11-11T00:00:00Z","cars":[
 {"game":"Test","car":"Peaky","class":"F","sessions":20,"drivers":4,"confidence":"medium","lat":[[70,17.0],[110,17.4],[150,18.5]],
  "power":{"rpm":[4000,4500,5000,5500,6000,6500,7000,7500],"wkg":[112.0,150.5,178.0,194.5,200.0,194.5,178.0,150.5],"rpm_to":7500,"peak_rpm":6000,"peak_wkg":200.0,
           "source":"fit","sessions":20,"gears":{"2":200.0,"3":155.0,"4":125.0,"5":105.0,"6":92.0},"shift":{"2":6750,"3":6650,"4":6500,"5":6400},"confidence":"high"}},
 {"game":"Test","car":"Revvy","class":"F","sessions":20,"drivers":4,"confidence":"medium","lat":[[70,17.0],[110,17.4],[150,18.5]],
  "power":{"rpm":[4000,4500,5000,5500,6000,6500,7000,7500],"wkg":[120.0,134.0,149.0,163.0,177.0,191.0,206.0,220.0],"rpm_to":7500,"peak_rpm":7500,"peak_wkg":220.0,
           "source":"torque","sessions":20,"gears":{"2":200.0,"3":155.0,"4":125.0,"5":105.0,"6":92.0},"shift":{},"confidence":"high"}},
 {"game":"Test","car":"No Engine","class":"F","sessions":2,"drivers":1,"confidence":"low","lat":[[70,17.0],[110,17.4],[150,18.5]]},
 {"game":"Test","car":"Half Engine","class":"F","sessions":2,"drivers":1,"confidence":"low","lat":[[70,17.0],[110,17.4],[150,18.5]],
  "power":{"rpm":[4000,4500,5000],"wkg":[100.0,110.0,120.0],"rpm_to":5000,"confidence":"medium"}}]}
"#;

    fn engines() -> (CarPower, CarPower) {
        let set = CarLimits::read_set(ENGINE_SET).expect("the test set reads");
        let power = |car: &str| (**set.iter().find(|c| c.car == car).unwrap().power.as_ref().unwrap()).clone();
        (power("Peaky"), power("Revvy"))
    }

    fn near(v: f32, target: f32, tol: f32) -> bool {
        !v.is_nan() && (v - target).abs() <= tol
    }

    fn peaky_ratio(peaky: &CarPower) -> impl Fn(i32) -> Option<f32> + '_ {
        move |gear| match (peaky.gears.get(&gear), peaky.gears.get(&(gear + 1))) {
            (Some(a), Some(b)) => Some(b / a),
            _ => None,
        }
    }

    fn shifted(groups: &[(i32, f32, usize)]) -> Vec<(i32, f32)> {
        groups
            .iter()
            .flat_map(|&(gear, rpm, times)| (0..times).map(move |i| (gear, rpm + ((i % 3) as f32 - 1.0) * 20.0)))
            .collect()
    }

    #[test]
    fn the_engine_is_read_and_its_curve_is_straight_between_points() {
        let set = CarLimits::read_set(ENGINE_SET).unwrap();
        let (peaky, revvy) = engines();
        assert_eq!(peaky.curve.len(), 8);
        assert_eq!(peaky.rpm_to, 7500.0);
        assert_eq!(peaky.gears.len(), 5);
        assert!(!peaky.from_game && revvy.from_game);
        assert_eq!(peaky.night_shift[&2], 6750);
        assert_eq!(peaky.confidence, LimitConfidence::High);
        // A car without an engine record has none, and three points are no curve
        assert!(set.iter().find(|c| c.car == "No Engine").unwrap().power.is_none());
        assert!(set.iter().find(|c| c.car == "Half Engine").unwrap().power.is_none());
        assert!(near(peaky.at(5750.0), 197.25, 0.01));
        assert_eq!(peaky.at(3000.0), 112.0);
        assert_eq!(peaky.at(9000.0), 150.5);
        assert!(CarPower::default().at(5000.0).is_nan());
        assert_eq!(peaky.to_string(), "peak 200 W/kg at 6000 rpm, measured to 7500, measured, 20 sessions, High");
    }

    #[test]
    fn where_to_shift_follows_from_the_curve_and_the_step() {
        let (peaky, revvy) = engines();
        let wide = peaky.shift_rpm(155.0 / 200.0).unwrap();
        let close = peaky.shift_rpm(92.0 / 105.0).unwrap();
        assert!(near(wide, 6760.0, 100.0), "{wide}");
        assert!(near(close, 6400.0, 100.0) && close < wide, "{close}");
        // An engine still gaining at the top goes to the limiter in every gear
        assert_eq!(revvy.shift_rpm(0.775), None);
        assert_eq!(revvy.shift_rpm(0.9), None);
        // A step that is no gear step gives no shift point
        assert_eq!(peaky.shift_rpm(0.99), None);
        assert_eq!(peaky.shift_rpm(0.3), None);
        assert_eq!(peaky.shift_rpm(f32::NAN), None);
        // Held to 7400 the next gear would have given a fifth more; at 6000 this gear gives a quarter more
        let (held, at_peak) = (peaky.edge(7400.0, 0.775), peaky.edge(6000.0, 0.775));
        assert!(held < -0.15 && held > -0.30, "{held}");
        assert!(at_peak > 0.20 && at_peak < 0.35, "{at_peak}");
        // The night's own shift points for this engine, found again with the same ratios (within 50 rpm)
        for gear in 2..=5 {
            let mine = peaky.shift_rpm(peaky.gears[&(gear + 1)] / peaky.gears[&gear]).unwrap();
            assert!((mine - peaky.night_shift[&gear] as f32).abs() <= 50.0, "gear {gear}: {mine}");
        }
    }

    #[test]
    fn the_ratios_as_driven_are_the_median_of_the_frames_under_drive() {
        let mut ratios = DrivenRatios::new();
        for _ in 0..39 {
            ratios.add(3, 155.0 * 40.0, 40.0, 0.8, 0.0);
        }
        assert_eq!(ratios.of(3), None, "39 frames in a gear are too few for its ratio");
        for i in 0..30 {
            ratios.add(3, (155.0 + ((i % 3) as f32 - 1.0) * 0.4) * (30.0 + i as f32), 30.0 + i as f32, 1.0, 0.0);
        }
        for _ in 0..8 {
            ratios.add(3, 190.0 * 35.0, 35.0, 1.0, 0.0); // wheelspin: the engine ahead of the road
        }
        for _ in 0..50 {
            ratios.add(3, 120.0 * 35.0, 35.0, 0.0, 0.6); // braking, the clutch in: not under drive
        }
        for _ in 0..50 {
            ratios.add(1, 400.0 * 14.0, 14.0, 1.0, 0.0); // first gear
        }
        assert!(near(ratios.of(3).unwrap(), 155.0, 0.5), "{:?}", ratios.of(3));
        assert_eq!(ratios.of(1), None);
        assert_eq!(ratios.of(4), None);
        ratios.reset();
        assert_eq!(ratios.of(3), None);
    }

    struct Runner {
        watch: ShiftWatch,
        clock: f32,
    }

    impl Runner {
        #[allow(clippy::too_many_arguments)]
        fn run(&mut self, gear: i32, from_rpm: f32, to_rpm: f32, seconds: f32, throttle: f32, brake: f32, speed: f32) {
            let n = (seconds * 20.0) as i32;
            for i in 0..n {
                let rpm = from_rpm + (to_rpm - from_rpm) * i as f32 / (n - 1).max(1) as f32;
                self.watch.add(self.clock, gear, rpm, speed, throttle, brake);
                self.clock += 0.05;
            }
        }
        fn full(&mut self, gear: i32, from_rpm: f32, to_rpm: f32, seconds: f32) {
            self.run(gear, from_rpm, to_rpm, seconds, 1.0, 0.0, 40.0);
        }
    }

    #[test]
    fn shifts_under_full_throttle_are_seen_at_the_engine_speed_just_before() {
        let mut r = Runner { watch: ShiftWatch::new(), clock: 0.0 };
        r.full(3, 5000.0, 7000.0, 1.5);
        r.full(4, 5600.0, 6900.0, 1.5);
        r.full(5, 5800.0, 6500.0, 1.0);
        let shifts = r.watch.shifts().to_vec();
        assert_eq!(shifts.len(), 2, "{shifts:?}");
        assert!(shifts[0].0 == 3 && near(shifts[0].1, 7000.0, 1.0));
        assert!(shifts[1].0 == 4 && near(shifts[1].1, 6900.0, 1.0));

        // A moment of neutral between the gears is looked through
        r.watch.reset();
        r.full(3, 5000.0, 7000.0, 1.5);
        r.full(0, 7000.0, 6000.0, 0.1);
        r.full(4, 5600.0, 6000.0, 0.5);
        assert_eq!(r.watch.shifts(), &[(3, 7000.0)]);

        // A lift before the shift, a downshift, a blip of throttle and the pit lane are no shift points
        r.watch.reset();
        r.full(3, 5000.0, 6200.0, 1.0);
        r.run(3, 6200.0, 6300.0, 0.3, 0.4, 0.0, 40.0);
        r.full(4, 5000.0, 5200.0, 0.5);
        r.full(4, 5200.0, 6800.0, 1.0);
        r.run(3, 7500.0, 7000.0, 0.5, 0.0, 0.8, 40.0);
        r.full(3, 5000.0, 5500.0, 0.2);
        r.full(4, 4300.0, 4400.0, 0.5);
        r.run(2, 5000.0, 7000.0, 1.0, 1.0, 0.0, 8.0);
        r.run(3, 5400.0, 5600.0, 0.5, 1.0, 0.0, 8.0);
        assert!(r.watch.shifts().is_empty(), "{:?}", r.watch.shifts());
    }

    #[test]
    fn the_drivers_shifting_is_judged_in_power_given_away() {
        let (peaky, revvy) = engines();
        let ratio = peaky_ratio(&peaky);
        let judge = |power: &CarPower, groups: &[(i32, f32, usize)], max: f32| ShiftAdvice::judge(power, &ratio, &shifted(groups), max);

        let late = judge(&peaky, &[(2, 7400.0, 4), (3, 7400.0, 6)], 0.0);
        assert!(late.kind == ShiftVerdictKind::Late && late.gear == 3 && late.shifts == 6, "{late:?}");
        assert!(near(late.best_rpm, 6650.0, 120.0) && near(late.driven_rpm, 7400.0, 25.0) && late.cost > 0.10, "{late:?}");
        // 150 rpm past the point on a flat stretch of the curve costs nothing worth a word
        assert_eq!(judge(&peaky, &[(2, 6900.0, 5), (3, 6800.0, 5)], 0.0).kind, ShiftVerdictKind::None);
        let soon = judge(&peaky, &[(2, 5600.0, 6), (3, 5700.0, 4)], 0.0);
        assert!(soon.kind == ShiftVerdictKind::Early && soon.gear == 2 && near(soon.best_rpm, 6760.0, 100.0) && soon.cost > 0.10, "{soon:?}");
        // An engine that gains to the top, shifted at 6000: early, and the target stays under the top of the measurement
        let short = judge(&revvy, &[(2, 6000.0, 5), (3, 6000.0, 5)], 0.0);
        assert!(short.kind == ShiftVerdictKind::Early && short.best_rpm < revvy.rpm_to - 99.0 && short.best_rpm > 7300.0, "{short:?}");
        assert_eq!(judge(&revvy, &[(2, 7400.0, 5), (3, 7420.0, 5)], 0.0).kind, ShiftVerdictKind::None);
        // Nobody is sent past 97% of the game's own maximum engine speed
        let capped = judge(&revvy, &[(2, 6000.0, 5), (3, 6000.0, 5)], 7200.0);
        assert!(capped.kind == ShiftVerdictKind::Early && near(capped.best_rpm, 0.97 * 7200.0, 1.0), "{capped:?}");
        assert_eq!(judge(&revvy, &[(2, 6900.0, 5), (3, 6900.0, 5)], 7200.0).kind, ShiftVerdictKind::None);
        // Seven shifts are too few to call a habit
        assert_eq!(judge(&peaky, &[(2, 7400.0, 3), (3, 7400.0, 4)], 0.0).kind, ShiftVerdictKind::None);
        // A gear shifted twice does not count
        let seven = judge(&peaky, &[(2, 7400.0, 2), (3, 7400.0, 7)], 0.0);
        assert!(seven.kind == ShiftVerdictKind::Late && seven.shifts == 7);
        // Late in one gear and early in another is no habit to name
        assert_eq!(judge(&peaky, &[(2, 7400.0, 5), (3, 5600.0, 5)], 0.0).kind, ShiftVerdictKind::None);
        // Gears without a known ratio cannot be judged
        let unknown = ShiftAdvice::judge(&peaky, |_| None, &shifted(&[(2, 7400.0, 5), (3, 7400.0, 5)]), 0.0);
        assert_eq!(unknown.kind, ShiftVerdictKind::None);
    }

    #[test]
    fn what_carlo_says_when_asked_is_one_of_four_shapes() {
        assert_eq!(ShiftPlan::from(&[]).kind, ShiftPlanKind::Unknown);
        assert_eq!(ShiftPlan::from(&[(2, None), (3, None), (4, None)]).kind, ShiftPlanKind::Limiter);
        assert_eq!(ShiftPlan::from(&[(2, Some(6400.0)), (3, Some(6300.0))]), ShiftPlan::new(ShiftPlanKind::One, 0, 6300, 0));
        assert_eq!(
            ShiftPlan::from(&[(2, None), (3, None), (4, Some(8750.0)), (5, Some(8700.0))]),
            ShiftPlan::new(ShiftPlanKind::FromGear, 4, 8700, 0)
        );
        assert_eq!(
            ShiftPlan::from(&[(2, Some(7250.0)), (3, Some(7150.0)), (4, Some(6950.0)), (5, Some(6950.0))]),
            ShiftPlan::new(ShiftPlanKind::Spread, 0, 7300, 7000)
        );
        assert_eq!(ShiftPlan::hundred(6449.0), 6400);
        assert_eq!(ShiftPlan::hundred(6450.0), 6500);
        assert_eq!(ShiftPlan::hundred(8650.0), 8700);
    }
}
