//! Port of `Setup/SetupCapabilities.cs`: what is known per setting and axle of a car (adjustable or fixed), and who
//! says so.

use super::setup_model::{named_enum, Axle, CarSetupProfile, SetupLimit, SetupParam, Slot};
use crate::championship::dotnet::{eq_ignore_case, to_upper_invariant};

named_enum! {
    pub enum SetupCapabilityState { Unknown, Adjustable, Fixed }
}

named_enum! {
    pub enum SetupCapabilitySource { Unknown, Class, Game, Research, Community, Disputed, Own }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct SetupCapabilityEvidence {
    pub state: SetupCapabilityState,
    pub source: SetupCapabilitySource,
}

impl Default for SetupCapabilityEvidence {
    fn default() -> Self {
        Self { state: SetupCapabilityState::Unknown, source: SetupCapabilitySource::Unknown }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct SetupCapabilityCar {
    pub game: String,
    pub car: String,
    pub car_class: String,
}

impl SetupCapabilityCar {
    /// The car as evidence is kept for it: the game under one name whatever the app calls it. `None` when there is
    /// no game or car, a name is too long or holds control characters, or a RaceRoom car comes without its class
    /// (RaceRoom has models of the same name in several classes).
    pub fn from(game: &str, car: &str, car_class: &str) -> Option<SetupCapabilityCar> {
        let game = game.trim();
        let car = car.trim();
        let car_class = car_class.trim();
        let length = |s: &str| s.encode_utf16().count();
        if length(game) == 0
            || length(game) > 64
            || length(car) == 0
            || length(car) > 160
            || length(car_class) > 160
            || game.chars().any(char::is_control)
            || car.chars().any(char::is_control)
            || car_class.chars().any(char::is_control)
        {
            return None;
        }
        let game = match to_upper_invariant(game).as_str() {
            "AMS2" | "AUTOMOBILISTA 2" | "AUTOMOBILISTA2" => "AMS2",
            "RACEROOM" | "RACE ROOM" | "RACEROOM RACING EXPERIENCE" | "R3E" | "RR" => "RaceRoom",
            "LE MANS ULTIMATE" | "LMU" => "LMU",
            "ASSETTO CORSA" | "AC" => "AC",
            "ASSETTO CORSA COMPETIZIONE" | "ACC" => "ACC",
            "ASSETTO CORSA EVO" | "AC EVO" => "Assetto Corsa EVO",
            "ASSETTO CORSA RALLY" | "AC RALLY" | "ACR" => "Assetto Corsa Rally",
            _ => game,
        };
        if game == "RaceRoom" && car_class.is_empty() {
            return None;
        }
        Some(SetupCapabilityCar { game: game.to_owned(), car: car.to_owned(), car_class: car_class.to_owned() })
    }

    pub fn matches(&self, other: &SetupCapabilityCar) -> bool {
        eq_ignore_case(&self.game, &other.game)
            && eq_ignore_case(&self.car, &other.car)
            && eq_ignore_case(&self.car_class, &other.car_class)
    }
}

/// The axles a setting is set on: front and rear for what a car has per axle, the car as a whole for the rest.
pub fn axles(param: SetupParam) -> &'static [Axle] {
    use SetupParam::*;
    match param {
        TyrePressure | Camber | Toe | Springs | AntiRollBar | SlowBump | SlowRebound | FastBump | FastRebound
        | RideHeight | Packers | BrakeDucts | TyreCompound | Abs | ThirdSpring | ThirdBumpStop | ThirdSlowBump
        | ThirdSlowRebound | ThirdFastBump | ThirdFastRebound => &[Axle::Front, Axle::Rear],
        _ => &[Axle::Both],
    }
}

/// Lays evidence from one source over the profile, setting by setting: what is said of the car as a whole goes
/// first and counts for each axle, what is said of an axle after it. The car's list follows: a setting that can be
/// adjusted on an axle is in it, one that is fixed everywhere is not.
pub fn apply(profile: &mut CarSetupProfile, source: SetupCapabilitySource, settings: &[(Slot, SetupCapabilityState)]) {
    // The settings in the order they first come by, each with what is said of it.
    let mut params: Vec<SetupParam> = Vec::new();
    for ((param, _), _) in settings {
        if !params.contains(param) {
            params.push(*param);
        }
    }
    for param in params {
        let axes = axles(param);
        let group = settings.iter().filter(|((p, _), _)| *p == param);
        let whole_car_first =
            group.clone().filter(|((_, a), _)| *a == Axle::Both).chain(group.filter(|((_, a), _)| *a != Axle::Both));
        for ((_, original), state) in whole_car_first {
            if *state == SetupCapabilityState::Unknown {
                continue;
            }
            let slot = (param, if axes == [Axle::Both] { Axle::Both } else { *original });
            let evidence = SetupCapabilityEvidence { state: *state, source };
            profile.capabilities.insert(slot, evidence);
            if slot.1 == Axle::Both {
                for axle in axes {
                    profile.capabilities.insert((param, *axle), evidence);
                }
            }
            if *state == SetupCapabilityState::Adjustable
                && source == SetupCapabilitySource::Own
                && profile.limits.get(&slot) == Some(&SetupLimit::Fixed)
            {
                profile.limits.remove(&slot);
            }
        }
        let states: Vec<SetupCapabilityState> = axes.iter().map(|axle| evidence(profile, param, *axle).state).collect();
        if states.contains(&SetupCapabilityState::Adjustable) {
            profile.adjustable.insert(param);
        } else if states.iter().all(|state| *state == SetupCapabilityState::Fixed) {
            profile.adjustable.remove(&param);
        }
    }
}

/// What is known of a setting on an axle: of that axle, else of the car as a whole, else nothing.
pub fn evidence(profile: &CarSetupProfile, param: SetupParam, axle: Axle) -> SetupCapabilityEvidence {
    profile
        .capabilities
        .get(&(param, axle))
        .or_else(|| profile.capabilities.get(&(param, Axle::Both)))
        .copied()
        .unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::setup::setup_capability_seed;
    use crate::setup::setup_model::Adjust;
    use Axle::{Both, Front, Rear};
    use SetupCapabilityState::{Adjustable, Fixed};
    use SetupParam::*;

    // tools/setup-screen-test/SetupCapabilityChecks.cs
    #[test]
    fn a_car_is_one_identity_whatever_the_game_is_called() {
        let bmw = SetupCapabilityCar::from("RaceRoom Racing Experience", "BMW M4 GT3 DTM", "DTM 2024").unwrap();
        assert_eq!(bmw.game, "RaceRoom");
        assert!(SetupCapabilityCar::from("RR", &bmw.car, &bmw.car_class).is_some_and(|rr| rr.matches(&bmw)));
        assert!(SetupCapabilityCar::from("RR", &bmw.car, "").is_none(), "RaceRoom needs the class");
        let rally = SetupCapabilityCar::from("Assetto Corsa Rally", "test car", "").unwrap();
        let original = SetupCapabilityCar::from("Assetto Corsa", "test car", "").unwrap();
        assert!(rally.game == "Assetto Corsa Rally" && original.game == "AC" && !rally.matches(&original));
        assert_eq!(SetupCapabilityCar::from(" automobilista 2 ", " Car ", " GT3 ").unwrap().game, "AMS2");
        assert_eq!(SetupCapabilityCar::from("BeamNG.drive", "pickup", "").unwrap().game, "BeamNG.drive");
        assert!(SetupCapabilityCar::from("", "car", "").is_none());
        assert!(SetupCapabilityCar::from("AMS2", " ", "").is_none());
        assert!(SetupCapabilityCar::from("AMS2", "car\u{7}", "").is_none());
        assert!(SetupCapabilityCar::from(&"x".repeat(65), "car", "").is_none());
        assert!(SetupCapabilityCar::from("AMS2", &"x".repeat(161), "").is_none());
    }

    #[test]
    fn evidence_per_axle_and_who_gave_it() {
        let bmw = SetupCapabilityCar::from("RaceRoom Racing Experience", "BMW M4 GT3 DTM", "DTM 2024").unwrap();
        let bmw_seed = setup_capability_seed::for_car(&bmw);
        let mut profile = CarSetupProfile {
            game: bmw.game.clone(),
            car: bmw.car.clone(),
            car_class: bmw.car_class.clone(),
            verified: true,
            ..Default::default()
        };
        let votes = [((FrontWing, Both), Adjustable), ((ThirdSpring, Front), Fixed), ((ThirdSpring, Rear), Adjustable)];
        apply(&mut profile, SetupCapabilitySource::Community, &votes);
        assert!(
            profile.has(ThirdSpring)
                && profile.blocked(ThirdSpring, Front, Adjust::Up)
                && !profile.blocked(ThirdSpring, Rear, Adjust::Up),
            "a fixed front control does not hide or block the adjustable rear control"
        );
        assert!(
            !profile.is_verified(ThirdSpring, Rear),
            "a community-only control stays unverified even on a profile verified by the game"
        );
        assert!(profile.is_verified(Camber, Front), "nothing known of it: the profile's word");

        apply(&mut profile, SetupCapabilitySource::Research, bmw_seed);
        assert!(
            !profile.has(FrontWing)
                && profile.blocked(FrontWing, Front, Adjust::Up)
                && evidence(&profile, FrontWing, Both).source == SetupCapabilitySource::Research,
            "the observed fixed front wing takes priority over a community report"
        );

        apply(&mut profile, SetupCapabilitySource::Own, &[((FrontWing, Both), Adjustable)]);
        assert!(
            profile.has(FrontWing)
                && !profile.blocked(FrontWing, Front, Adjust::Up)
                && evidence(&profile, FrontWing, Both).source == SetupCapabilitySource::Own,
            "the player's correction takes effect for their current profile"
        );
    }

    // tools/setup-screen-test, check 7
    #[test]
    fn a_change_on_both_axles_is_blocked_only_when_both_are_fixed() {
        let mut car = CarSetupProfile { game: "RaceRoom".into(), car: "x".into(), car_class: "y".into(), ..Default::default() };
        apply(&mut car, SetupCapabilitySource::Game, &[((TyrePressure, Front), Adjustable), ((TyrePressure, Rear), Fixed)]);
        assert!(!car.blocked(TyrePressure, Both, Adjust::Down) && car.blocked(TyrePressure, Rear, Adjust::Down));
        assert!(car.has(TyrePressure));
        apply(&mut car, SetupCapabilitySource::Game, &[((TyrePressure, Front), Fixed)]);
        assert!(car.blocked(TyrePressure, Both, Adjust::Down) && !car.has(TyrePressure));
    }

    #[test]
    fn the_whole_car_goes_first_and_a_setting_of_the_car_has_one_slot() {
        // Said of the car as a whole after an axle in the list: still laid first, so the axle's word stays.
        let mut car = CarSetupProfile::default();
        apply(&mut car, SetupCapabilitySource::Game, &[((Camber, Rear), Fixed), ((Camber, Both), Adjustable)]);
        assert_eq!(evidence(&car, Camber, Front).state, Adjustable);
        assert_eq!(evidence(&car, Camber, Rear).state, Fixed);
        assert!(car.has(Camber));
        // Brake bias is the car's: "front" and "rear" both land on the one slot, the last one said stands.
        apply(&mut car, SetupCapabilitySource::Game, &[((BrakeBias, Front), Adjustable), ((BrakeBias, Rear), Fixed)]);
        assert_eq!(evidence(&car, BrakeBias, Both).state, Fixed);
        assert!(!car.capabilities.contains_key(&(BrakeBias, Front)) && !car.has(BrakeBias));
        // Unknown says nothing.
        apply(&mut car, SetupCapabilitySource::Game, &[((Toe, Front), SetupCapabilityState::Unknown)]);
        assert!(!car.capabilities.contains_key(&(Toe, Front)) && !car.has(Toe));
        // The driver's own tick takes a "fixed" said earlier off that slot.
        car.limits.insert((Toe, Rear), SetupLimit::Fixed);
        apply(&mut car, SetupCapabilitySource::Own, &[((Toe, Rear), Adjustable)]);
        assert!(car.limits.is_empty() && car.has(Toe));
    }

    #[test]
    fn settings_per_axle() {
        assert_eq!(axles(Abs), [Front, Rear]);
        assert_eq!(axles(ThirdBumpStop), [Front, Rear]);
        assert_eq!(axles(BrakeBias), [Both]);
        assert_eq!(axles(Caster), [Both]);
        assert_eq!(axles(FrontWing), [Both]);
    }
}
