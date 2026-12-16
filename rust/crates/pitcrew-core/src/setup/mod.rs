//! Car setups (port of PitCrew.Core/Setup).
//!
//! What a car can adjust in each game ([`setup_catalog`], [`setup_capabilities`], the setup files in [`files`] and
//! the setup screens in [`screen`]), what the driver said of it ([`setup_overrides`], [`setup_options`]), what Carlo
//! gathers over a stint ([`stint_data`], [`grip_envelope`], [`tyre_grip_stats`], [`grip_channels`]) and the advice he
//! makes of it ([`setup_advisor`]), with the temperature windows of brakes and tyres ([`brake_window`],
//! [`heat_colors`]).

pub mod brake_window;
pub mod files;
pub mod grip_channels;
pub mod grip_envelope;
pub mod heat_colors;
pub mod screen;
pub mod setup_advisor;
pub mod setup_capabilities;
pub mod setup_capability_seed;
pub mod setup_catalog;
pub mod setup_file_reader;
pub mod setup_model;
pub mod setup_options;
pub mod setup_test;
pub mod setup_overrides;
pub mod stint_data;
pub(crate) mod text;
pub mod tyre_grip_stats;

pub use brake_window::{BrakeWindow, MeasuredTyreRange, TyreWindow};
pub use grip_channels::GripChannels;
pub use grip_envelope::{GripBand, GripEnvelope, GripShift};
pub use setup_advisor::DownforceNeed;
pub use setup_capabilities::{SetupCapabilityCar, SetupCapabilityEvidence, SetupCapabilitySource, SetupCapabilityState};
pub use setup_model::{
    Adjust, Axle, CarSetupProfile, CheckArea, SetupAdvice, SetupChange, SetupCheck, SetupLimit, SetupParam, Slot, Symptom,
};
pub use setup_options::{SetupOptionRow, SetupOptionState};
pub use stint_data::{CornerPart, StintData};
pub use text::{CiMap, OrderedMap};
pub use tyre_grip_stats::TyreGripStats;
