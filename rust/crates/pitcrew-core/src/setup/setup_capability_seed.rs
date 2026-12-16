//! Port of `Setup/SetupCapabilitySeed.cs`.
//!
//! Garage observations from RaceRoom and AMS2 on 22 November 2026, scoped to the observed car and class.

use super::setup_capabilities::{SetupCapabilityCar, SetupCapabilityState};
use super::setup_model::{Axle, SetupParam, Slot};
use crate::championship::dotnet::eq_ignore_case;
use std::sync::LazyLock;
use Axle::{Both, Front, Rear};
use SetupCapabilityState::{Adjustable, Fixed};
use SetupParam::*;

type Seed = Vec<(Slot, SetupCapabilityState)>;

const MAIN_SUSPENSION: [SetupParam; 9] =
    [Camber, Toe, Springs, AntiRollBar, SlowBump, SlowRebound, FastBump, FastRebound, RideHeight];

const THIRD_SPRING_AND_DAMPERS: [SetupParam; 5] =
    [ThirdSpring, ThirdSlowBump, ThirdSlowRebound, ThirdFastBump, ThirdFastRebound];

fn with(base: &[SetupParam], more: &[SetupParam]) -> Vec<SetupParam> {
    base.iter().chain(more).copied().collect()
}

fn observe(observations: &[(Axle, SetupCapabilityState, &[SetupParam])]) -> Seed {
    let mut settings = Seed::new();
    for (axle, state, parameters) in observations {
        for parameter in *parameters {
            debug_assert!(!settings.iter().any(|(slot, _)| *slot == (*parameter, *axle)), "{parameter} {axle} twice");
            settings.push(((*parameter, *axle), *state));
        }
    }
    settings
}

// RaceRoom model 12790, class 12770. The earlier DTM model has the same display name.
static BMW_DTM_2024: LazyLock<Seed> = LazyLock::new(|| {
    let axle = with(&MAIN_SUSPENSION, &[TyrePressure, Abs]);
    observe(&[
        (
            Both,
            Adjustable,
            &[
                BrakeBias, BrakePressure, DiffPreload, EngineBraking, EngineMap, FfbMultiplier, RearWing,
                TractionControl, TractionControlCut, TractionControlSlip, TractionControlLateral,
            ],
        ),
        (Front, Adjustable, &axle),
        (Rear, Adjustable, &axle),
        (Both, Fixed, &[FrontWing, GearRatios, FinalDrive, RevLimit]),
        (Front, Fixed, &[TyreCompound]),
        (Rear, Fixed, &[TyreCompound]),
    ])
});

// The current game's class ID still says Gen2. The observed vehicle is specifically the Hybrid Gen3.
static FORMULA_ULTIMATE_GEN3: LazyLock<Seed> = LazyLock::new(|| {
    let mut axle = with(&MAIN_SUSPENSION, &THIRD_SPRING_AND_DAMPERS);
    axle.extend([ThirdBumpStop, Packers]);
    observe(&[
        (
            Both,
            Adjustable,
            &[
                BrakeBias, BoostPressure, DiffClutches, DiffPreload, DiffPower, DiffCoast, EngineBraking, EngineMap,
                FuelLevel, Radiator, SteeringLock, Caster, FrontWing, RearWing,
            ],
        ),
        (Front, Adjustable, &axle),
        (Rear, Adjustable, &axle),
        (Both, Fixed, &[Abs, TractionControl]),
    ])
});

static GINETTA_G58_GEN2: LazyLock<Seed> = LazyLock::new(|| {
    let axle = with(&MAIN_SUSPENSION, &[ThirdBumpStop, Packers]);
    observe(&[
        (
            Both,
            Adjustable,
            &[
                Abs, BrakeBias, DiffClutches, DiffPreload, DiffPower, DiffCoast, EngineBraking, EngineMap, FuelLevel,
                Radiator, SteeringLock, TractionControl,
            ],
        ),
        (Front, Adjustable, &axle),
        (Rear, Adjustable, &axle),
        (Both, Fixed, &[BoostPressure, Caster]),
        (Front, Fixed, &THIRD_SPRING_AND_DAMPERS),
        (Rear, Fixed, &THIRD_SPRING_AND_DAMPERS),
    ])
});

static AUDI_R8_LMS_GT3: LazyLock<Seed> = LazyLock::new(|| {
    observe(&[
        (
            Both,
            Adjustable,
            &[Abs, DiffClutches, DiffPreload, EngineBraking, EngineMap, FuelLevel, Radiator, TractionControl],
        ),
        (Both, Fixed, &[BoostPressure, DiffPower, DiffCoast]),
    ])
});

/// What was seen in the garage of this car, per setting and axle; empty for a car that was not looked at.
pub fn for_car(car: &SetupCapabilityCar) -> &'static [(Slot, SetupCapabilityState)] {
    let is = |actual: &str, expected: &str| eq_ignore_case(actual, expected);
    if is(&car.game, "RaceRoom") && is(&car.car, "BMW M4 GT3 DTM") && is(&car.car_class, "DTM 2024") {
        return &BMW_DTM_2024;
    }

    if is(&car.game, "AMS2") {
        if is(&car.car, "Formula Ultimate Hybrid Gen3") && is(&car.car_class, "F-Ultimate_Gen2") {
            return &FORMULA_ULTIMATE_GEN3;
        }
        if is(&car.car, "Ginetta G58 Gen2") && is(&car.car_class, "P1Gen2") {
            return &GINETTA_G58_GEN2;
        }
        if is(&car.car, "Audi R8 LMS GT3") && is(&car.car_class, "GT3") {
            return &AUDI_R8_LMS_GT3;
        }
    }

    &[]
}

/// What the seed says of one setting on one axle (`Unknown` when nothing).
pub fn state(seed: &[(Slot, SetupCapabilityState)], param: SetupParam, axle: Axle) -> SetupCapabilityState {
    seed.iter().find(|(slot, _)| *slot == (param, axle)).map_or(SetupCapabilityState::Unknown, |(_, state)| *state)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::setup::text::tests::assert_lines;

    fn car(game: &str, car: &str, class: &str) -> SetupCapabilityCar {
        SetupCapabilityCar::from(game, car, class).unwrap()
    }

    // tools/setup-screen-test/SetupCapabilityChecks.cs
    #[test]
    fn seeds_belong_to_the_observed_car_and_class() {
        let bmw = car("RaceRoom Racing Experience", "BMW M4 GT3 DTM", "DTM 2024");
        let bmw_seed = for_car(&bmw);
        assert!(state(bmw_seed, BrakeBias, Both) == Adjustable && state(bmw_seed, FrontWing, Both) == Fixed);
        assert!(for_car(&SetupCapabilityCar { car_class: "DTM 2023".into(), ..bmw.clone() }).is_empty());
        assert!(for_car(&SetupCapabilityCar { car_class: String::new(), ..bmw.clone() }).is_empty());

        let formula = for_car(&car("Automobilista 2", "Formula Ultimate Hybrid Gen3", "F-Ultimate_Gen2"));
        let ginetta = for_car(&car("Automobilista 2", "Ginetta G58 Gen2", "P1Gen2"));
        assert!(
            state(formula, ThirdSpring, Front) == Adjustable
                && state(formula, ThirdFastRebound, Rear) == Adjustable
                && state(ginetta, ThirdSpring, Front) == Fixed
                && state(ginetta, ThirdFastRebound, Rear) == Fixed
                && state(ginetta, ThirdBumpStop, Rear) == Adjustable,
            "AMS2 Formula and Ginetta have different third suspension controls"
        );
        assert!(for_car(&car("Automobilista 2", "Audi R8 LMS GT3", "GT4")).is_empty());
        assert_eq!(state(for_car(&car("ams2", "audi r8 lms gt3", "gt3")), DiffPower, Both), Fixed);
    }

    #[test]
    fn the_seeds_are_the_csharp_seeds() {
        let mut ours = Vec::new();
        for (game, name, class) in [
            ("RaceRoom", "BMW M4 GT3 DTM", "DTM 2024"),
            ("AMS2", "Formula Ultimate Hybrid Gen3", "F-Ultimate_Gen2"),
            ("AMS2", "Ginetta G58 Gen2", "P1Gen2"),
            ("AMS2", "Audi R8 LMS GT3", "GT3"),
            ("AMS2", "Audi R8 LMS GT3", "GT4"),
        ] {
            let mut seed: Vec<_> = for_car(&car(game, name, class)).to_vec();
            seed.sort();
            let items: Vec<String> = seed.iter().map(|((p, a), s)| format!("{p}/{a}={s}")).collect();
            ours.push(format!("{name}: {} {}", seed.len(), items.join(" ")));
        }
        assert_lines(&ours, "capability seed");
    }
}
