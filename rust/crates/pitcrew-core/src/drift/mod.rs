//! Drift scoring (port of `PitCrew.Core/Drift`).
//!
//! The damage per part comes from [`crate::models::VehicleDamage`] (the C# `Models/VehicleDamage.cs`).

mod proximity;
mod scorer;

pub use proximity::{DriftProximity, ProximitySource};
pub use scorer::{DriftEvent, DriftEventHandler, DriftEventKind, DriftRunStats, DriftScorer, DriftState};
