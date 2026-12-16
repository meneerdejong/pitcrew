//! Destruction-derby scoring (port of `PitCrew.Core/Destruction`).
//!
//! Two things it uses live in [`crate::models`] and are re-exported here, where they were first ported:
//! [`VehicleDamage`] (the C# `Models/VehicleDamage.cs`) and [`Vec3`] (what the C# takes from
//! `System.Numerics.Vector3`).

mod scorer;
mod stunt_frame;

pub use crate::models::{Vec3, VehicleDamage};
pub use scorer::{DestructionRunStats, DestructionScorer, Pose, StuntEvent, StuntEventKind};
pub use stunt_frame::StuntFrame;
