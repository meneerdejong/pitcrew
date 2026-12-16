//! Port of the storage types of `CornerModels.cs` (`Corner`, `TrackLayout`, `CornerPassData`): what the store saves
//! and reads for the old corner detection. `CornerAnalysis` in that file belongs to the analysis and is not here.

use super::dotnet::DateTime;
use serde::{Deserialize, Serialize};

/// Represents a detected corner on a track. In `track_layouts.corners_json` with the C# property names.
#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Corner {
    pub corner_number: i32,
    /// LapDistance at corner entry
    pub entry_distance: f32,
    /// LapDistance at apex
    pub apex_distance: f32,
    /// LapDistance at corner exit
    pub exit_distance: f32,
    /// Learned brake point
    pub typical_brake_point: f32,
    /// "Left" or "Right"
    pub direction: String,
    /// "Hairpin", "Chicane", "Fast", "Medium", "Slow"
    pub corner_type: String,
    /// Named corner (e.g. "Eau Rouge", "La Source") from CrewChief data
    pub corner_name: String,
    /// Common overtaking location from CrewChief data
    pub is_overtaking_spot: bool,
}

/// Track layout with all corners
#[derive(Debug, Clone, PartialEq, Default)]
pub struct TrackLayout {
    pub track_name: String,
    pub track_variation: String,
    pub track_length: f32,
    pub corners: Vec<Corner>,
    pub last_updated: DateTime,
    pub laps_analyzed: i32,
    pub game_version: String,
}

/// Data collected for a single corner pass
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CornerPassData {
    pub session_id: i32,
    pub lap_number: i32,
    pub corner_number: i32,

    // Timing
    pub entry_time: f32,
    pub apex_time: f32,
    pub exit_time: f32,

    // Brake data
    pub brake_point_distance: f32,
    pub max_brake_pressure: f32,
    pub brake_duration: f32,

    // Speed data
    pub entry_speed: f32,
    pub apex_speed: f32,
    pub exit_speed: f32,
    pub min_speed: f32,

    // Gear data
    /// Gear at corner entry
    pub entry_gear: i32,
    /// Gear at min-speed point (apex)
    pub apex_gear: i32,
    /// Gear at corner exit
    pub exit_gear: i32,

    // Technique indicators
    /// Brake + Steering overlap
    pub trail_braking: bool,
    /// Early throttle application
    pub throttle_on_apex: f32,
    pub max_steering: f32,
    /// Seconds with no brake & no throttle (dead zone)
    pub coasting_duration: f32,

    // Screenshot UUIDs: one per corner phase, referencing files in Screenshots folder
    /// UUID of screenshot captured at first brake input
    pub screenshot_brake_id: Option<String>,
    /// UUID of screenshot captured when steering exceeds threshold (turn-in)
    pub screenshot_turn_in_id: Option<String>,
    /// UUID of screenshot captured at throttle application past 50%
    pub screenshot_throttle_id: Option<String>,
    /// UUID of screenshot captured when steering straightens (corner exit)
    pub screenshot_exit_id: Option<String>,
    pub timestamp: DateTime,
}

impl CornerPassData {
    pub fn corner_time(&self) -> f32 {
        self.exit_time - self.entry_time
    }
}
