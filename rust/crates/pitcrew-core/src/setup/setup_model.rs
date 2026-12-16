//! Port of `Setup/SetupModel.cs`: what can be set up on a car, what Carlo saw and advises, and the profile of one car
//! in one game.

use super::brake_window::BrakeWindow;
use super::setup_capabilities::{
    self, SetupCapabilityEvidence, SetupCapabilitySource, SetupCapabilityState,
};
use super::text::OrderedMap;
use crate::strategy::CompoundKind;
use std::collections::BTreeSet;

/// An enum whose values have the C# names: printed by them, and read back as `Enum.TryParse` reads them (the name,
/// or the number of a value).
macro_rules! named_enum {
    ($(#[$m:meta])* pub enum $name:ident { $( $(#[$vm:meta])* $v:ident ),* $(,)? }) => {
        $(#[$m])*
        #[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
        pub enum $name { $( $(#[$vm])* $v ),* }

        impl $name {
            /// Every value, in the order of the C# enum.
            pub const ALL: &'static [$name] = &[ $( $name::$v ),* ];

            /// The name as the C# `ToString()` gives it.
            pub fn name(self) -> &'static str {
                match self { $( $name::$v => stringify!($v) ),* }
            }

            /// `Enum.TryParse`: the name (with or without regard to case), or the number of a value.
            pub fn parse(text: &str, ignore_case: bool) -> Option<Self> {
                let text = text.trim();
                for value in Self::ALL {
                    let name = value.name();
                    if if ignore_case { name.eq_ignore_ascii_case(text) } else { name == text } {
                        return Some(*value);
                    }
                }
                let number = crate::setup::text::parse_int(text)?;
                Self::ALL.get(usize::try_from(number).ok()?).copied()
            }
        }

        impl std::fmt::Display for $name {
            fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
                f.write_str(self.name())
            }
        }
    };
}
pub(crate) use named_enum;

named_enum! {
    /// What can be set up on a car. Per axle (front/rear) where that applies.
    pub enum SetupParam {
        TyrePressure, Camber, Toe, Caster,
        Springs, AntiRollBar, SlowBump, SlowRebound, FastBump, FastRebound, RideHeight, Packers,
        FrontWing, RearWing,
        BrakeBias, BrakePressure, BrakeDucts, Radiator,
        DiffPower, DiffCoast, DiffPreload, FinalDrive, GearRatios,
        TractionControl, Abs, EngineBraking, EngineMap,
        ThirdSpring, ThirdBumpStop, ThirdSlowBump, ThirdSlowRebound, ThirdFastBump, ThirdFastRebound,
        DiffClutches, SteeringRatio, SteeringLock, TyreCompound, RevLimit, FuelLevel, BoostPressure, FfbMultiplier,
        TractionControlCut, TractionControlSlip, TractionControlLateral, BrakeMigration, EnergyDeploy, EnergyRegen,
        WeightJacker,
    }
}

named_enum! {
    pub enum Axle { Both, Front, Rear }
}

impl Default for Axle {
    fn default() -> Self {
        Axle::Both
    }
}

named_enum! {
    /// The direction of a change. Up is always "more": more pressure, more negative camber, stiffer, higher, more
    /// wing, brake to the front, open cooling ducts, more lock, a longer ratio, more intervention.
    pub enum Adjust { Up, Down }
}

named_enum! {
    /// What the driver told Carlo about a setting in the car's setup screen (talk-back, 23 October 2026): it is on
    /// its highest step, on its lowest, or it cannot be adjusted on this axle.
    pub enum SetupLimit { AtMax, AtMin, Fixed }
}

named_enum! {
    /// What Carlo saw in the data.
    pub enum Symptom {
        PressureHigh, PressureLow, CamberTooMuch, CamberTooLittle,
        FrontLocking, RearLocking, ExitWheelspin,
        EntryOversteer, MidOversteer, ExitOversteer,
        Understeer, RearHotter,
        Bottoming, BrakesHot, BrakesCold, EngineHot, EngineCold,
        OnLimiter, TopGearUnused, TopGearLong,
        WetConditions,
    }
}

/// A proposed change, with the reason and how strong the evidence is.
#[derive(Debug, Clone, PartialEq)]
pub struct SetupChange {
    pub param: SetupParam,
    pub axle: Axle,
    pub direction: Adjust,
    pub why: Symptom,
    pub evidence: f32,
    pub severity: i32,

    /// Where the setting stands now, when the game shows it (LMU's setup file).
    pub current: Option<String>,

    /// Is this setting certainly on this car (read from the game), or is it an estimate by class?
    pub verified: bool,

    /// Where in the lap it happens (metres from the line), the worst first; empty when it is everywhere. Carlo said
    /// "the rear of the car is hitting the ground" without where, and the driver wondered whether he did not mean
    /// the front (Spa, 1 October: the rear, in Eau Rouge and Blanchimont).
    pub spots: Vec<f32>,
}

named_enum! {
    /// What Carlo looked at and found in order: tyres, brakes, balance.
    pub enum CheckArea { Tyres, Brakes, Balance }
}

/// Something Carlo checked and found good, with the numbers. He only gave advice on what was wrong, so the driver
/// heard nothing about pressure, camber or springs and thought Carlo did not look at them (Spa, 1 October).
/// Tyres: A = centre, B..C = the edges (°C). Brakes: A = front, B = rear (°C, the highest per lap).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SetupCheck {
    pub area: CheckArea,
    pub a: f32,
    pub b: f32,
    pub c: f32,
}

impl SetupCheck {
    pub fn new(area: CheckArea, a: f32, b: f32, c: f32) -> Self {
        Self { area, a, b, c }
    }
}

/// Carlo's setup advice after a stint.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct SetupAdvice {
    pub changes: Vec<SetupChange>,

    /// Things he saw but for which this car has no knob.
    pub not_adjustable: Vec<Symptom>,

    /// What he checked and found in order.
    pub checks: Vec<SetupCheck>,

    pub wet: bool,
    pub car_description: String,
    pub laps: i32,
    pub enough: bool,
}

/// A setting on an axle: the key of what is known per setting.
pub type Slot = (SetupParam, Axle);

/// What can be set up on this car in this game.
///
/// For LMU and AC that comes from the setup files the game itself writes (they say per setting whether it is
/// adjustable) and then it is certain (`verified`). AMS2's setup files are binary; there it comes from the class
/// table in `setup_catalog`, filled out with what the telemetry shows (a car that reports a TC setting has TC).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CarSetupProfile {
    pub game: String,
    pub car: String,
    pub car_class: String,
    pub adjustable: BTreeSet<SetupParam>,
    pub verified: bool,

    /// Where it comes from: "LMU-setupbestand", "AMS2-klasse GT3", "algemeen".
    pub source: String,

    /// The same for the screen: a text key of the app with its arguments (`source` is Dutch, for the logs).
    pub source_key: String,
    pub source_args: Vec<String>,

    /// Where the settings stand as the game shows them, per setting and axle ("P2", "46.0:54.0").
    pub current: OrderedMap<Slot, String>,

    /// The step a setting is on, as LMU's setup file gives it before the "//" (0 is the first step of the garage's
    /// list), per setting and axle; for the wheels of an axle the highest. Empty for the other games.
    pub steps: OrderedMap<Slot, i32>,

    /// Kinds of tyre this car has, as far as known.
    pub compounds: BTreeSet<CompoundKind>,

    pub capabilities: OrderedMap<Slot, SetupCapabilityEvidence>,

    /// The brake window the game gives for this car (`BrakeWindow::from_game`), set once the telemetry has shown it.
    pub game_brakes: Option<BrakeWindow>,

    /// What the driver told Carlo in the setup screen, per setting and axle (`setup_overrides` keeps it per car).
    pub limits: OrderedMap<Slot, SetupLimit>,

    /// A limit was let go here (Carlo advised the other way, so it will not be on its limit any more): save it.
    pub limits_changed: bool,
}

impl CarSetupProfile {
    pub fn has(&self, p: SetupParam) -> bool {
        self.adjustable.contains(&p)
    }

    pub fn is_verified(&self, param: SetupParam, axle: Axle) -> bool {
        let source = setup_capabilities::evidence(self, param, axle).source;
        if source == SetupCapabilitySource::Community {
            false
        } else {
            self.verified
                || matches!(
                    source,
                    SetupCapabilitySource::Game | SetupCapabilitySource::Research | SetupCapabilitySource::Own
                )
        }
    }

    /// The temperatures this car's brakes work in: the game's own window when it gives one (RaceRoom), otherwise by
    /// material (carbon or steel).
    pub fn brakes(&self) -> BrakeWindow {
        self.game_brakes.unwrap_or_else(|| BrakeWindow::for_class(&self.game, &self.car_class))
    }

    /// The setting of this axle is on the garage's first step, the lowest: "drop the pressures a step" cannot be done
    /// ("Carlo, the tyre pressure cannot go lower", LMU Ferrari 499P, 23 October 2026), nor "soften the rear
    /// anti-roll bar a click" on a bar that is detached (step 0 of LMU's list: "I have changed the anti-roll bar rear
    /// from P1 to detached"). Only for those two, whose lists run from low to high; other settings' lists may run
    /// either way.
    pub fn at_lowest_step(&self, p: SetupParam, a: Axle) -> bool {
        matches!(p, SetupParam::TyrePressure | SetupParam::AntiRollBar)
            && (self.steps.get(&(p, a)) == Some(&0) || (a != Axle::Both && self.steps.get(&(p, Axle::Both)) == Some(&0)))
    }

    pub fn at_lowest_pressure(&self, a: Axle) -> bool {
        self.at_lowest_step(SetupParam::TyrePressure, a)
    }

    /// This change cannot be made: the setting is on its limit that way, or not adjustable on that axle, as the
    /// driver said or as the setup file shows. A change on both axles is blocked when the setting is, or when both
    /// axles are.
    pub fn blocked(&self, p: SetupParam, a: Axle, d: Adjust) -> bool {
        if d == Adjust::Down && self.at_lowest_step(p, a) {
            return true;
        }
        let fixed = |axle: Axle| setup_capabilities::evidence(self, p, axle).state == SetupCapabilityState::Fixed;
        // On both axles only when both are fixed: "pressures down all round" still holds for the axle that can change.
        if if a == Axle::Both { fixed(Axle::Front) && fixed(Axle::Rear) } else { fixed(a) } {
            return true;
        }
        let own = SetupCapabilityEvidence { state: SetupCapabilityState::Adjustable, source: SetupCapabilitySource::Own };
        let on = |limit_axle: Axle, option_axle: Axle| match self.limits.get(&(p, limit_axle)) {
            Some(l) => {
                (*l == SetupLimit::Fixed && setup_capabilities::evidence(self, p, option_axle) != own)
                    || (*l == SetupLimit::AtMax && d == Adjust::Up)
                    || (*l == SetupLimit::AtMin && d == Adjust::Down)
            }
            None => false,
        };
        if a == Axle::Both {
            on(Axle::Both, a) || (on(Axle::Front, Axle::Front) && on(Axle::Rear, Axle::Rear))
        } else {
            on(Axle::Both, a) || on(a, a)
        }
    }

    /// Carlo advises this change: a limit the other way is no limit any more once it is made.
    pub fn advised(&mut self, p: SetupParam, a: Axle, d: Adjust) {
        let axles: &[Axle] = if a == Axle::Both { &[Axle::Both, Axle::Front, Axle::Rear] } else { &[a, Axle::Both] };
        for axle in axles {
            if let Some(l) = self.limits.get(&(p, *axle)).copied() {
                if (l == SetupLimit::AtMax && d == Adjust::Down) || (l == SetupLimit::AtMin && d == Adjust::Up) {
                    self.limits.remove(&(p, *axle));
                    self.limits_changed = true;
                }
            }
        }
    }

    pub fn current_value(&self, p: SetupParam, a: Axle) -> Option<&str> {
        self.current.get(&(p, a)).or_else(|| self.current.get(&(p, Axle::Both))).map(String::as_str)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_are_the_csharp_names() {
        assert_eq!(SetupParam::ALL.len(), 48);
        assert_eq!(SetupParam::AntiRollBar.to_string(), "AntiRollBar");
        assert_eq!(SetupParam::ALL[0], SetupParam::TyrePressure);
        assert_eq!(SetupParam::ALL[47], SetupParam::WeightJacker);
        assert_eq!(SetupParam::parse("rearwing", true), Some(SetupParam::RearWing));
        assert_eq!(SetupParam::parse("rearwing", false), None);
        assert_eq!(SetupParam::parse(" RearWing ", false), Some(SetupParam::RearWing));
        assert_eq!(SetupParam::parse("1", false), Some(SetupParam::Camber));
        assert_eq!(SetupParam::parse("48", true), None);
        assert_eq!(SetupParam::parse("Wing", true), None);
        assert_eq!(Axle::parse("REAR", true), Some(Axle::Rear));
        assert_eq!(SetupLimit::parse("atmax", true), Some(SetupLimit::AtMax));
        assert_eq!(Symptom::ALL.len(), 21);
        assert_eq!(format!("{} {} {}", Adjust::Down, CheckArea::Balance, Symptom::TopGearLong), "Down Balance TopGearLong");
        assert!(SetupParam::Camber < SetupParam::Abs && Axle::default() == Axle::Both);
    }

    #[test]
    fn the_first_step_of_the_garage_blocks_going_lower() {
        let mut car = CarSetupProfile::default();
        car.steps.insert((SetupParam::TyrePressure, Axle::Front), 0);
        car.steps.insert((SetupParam::AntiRollBar, Axle::Both), 0);
        car.steps.insert((SetupParam::Camber, Axle::Front), 0);
        assert!(car.at_lowest_pressure(Axle::Front) && !car.at_lowest_pressure(Axle::Rear));
        assert!(!car.at_lowest_pressure(Axle::Both));
        assert!(car.at_lowest_step(SetupParam::AntiRollBar, Axle::Rear), "the car's step holds for each axle");
        assert!(!car.at_lowest_step(SetupParam::Camber, Axle::Front), "only pressure and bar lists run low to high");
        assert!(car.blocked(SetupParam::TyrePressure, Axle::Front, Adjust::Down));
        assert!(!car.blocked(SetupParam::TyrePressure, Axle::Front, Adjust::Up));
    }

    // tools/talkback-sim: what the driver said in the setup screen.
    #[test]
    fn limits_block_one_way_and_are_let_go_when_carlo_advises_the_other() {
        let mut car = CarSetupProfile::default();
        car.adjustable.extend([SetupParam::Camber, SetupParam::RideHeight]);
        car.limits.insert((SetupParam::Camber, Axle::Rear), SetupLimit::AtMax);
        assert!(car.blocked(SetupParam::Camber, Axle::Rear, Adjust::Up));
        assert!(!car.blocked(SetupParam::Camber, Axle::Rear, Adjust::Down));
        assert!(!car.blocked(SetupParam::Camber, Axle::Front, Adjust::Up));
        assert!(!car.blocked(SetupParam::Camber, Axle::Both, Adjust::Up), "both axles: only when both are on it");
        car.limits.insert((SetupParam::Camber, Axle::Front), SetupLimit::AtMax);
        assert!(car.blocked(SetupParam::Camber, Axle::Both, Adjust::Up));
        car.advised(SetupParam::Camber, Axle::Rear, Adjust::Down);
        assert!(car.limits_changed && !car.blocked(SetupParam::Camber, Axle::Rear, Adjust::Up));

        car.limits.insert((SetupParam::RideHeight, Axle::Both), SetupLimit::AtMin);
        assert!(car.blocked(SetupParam::RideHeight, Axle::Front, Adjust::Down));
        car.advised(SetupParam::RideHeight, Axle::Front, Adjust::Up);
        assert!(!car.blocked(SetupParam::RideHeight, Axle::Front, Adjust::Down));

        car.limits.insert((SetupParam::Toe, Axle::Rear), SetupLimit::Fixed);
        assert!(car.blocked(SetupParam::Toe, Axle::Rear, Adjust::Up) && car.blocked(SetupParam::Toe, Axle::Rear, Adjust::Down));
        car.advised(SetupParam::Toe, Axle::Rear, Adjust::Down);
        assert!(car.blocked(SetupParam::Toe, Axle::Rear, Adjust::Up), "fixed is not let go by advice");
    }

    #[test]
    fn the_current_value_of_an_axle_falls_back_on_the_cars() {
        let mut car = CarSetupProfile::default();
        car.current.insert((SetupParam::BrakeBias, Axle::Both), "56.0 %".into());
        car.current.insert((SetupParam::Camber, Axle::Front), "-3.2".into());
        assert_eq!(car.current_value(SetupParam::BrakeBias, Axle::Front), Some("56.0 %"));
        assert_eq!(car.current_value(SetupParam::Camber, Axle::Front), Some("-3.2"));
        assert_eq!(car.current_value(SetupParam::Camber, Axle::Rear), None);
    }

    #[test]
    fn brakes_are_the_games_window_or_by_material() {
        let mut car = CarSetupProfile { game: "Automobilista 2".into(), car_class: "LMDh".into(), ..Default::default() };
        assert_eq!(car.brakes(), BrakeWindow::CARBON_CARBON);
        car.car_class = "GT3".into();
        assert_eq!(car.brakes(), BrakeWindow::STEEL);
        car.game_brakes = BrakeWindow::from_game(false, Some(&[250.0, 550.0, 850.0]));
        assert_eq!(car.brakes().danger, 1000.0);
    }
}
