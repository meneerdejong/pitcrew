//! What this module uses of the parts of `PitCrew.Services` that are not ported yet, as traits and plain data:
//! exactly what is called, nothing more.
//!
//! | C# | here |
//! |---|---|
//! | `Localization.L.Get(key, args)` | [`Localizer`] |
//! | `CoachingEngine` as `RaceDataSummarizer` reads it (`CarloStrategyContext`, `TyreWearPerLap`, `FuelPerLap`) | [`LiveCoaching`] |
//! | `CoachingEngine` as `SessionHost` drives it (`TtsEnabled`, `UpdateReplayViewing`, `UpdateSpotter`, `WatchSetupScreen`, the modes, `AnalyzeTelemetry`) | [`HostCoaching`] |
//! | `CornerAnalysisEngine` (`AnalysisReady`, `FocusCorners`, `CurrentAnalysis`) and `TrackLayout.Corners` | [`CornerAnalysis`], [`CornerFinding`], [`TrackCorner`] |
//! | `CornerDetectionService` (`ProcessTelemetry`, `CurrentTrack`) | [`CornerDetection`] |
//! | `VoiceChatManager.UpdateTelemetry` | [`VoiceChat`] |
//! | `AiChatService.IsConfigured` | [`AiChat`] |
//! | `PitCrewApiClient` as `RaceDetectionService` and `DebugRecorder` use it | [`RacePresenceApi`], [`DebugUploadApi`] (both implemented for the real client) |
//!
//! The commentary's own stand-ins (`ResponseManager` and `L` as `PhraseBook`, `RaceCommentary.IAir` as `Air`, the AI
//! delegate) are used as they are, from [`crate::commentary`].

use pitcrew_core::models::TelemetryData;

use crate::api::dto::RaceDetectionResult;
use crate::api::PitCrewApiClient;

/// `L.Get(key, args)`: a string of the interface language, filled in. The arguments are already text, written as
/// the invariant culture writes them.
pub trait Localizer {
    fn get(&self, key: &str, args: &[String]) -> String;
}

/// A corner of the track as the chat context names it (`TrackLayout.Corners`).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct TrackCorner {
    pub corner_number: i32,
    /// `CornerType.ToString()`.
    pub corner_type: String,
    /// `Direction.ToString()`.
    pub direction: String,
}

/// What the corner analysis found for one corner (`CornerAnalysisEngine.CurrentAnalysis`).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CornerFinding {
    pub corner_number: i32,
    pub primary_issue: String,
    pub suggestion: String,
    pub best_time: f32,
    pub average_time: f32,
    pub time_lost_vs_best: f32,
    pub average_brake_point: f32,
    pub optimal_brake_point: f32,
    pub brake_point_delta: f32,
}

/// The corner analysis as the chat context reads it.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CornerAnalysis {
    pub analysis_ready: bool,
    pub focus_corners: Vec<i32>,
    pub current_analysis: Vec<CornerFinding>,
}

/// The coaching engine as the chat context reads it.
pub trait LiveCoaching {
    /// `CarloStrategyContext()`: Carlo's own strategy, or `None`.
    fn carlo_strategy_context(&self) -> Option<String>;
    /// `TyreWearPerLap`.
    fn tyre_wear_per_lap(&self) -> Option<Vec<f32>>;
    /// `FuelPerLap` (a share of the tank).
    fn fuel_per_lap(&self) -> f32;
}

/// The coaching engine as the session host drives it.
pub trait HostCoaching: LiveCoaching {
    fn set_tts_enabled(&mut self, on: bool);
    /// `UpdateReplayViewing(t, game)`: true when the frame is a replay (or another car) being watched.
    fn update_replay_viewing(&mut self, t: &TelemetryData, game: &str) -> bool;
    fn update_spotter(&mut self, t: &TelemetryData);
    fn watch_setup_screen(&mut self, t: &TelemetryData, game: &str);
    fn set_drift_mode(&mut self, on: bool);
    fn set_destruction_mode(&mut self, on: bool);
    fn set_rally_mode(&mut self, on: bool);
    fn analyze_telemetry(&mut self, t: &TelemetryData);
}

pub trait CornerDetection {
    fn process_telemetry(&mut self, t: &TelemetryData);
    /// `CurrentTrack?.Corners`.
    fn current_corners(&self) -> Option<Vec<TrackCorner>>;
    /// The corner analysis engine's state now.
    fn analysis(&self) -> Option<CornerAnalysis>;
}

pub trait VoiceChat {
    fn update_telemetry(&mut self, t: &TelemetryData);
}

pub trait AiChat {
    fn is_configured(&self) -> bool;
}

/// The server as the race detection uses it.
pub trait RacePresenceApi {
    fn update_race_presence(
        &self,
        player_name: &str,
        track_name: &str,
        session_type: &str,
        participant_names: &[&str],
        lobby_id: Option<&str>,
    ) -> Option<RaceDetectionResult>;
    fn clear_race_presence(&self);
}

impl RacePresenceApi for PitCrewApiClient {
    fn update_race_presence(
        &self,
        player_name: &str,
        track_name: &str,
        session_type: &str,
        participant_names: &[&str],
        lobby_id: Option<&str>,
    ) -> Option<RaceDetectionResult> {
        PitCrewApiClient::update_race_presence(
            self,
            player_name,
            track_name,
            session_type,
            participant_names,
            lobby_id,
        )
    }

    fn clear_race_presence(&self) {
        PitCrewApiClient::clear_race_presence(self)
    }
}

/// The server as the debug recorder uses it: a batch of frames (each one JSON object), true when it was taken.
pub trait DebugUploadApi {
    fn send_debug_batch(&self, session_key: &str, frames: &[serde_json::Value]) -> bool;
}

impl DebugUploadApi for PitCrewApiClient {
    fn send_debug_batch(&self, session_key: &str, frames: &[serde_json::Value]) -> bool {
        PitCrewApiClient::send_debug_batch(self, session_key, frames)
    }
}
