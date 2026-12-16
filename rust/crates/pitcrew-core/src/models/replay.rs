//! Port of `Models/ReplayTelemetry.cs`.

/// Native replay evidence, independent of the live player's identity. `None` means unavailable, never normal-speed
/// playback or the player's car. A user may explicitly select replay viewing for a feed without a native replay flag.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct ReplayTelemetry {
    pub active: Option<bool>,
    pub position_seconds: Option<f64>,
    pub playback_speed: Option<f32>,
    pub focus_id: String,
    pub timeline_id: String,
    pub focus_world_position: Option<[f32; 3]>,
    pub focus_distance_meters: Option<f64>,
    pub vehicle_telemetry_available: bool,
    pub inputs_available: bool,
    pub wheel_telemetry_available: bool,
    pub field_available: bool,
    pub weather_available: bool,
    pub race_clock_available: bool,
}
