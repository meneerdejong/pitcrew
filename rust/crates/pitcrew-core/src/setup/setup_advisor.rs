//! Port of `Setup/SetupAdvisor.cs`.
//!
//! From stint data to setup changes, for exactly this car.
//!
//! Every symptom has a row of remedies in the order in which an engineer would try them; Carlo picks the first the
//! car has. When the car has none, the symptom is listed as "not adjustable" (then it is driving style, and that is
//! Jack's ground).
//!
//! The order depends on track and weather: on a track for little downforce you would rather solve balance
//! mechanically (wing costs top speed), in fast corners rather with the wings; in the rain softer, higher, more wing
//! and more TC.

use super::brake_window::BrakeWindow;
use super::setup_model::{
    named_enum, Adjust, Axle, CarSetupProfile, CheckArea, SetupAdvice, SetupChange, SetupCheck, SetupParam, Symptom,
};
use super::stint_data::{CornerPart, StintData};
use crate::championship::dotnet::to_lower_invariant;
use crate::strategy::{maxf, minf};
use SetupParam::*;

named_enum! {
    /// How much downforce a track asks for.
    pub enum DownforceNeed { Low, Medium, High }
}

const KNOWN_TRACKS: [(&str, DownforceNeed); 18] = [
    ("monza", DownforceNeed::Low),
    ("le mans", DownforceNeed::Low),
    ("lemans", DownforceNeed::Low),
    ("sarthe", DownforceNeed::Low),
    ("daytona", DownforceNeed::Low),
    ("indianapolis", DownforceNeed::Low),
    ("talladega", DownforceNeed::Low),
    ("baku", DownforceNeed::Low),
    ("jeddah", DownforceNeed::Low),
    ("monaco", DownforceNeed::High),
    ("azure", DownforceNeed::High),
    ("hungaroring", DownforceNeed::High),
    ("long beach", DownforceNeed::High),
    ("longbeach", DownforceNeed::High),
    ("brands", DownforceNeed::High),
    ("adelaide", DownforceNeed::High),
    ("kyalami", DownforceNeed::High),
    ("zandvoort", DownforceNeed::High),
];

pub fn track_need(track: &str, d: &StintData) -> DownforceNeed {
    let t = to_lower_invariant(track);
    for (name, need) in KNOWN_TRACKS {
        if t.contains(name) {
            return need;
        }
    }
    if d.seconds() < 60.0 {
        return DownforceNeed::Medium;
    }
    let full = d.full_throttle_fraction();
    if full > 0.62 {
        DownforceNeed::Low
    } else if full < 0.42 {
        DownforceNeed::High
    } else {
        DownforceNeed::Medium
    }
}

type Remedy = (SetupParam, Axle, Adjust);

struct Finding {
    why: Symptom,
    evidence: f32,
    severity: i32,
    remedies: Vec<Remedy>,
    all_remedies: bool,
    spots: Vec<f32>,
}

impl Finding {
    fn new(why: Symptom, evidence: f32, severity: i32, remedies: &[Remedy]) -> Self {
        Self { why, evidence, severity, remedies: remedies.to_vec(), all_remedies: false, spots: Vec::new() }
    }
}

/// `tried`: changes that are in the car already (advised earlier and made): then the next remedy.
pub fn analyse(
    d: &StintData,
    car: &mut CarSetupProfile,
    track: &str,
    wet_now: bool,
    tried: Option<&[(SetupParam, Axle)]>,
) -> SetupAdvice {
    let wet = wet_now || d.rain_avg() > 0.15;
    let mut advice = SetupAdvice {
        wet,
        laps: d.laps(),
        enough: d.seconds() >= 60.0 && d.laps() >= 1,
        car_description: car.source.clone(),
        ..Default::default()
    };
    if !advice.enough {
        return advice;
    }

    let need = track_need(track, d);
    let mut findings: Vec<Finding> = Vec::new();

    tyres(d, &mut findings);
    brakes(d, &car.brakes(), &mut findings);
    balance(d, need, &mut findings);
    chassis(d, &mut findings);
    engine(d, &mut findings);
    if wet {
        findings.push(Finding {
            all_remedies: true,
            ..Finding::new(
                Symptom::WetConditions,
                d.rain_avg(),
                2,
                &[
                    (AntiRollBar, Axle::Both, Adjust::Down),
                    (RideHeight, Axle::Both, Adjust::Up),
                    (RearWing, Axle::Rear, Adjust::Up),
                    (TractionControl, Axle::Both, Adjust::Up),
                    (Abs, Axle::Both, Adjust::Up),
                ],
            )
        });
    }

    // The most important first; per knob only one direction.
    let mut order: Vec<&Finding> = findings.iter().collect();
    order.sort_by(|a, b| b.severity.cmp(&a.severity));
    for f in order {
        let mut picks: Vec<Remedy> = f
            .remedies
            .iter()
            .copied()
            .filter(|r| car.has(r.0) && !tried.is_some_and(|tried| tried.contains(&(r.0, r.1))))
            .collect();
        // Past a limit (the garage's lowest step, or what the driver told Carlo) is no advice: left out, and not
        // called "not adjustable" either
        let before = picks.len();
        picks.retain(|r| !car.blocked(r.0, r.1, r.2));
        let at_limit = picks.len() < before;
        if picks.is_empty() {
            if !at_limit {
                advice.not_adjustable.push(f.why);
            }
            continue;
        }
        for r in picks.iter().take(if f.all_remedies { 3 } else { 1 }) {
            if advice.changes.iter().any(|c| c.param == r.0 && (c.axle == r.1 || c.axle == Axle::Both || r.1 == Axle::Both)) {
                continue;
            }
            car.advised(r.0, r.1, r.2);
            advice.changes.push(SetupChange {
                param: r.0,
                axle: r.1,
                direction: r.2,
                why: f.why,
                evidence: f.evidence,
                severity: f.severity,
                current: car.current_value(r.0, r.1).map(str::to_owned),
                verified: car.is_verified(r.0, r.1),
                spots: f.spots.clone(),
            });
        }
    }

    add_checks(d, &findings, &mut advice);
    advice
}

/// What was checked and is good, with the numbers: the tyres (pressure and camber from the temperature across the
/// tread), the brakes, the balance. So the driver hears that Carlo did look at them.
fn add_checks(d: &StintData, findings: &[Finding], advice: &mut SetupAdvice) {
    let seen = |s: &[Symptom]| findings.iter().any(|f| s.contains(&f.why));

    if d.has_tyres()
        && !d.flat_tread()
        && !seen(&[Symptom::PressureHigh, Symptom::PressureLow, Symptom::CamberTooMuch, Symptom::CamberTooLittle])
    {
        let (mut centre, mut lo, mut hi) = (0f32, f32::MAX, f32::MIN);
        for w in 0..4 {
            centre += d.centre(w) / 4.0;
            lo = minf(lo, minf(d.inner(w), d.outer(w)));
            hi = maxf(hi, maxf(d.inner(w), d.outer(w)));
        }
        // Only in the working range of a slick: cold tyres (59 degrees in an LMU stint) are not "good".
        if (70.0..=115.0).contains(&centre) {
            advice.checks.push(SetupCheck::new(CheckArea::Tyres, centre, lo, hi));
        }
    }
    if d.brake_laps() >= 2 && !seen(&[Symptom::BrakesHot, Symptom::BrakesCold, Symptom::FrontLocking, Symptom::RearLocking]) {
        let front = (d.brake_peak(0) + d.brake_peak(1)) / 2.0;
        let rear = (d.brake_peak(2) + d.brake_peak(3)) / 2.0;
        if front > 50.0 {
            advice.checks.push(SetupCheck::new(CheckArea::Brakes, front, rear, 0.0));
        }
    }
    let cornering = d.corner_seconds(CornerPart::Entry) + d.corner_seconds(CornerPart::Mid) + d.corner_seconds(CornerPart::Exit);
    if cornering > 30.0
        && !seen(&[
            Symptom::EntryOversteer,
            Symptom::MidOversteer,
            Symptom::ExitOversteer,
            Symptom::Understeer,
            Symptom::RearHotter,
            Symptom::ExitWheelspin,
        ])
    {
        advice.checks.push(SetupCheck::new(CheckArea::Balance, 0.0, 0.0, 0.0));
    }
}

/// Pressure (centre against the edges) and camber (inside against outside), per axle.
fn tyres(d: &StintData, f: &mut Vec<Finding>) {
    if !d.has_tyres() || d.flat_tread() {
        return;
    }
    for (axle, a, b) in [(Axle::Front, 0, 1), (Axle::Rear, 2, 3)] {
        let centre = (d.centre(a) + d.centre(b)) / 2.0;
        let edges = (d.inner(a) + d.outer(a) + d.inner(b) + d.outer(b)) / 4.0;
        let delta = centre - edges;
        if centre > 10.0 && edges > 10.0 {
            if delta > 5.0 {
                f.push(Finding::new(
                    Symptom::PressureHigh,
                    delta,
                    if delta > 8.0 { 2 } else { 1 },
                    &[(TyrePressure, axle, Adjust::Down)],
                ));
            } else if delta < -5.0 {
                f.push(Finding::new(
                    Symptom::PressureLow,
                    -delta,
                    if delta < -8.0 { 2 } else { 1 },
                    &[(TyrePressure, axle, Adjust::Up)],
                ));
            }
        }

        let camber = (d.inner(a) - d.outer(a) + d.inner(b) - d.outer(b)) / 2.0;
        if d.inner(a) > 10.0 {
            if camber > 12.0 {
                f.push(Finding::new(
                    Symptom::CamberTooMuch,
                    camber,
                    if camber > 18.0 { 2 } else { 1 },
                    &[(Camber, axle, Adjust::Down)],
                ));
            } else if camber < 2.0 {
                f.push(Finding::new(
                    Symptom::CamberTooLittle,
                    camber,
                    if camber < -3.0 { 2 } else { 1 },
                    &[(Camber, axle, Adjust::Up)],
                ));
            }
        }
    }
}

/// Locking, wheelspin and brake temperatures.
fn brakes(d: &StintData, w: &BrakeWindow, f: &mut Vec<Finding>) {
    if d.wheel_speeds_known() && d.braking_seconds() > 10.0 {
        let front = d.front_lock_seconds() / d.braking_seconds();
        let rear = d.rear_lock_seconds() / d.braking_seconds();
        if front > 0.05 && front > rear * 1.5 {
            f.push(Finding::new(
                Symptom::FrontLocking,
                front * 100.0,
                if front > 0.10 { 3 } else { 2 },
                &[
                    (BrakeBias, Axle::Both, Adjust::Down),
                    (Abs, Axle::Both, Adjust::Up),
                    (BrakePressure, Axle::Both, Adjust::Down),
                ],
            ));
        } else if rear > 0.04 && rear > front * 1.5 {
            f.push(Finding::new(
                Symptom::RearLocking,
                rear * 100.0,
                if rear > 0.08 { 3 } else { 2 },
                &[
                    (BrakeBias, Axle::Both, Adjust::Up),
                    (EngineBraking, Axle::Both, Adjust::Down),
                    (DiffCoast, Axle::Both, Adjust::Up),
                    (Abs, Axle::Both, Adjust::Up),
                ],
            ));
        }
    }

    if d.wheel_speeds_known() && d.power_seconds() > 20.0 {
        let spin = d.wheelspin_seconds() / d.power_seconds();
        if spin > 0.05 {
            f.push(Finding::new(
                Symptom::ExitWheelspin,
                spin * 100.0,
                if spin > 0.10 { 3 } else { 2 },
                &[
                    (TractionControl, Axle::Both, Adjust::Up),
                    (AntiRollBar, Axle::Rear, Adjust::Down),
                    (Springs, Axle::Rear, Adjust::Down),
                    (RearWing, Axle::Rear, Adjust::Up),
                ],
            ));
        }
    }

    if d.brake_laps() >= 2 {
        let front = (d.brake_peak(0) + d.brake_peak(1)) / 2.0;
        let rear = (d.brake_peak(2) + d.brake_peak(3)) / 2.0;
        if front > w.hot {
            f.push(Finding::new(
                Symptom::BrakesHot,
                front,
                if front > w.danger { 2 } else { 1 },
                &[(BrakeDucts, Axle::Front, Adjust::Up)],
            ));
        }
        if rear > w.rear_hot() {
            f.push(Finding::new(
                Symptom::BrakesHot,
                rear,
                if rear > w.danger - 50.0 { 2 } else { 1 },
                &[(BrakeDucts, Axle::Rear, Adjust::Up)],
            ));
        }
        if front > 0.0 && front < w.cold && rear < w.cold - 50.0 {
            f.push(Finding::new(Symptom::BrakesCold, front, 1, &[(BrakeDucts, Axle::Both, Adjust::Down)]));
        }
    }
}

/// Over- and understeer, per part of the corner.
fn balance(d: &StintData, need: DownforceNeed, f: &mut Vec<Finding>) {
    let aero_track = need == DownforceNeed::High || d.fast_corner_share() > 0.5;

    let entry = d.countersteer_share(CornerPart::Entry, None);
    let mid = d.countersteer_share(CornerPart::Mid, None);
    let exit = d.countersteer_share(CornerPart::Exit, None);

    if entry > 0.03 && d.corner_seconds(CornerPart::Entry) > 10.0 {
        f.push(Finding::new(
            Symptom::EntryOversteer,
            entry * 100.0,
            if entry > 0.07 { 2 } else { 1 },
            &[
                (BrakeBias, Axle::Both, Adjust::Up),
                (DiffCoast, Axle::Both, Adjust::Up),
                (EngineBraking, Axle::Both, Adjust::Down),
                (AntiRollBar, Axle::Rear, Adjust::Down),
            ],
        ));
    }

    if mid > 0.03 && d.corner_seconds(CornerPart::Mid) > 10.0 {
        let fast = d.countersteer_share(CornerPart::Mid, Some(true)) > d.countersteer_share(CornerPart::Mid, Some(false)) * 1.5;
        let mech: [Remedy; 3] = [
            (AntiRollBar, Axle::Rear, Adjust::Down),
            (AntiRollBar, Axle::Front, Adjust::Up),
            (Springs, Axle::Rear, Adjust::Down),
        ];
        let aero: [Remedy; 1] = [(RearWing, Axle::Rear, Adjust::Up)];
        let remedies = if fast { [&aero[..], &mech[..]].concat() } else { [&mech[..], &aero[..]].concat() };
        f.push(Finding::new(Symptom::MidOversteer, mid * 100.0, if mid > 0.07 { 2 } else { 1 }, &remedies));
    }

    if exit > 0.03 && d.corner_seconds(CornerPart::Exit) > 10.0 {
        f.push(Finding::new(
            Symptom::ExitOversteer,
            exit * 100.0,
            if exit > 0.07 { 2 } else { 1 },
            &[
                (TractionControl, Axle::Both, Adjust::Up),
                (DiffPower, Axle::Both, Adjust::Down),
                (AntiRollBar, Axle::Rear, Adjust::Down),
                (RearWing, Axle::Rear, Adjust::Up),
            ],
        ));
    }

    // Front against rear: the axle that works harder gets warmer.
    if !d.has_tyres() {
        return;
    }
    let front = (d.tyre_avg(0) + d.tyre_avg(1)) / 2.0;
    let rear = (d.tyre_avg(2) + d.tyre_avg(3)) / 2.0;
    // 6 degrees, not 10: the 963 at Laguna Seca ran its rears 7-8 hotter (105-108) and spun on them (2 October).
    if front - rear > 6.0 && mid < 0.02 {
        let mech: [Remedy; 3] = [
            (AntiRollBar, Axle::Front, Adjust::Down),
            (AntiRollBar, Axle::Rear, Adjust::Up),
            (Springs, Axle::Front, Adjust::Down),
        ];
        let aero: [Remedy; 2] = [(FrontWing, Axle::Front, Adjust::Up), (RearWing, Axle::Rear, Adjust::Down)];
        let remedies = if aero_track { [&aero[..], &mech[..]].concat() } else { [&mech[..], &aero[..]].concat() };
        f.push(Finding::new(Symptom::Understeer, front - rear, if front - rear > 14.0 { 2 } else { 1 }, &remedies));
    } else if rear - front > 6.0 && mid < 0.03 && exit < 0.03 {
        f.push(Finding::new(
            Symptom::RearHotter,
            rear - front,
            1,
            &[(AntiRollBar, Axle::Rear, Adjust::Down), (RearWing, Axle::Rear, Adjust::Up)],
        ));
    }
}

/// Ride height: on the floor. In one or two places (a compression like Eau Rouge, a kerb) it is a matter of the last
/// centimetres of travel: a packer or stiffer springs, and the rest of the track keeps its ride height (which costs
/// downforce and balance). Everywhere, or on the straights: then the car is too low and the ride height goes up.
fn chassis(d: &StintData, f: &mut Vec<Finding>) {
    if d.seconds() <= 0.0 {
        return;
    }
    for (axle, low) in [(Axle::Front, d.front_low_seconds()), (Axle::Rear, d.rear_low_seconds())] {
        let share = low / d.seconds();
        if share <= 0.005 {
            continue;
        }
        // In one or two places: most of the time on the floor falls in the two worst places.
        let spots = d.low_spot_times(axle);
        let sum = |spots: &[(f32, f32)]| spots.iter().map(|x| f64::from(x.1)).sum::<f64>() as f32;
        let total = sum(&spots);
        let local = !spots.is_empty() && sum(&spots[..spots.len().min(2)]) >= 0.75 * total;
        let remedies: [Remedy; 3] = if local {
            [(Packers, axle, Adjust::Up), (Springs, axle, Adjust::Up), (RideHeight, axle, Adjust::Up)]
        } else {
            [(RideHeight, axle, Adjust::Up), (Springs, axle, Adjust::Up), (Packers, axle, Adjust::Up)]
        };
        f.push(Finding {
            spots: spots.iter().take(3).map(|x| x.0).collect(),
            ..Finding::new(Symptom::Bottoming, share * 100.0, if share > 0.02 { 2 } else { 1 }, &remedies)
        });
    }
}

/// Cooling and gears.
fn engine(d: &StintData, f: &mut Vec<Finding>) {
    if d.water_max() > 112.0 {
        f.push(Finding::new(Symptom::EngineHot, d.water_max(), 2, &[(Radiator, Axle::Both, Adjust::Up)]));
    } else if d.water_max() > 1.0 && d.water_max() < 85.0 && d.water_avg() < 72.0 && d.seconds() > 120.0 {
        f.push(Finding::new(Symptom::EngineCold, d.water_avg(), 1, &[(Radiator, Axle::Both, Adjust::Down)]));
    }

    if d.num_gears() <= 0 || d.laps() < 1 {
        return;
    }
    let limiter_per_lap = d.limiter_top_gear_seconds() / d.laps() as f32;
    if limiter_per_lap > 1.0 {
        f.push(Finding::new(
            Symptom::OnLimiter,
            limiter_per_lap,
            1,
            &[(FinalDrive, Axle::Both, Adjust::Up), (GearRatios, Axle::Both, Adjust::Up)],
        ));
    } else if d.laps() >= 2 && d.top_gear_used() < d.num_gears() {
        f.push(Finding::new(
            Symptom::TopGearUnused,
            d.top_gear_used() as f32,
            1,
            &[(FinalDrive, Axle::Both, Adjust::Down), (GearRatios, Axle::Both, Adjust::Down)],
        ));
    } else if d.laps() >= 2 && d.top_gear_max_rpm_fraction() < 0.88 {
        f.push(Finding::new(
            Symptom::TopGearLong,
            d.top_gear_max_rpm_fraction() * 100.0,
            1,
            &[(GearRatios, Axle::Both, Adjust::Down), (FinalDrive, Axle::Both, Adjust::Down)],
        ));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::setup::setup_capabilities::{self, SetupCapabilitySource, SetupCapabilityState};
    use crate::setup::setup_catalog;
    use crate::setup::setup_model::SetupLimit;
    use crate::setup::stint_data::tests::stint;
    use crate::setup::text::round_trip_f32 as r;
    use crate::setup::text::tests::assert_lines;
    use crate::strategy::EngineerSample;

    fn dump(name: &str, a: &SetupAdvice) -> Vec<String> {
        let mut lines = vec![format!(
            "{name}: wet {} laps {} enough {} car '{}' not adjustable [{}] checks [{}]",
            a.wet,
            a.laps,
            a.enough,
            a.car_description,
            a.not_adjustable.iter().map(Symptom::to_string).collect::<Vec<_>>().join(","),
            a.checks.iter().map(|c| format!("{} {} {} {}", c.area, r(c.a), r(c.b), r(c.c))).collect::<Vec<_>>().join("; "),
        )];
        for c in &a.changes {
            lines.push(format!(
                "  {} {} {} because {} {} severity {} current {} verified {} spots [{}]",
                c.param,
                c.axle,
                c.direction,
                c.why,
                r(c.evidence),
                c.severity,
                c.current.as_deref().unwrap_or("-"),
                c.verified,
                c.spots.iter().map(|s| r(*s)).collect::<Vec<_>>().join(" "),
            ));
        }
        lines
    }

    /// The stints of `stint_data` through the advisor, for cars with many and with few knobs: the advice must be the
    /// C# advice, change for change.
    #[test]
    fn the_advice_is_the_csharp_advice() {
        let mut ours = Vec::new();
        let stints = [("clean", 11, 0, 6), ("troubled", 23, 1, 6), ("wet", 5, 2, 4), ("rear", 31, 3, 5), ("short", 3, 1, 0)];
        let cars = [
            ("Automobilista 2", "GT3"),
            ("Automobilista 2", "F-Ultimate_Gen2"),
            ("Automobilista 2", "F-Vee"),
            ("Le Mans Ultimate", "Hypercar"),
            ("Assetto Corsa", ""),
        ];
        for (stint_name, seed, variant, laps) in stints {
            let d = stint(seed, variant, laps);
            for (game, class) in cars {
                for track in ["Spa-Francorchamps", "Autodromo Nazionale Monza", "Circuit Zandvoort"] {
                    let mut car = setup_catalog::for_class(game, "car", class);
                    let advice = analyse(&d, &mut car, track, false, None);
                    ours.extend(dump(&format!("{stint_name} | {game} {class} | {track} | need {}", track_need(track, &d)), &advice));
                }
            }
        }
        // What was tried already, what the driver said, what the setup file shows.
        let d = stint(23, 1, 6);
        let mut car = setup_catalog::for_class("Automobilista 2", "car", "F-Ultimate_Gen2");
        let tried = [(BrakeBias, Axle::Both), (RideHeight, Axle::Front), (AntiRollBar, Axle::Rear)];
        ours.extend(dump("tried", &analyse(&d, &mut car, "Spa", true, Some(&tried))));
        car.limits.insert((Radiator, Axle::Both), SetupLimit::AtMax);
        car.limits.insert((BrakeBias, Axle::Both), SetupLimit::AtMax);
        car.limits.insert((Camber, Axle::Front), SetupLimit::Fixed);
        car.current.insert((TyrePressure, Axle::Both), "1.70 bar".into());
        car.current.insert((Packers, Axle::Front), "10mm".into());
        car.steps.insert((AntiRollBar, Axle::Rear), 0);
        setup_capabilities::apply(
            &mut car,
            SetupCapabilitySource::Game,
            &[((Packers, Axle::Front), SetupCapabilityState::Adjustable), ((GearRatios, Axle::Both), SetupCapabilityState::Fixed)],
        );
        ours.extend(dump("limited", &analyse(&d, &mut car, "Spa", false, None)));
        ours.push(format!("limits changed {} left {}", car.limits_changed, car.limits.len()));
        assert_lines(&ours, "setup advice");
    }

    // tools/talkback-sim: a wet stint asks for a softer bar, a higher car, more wing, more TC; with the ride height at
    // its maximum Carlo skips that one and goes on to the next.
    #[test]
    fn a_setting_on_its_maximum_is_skipped_for_the_next_remedy() {
        let mut stint = StintData::new();
        for i in 0..=1500 {
            let mut s = EngineerSample {
                time: i as f32 * 0.1,
                in_car: true,
                speed: 40.0,
                throttle: 0.5,
                laps_completed: if i < 750 { 0 } else { 1 },
                rain: 0.6,
                ..Default::default()
            };
            s.brake_temp = [400.0; 4];
            stint.add(&s);
        }
        let mut wet_car = CarSetupProfile { car: "Test GT3".into(), car_class: "GT3".into(), ..Default::default() };
        wet_car.adjustable.extend([AntiRollBar, RideHeight, RearWing, TractionControl]);
        let free = analyse(&stint, &mut wet_car, "Spa", true, None).changes;
        wet_car.limits.insert((RideHeight, Axle::Both), SetupLimit::AtMax);
        let limited = analyse(&stint, &mut wet_car, "Spa", true, None).changes;
        assert!(free.iter().any(|c| c.param == RideHeight));
        assert!(!limited.iter().any(|c| c.param == RideHeight && c.direction == Adjust::Up));
        assert!(limited.iter().any(|c| c.param == TractionControl), "ride height at its maximum: not asked for, TC instead");
        assert_eq!(free.iter().map(|c| c.param).collect::<Vec<_>>(), [AntiRollBar, RideHeight, RearWing]);
        assert!(free.iter().all(|c| c.why == Symptom::WetConditions && c.severity == 2 && !c.verified));
    }

    #[test]
    fn a_track_asks_for_downforce_by_its_name_or_by_how_much_is_flat_out() {
        let empty = StintData::new();
        assert_eq!(track_need("Autodromo Nazionale MONZA", &empty), DownforceNeed::Low);
        assert_eq!(track_need("Circuit de Monaco", &empty), DownforceNeed::High);
        assert_eq!(track_need("Spa", &empty), DownforceNeed::Medium);
        let flat_out = |throttle: f32| {
            let mut d = StintData::new();
            for i in 0..1000 {
                let throttle = if (i % 100) as f32 / 100.0 < throttle { 1.0 } else { 0.4 };
                d.add(&EngineerSample { time: i as f32 * 0.1, in_car: true, speed: 50.0, throttle, ..Default::default() });
            }
            d
        };
        assert_eq!(track_need("Spa", &flat_out(0.7)), DownforceNeed::Low);
        assert_eq!(track_need("Spa", &flat_out(0.5)), DownforceNeed::Medium);
        assert_eq!(track_need("Spa", &flat_out(0.3)), DownforceNeed::High);
        assert_eq!(track_need("Brands Hatch", &flat_out(0.7)), DownforceNeed::High, "the name goes first");
    }

    #[test]
    fn too_short_a_stint_gives_no_advice() {
        let d = stint(3, 1, 0);
        let mut car = setup_catalog::for_class("Automobilista 2", "car", "GT3");
        let advice = analyse(&d, &mut car, "Spa", true, None);
        assert!(!advice.enough && advice.wet && advice.changes.is_empty() && advice.checks.is_empty());
        assert_eq!(advice.car_description, "AMS2-klasse GT3");
    }
}
