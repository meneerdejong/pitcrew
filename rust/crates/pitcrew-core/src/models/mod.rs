//! The telemetry model every game reader fills (port of `PitCrew.Core/Models` and `SharedMemory/AMS2Enums.cs`).

mod enums;
mod race_control;
mod replay;
mod telemetry;
mod track_limit_codec;
mod track_limits;
pub mod tyre_wear_scale;
mod vec3;
mod vehicle_damage;

pub use enums::*;
pub use race_control::*;
pub use replay::ReplayTelemetry;
pub use telemetry::{CarPosition, ParticipantData, TelemetryData};
pub use track_limit_codec::TrackLimitTelemetryCodec;
pub use track_limits::{TrackLimitTelemetry, WheelTrackTelemetry};
pub use vec3::Vec3;
pub use vehicle_damage::VehicleDamage;
