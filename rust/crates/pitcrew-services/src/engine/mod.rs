//! The coaching engine that drives Jack, Carlo and Fred during a session.
//!
//! | C# (`PitCrew.Services`) | Rust (this module) |
//! |---|---|
//! | `CoachingEngine.cs`: the session, the lap, the frame, Carlo's and Jack's rules of the priority chain | [`coaching_engine`] |
//! | `CoachingEngine.cs`: `Speak`, `CanSpeak`, the switches per coach, the clocks; the C# events | [`core`] (`EngineEvent`) |
//! | `CoachingEngine.Awareness.cs` | [`awareness`] |
//! | `CoachingEngine.BrakeTrainer.cs` | [`brake_trainer`] |
//! | `CoachingEngine.CalmMoments.cs` | [`calm_moments`] |
//! | `CoachingEngine.CarHealth.cs` | [`car_health`] |
//! | `CoachingEngine.CarLimit.cs` | [`car_limit`] |
//! | `CoachingEngine.Carlo.cs` | [`carlo`] |
//! | `CoachingEngine.Chat.cs` | [`chat`] |
//! | `CoachingEngine.Commentary.cs` | [`commentary`] (with `commentary::engine_air`'s rule) |
//! | `CoachingEngine.CornerCoach.cs` | [`corner_coach`] |
//! | `CoachingEngine.Drift.cs` | [`drift`] |
//! | `CoachingEngine.Experiment.cs` | [`experiment`] |
//! | `CoachingEngine.ForceFeedback.cs` | [`force_feedback`] |
//! | `CoachingEngine.GameWindows.cs` | [`game_windows`] |
//! | `CoachingEngine.Heat.cs` | [`heat`] |
//! | `CoachingEngine.JackTalk.cs` | [`jack_talk`] |
//! | `CoachingEngine.Memory.cs` | [`memory`] |
//! | `CoachingEngine.Practice.cs` | [`practice`] |
//! | `CoachingEngine.Replay.cs` | [`replay`] |
//! | `CoachingEngine.SessionPolicy.cs` | [`session_policy`] |
//! | `CoachingEngine.SessionWatches.cs` | [`session_watches`] |
//! | `CoachingEngine.SetupTalk.cs` | [`setup_talk`] |
//! | `CoachingEngine.ShiftPoints.cs` | [`shift_points`] |
//! | `CoachingEngine.Spotter.cs` | [`spotter`] |
//! | `CoachingEngine.Stunts.cs` | [`stunts`] |
//! | `CoachingEngine.TalkBack.cs` | [`talk_back`] |
//! | `SpotterAudioGate.cs` | [`spotter_audio_gate`] |
//! | `TtsService`, `CuePlayer`, `ScreenshotService`, `SetupCapabilityService`, `SetupScreenWatcher`, DirectInput, the clocks | [`stand_ins`] |
//!
//! How it differs in shape from the C#:
//!
//! - **Events are values.** `OnCoachMessage`, `OnAwareness`, `OnSpotter`, `OnPitSetupAdvice`, `OnCarloSetupAdvice`,
//!   `OnCarloStrategy`, `OnCarloMeasurement`, `OnCornerMapReady`, `OnExperimentEvent`, `OnExperimentDone` and
//!   `OnCoachFocus` are [`EngineEvent`]s, taken in order with [`CoachingEngine::take_events`]. Lines for sync.log
//!   come the same way (`EngineEvent::SyncLog`), without the time in front.
//! - **Timers are a list.** What the C# does with `Task.Delay` and `Task.Run` (the intros, Carlo's recommendations
//!   ten seconds apart, the damage check, a compliment that waits for the air) waits on the wall clock and is run by
//!   [`CoachingEngine::pump`], which every call into the engine does first. `Task.Run` work runs when the call that
//!   started it returns.
//! - **Time is seconds.** `DateTime.MinValue` is negative infinity. The wall clock, the speech clock and the corner
//!   clock can each be given (`with`, `set_speech_clock`, `set_corner_clock`).
//! - **The tracker is updated by its owner**, as in the C#: `tracker.update(&frame, &mut engine.tracker_events())`
//!   gives Fred the events `RaceCommentary.Attach` subscribes to.
//!
//! Not ported, because nothing reads them: `SetTrackLayout` (the old corner layout was only written), and the
//! methods the C# keeps but never calls (`CheckFuelStrategy`, `CheckFuelPitWindow`, `CheckFuelCritical`,
//! `CheckFuelLow`). `_lastFuelLevel` is only written by one of those, so it stays 1 here as there.
//!
//! `testdata/EngineGolden.cs` records a scripted session with the C# engine. The Rust test checks its caption
//! events, persona switches, session frequency and the expiry of a requested quiet lap against that transcript.
//!
//! `replay_tests` plays whole simulated sessions (practice and a race with a field in English and Dutch, a race with
//! flags, rain and damage, qualifying, a restart, talking back, drift, a rally stage) through this engine and holds
//! everything it raises to what the C# engine raised for the same frames on the same virtual clock
//! (`testdata/README.md`: how the C#'s clock and timers were replaced, and what is not covered).

mod awareness;
mod brake_trainer;
mod calm_moments;
mod car_health;
mod car_limit;
pub mod carlo;
mod chat;
pub mod coaching_engine;
pub mod commentary;
pub mod core;
mod corner_coach;
pub mod jack_evidence;
mod drift;
mod experiment;
mod force_feedback;
mod game_windows;
mod heat;
mod jack_talk;
pub mod memory;
mod practice;
pub mod replay;
mod session_policy;
mod session_watches;
mod setup_talk;
mod setup_test;
mod shift_points;
pub mod spotter;
pub mod spotter_audio_gate;
pub mod stand_ins;
mod stunts;
mod talk_back;
mod text_only;

#[cfg(test)]
mod replay_tests;
#[cfg(test)]
mod tests;

pub use self::core::EngineEvent;
pub use coaching_engine::CoachingEngine;
pub use memory::MemoryNote;
pub use spotter_audio_gate::SpotterAudioGate;
pub use text_only::TextOnlySpeech;
