//! A game's raw numbers as the shared enums: the C# casts `(GameState)value`.
//!
//! A C# enum keeps any number it is cast from; a Rust enum cannot. A number outside the enum (a newer game version)
//! becomes the enum's zero value here, or `Invalid` for the two enums that have one at -1.

use crate::models::{
    ErsDeploymentMode, FlagColour, FlagReason, GameState, LaunchStage, PitMode, PitSchedule, RaceState, SessionState,
    YellowFlagState,
};

pub fn game_state(value: u32) -> GameState {
    match value {
        1 => GameState::FrontEnd,
        2 => GameState::IngamePlaying,
        3 => GameState::IngamePaused,
        4 => GameState::IngameInMenuTimeTicking,
        5 => GameState::IngameRestarting,
        6 => GameState::IngameReplay,
        7 => GameState::FrontEndReplay,
        _ => GameState::Exited,
    }
}

pub fn session_state(value: u32) -> SessionState {
    match value {
        1 => SessionState::Practice,
        2 => SessionState::Test,
        3 => SessionState::Qualify,
        4 => SessionState::FormationLap,
        5 => SessionState::Race,
        6 => SessionState::TimeAttack,
        _ => SessionState::Invalid,
    }
}

pub fn race_state(value: u32) -> RaceState {
    match value {
        1 => RaceState::NotStarted,
        2 => RaceState::Racing,
        3 => RaceState::Finished,
        4 => RaceState::Disqualified,
        5 => RaceState::Retired,
        6 => RaceState::DNF,
        _ => RaceState::Invalid,
    }
}

pub fn flag_colour(value: u32) -> FlagColour {
    match value {
        1 => FlagColour::Green,
        2 => FlagColour::Blue,
        3 => FlagColour::WhiteSlowCar,
        4 => FlagColour::WhiteFinalLap,
        5 => FlagColour::Red,
        6 => FlagColour::Yellow,
        7 => FlagColour::DoubleYellow,
        8 => FlagColour::BlackAndWhite,
        9 => FlagColour::BlackOrangeCircle,
        10 => FlagColour::Black,
        11 => FlagColour::Chequered,
        _ => FlagColour::None,
    }
}

pub fn flag_reason(value: u32) -> FlagReason {
    match value {
        1 => FlagReason::SoloCrash,
        2 => FlagReason::VehicleCrash,
        3 => FlagReason::VehicleObstruction,
        _ => FlagReason::None,
    }
}

pub fn pit_mode(value: u32) -> PitMode {
    match value {
        1 => PitMode::DrivingIntoPits,
        2 => PitMode::InPit,
        3 => PitMode::DrivingOutOfPits,
        4 => PitMode::InGarage,
        5 => PitMode::DrivingOutOfGarage,
        _ => PitMode::None,
    }
}

pub fn pit_schedule(value: u32) -> PitSchedule {
    match value {
        1 => PitSchedule::PlayerRequested,
        2 => PitSchedule::EngineerRequested,
        3 => PitSchedule::DamageRequested,
        4 => PitSchedule::Mandatory,
        5 => PitSchedule::DriveThrough,
        6 => PitSchedule::StopGo,
        7 => PitSchedule::PitspotOccupied,
        _ => PitSchedule::None,
    }
}

pub fn ers_deployment_mode(value: i32) -> ErsDeploymentMode {
    match value {
        1 => ErsDeploymentMode::Off,
        2 => ErsDeploymentMode::Build,
        3 => ErsDeploymentMode::Balanced,
        4 => ErsDeploymentMode::Attack,
        5 => ErsDeploymentMode::Qual,
        _ => ErsDeploymentMode::None,
    }
}

pub fn yellow_flag_state(value: i32) -> YellowFlagState {
    match value {
        0 => YellowFlagState::NoFlag,
        1 => YellowFlagState::Pending,
        2 => YellowFlagState::PitsClosed,
        3 => YellowFlagState::PitLeadLap,
        4 => YellowFlagState::PitsOpen,
        5 => YellowFlagState::PitsOpen2,
        6 => YellowFlagState::LastLap,
        7 => YellowFlagState::Resume,
        8 => YellowFlagState::RaceHalt,
        _ => YellowFlagState::Invalid,
    }
}

pub fn launch_stage(value: i32) -> LaunchStage {
    match value {
        0 => LaunchStage::Off,
        1 => LaunchStage::Rev,
        2 => LaunchStage::On,
        _ => LaunchStage::Invalid,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_value_of_an_enum_casts_back_to_itself() {
        for value in 0..8 {
            assert_eq!(game_state(value) as u32, value);
        }
        for value in 0..7 {
            assert_eq!(session_state(value) as u32, value);
            assert_eq!(race_state(value) as u32, value);
        }
        for value in 0..12 {
            assert_eq!(flag_colour(value) as u32, value);
        }
        for value in 0..4 {
            assert_eq!(flag_reason(value) as u32, value);
        }
        for value in 0..6 {
            assert_eq!(pit_mode(value) as u32, value);
            assert_eq!(ers_deployment_mode(value as i32) as i32, value as i32);
        }
        for value in 0..8 {
            assert_eq!(pit_schedule(value) as u32, value);
        }
        for value in -1..9 {
            assert_eq!(yellow_flag_state(value) as i32, value);
        }
        for value in -1..3 {
            assert_eq!(launch_stage(value) as i32, value);
        }
    }

    #[test]
    fn a_number_outside_the_enum_is_its_zero_or_invalid() {
        assert_eq!(game_state(99), GameState::Exited);
        assert_eq!(pit_mode(u32::MAX), PitMode::None);
        assert_eq!(yellow_flag_state(42), YellowFlagState::Invalid);
        assert_eq!(launch_stage(-7), LaunchStage::Invalid);
    }
}
