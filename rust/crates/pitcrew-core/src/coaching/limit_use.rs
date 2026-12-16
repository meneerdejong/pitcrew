//! Port of `Coaching/LimitUse.cs`.

use std::fmt;

use super::car_limits::{CarLimit, LimitConfidence};
use super::shared::{cornering_band, CornerPass, GripBand};
use super::text::fixed;

/// What one corner asks of the car: the hardest cornering of the driver's usual pass, as a share of what the car holds
/// at that speed ([`CarLimit::lat_at`]). 1 = all of it.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct CornerUse {
    pub turn: i32,
    pub band: GripBand,
    /// The speed where the pass corners hardest.
    pub kph: f32,
    pub share: f32,
    /// How many passes of this session it is the median of.
    pub passes: i32,
}

/// What the driver uses of the car in one kind of corner (the median over its corners), or under braking.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct BandUse {
    pub band: GripBand,
    pub share: f32,
    pub corners: i32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum LimitVerdictKind {
    /// Nothing to say: no limit for this car, too few passes, or nothing stands out.
    #[default]
    None,
    /// One kind of corner where the driver uses clearly less of the car than in the others.
    CornersWeak,
    /// The corners are used, the brakes are not.
    BrakingWeak,
    /// The same share of the car in every kind of corner, and on the brakes: the time left is not in more commitment.
    AllUsed,
}

/// What [`LimitUse::judge`] makes of a session against the car.
#[derive(Debug, Clone, PartialEq)]
pub struct LimitVerdict {
    pub kind: LimitVerdictKind,
    /// The band the verdict is about.
    pub band: GripBand,
    /// The share in use there, in percent of what the driver himself shows the car to hold in his best kind of corner
    /// (see [`LimitUse`]): "84" is 84% of the grip the car has at that speed, on these tyres, today.
    pub percent: f32,
    /// Every band that could be measured (cornering bands, and braking when it could), for the log.
    pub bands: Vec<BandUse>,
    /// Every corner that could be measured.
    pub corners: Vec<CornerUse>,
}

impl LimitVerdict {
    pub fn nothing() -> LimitVerdict {
        LimitVerdict { kind: LimitVerdictKind::None, band: GripBand::default(), percent: f32::NAN, bands: Vec::new(), corners: Vec::new() }
    }

    /// The share in use in a band, in percent of the driver's best kind of corner (what `percent` is for the verdict's
    /// own band); NaN when the band or a cornering band could not be measured.
    pub fn relative_percent(&self, band: GripBand) -> f32 {
        let (mut best, mut own) = (f32::NAN, f32::NAN);
        for b in &self.bands {
            if b.band == band {
                own = b.share;
            }
            if b.band != GripBand::Braking && (best.is_nan() || b.share > best) {
                best = b.share;
            }
        }
        if best > 0.0 {
            own / best * 100.0
        } else {
            f32::NAN
        }
    }
}

impl fmt::Display for LimitVerdict {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{:?}", self.kind)?;
        if !matches!(self.kind, LimitVerdictKind::None | LimitVerdictKind::AllUsed) {
            write!(f, " {:?} {}%", self.band, fixed(self.percent as f64, 0))?;
        }
        let bands: Vec<String> = self
            .bands
            .iter()
            .map(|b| format!("{:?} {}% ({})", b.band, fixed((b.share * 100.0) as f64, 0), b.corners))
            .collect();
        let corners: Vec<String> = self
            .corners
            .iter()
            .map(|c| format!("T{}:{}km/h={}%", c.turn, fixed(c.kph as f64, 0), fixed((c.share * 100.0) as f64, 0)))
            .collect();
        write!(f, " [{}] {}", bands.join(", "), corners.join(" "))
    }
}

/// How much of the car the driver uses, corner by corner: the hardest cornering of his usual pass against what the car
/// holds at that speed ([`CarLimit`], the car as every PitCrew driver drove it), and the hardest braking of each real
/// braking zone against what the car stops with at that speed.
///
/// Per corner and not per lap: a lap whose only fast corners are flat kinks (Laguna Seca) shows little cornering force
/// above 160 km/h whoever drives it, and a flowing lap with two real stops (Suzuka) little braking; a count over the
/// whole lap called both a careful driver (the owner's recorded sessions, replayed 10 November 2026).
///
/// The level of the driver and the car's record can differ for reasons that are not the driver: a harder tyre, a full
/// tank, a cold track, less wing, a record made by few. So the verdict never rests on the level. The driver's best
/// kind of corner is taken as what the car holds today, and a kind of corner is weak when it is clearly behind that
/// one, in the same session on the same tyres: that difference is his. What the car's record adds is the shape: how
/// much more it holds at 200 km/h than at 100, the grip that comes from the air and has to be trusted before it is
/// felt.
pub struct LimitUse;

const CORNER_BANDS: [GripBand; 3] = [GripBand::Slow, GripBand::Medium, GripBand::Fast];

impl LimitUse {
    /// Valid passes of a corner in the session before it counts.
    pub const MIN_PASSES: usize = 3;
    /// A kind of corner is weak from this share of the driver's best kind down (two corners or more of that kind)...
    pub const WEAK_BELOW: f32 = 0.90;
    /// ...and when it is one corner only, which may be a crest or an off-camber one, from this.
    pub const WEAK_BELOW_SINGLE: f32 = 0.85;
    /// Whatever the others do, a kind of corner at this share of the car's own record or more is not weak.
    pub const NOT_WEAK_FROM: f32 = 0.97;
    /// Braking is weak from this share of the driver's best kind of corner down. Further off than a corner has to be:
    /// braking varies more from lap to lap, and a zone that runs downhill shows less deceleration for the same work of
    /// the tyres (the slope is not in the measure; Laguna Seca's zones came out at 0.85 for a driver who braked
    /// normally).
    pub const BRAKING_WEAK_BELOW: f32 = 0.82;
    /// From this share in every kind of corner (and 0.90 on the brakes) the driver uses the car evenly.
    pub const ALL_FROM: f32 = 0.95;
    /// "All used" is only said when the best kind of corner is at least this share of the car's own record.
    pub const ALL_NEEDS_LEVEL: f32 = 0.90;
    /// A braking zone counts when the car loses at least this share of its speed in it (a real stop, not a dab).
    pub const REAL_STOP_SHARE: f32 = 0.25;
    /// The car loses at least this much speed (m/s) into a corner of its own.
    pub const SLOWS_BY: f32 = 1.5;

    /// The car's record can carry a verdict: its own with medium confidence, or its class's with high (the shape of a
    /// class is shared).
    pub fn usable(limit: Option<&CarLimit>) -> bool {
        limit.is_some_and(|l| {
            l.lat.len() >= 3
                && l.confidence >= if l.from_class { LimitConfidence::High } else { LimitConfidence::Medium }
        })
    }

    /// A corner the driver brakes or lifts for: one the car's grip decides, not the throttle pedal.
    pub fn slows_for<R: CornerPass>(run: &R) -> bool {
        run.braked() || run.lift_point().is_some()
    }

    /// A corner of its own: the driver really slows for it, picks the throttle up again in it and leaves it faster
    /// than its slowest point. A kink in the braking zone of the next corner (Zandvoort's Gerlach before Hugenholtz)
    /// is driven through on the brakes, and a curve the car accelerates through with a breath off the throttle (the
    /// Hunserug after it) is the engine's, not the tyres': their cornering force says nothing about what the driver
    /// dares.
    pub fn own_corner<R: CornerPass>(run: &R) -> bool {
        Self::slows_for(run)
            && run.throttle_on().is_some()
            && run.exit_speed() > run.min_speed() + 0.5
            && run.entry_speed() - run.min_speed() >= Self::SLOWS_BY
    }

    /// "All of the car is used" can be said: the car's own record, made by enough drivers. With a record made by one
    /// or two, the driver may be most of it himself (the owner's own sessions are a third of the archive), and he
    /// would be told he is on the limit of a car nobody else has explored.
    pub fn can_say_all_used(limit: &CarLimit) -> bool {
        !limit.from_class && limit.confidence == LimitConfidence::High
    }

    /// The corners of a session against the car: per corner the median over its valid passes that were a corner of
    /// their own ([`own_corner`](Self::own_corner)) with no other car in them, each against what the car holds at
    /// that speed under the load the road put on the tyres there ([`CarLimit::holds_at`]).
    pub fn corners<R: CornerPass>(limit: &CarLimit, runs_per_turn: &[&[R]]) -> Vec<CornerUse> {
        let mut corners = Vec::new();
        for runs in runs_per_turn {
            let mut shares = Vec::new();
            let mut speeds = Vec::new();
            for r in runs.iter() {
                if !r.valid()
                    || r.in_traffic()
                    || !Self::own_corner(r)
                    || r.peak_lat().is_nan()
                    || r.peak_lat_speed().is_nan()
                    || r.peak_lat() <= 0.0
                {
                    continue;
                }
                let holds = limit.holds_at(r.peak_lat_speed() * 3.6, r.peak_lat_vert());
                if holds.is_nan() || holds <= 0.0 {
                    continue;
                }
                shares.push(r.peak_lat() / holds);
                speeds.push(r.peak_lat_speed());
            }
            if shares.len() < Self::MIN_PASSES {
                continue;
            }
            let speed = median(&speeds);
            corners.push(CornerUse {
                turn: runs[0].turn_number(),
                band: cornering_band(speed),
                kph: speed * 3.6,
                share: median(&shares),
                passes: shares.len() as i32,
            });
        }
        corners
    }

    /// The braking of a session against the car: per real braking zone the median over its passes of the hardest
    /// deceleration against what the car stops with at that speed; over the zones the upper quartile, since the
    /// hardest stops show what the driver dares. NaN with fewer than two zones. With it: how many zones counted.
    pub fn braking<R: CornerPass>(limit: &CarLimit, runs_per_turn: &[&[R]]) -> (f32, i32) {
        let mut per_zone: Vec<f32> = Vec::new();
        for runs in runs_per_turn {
            let mut shares = Vec::new();
            for r in runs.iter() {
                if !r.valid() || r.in_traffic() || !r.braked() || r.peak_decel().is_nan() || r.peak_decel_speed().is_nan() {
                    continue;
                }
                if r.entry_speed() < 25.0 || r.entry_speed() - r.min_speed() < Self::REAL_STOP_SHARE * r.entry_speed() {
                    continue;
                }
                let stops = limit.brake_at(r.peak_decel_speed() * 3.6);
                if stops.is_nan() || stops <= 0.0 {
                    continue;
                }
                shares.push(r.peak_decel() / stops);
            }
            if shares.len() >= Self::MIN_PASSES {
                per_zone.push(median(&shares));
            }
        }
        let zones = per_zone.len();
        if zones < 2 {
            return (f32::NAN, zones as i32);
        }
        per_zone.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let at = (zones - 1).min((0.75 * (zones - 1) as f32).ceil() as usize);
        (per_zone[at], zones as i32)
    }

    /// The verdict over a session's passes (per turn, as the corner coach keeps them).
    pub fn judge<R: CornerPass>(limit: Option<&CarLimit>, runs_per_turn: &[&[R]]) -> LimitVerdict {
        let Some(limit) = limit.filter(|l| Self::usable(Some(*l))) else {
            return LimitVerdict::nothing();
        };
        let all: Vec<&[R]> = runs_per_turn.iter().copied().filter(|r| !r.is_empty()).collect();
        let corners = Self::corners(limit, &all);
        let mut bands: Vec<BandUse> = Vec::new();
        for band in CORNER_BANDS {
            let in_band: Vec<f32> = corners.iter().filter(|c| c.band == band).map(|c| c.share).collect();
            if !in_band.is_empty() {
                bands.push(BandUse { band, share: median(&in_band), corners: in_band.len() as i32 });
            }
        }
        let (braking, zones) = if limit.brake.len() >= 3 { Self::braking(limit, &all) } else { (f32::NAN, 0) };
        let corner_bands = bands.clone();
        if !braking.is_nan() {
            bands.push(BandUse { band: GripBand::Braking, share: braking, corners: zones });
        }
        let none = |bands: Vec<BandUse>, corners: Vec<CornerUse>| LimitVerdict {
            kind: LimitVerdictKind::None,
            band: GripBand::default(),
            percent: f32::NAN,
            bands,
            corners,
        };
        if corner_bands.len() < 2 {
            return none(bands, corners);
        }

        // The first of the highest and the first of the lowest, as MaxBy and MinBy give them
        let (mut best, mut weak) = (corner_bands[0], corner_bands[0]);
        for b in &corner_bands[1..] {
            if b.share > best.share {
                best = *b;
            }
            if b.share < weak.share {
                weak = *b;
            }
        }
        let rel = weak.share / best.share;
        if rel <= (if weak.corners >= 2 { Self::WEAK_BELOW } else { Self::WEAK_BELOW_SINGLE }) && weak.share < Self::NOT_WEAK_FROM {
            return LimitVerdict { kind: LimitVerdictKind::CornersWeak, band: weak.band, percent: rel * 100.0, bands, corners };
        }

        let rel_braking = if braking.is_nan() { f32::NAN } else { braking / best.share };
        if !rel_braking.is_nan() && rel_braking <= Self::BRAKING_WEAK_BELOW && braking < Self::NOT_WEAK_FROM {
            return LimitVerdict {
                kind: LimitVerdictKind::BrakingWeak,
                band: GripBand::Braking,
                percent: rel_braking * 100.0,
                bands,
                corners,
            };
        }

        // "All used" includes the brakes: with a brake curve for the car the stops must have been measured, or a
        // session heard "you use all of it" halfway and "your braking is weak" at its end (the owner's Suzuka
        // practice, replayed 10 November).
        let brakes_used =
            if limit.brake.len() < 3 { rel_braking.is_nan() || rel_braking >= 0.90 } else { rel_braking >= 0.90 };
        if Self::can_say_all_used(limit) && rel >= Self::ALL_FROM && best.share >= Self::ALL_NEEDS_LEVEL && brakes_used {
            return LimitVerdict { kind: LimitVerdictKind::AllUsed, band: weak.band, percent: rel * 100.0, bands, corners };
        }
        none(bands, corners)
    }

    /// The corner to start with in a weak band: the one whose usual pass asks the least of the car. `None` without
    /// one.
    pub fn weakest_corner(verdict: &LimitVerdict, band: GripBand) -> Option<CornerUse> {
        let mut weakest: Option<CornerUse> = None;
        for c in verdict.corners.iter().filter(|c| c.band == band) {
            if weakest.map_or(true, |w| c.share < w.share) {
                weakest = Some(*c);
            }
        }
        weakest
    }
}

fn median(values: &[f32]) -> f32 {
    let mut v = values.to_vec();
    v.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    if v.len() % 2 == 1 {
        v[v.len() / 2]
    } else {
        (v[v.len() / 2 - 1] + v[v.len() / 2]) / 2.0
    }
}

#[cfg(test)]
mod tests {
    //! tools/limit-test: a session's corners against a made-up car. It holds 17.0 m/s² at 80 km/h, 17.9 at 130, 20.1
    //! at 200 and 20.4 at 210; it stops with 14.0 at 80 and 17.2 at 200.
    use super::*;
    use crate::coaching::car_limits::tests::TEST_SET;
    use crate::coaching::car_limits::CarLimits;
    use crate::coaching::shared::testing::Pass;
    use std::sync::Arc;

    struct Cars {
        car: Arc<CarLimit>,
        low: Arc<CarLimit>,
        class: Arc<CarLimit>,
    }

    fn cars() -> Cars {
        let set = CarLimits::read_set(TEST_SET).unwrap();
        Cars {
            car: Arc::clone(set.iter().find(|c| c.car == "Test GT").unwrap()),
            low: Arc::clone(set.iter().find(|c| c.car == "Test Low").unwrap()),
            class: Arc::clone(set.iter().find(|c| c.from_class).unwrap()),
        }
    }

    #[derive(Clone, Copy)]
    struct Spec {
        turn: i32,
        kph: f32,
        share: f32,
        passes: usize,
        vert: f32,
        own: bool,
        traffic: bool,
        brake_share: f32,
    }

    fn corner(turn: i32, kph: f32, share: f32) -> Spec {
        Spec { turn, kph, share, passes: 4, vert: 0.0, own: true, traffic: false, brake_share: f32::NAN }
    }

    /// A pass that asks `share` of what the car holds, as the corner coach measures it; four passes per corner make a
    /// session.
    fn passes(car: &CarLimit, spec: Spec) -> Vec<Pass> {
        (0..spec.passes)
            .map(|i| {
                let share = spec.share * (1.0 + 0.01 * (i as f32 - 1.5));
                Pass {
                    turn_number: spec.turn,
                    valid: true,
                    in_traffic: spec.traffic,
                    min_speed: spec.kph / 3.6,
                    exit_speed: spec.kph / 3.6 + 6.0,
                    entry_speed: spec.kph / 3.6 + 30.0,
                    brake_point: Some(100.0),
                    throttle_on: if spec.own { Some(200.0) } else { None },
                    peak_lat: share * car.holds_at(spec.kph, spec.vert),
                    peak_lat_speed: spec.kph / 3.6,
                    peak_lat_vert: spec.vert,
                    peak_decel: if spec.brake_share.is_nan() { f32::NAN } else { spec.brake_share * car.brake_at(spec.kph + 100.0) },
                    peak_decel_speed: (spec.kph + 100.0) / 3.6,
                    ..Default::default()
                }
            })
            .collect()
    }

    fn session(car: &CarLimit, limit: Option<&CarLimit>, specs: &[Spec]) -> LimitVerdict {
        let runs: Vec<Vec<Pass>> = specs.iter().map(|&s| passes(car, s)).collect();
        let slices: Vec<&[Pass]> = runs.iter().map(|r| r.as_slice()).collect();
        LimitUse::judge(limit, &slices)
    }

    fn near(v: f32, target: f32, tol: f32) -> bool {
        !v.is_nan() && (v - target).abs() <= tol
    }

    #[test]
    fn a_kind_of_corner_clearly_behind_the_drivers_best_is_weak() {
        let c = cars();
        let car = &*c.car;
        let timid_fast = session(car, Some(car), &[corner(1, 80.0, 0.97), corner(2, 130.0, 0.97), corner(3, 200.0, 0.80), corner(4, 210.0, 0.82)]);
        assert!(
            timid_fast.kind == LimitVerdictKind::CornersWeak && timid_fast.band == GripBand::Fast && timid_fast.percent > 81.0 && timid_fast.percent < 86.0,
            "{timid_fast}"
        );
        assert_eq!(LimitUse::weakest_corner(&timid_fast, GripBand::Fast).map(|c| c.turn), Some(3));
        assert_eq!(LimitUse::weakest_corner(&timid_fast, GripBand::Braking), None);
        assert!(near(timid_fast.relative_percent(GripBand::Fast), timid_fast.percent, 0.01));
        assert!(near(timid_fast.relative_percent(GripBand::Slow), 100.0, 1.5));
        assert_eq!(timid_fast.to_string(), "CornersWeak Fast 84% [Slow 97% (1), Medium 97% (1), Fast 81% (2)] T1:80km/h=97% T2:130km/h=97% T3:200km/h=80% T4:210km/h=82%");

        // Every kind of corner 12% under the car is the tyres or the day, not the driver: nothing said
        let all_low = session(car, Some(car), &[corner(1, 80.0, 0.88), corner(2, 130.0, 0.88), corner(3, 200.0, 0.88), corner(4, 210.0, 0.88)]);
        assert_eq!(all_low.kind, LimitVerdictKind::None, "{all_low}");
        // One fast corner 11% behind may be a crest: not enough for a verdict; 20% behind is
        let one_corner = session(car, Some(car), &[corner(1, 80.0, 0.97), corner(2, 130.0, 0.97), corner(3, 200.0, 0.86)]);
        assert_eq!(one_corner.kind, LimitVerdictKind::None, "{one_corner}");
        let one_far = session(car, Some(car), &[corner(1, 80.0, 0.97), corner(2, 130.0, 0.97), corner(3, 200.0, 0.78)]);
        assert!(one_far.kind == LimitVerdictKind::CornersWeak && one_far.band == GripBand::Fast, "{one_far}");
        let slow_weak = session(car, Some(car), &[corner(1, 80.0, 0.84), corner(5, 70.0, 0.86), corner(2, 130.0, 0.97), corner(3, 200.0, 0.98)]);
        assert!(slow_weak.kind == LimitVerdictKind::CornersWeak && slow_weak.band == GripBand::Slow, "{slow_weak}");
    }

    #[test]
    fn what_does_not_count_as_a_corner_of_the_drivers_own() {
        let c = cars();
        let car = &*c.car;
        // A compression: the same share of what the tyres hold is a fifth more cornering force than on the flat
        let dip = Spec { vert: 3.5, ..corner(2, 130.0, 0.95) };
        assert!(passes(car, dip)[0].peak_lat > 1.1 * car.lat_at(130.0));
        let with_dip = session(car, Some(car), &[corner(1, 80.0, 0.95), dip, corner(3, 200.0, 0.93), corner(4, 210.0, 0.94)]);
        let share = with_dip.corners.iter().find(|c| c.turn == 2).unwrap().share;
        assert!(with_dip.kind != LimitVerdictKind::CornersWeak && share > 0.93 && share < 0.97, "{with_dip}");

        // A kink driven through on the brakes for the next corner does not count
        let kink = session(car, Some(car), &[corner(1, 80.0, 0.97), corner(2, 130.0, 0.97), Spec { own: false, ..corner(3, 200.0, 0.60) }, corner(4, 210.0, 0.96)]);
        assert!(kink.kind != LimitVerdictKind::CornersWeak && kink.corners.iter().all(|c| c.turn != 3), "{kink}");
        // Passes with a car in the way do not count
        let traffic = session(car, Some(car), &[corner(1, 80.0, 0.97), corner(2, 130.0, 0.97), Spec { traffic: true, ..corner(3, 200.0, 0.70) }, corner(4, 210.0, 0.96)]);
        assert!(traffic.corners.iter().all(|c| c.turn != 3), "{traffic}");
        // Two passes per corner are too few
        let two = |turn, kph, share| Spec { passes: 2, ..corner(turn, kph, share) };
        let few = session(car, Some(car), &[two(1, 80.0, 0.97), two(2, 130.0, 0.97), two(3, 200.0, 0.75)]);
        assert!(few.kind == LimitVerdictKind::None && few.corners.is_empty(), "{few}");

        let own = passes(car, corner(1, 80.0, 0.97));
        assert!(LimitUse::slows_for(&own[0]) && LimitUse::own_corner(&own[0]));
        let flat = Pass { brake_point: None, ..own[0].clone() };
        assert!(!LimitUse::slows_for(&flat) && !LimitUse::own_corner(&flat));
        assert!(LimitUse::own_corner(&Pass { brake_point: None, lift_point: Some(90.0), ..own[0].clone() }));
        assert!(!LimitUse::own_corner(&Pass { exit_speed: own[0].min_speed + 0.4, ..own[0].clone() }));
        assert!(!LimitUse::own_corner(&Pass { entry_speed: own[0].min_speed + 1.0, ..own[0].clone() }));
    }

    #[test]
    fn the_brakes_and_using_all_of_the_car() {
        let c = cars();
        let car = &*c.car;
        let braked = |turn, kph, share, brake_share| Spec { brake_share, ..corner(turn, kph, share) };
        let soft = session(car, Some(car), &[braked(1, 80.0, 0.97, 0.74), braked(2, 130.0, 0.97, 0.76), braked(3, 200.0, 0.96, 0.70)]);
        assert!(
            soft.kind == LimitVerdictKind::BrakingWeak && soft.band == GripBand::Braking && soft.percent > 74.0 && soft.percent < 82.0,
            "{soft}"
        );
        let normal = session(car, Some(car), &[braked(1, 80.0, 0.97, 0.84), braked(2, 130.0, 0.97, 0.86), braked(3, 200.0, 0.96, 0.85)]);
        assert_ne!(normal.kind, LimitVerdictKind::BrakingWeak, "{normal}");
        let on_it = [braked(1, 80.0, 0.97, 0.95), braked(2, 130.0, 0.96, 0.93), braked(3, 200.0, 0.95, 0.94)];
        assert_eq!(session(car, Some(car), &on_it).kind, LimitVerdictKind::AllUsed);
        // With a brake curve the stops must have been measured before "all used" is said
        assert_eq!(session(car, Some(car), &[corner(1, 80.0, 0.97), corner(2, 130.0, 0.96), corner(3, 200.0, 0.95)]).kind, LimitVerdictKind::None);

        // With only the class's record nobody is told he uses all of the car, but it does show a weak kind of corner
        let class = &*c.class;
        assert!(LimitUse::usable(Some(class)) && !LimitUse::can_say_all_used(class) && LimitUse::can_say_all_used(car));
        assert_eq!(session(car, Some(class), &[corner(1, 80.0, 0.97), corner(2, 130.0, 0.96), corner(3, 200.0, 0.95)]).kind, LimitVerdictKind::None);
        let weak_class = session(car, Some(class), &[corner(1, 80.0, 0.97), corner(2, 130.0, 0.97), corner(3, 200.0, 0.80), corner(4, 210.0, 0.82)]);
        assert!(weak_class.kind == LimitVerdictKind::CornersWeak && weak_class.band == GripBand::Fast, "{weak_class}");
        // A car few drove gives no verdict, and neither does no car
        assert!(!LimitUse::usable(Some(&c.low)) && !LimitUse::usable(None));
        let specs = [corner(1, 80.0, 0.97), corner(2, 130.0, 0.97), corner(3, 140.0, 0.70)];
        let low = session(car, Some(&c.low), &specs);
        assert!(low.kind == LimitVerdictKind::None && low.percent.is_nan() && low.bands.is_empty() && low.corners.is_empty());
        assert_eq!(session(car, None, &specs).kind, LimitVerdictKind::None);
        assert_eq!(LimitVerdict::nothing().to_string(), "None [] ");
    }
}
