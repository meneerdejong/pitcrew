//! Rally stages (port of `PitCrew.Core/Rally`).
//!
//! The damage per part comes from [`crate::models::VehicleDamage`] (the C# `Models/VehicleDamage.cs`).

mod stage_tracker;

pub use stage_tracker::{
    CarCondition, ConditionArea, RallyEvent, RallyEventHandler, RallyEventKind, RallyFrame, RallyReference,
    RallyStageStats, RallyStageTracker, StageState,
};
