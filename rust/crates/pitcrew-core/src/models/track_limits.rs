//! Port of `Models/TrackLimitTelemetry.cs`.

use std::collections::BTreeMap;

/// Optional, source-labelled observations. `None` means unavailable. Surface validity, AI corridors, approximate
/// road edges and the game's verdict are distinct facts. Never infer a legal boundary, penalty or tyre-count rule
/// from missing values.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct TrackLimitTelemetry {
    pub source: String,
    pub source_version: String,
    /// Seconds since the Unix epoch (UTC); 0 when not set.
    pub observed_at_utc: f64,
    pub source_time_seconds: Option<f64>,
    pub source_sequence: Option<i64>,
    pub track_id: String,
    pub layout_id: String,
    pub car_id: String,
    pub wheels_outside: Option<i32>,
    pub allowed_tyres_out: Option<i32>,
    pub penalties_enabled: Option<bool>,
    pub lap_valid: Option<bool>,
    /// Join metadata, separate from the raw source's `lap_valid` observation.
    pub joined_lap_validity_known: Option<bool>,
    pub joined_previous_lap_valid: Option<bool>,
    pub lap_cuts: Option<i32>,
    pub last_lap_cuts: Option<i32>,
    pub penalty_type: Option<i32>,
    pub penalty_parameter: Option<f64>,
    pub limit_steps: Option<f64>,
    pub steps_per_penalty: Option<i32>,
    pub steps_per_point: Option<i32>,
    pub num_penalties: Option<i32>,
    pub path_lateral_m: Option<f64>,
    pub track_edge_m: Option<f64>,
    pub ai_left_m: Option<f64>,
    pub ai_right_m: Option<f64>,
    pub body_size_m: Option<Vec<f32>>,
    pub geometry_source: String,
    pub geometry_kind: String,
    pub geometry_left_m: Option<f64>,
    pub geometry_right_m: Option<f64>,
    pub geometry_lateral_m: Option<f64>,
    pub geometry_flag: Option<i32>,
    pub wheels: Vec<WheelTrackTelemetry>,
    /// Additional named, finite raw channels; names are protocol identifiers, not a shared unit/enum.
    pub channels: BTreeMap<String, f64>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct WheelTrackTelemetry {
    pub contact_point: Option<[f32; 3]>,
    pub position: Option<[f32; 3]>,
    pub contact_normal: Option<[f32; 3]>,
    pub outside_direction: Option<[f32; 3]>,
    pub width_m: Option<f64>,
    pub radius_m: Option<f64>,
    pub surface_valid: Option<bool>,
    pub surface_section: Option<i32>,
    pub surface_origin: Option<i32>,
    pub surface_type: Option<i32>,
    pub surface_name: String,
    pub surface_pitlane: Option<bool>,
    pub surface_grip: Option<f64>,
    pub contact_material_id1: Option<i32>,
    pub contact_material_id2: Option<i32>,
    pub in_contact: Option<bool>,
    pub channels: BTreeMap<String, f64>,
}
