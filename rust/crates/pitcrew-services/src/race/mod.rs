//! The field, the recording and the replay.
//!
//! | C# (`PitCrew.Services`) | Rust (this module) |
//! |---|---|
//! | `ParticipantTracker.cs` | [`participant_tracker`] |
//! | `RaceCommentary.Attach(tracker)`: the tracker as Fred's field, Fred as the listener of its events | [`fred`] |
//! | `RaceDetectionService.cs` | [`race_detection_service`] |
//! | `RaceDataSummarizer.cs` | [`race_data_summarizer`] |
//! | `SessionRecorder.cs` | [`session_recorder`] |
//! | `DebugRecorder.cs` | [`debug_recorder`] |
//! | `RecordingProfileSwitch.cs` | [`recording_profile_switch`] |
//! | `SessionHost.cs` | [`session_host`] |
//! | `TrackLimits/` | [`track_limits`] (its own table) |
//! | `Replay/` | [`replay`] (its own table) |
//! | `DateTime`, `TimeSpan` where the tracker shares its time with Fred | [`clock`] |
//! | `Dictionary<string, T>` walked in .NET's order | `name_map` |
//! | what is not ported yet (`L`, `CoachingEngine`, corner detection, voice chat, AI chat) | [`stand_ins`] |
//!
//! `testdata/` holds the C# generator of the golden files and the files themselves (`testdata/README.md`).

pub mod clock;
pub mod debug_recorder;
mod fred;
mod name_map;
pub mod participant_tracker;
pub mod race_data_summarizer;
pub mod race_detection_service;
pub mod recording_profile_switch;
pub mod replay;
pub mod session_host;
pub mod session_recorder;
pub mod stand_ins;
pub mod track_limits;

#[cfg(test)]
pub(crate) mod codec;
#[cfg(test)]
mod fred_replay_tests;
#[cfg(test)]
mod golden_tests;
#[cfg(test)]
mod tape;
#[cfg(test)]
mod testdata_frames;

pub use debug_recorder::DebugRecorder;
pub use participant_tracker::{NoEvents, ParticipantTracker, TrackerEvents};
pub use race_data_summarizer::RaceDataSummarizer;
pub use race_detection_service::RaceDetectionService;
pub use recording_profile_switch::RecordingProfileSwitch;
pub use session_host::SessionHost;
pub use session_recorder::SessionRecorder;