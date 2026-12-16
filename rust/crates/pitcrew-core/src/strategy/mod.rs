//! Race strategy and the race engineer (port of PitCrew.Core/Strategy).
//!
//! The tyre kinds ([`tyre_compounds`]), what the player tells Carlo about the race ([`race_plan`]), the stop and fuel
//! arithmetic ([`strategy_calculator`]), the sample Carlo is fed ([`engineer_sample`]), the values in his sentences
//! and where he talks to ([`engineer_values`]) and Carlo himself ([`race_engineer`]).

pub mod engineer_sample;
pub mod engineer_values;
pub mod race_engineer;
pub mod race_plan;
pub mod strategy_calculator;
pub mod tyre_compounds;

pub use engineer_sample::{EngineerCar, EngineerSample, EngineerSession, PitPhase};
pub use engineer_values::{
    EngineerHistory, EngineerMessage, EngineerOutput, EngineerPhrase, EngineerValue, FuelSourceKind, StopWork,
    StrategySnapshot, TrafficRef,
};
pub use race_engineer::{RaceEngineer, RainLimits};
pub use race_plan::{RaceLength, RacePlan, WeatherForecast};
pub use strategy_calculator::{PlannedStop, StopReason, StrategyInput, StrategyResult};
pub use tyre_compounds::CompoundKind;

/// `MathF.Max`: a NaN on either side gives NaN (Rust's `f32::max` would drop it).
pub(crate) fn maxf(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else if a > b {
        a
    } else {
        b
    }
}

/// `MathF.Min`: a NaN on either side gives NaN.
pub(crate) fn minf(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else if a < b {
        a
    } else {
        b
    }
}
