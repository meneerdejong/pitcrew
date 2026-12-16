//! Port of `Strategy/StrategyCalculator.cs`.
//!
//! Carlo's arithmetic for the race: how much fuel has to go in, when you have to come in, how many litres go in then
//! and whether tyres have to go on.
//!
//! Without state, so the same arithmetic is used before the start (how much to fuel) and halfway through the race
//! (does the plan still hold), and it can be tested on its own.
//!
//! The stints are divided as evenly as possible: that keeps the car light and the tyres evenly loaded. A stop for the
//! weather is fixed in the lap in which it turns; the rest is divided around it. When the whole race fits in the
//! tank, all the fuel goes in at the start and the stops are for tyres only: refuelling costs time in the pits that
//! you then do not have to lose.

use super::tyre_compounds::{self, CompoundKind};
use super::{maxf, minf};
use crate::championship::dotnet::clamp_f32;

/// Why a stop is in the plan. Flags: a stop can have several reasons.
#[derive(Clone, Copy, PartialEq, Eq, Hash, Default)]
pub struct StopReason(u32);

#[allow(non_upper_case_globals)]
impl StopReason {
    pub const None: StopReason = StopReason(0);
    pub const Fuel: StopReason = StopReason(1);
    pub const Tyres: StopReason = StopReason(2);
    pub const Mandatory: StopReason = StopReason(4);
    pub const Weather: StopReason = StopReason(8);

    pub fn bits(self) -> u32 {
        self.0
    }

    /// One of the reasons in `flag` is among this stop's.
    pub fn has(self, flag: StopReason) -> bool {
        self.0 & flag.0 != 0
    }
}

impl std::ops::BitOr for StopReason {
    type Output = StopReason;
    fn bitor(self, other: StopReason) -> StopReason {
        StopReason(self.0 | other.0)
    }
}

impl std::ops::BitOrAssign for StopReason {
    fn bitor_assign(&mut self, other: StopReason) {
        self.0 |= other.0;
    }
}

/// As the C# flags enum prints: "None", "Fuel", "Fuel, Mandatory".
impl std::fmt::Display for StopReason {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        if self.0 == 0 {
            return f.write_str("None");
        }
        let names = [(1, "Fuel"), (2, "Tyres"), (4, "Mandatory"), (8, "Weather")];
        if self.0 & !15 != 0 {
            return write!(f, "{}", self.0);
        }
        let parts: Vec<&str> = names.iter().filter(|(bit, _)| self.0 & bit != 0).map(|(_, name)| *name).collect();
        f.write_str(&parts.join(", "))
    }
}

impl std::fmt::Debug for StopReason {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        std::fmt::Display::fmt(self, f)
    }
}

/// A planned pit stop.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct PlannedStop {
    /// In at the end of this lap, numbered as the game shows the lap ("lap 12 of 25"): you drive lap 12 and then go
    /// into the pits.
    pub lap: i32,

    /// Litres in the tank on arrival, if the plan holds.
    pub fuel_on_arrival: f32,

    /// Litres to add, rounded up. Zero: tyres only (or nothing).
    pub fuel_to_add: f32,

    pub change_tyres: bool,

    /// Which tyre goes on. Unknown = a new set of the same.
    pub compound: CompoundKind,

    pub reason: StopReason,
}

/// Everything the sum needs, before the start or halfway through the race.
#[derive(Debug, Clone, PartialEq)]
pub struct StrategyInput {
    /// Race distance in laps (an estimate in a timed race).
    pub total_laps: f32,

    /// How far we are: laps covered plus the part of the running one. Zero before the start.
    pub progress: f32,

    pub litres_per_lap: f32,

    /// Tank size in litres. Zero: unknown, then no limit.
    pub tank_capacity: f32,

    /// Litres in the tank now. NaN: before the start, then the plan works out how much has to go in.
    pub fuel_now: f32,

    pub reserve_laps: f32,

    /// What goes before lap one (formation lap). Only before the start.
    pub pre_start_litres: f32,

    pub refuelling_allowed: bool,
    pub mandatory_stops_left: i32,
    pub mandatory_tyre_change: bool,

    /// Wear of the worst tyre, 0 = new.
    pub tyre_wear_now: f32,

    /// Wear per lap of the worst tyre. Zero: unknown, or wear is off.
    pub tyre_wear_per_lap: f32,

    /// How far a tyre may wear before it has to come off.
    pub tyre_wear_limit: f32,

    pub compound: CompoundKind,

    /// Which dry tyres the car has. Empty: only the tyre that is on it.
    pub dry_compounds: Vec<CompoundKind>,

    /// Which rain tyre has to go on when it is wet (wet or inter).
    pub wet_compound: CompoundKind,

    pub wet_now: bool,

    /// Lap in which the weather turns. Zero: no turn expected.
    pub weather_change_lap: i32,

    /// True: it is going to rain. False: it dries up.
    pub turns_wet: bool,

    /// A stop that is already settled: called for the rain, to cover an undercut, under a safety car, or because it
    /// has been announced. Zero: none.
    pub forced_stop_lap: i32,
    pub forced_stop_reason: StopReason,

    /// Which tyre has to go on at the settled stop. Unknown: choose.
    pub forced_compound: CompoundKind,
}

impl Default for StrategyInput {
    fn default() -> Self {
        Self {
            total_laps: 0.0,
            progress: 0.0,
            litres_per_lap: 0.0,
            tank_capacity: 0.0,
            fuel_now: f32::NAN,
            reserve_laps: 1.0,
            pre_start_litres: 0.0,
            refuelling_allowed: true,
            mandatory_stops_left: 0,
            mandatory_tyre_change: false,
            tyre_wear_now: 0.0,
            tyre_wear_per_lap: 0.0,
            tyre_wear_limit: 0.5,
            compound: CompoundKind::Unknown,
            dry_compounds: Vec::new(),
            wet_compound: CompoundKind::Wet,
            wet_now: false,
            weather_change_lap: 0,
            turns_wet: false,
            forced_stop_lap: 0,
            forced_stop_reason: StopReason::None,
            forced_compound: CompoundKind::Unknown,
        }
    }
}

/// The plan: how much fuel, which stops, and how tight it is.
#[derive(Debug, Clone, PartialEq)]
pub struct StrategyResult {
    pub pre_race: bool,
    pub total_laps: f32,
    pub laps_to_go: f32,
    pub litres_per_lap: f32,

    /// Litres needed from now to the flag, with the margin.
    pub litres_to_finish: f32,

    /// Before the start: how much has to go in the tank.
    pub start_fuel: f32,

    pub stops: Vec<PlannedStop>,

    /// Above zero: save this many litres a lap, because refuelling is not possible (enough).
    pub fuel_save_per_lap: f32,

    /// Litres left at the flag when the plan is followed (the margin).
    pub margin_at_flag: f32,

    /// How many litres are short to the flag (with margin) when you do not stop. When that is only a little, saving
    /// is cheaper than a stop.
    pub litres_short_without_stop: f32,

    /// Wear of the worst tyre at the flag. NaN: unknown.
    pub tyre_wear_at_flag: f32,
}

impl StrategyResult {
    pub fn next_stop(&self) -> Option<&PlannedStop> {
        self.stops.first()
    }
}

const ENDLESS: f32 = 1e6;

struct Segment {
    start: f32,
    end: f32,
    first_max: f32,
    later_max: f32,
    binding: StopReason,
    extra: i32,
    mandatory_added: i32,
}

pub fn plan(i: &StrategyInput) -> StrategyResult {
    let pre = i.fuel_now.is_nan();
    let lpl = maxf(i.litres_per_lap, 0.01);
    let reserve = i.reserve_laps * lpl;
    let cap = if i.tank_capacity > 0.0 { i.tank_capacity } else { ENDLESS };
    let progress = clamp_f32(i.progress, 0.0, maxf(0.0, i.total_laps));
    let to_go = maxf(0.0, i.total_laps - progress);
    let pre_start = if pre { i.pre_start_litres } else { 0.0 };

    let mut r = StrategyResult {
        pre_race: pre,
        total_laps: i.total_laps,
        laps_to_go: to_go,
        litres_per_lap: i.litres_per_lap,
        litres_to_finish: to_go * lpl + reserve + pre_start,
        start_fuel: 0.0,
        stops: Vec::new(),
        fuel_save_per_lap: 0.0,
        margin_at_flag: 0.0,
        litres_short_without_stop: 0.0,
        tyre_wear_at_flag: f32::NAN,
    };
    if to_go <= 0.01 {
        return r;
    }

    let lap_in_progress = progress.floor() as i32 + 1;
    let finish_lap = (i.total_laps - 0.001).ceil() as i32;
    let refuel = i.refuelling_allowed;

    // How many laps a stint may last, on fuel and on tyres.
    let first_fuel = if pre { cap - pre_start } else { i.fuel_now };
    let fuel_laps_first = if refuel { maxf(0.0, (first_fuel - reserve) / lpl) } else { ENDLESS };
    let fuel_laps_later = if refuel { maxf(0.5, (cap - reserve) / lpl) } else { ENDLESS };
    let wpl = i.tyre_wear_per_lap;
    let tyre_laps_first = if wpl > 0.0 { maxf(0.0, (i.tyre_wear_limit - i.tyre_wear_now) / wpl) } else { ENDLESS };
    let tyre_laps_later = if wpl > 0.0 { maxf(0.5, i.tyre_wear_limit / wpl) } else { ENDLESS };

    // When the whole race fits in one tank, nobody refuels on the way.
    let available = if pre { cap - pre_start } else { i.fuel_now };
    let fits_in_tank = to_go * lpl + reserve <= available + 0.01;
    r.litres_short_without_stop = maxf(0.0, to_go * lpl + reserve - available);

    // ── Fixed stops: the weather (forecast), and what has been called already ──
    let mut fixed_stops: Vec<(f32, StopReason)> = Vec::new();
    if i.weather_change_lap > 0
        && (if i.turns_wet { !i.wet_now } else { i.wet_now })
        && finish_lap - i.weather_change_lap >= 2
    {
        let lap = i.weather_change_lap.max(lap_in_progress);
        if lap < finish_lap {
            fixed_stops.push((lap as f32, StopReason::Weather));
        }
    }
    if i.forced_stop_lap >= lap_in_progress
        && i.forced_stop_lap < finish_lap
        && fixed_stops.iter().all(|f| f.0 as i32 != i.forced_stop_lap)
    {
        fixed_stops.push((
            i.forced_stop_lap as f32,
            if i.forced_stop_reason == StopReason::None { StopReason::Fuel } else { i.forced_stop_reason },
        ));
    }
    fixed_stops.sort_by(|a, b| a.0.total_cmp(&b.0));

    // ── Stretches between the fixed points, each with enough stops for fuel and tyres ──
    let mut points = vec![progress];
    points.extend(fixed_stops.iter().map(|f| f.0));
    points.push(i.total_laps);

    let mut segments: Vec<Segment> = Vec::new();
    for k in 0..points.len() - 1 {
        let len = points[k + 1] - points[k];
        let first = k == 0;
        let mut fuel_max = if first { fuel_laps_first } else { fuel_laps_later };
        let tyre_max = if first { tyre_laps_first } else { tyre_laps_later };
        if fits_in_tank {
            fuel_max = ENDLESS;
        }
        let first_max = minf(fuel_max, tyre_max);
        let later_max = minf(if fits_in_tank { ENDLESS } else { fuel_laps_later }, tyre_laps_later);
        let extra = if len <= first_max + 0.001 {
            0
        } else {
            ((len - first_max) / maxf(later_max, 0.5) - 0.001).ceil() as i32
        };
        segments.push(Segment {
            start: points[k],
            end: points[k + 1],
            first_max,
            later_max,
            binding: if fuel_max <= tyre_max { StopReason::Fuel } else { StopReason::Tyres },
            extra,
            mandatory_added: 0,
        });
    }

    // Mandatory stops that are not in there by themselves yet: in the longest stretch.
    let planned = fixed_stops.len() as i32 + segments.iter().map(|s| s.extra).sum::<i32>();
    let mut extra = i.mandatory_stops_left - planned;
    while extra > 0 {
        let mut longest = 0;
        let length = |s: &Segment| (s.end - s.start) / (s.extra + 1) as f32;
        for (k, s) in segments.iter().enumerate() {
            if length(s) > length(&segments[longest]) {
                longest = k;
            }
        }
        segments[longest].extra += 1;
        segments[longest].mandatory_added += 1;
        extra -= 1;
    }

    // ── Dividing: as evenly as possible, but never longer than the tank or the tyre allows ──
    let mut stops: Vec<PlannedStop> = Vec::new();
    for (k, seg) in segments.iter().enumerate() {
        for lap in distribute(seg, lap_in_progress, finish_lap, i.mandatory_stops_left > 0) {
            let reason = if seg.mandatory_added > 0 && seg.extra - seg.mandatory_added <= 0 {
                StopReason::Mandatory
            } else {
                seg.binding
            };
            stops.push(PlannedStop { lap, reason, ..Default::default() });
        }
        if k < fixed_stops.len() {
            stops.push(PlannedStop { lap: fixed_stops[k].0 as i32, reason: fixed_stops[k].1, ..Default::default() });
        }
    }

    // Two stops in the same lap become one.
    let mut merged: Vec<PlannedStop> = Vec::new();
    for s in stops {
        match merged.iter_mut().find(|m| m.lap == s.lap) {
            Some(m) => m.reason |= s.reason,
            None => merged.push(s),
        }
    }
    merged.sort_by_key(|s| s.lap);
    let mut stops = merged;
    if i.mandatory_stops_left > 0 {
        for s in stops.iter_mut().take(i.mandatory_stops_left as usize) {
            s.reason |= StopReason::Mandatory;
        }
    }

    // ── Fuel at the start ──
    let mut fuel;
    if pre {
        let start = if !refuel || fits_in_tank || stops.is_empty() {
            minf(cap, to_go * lpl + reserve + pre_start)
        } else {
            minf(cap, (stops[0].lap as f32 - progress) * lpl + reserve + pre_start)
        };
        r.start_fuel = start.ceil();
        fuel = r.start_fuel - pre_start;
    } else {
        fuel = i.fuel_now;
    }

    // ── Along the stops: what is left, what has to go in, which tyres ──
    let mut pos = progress;
    let mut wear = i.tyre_wear_now;
    let mut compound = i.compound;
    let mut wet = i.wet_now;
    for k in 0..stops.len() {
        let next = if k + 1 < stops.len() { stops[k + 1].lap as f32 } else { i.total_laps };
        let s = &mut stops[k];
        let laps = s.lap as f32 - pos;
        fuel -= laps * lpl;
        wear += laps * maxf(wpl, 0.0);
        s.fuel_on_arrival = maxf(0.0, fuel);

        let next_laps = next - s.lap as f32;

        if refuel && !fits_in_tank {
            let need = next_laps * lpl + reserve;
            let add = clamp_f32(need - fuel, 0.0, maxf(0.0, cap - fuel));
            if add > 0.05 {
                s.fuel_to_add = add.ceil();
                fuel += s.fuel_to_add;
            }
        }

        let forced = s.lap == i.forced_stop_lap && i.forced_compound != CompoundKind::Unknown;
        if forced {
            wet = tyre_compounds::is_wet(i.forced_compound);
        } else if s.reason.has(StopReason::Weather) {
            wet = i.turns_wet;
        }
        let change = s.reason.has(StopReason::Weather)
            || forced
            || (s.reason.has(StopReason::Mandatory) && i.mandatory_tyre_change)
            || s.reason.has(StopReason::Tyres)
            || (wpl > 0.0 && wear + next_laps * wpl > i.tyre_wear_limit * 0.9);
        if change {
            s.change_tyres = true;
            s.compound = if forced {
                i.forced_compound
            } else if wet {
                i.wet_compound
            } else {
                choose_dry(i, compound, next_laps)
            };
            if s.compound != CompoundKind::Unknown {
                compound = s.compound;
            }
            wear = 0.0;
        }
        pos = s.lap as f32;
    }

    fuel -= (i.total_laps - pos) * lpl;
    r.margin_at_flag = fuel;
    if wpl > 0.0 {
        r.tyre_wear_at_flag = wear + (i.total_laps - pos) * wpl;
    }
    // Without refuelling, saving is the only way out; the margin may be used up for it.
    if !refuel && r.litres_short_without_stop > 0.0 {
        r.fuel_save_per_lap = r.litres_short_without_stop / maxf(to_go, 0.5);
    }

    r.stops = stops;
    r
}

/// The softest dry tyre that makes the next stint. The wear of the tyre that is on the car is measured; the others
/// are estimated from it.
fn choose_dry(i: &StrategyInput, current: CompoundKind, stint_laps: f32) -> CompoundKind {
    let options: Vec<CompoundKind> =
        i.dry_compounds.iter().copied().filter(|c| !tyre_compounds::is_wet(*c) && *c != CompoundKind::Unknown).collect();
    let basis =
        if tyre_compounds::is_wet(current) || current == CompoundKind::Unknown { CompoundKind::Medium } else { current };
    if options.is_empty() {
        return if tyre_compounds::is_wet(current) { CompoundKind::Unknown } else { current };
    }
    if i.tyre_wear_per_lap <= 0.0 || tyre_compounds::is_wet(current) {
        return if options.contains(&basis) { basis } else { options[0] };
    }

    for kind in [CompoundKind::Soft, CompoundKind::Medium, CompoundKind::Hard] {
        if !options.contains(&kind) {
            continue;
        }
        let rate = i.tyre_wear_per_lap * tyre_compounds::life_factor(basis) / tyre_compounds::life_factor(kind);
        if i.tyre_wear_limit / rate >= stint_laps * 1.05 {
            return kind;
        }
    }
    // The longest-lived one, the first of them in the car's list.
    let mut best = options[0];
    for kind in &options[1..] {
        if tyre_compounds::life_factor(*kind) > tyre_compounds::life_factor(best) {
            best = *kind;
        }
    }
    best
}

/// The laps in which you come in, divided evenly over the stretch.
fn distribute(seg: &Segment, lap_in_progress: i32, finish_lap: i32, mandatory_pending: bool) -> Vec<i32> {
    let mut laps = Vec::new();
    if seg.extra <= 0 {
        return laps;
    }

    let mut prev = seg.start;
    let mut last = seg.start.floor() as i32;

    // One stop for fuel only, and after the stop there is only a small stretch left: a splash-and-dash. That one as
    // late as the tank allows: then you know the most (saving may still make it, or a safety car comes) and nothing
    // is lost.
    let len0 = seg.end - seg.start;
    // Not when a mandatory stop is still to come: that stop has to happen anyway, and pushing it (and the fuel with
    // it) to the last lap because the tank is a few tenths short made Carlo announce "box in lap 21 of 22" in the
    // third real drive.
    let splash = seg.extra == 1
        && seg.binding == StopReason::Fuel
        && seg.mandatory_added == 0
        && !mandatory_pending
        && seg.first_max < len0
        && len0 - seg.first_max <= 0.4 * len0;

    for k in 1..=seg.extra {
        let stints_left = seg.extra - k + 2;
        let ideal = if splash { seg.first_max } else { (seg.end - prev) / stints_left as f32 };
        let max = if k == 1 { seg.first_max } else { seg.later_max };
        let len = minf(ideal, max);
        let mut lap = (prev + len + 0.001).floor() as i32;
        lap = lap.max(lap_in_progress.max(last + 1));
        lap = lap.min(finish_lap - 1);
        if lap <= last {
            break;
        }
        laps.push(lap);
        last = lap;
        prev = lap as f32;
    }
    laps
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::setup::text::round_trip_f32 as r;
    use crate::strategy::race_plan::tests::{section, GOLDEN};

    use CompoundKind::{Hard, Inter, Medium, Soft, Wet};

    /// The cases of tools/carlo-sim (`--plan-test`) and more: every branch of the plan.
    fn inputs() -> Vec<(&'static str, StrategyInput)> {
        let d = StrategyInput::default;
        vec![
            ("25 laps, 2.4 l, tank 100", StrategyInput { total_laps: 25.0, litres_per_lap: 2.4, tank_capacity: 100.0, ..d() }),
            ("60 laps, 3.0 l, tank 100", StrategyInput { total_laps: 60.0, litres_per_lap: 3.0, tank_capacity: 100.0, ..d() }),
            (
                "100 laps, tyres 1% a lap",
                StrategyInput {
                    total_laps: 100.0,
                    litres_per_lap: 3.0,
                    tank_capacity: 100.0,
                    tyre_wear_per_lap: 0.01,
                    compound: Medium,
                    dry_compounds: vec![Soft, Medium, Hard],
                    ..d()
                },
            ),
            (
                "40 laps, no refuelling",
                StrategyInput { total_laps: 40.0, litres_per_lap: 2.6, tank_capacity: 100.0, refuelling_allowed: false, ..d() },
            ),
            (
                "20 laps, one mandatory stop with tyres",
                StrategyInput {
                    total_laps: 20.0,
                    litres_per_lap: 2.0,
                    tank_capacity: 100.0,
                    mandatory_stops_left: 1,
                    mandatory_tyre_change: true,
                    compound: Medium,
                    dry_compounds: vec![Soft, Medium],
                    ..d()
                },
            ),
            (
                "25 laps, rain around lap 12",
                StrategyInput {
                    total_laps: 25.0,
                    litres_per_lap: 2.4,
                    tank_capacity: 100.0,
                    weather_change_lap: 12,
                    turns_wet: true,
                    ..d()
                },
            ),
            (
                "live: 9.4 of 25 done, 34 l",
                StrategyInput {
                    total_laps: 25.0,
                    progress: 9.4,
                    fuel_now: 34.0,
                    litres_per_lap: 2.4,
                    tank_capacity: 100.0,
                    ..d()
                },
            ),
            (
                "live: forced stop lap 9 for wets",
                StrategyInput {
                    total_laps: 25.0,
                    progress: 7.3,
                    fuel_now: 60.0,
                    litres_per_lap: 4.0,
                    tank_capacity: 100.0,
                    forced_stop_lap: 9,
                    forced_stop_reason: StopReason::Weather,
                    forced_compound: Wet,
                    ..d()
                },
            ),
            (
                "splash and dash",
                StrategyInput { total_laps: 30.0, litres_per_lap: 3.0, tank_capacity: 75.0, ..d() },
            ),
            (
                "a few tenths short with a mandatory stop",
                StrategyInput {
                    total_laps: 22.0,
                    litres_per_lap: 4.4,
                    tank_capacity: 95.0,
                    mandatory_stops_left: 1,
                    ..d()
                },
            ),
            (
                "three mandatory stops",
                StrategyInput {
                    total_laps: 30.0,
                    litres_per_lap: 2.0,
                    tank_capacity: 100.0,
                    mandatory_stops_left: 3,
                    mandatory_tyre_change: true,
                    tyre_wear_per_lap: 0.02,
                    compound: Soft,
                    dry_compounds: vec![Soft, Hard],
                    ..d()
                },
            ),
            (
                "tyres give out before the fuel",
                StrategyInput {
                    total_laps: 50.0,
                    litres_per_lap: 1.5,
                    tank_capacity: 120.0,
                    tyre_wear_per_lap: 0.03,
                    tyre_wear_now: 0.1,
                    compound: Soft,
                    dry_compounds: vec![Soft, Medium, Hard],
                    ..d()
                },
            ),
            (
                "drying from a wet start",
                StrategyInput {
                    total_laps: 35.0,
                    litres_per_lap: 2.8,
                    tank_capacity: 60.0,
                    wet_now: true,
                    weather_change_lap: 10,
                    turns_wet: false,
                    compound: Wet,
                    dry_compounds: vec![Medium, Hard],
                    tyre_wear_per_lap: 0.012,
                    ..d()
                },
            ),
            (
                "no tank size known",
                StrategyInput { total_laps: 18.0, litres_per_lap: 3.3, pre_start_litres: 2.5, ..d() },
            ),
            (
                "timed race, 27.4 laps, formation lap",
                StrategyInput {
                    total_laps: 27.4,
                    litres_per_lap: 3.65,
                    tank_capacity: 65.0,
                    pre_start_litres: 3.0,
                    reserve_laps: 1.5,
                    ..d()
                },
            ),
            (
                "live: almost home",
                StrategyInput {
                    total_laps: 20.0,
                    progress: 19.995,
                    fuel_now: 3.0,
                    litres_per_lap: 2.0,
                    tank_capacity: 50.0,
                    ..d()
                },
            ),
            (
                "live: short without refuelling",
                StrategyInput {
                    total_laps: 20.0,
                    progress: 12.5,
                    fuel_now: 14.0,
                    litres_per_lap: 2.2,
                    tank_capacity: 50.0,
                    refuelling_allowed: false,
                    ..d()
                },
            ),
            (
                "live: forced stop without a tyre, rain forecast in the same lap",
                StrategyInput {
                    total_laps: 40.0,
                    progress: 10.2,
                    fuel_now: 30.0,
                    litres_per_lap: 2.5,
                    tank_capacity: 80.0,
                    forced_stop_lap: 15,
                    weather_change_lap: 15,
                    turns_wet: true,
                    wet_compound: Inter,
                    tyre_wear_per_lap: 0.015,
                    tyre_wear_now: 0.2,
                    compound: Medium,
                    dry_compounds: vec![Medium],
                    ..d()
                },
            ),
            (
                "live: forced stop and rain later",
                StrategyInput {
                    total_laps: 40.0,
                    progress: 10.2,
                    fuel_now: 30.0,
                    litres_per_lap: 2.5,
                    tank_capacity: 80.0,
                    forced_stop_lap: 12,
                    forced_stop_reason: StopReason::Tyres,
                    weather_change_lap: 25,
                    turns_wet: true,
                    tyre_wear_per_lap: 0.015,
                    tyre_wear_now: 0.2,
                    compound: Hard,
                    dry_compounds: vec![Soft, Medium, Hard],
                    ..d()
                },
            ),
            (
                "live: on wets, no dry tyres known",
                StrategyInput {
                    total_laps: 30.0,
                    progress: 3.0,
                    fuel_now: 20.0,
                    litres_per_lap: 3.0,
                    tank_capacity: 45.0,
                    wet_now: true,
                    weather_change_lap: 8,
                    compound: Wet,
                    ..d()
                },
            ),
            (
                "long race, small tank, fast wear",
                StrategyInput {
                    total_laps: 120.0,
                    litres_per_lap: 4.1,
                    tank_capacity: 55.0,
                    tyre_wear_per_lap: 0.021,
                    compound: Medium,
                    dry_compounds: vec![Hard, Medium, Soft],
                    mandatory_stops_left: 2,
                    ..d()
                },
            ),
            ("no race at all", StrategyInput { litres_per_lap: 2.0, tank_capacity: 50.0, ..d() }),
        ]
    }

    fn show(title: &str, input: &StrategyInput) -> Vec<String> {
        let p = plan(input);
        let mut lines = vec![format!(
            "{title}: need {} start {} margin {} short {} save {} togo {} wear {} pre {}",
            r(p.litres_to_finish),
            r(p.start_fuel),
            r(p.margin_at_flag),
            r(p.litres_short_without_stop),
            r(p.fuel_save_per_lap),
            r(p.laps_to_go),
            r(p.tyre_wear_at_flag),
            p.pre_race
        )];
        for s in &p.stops {
            lines.push(format!(
                "  stop {} ({}) arrive {} add {} tyres {} {}",
                s.lap,
                s.reason,
                r(s.fuel_on_arrival),
                r(s.fuel_to_add),
                s.change_tyres,
                s.compound
            ));
        }
        lines
    }

    #[test]
    fn plans_are_the_csharp_plans_number_for_number() {
        let ours: Vec<String> = inputs().iter().flat_map(|(title, input)| show(title, input)).collect();
        let theirs = section(GOLDEN, "strategy");
        assert_eq!(ours.len(), theirs.len(), "{ours:#?}");
        for (a, b) in ours.iter().zip(theirs) {
            assert_eq!(a, b);
        }
    }

    #[test]
    fn a_race_that_fits_in_the_tank_needs_no_stop() {
        let p = plan(&StrategyInput { total_laps: 25.0, litres_per_lap: 2.4, tank_capacity: 100.0, ..Default::default() });
        assert!(p.pre_race && p.stops.is_empty() && p.next_stop().is_none());
        // 25 laps and one in reserve at 2.4 litres: 62.4, rounded up.
        assert_eq!(p.start_fuel, 63.0);
        assert!(p.tyre_wear_at_flag.is_nan());
    }

    #[test]
    fn a_mandatory_stop_with_tyres_is_planned_and_marked() {
        let (_, input) = inputs().remove(4);
        let p = plan(&input);
        assert_eq!(p.stops.len(), 1);
        let stop = p.next_stop().unwrap();
        assert_eq!(stop.lap, 10);
        assert!(stop.reason.has(StopReason::Mandatory) && stop.change_tyres);
        assert_eq!(stop.fuel_to_add, 0.0, "the race fits in the tank: the stop is for tyres only");
    }

    #[test]
    fn stop_reasons_print_as_the_csharp_flags() {
        assert_eq!(StopReason::None.to_string(), "None");
        assert_eq!(StopReason::Fuel.to_string(), "Fuel");
        assert_eq!((StopReason::Mandatory | StopReason::Fuel).to_string(), "Fuel, Mandatory");
        assert_eq!((StopReason::Weather | StopReason::Tyres | StopReason::Fuel).to_string(), "Fuel, Tyres, Weather");
        let mut reason = StopReason::Tyres;
        reason |= StopReason::Weather;
        assert!(reason.has(StopReason::Weather) && !reason.has(StopReason::Fuel));
        assert_eq!(reason.bits(), 10);
    }
}
