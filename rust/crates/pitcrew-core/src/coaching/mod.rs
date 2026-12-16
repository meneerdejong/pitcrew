//! The coaches (port of PitCrew.Core/Coaching).
//!
//! Ported so far: the data and knowledge layer the coaches stand on. One file per C# file:
//!
//! | C# (`Coaching/`) | Rust |
//! |---|---|
//! | `BalanceDetector.cs` | [`balance_detector`] |
//! | `CarHealth.cs` | [`car_health`] |
//! | `CarLimits.cs` | [`car_limits`] |
//! | `CarPower.cs` | [`car_power`] |
//! | `CircuitIdentity.cs` | [`circuit_identity`] |
//! | `CoachMessages.cs` | [`coach_messages`] |
//! | `CombinedLap.cs` | [`combined_lap`] |
//! | `CommunityInsights.cs` | [`community_insights`] |
//! | `CornerNameCatalog.cs`, `CornerNameCatalog.Curated.cs` | [`corner_name_catalog`] |
//! | `CornerTimeModel.cs` | [`corner_time_model`] |
//! | `DriverNames.cs` | [`driver_names`] |
//! | `FfbClipping.cs` | [`ffb_clipping`] |
//! | `FieldLap.cs` | [`field_lap`] |
//! | `IdealLap.cs` | [`ideal_lap`] |
//! | `LapPath.cs` | [`lap_path`] |
//! | `LimitUse.cs` | [`limit_use`] |
//! | `ReferenceFiles.cs` | [`reference_files`] |
//! | `SkillLadder.cs` | [`skill_ladder`] |
//! | `SpeechTopics.cs` | [`speech_topics`] |
//! | `SpokenNames.cs` | [`spoken_names`] |
//! | `TrackCornerMap.cs` | [`track_corner_map`] |
//! | `TrackGuides.cs` | [`track_guides`] |
//! | `TrackHistory.cs` | [`track_history`] |
//! | `TrackOverview.cs` | [`track_overview`] |
//! | `TrackSurface.cs` | [`track_surface`] |
//! | `TrackVerdicts.cs` | [`track_verdicts`] |
//!
//! [`shared`] holds the few things these files need from C# files that were ported separately (the session trace, a
//! corner pass, the kinds of finding): as traits and plain enums, which the real types implement. The grip bands
//! there are `setup::grip_envelope`'s, re-exported.
//!
//! Where the C# keeps references to a `TrackTurn` object (the overview's last turn, a lost-lap spot), the Rust keeps
//! the turn's index in `TrackCornerMap::turns` or a copy of the turn.

pub mod balance_detector;
pub mod car_health;
pub mod car_limits;
pub mod car_power;
pub mod circuit_identity;
pub mod coach_messages;
pub mod combined_lap;
pub mod community_insights;
pub mod corner_name_catalog;
pub mod corner_time_model;
pub mod driver_names;
pub mod ffb_clipping;
pub mod ffb_signal_log;
pub mod field_lap;
pub mod ideal_lap;
pub mod lap_path;
pub mod limit_use;
pub mod reference_files;
pub mod shared;
pub mod skill_ladder;
pub mod speech_topics;
pub mod spoken_names;
pub mod track_corner_map;
pub mod track_guides;
pub mod track_history;
pub mod track_overview;
pub mod track_surface;
pub mod track_verdicts;

mod json;
mod text;

pub use balance_detector::{BalanceDetector, BalanceEvent, BalanceKind, BalancePhase};
pub use car_health::{CarHealth, CarHealthCall, WheelRef};
pub use car_limits::{CarLimit, CarLimits, CarWorkingRange, LimitConfidence, WorkingSpread};
pub use car_power::{
    CarPower, DrivenRatios, ShiftAdvice, ShiftPlan, ShiftPlanKind, ShiftVerdict, ShiftVerdictKind, ShiftWatch,
};
pub use circuit_identity::CircuitIdentity;
pub use coach_messages::{
    CoachArg, CoachMessage, CoachMode, CoachPhrase, CornerCoachOutput, CueWord, GuideField, GuideNote, TurnRef,
};
pub use combined_lap::{CombinedLap, CombinedPiece, GridLap};
pub use community_insights::{CommunityCorner, CommunityInsights, InsightCorner, InsightDriver, InsightSource};
pub use corner_name_catalog::CornerNameCatalog;
pub use corner_time_model::CornerTimeModel;
pub use driver_names::DriverNames;
pub use ffb_clipping::{FfbClipping, FfbClippingReport};
pub use ffb_signal_log::FfbSignalLog;
pub use field_lap::{FieldLap, FieldPiece};
pub use ideal_lap::{IdealCorner, IdealLap};
pub use lap_path::LapPath;
pub use limit_use::{BandUse, CornerUse, LimitUse, LimitVerdict, LimitVerdictKind};
pub use reference_files::ReferenceFiles;
pub use shared::{cornering_band, trace_flags, CornerPass, FindingKind, GripBand, TraceView, TRACE_STEP};
pub use skill_ladder::{ControlScore, CornerControl, SkillLadder, SkillPrinciple, SkillRung};
pub use speech_topics::SpeechTopics;
pub use spoken_names::SpokenNames;
pub use track_corner_map::{DrawnCorner, TrackCornerMap, TrackTurn, TurnKind};
pub use track_guides::TrackGuides;
pub use track_history::TrackHistory;
pub use track_overview::TrackOverview;
pub use track_surface::TrackSurface;
pub use track_verdicts::{LostLap, LostLapSpot, TrackVerdicts};

// ── The spotter and race coaching ──
//
// | C# (`Coaching/`) | Rust |
// |---|---|
// | `RaceAwareness.cs` | [`race_awareness`] |
// | `RaceSpotter.cs` | [`race_spotter`] |
// | `RaceTactics.cs` | [`race_tactics`] |
// | `SessionWatches.cs` | [`session_watches`] |
// | `TrafficPassWatch.cs` | [`traffic_pass_watch`] |
//
// The C# nested types carry their owner's name here (`RaceSpotter.Call` is `SpotterCall`, `RaceAwareness.Call` is
// `AwarenessCall`). Calls come back as a list from `update`, as in the C#; `RaceTactics` hands its messages to the
// corner coach through the `RaceCoach` trait, given to each call.
pub mod race_awareness;
pub mod race_spotter;
pub mod race_tactics;
pub mod session_watches;
pub mod traffic_pass_watch;

pub use race_awareness::{AwarenessCall, RaceAwareness};
pub use race_spotter::{MirrorCar, RaceSpotter, SpotterCall, SpotterCalls, SpotterKind, SpotterSides};
pub use race_tactics::{RaceCar, RaceCoach, RaceTactics};
pub use session_watches::{BatteryFullWatch, BottomingWatch, HypercarLockupWatch, WetAdaptationWatch};
pub use traffic_pass_watch::TrafficPassWatch;
// ── Jack, the corner coach ──
//
// | C# (`Coaching/`) | Rust |
// |---|---|
// | `SessionTrace.cs` | `session_trace` |
// | `CornerRun.cs` | `corner_run` |
// | `CornerDiagnosis.cs` | `corner_diagnosis` (the kinds of finding stay in `shared`) |
// | `CornerCoach.cs` | `corner_coach` (with `corner_coach/focus.rs`, `feedback.rs`, `cues.rs`, `speech.rs`, `track.rs`) |
// | `CornerCoach.CarLap.cs`, `.Combined.cs`, `.Limit.cs`, `.Memory.cs`, `.Talk.cs`, `.Verdicts.cs` | `corner_coach/car_lap.rs`, `combined.rs`, `limit.rs`, `memory.rs`, `talk.rs`, `verdicts.rs` |
// | `SessionMemory.cs` | `session_memory` |
// | `CoachReplay.cs` | `coach_replay` |
// | `WelcomeBack.cs` | `welcome_back` |
//
// `session_trace::TraceWindow` implements `shared::TraceView` and `corner_run::CornerRun` implements
// `shared::CornerPass`: the knowledge layer reads the real types through the traits it already had.
pub mod brake_beeper;
pub mod brake_trainer;
pub mod coach_replay;
pub mod corner_coach;
pub mod corner_diagnosis;
pub mod corner_run;
pub mod session_memory;
pub mod session_trace;
pub mod welcome_back;

pub use brake_beeper::{BrakeBeeper, BrakeCountBeep};
pub use brake_trainer::{BrakeMeterPhase, BrakeMeterState, BrakeTrace, BrakeTraceSource, BrakeTrainer, BrakeZoneResult, BrakeZoneVerdict};
pub use coach_replay::CoachReplay;
pub use corner_coach::{CornerCoach, CornerCoachEvent, CornerCoachOptions, CornerRequestResult};
pub use corner_diagnosis::{CornerDiagnosis, CornerFinding, CornerTargets, PressureBand};
pub use corner_run::{CornerMeasure, CornerRun, Placement, Slot};
pub use session_memory::{SessionMemory, SessionRecall};
pub use session_trace::{CoachSample, SessionTrace, TraceWindow};
pub use welcome_back::{WelcomeArg, WelcomeBack, WelcomeFacts, WelcomeLine};

// ── Joining the ports ──
//
// `race_coach`: `RaceCoach` (what `RaceTactics` asks of the corner coach) for the real `CornerCoach`.
pub mod race_coach;

// ── TalkBack: the driver talking to the coaches ──
//
// | C# (`Coaching/`) | Rust |
// |---|---|
// | `TalkBack.cs` | `talk_back` (with `talk_back/answer.rs` for the values of Carlo's answers, `re.rs` and `unicode.rs`) |
// | `TalkBack.Chat.cs`, `.Jack.cs`, `.Race.cs`, `.Setup.cs` | `talk_back/chat.rs`, `jack.rs`, `race.rs`, `setup.rs` |
//
// The C# static class is the unit struct `TalkBack` with associated functions. Carlo's answers are a `TalkMessage`
// (the engineer's values are no `CoachArg`); `StopWork` and `RainLimits` stand in for `Strategy/EngineerValues.cs`
// and `RaceEngineer.RainLimits` until `RaceEngineer.cs` is ported.
pub mod talk_back;

pub use talk_back::{
    CornerAsk, CornerAskKind, RaceFacts, RainLimits, SetupFact, SetupFactKind, StopWork, TalkBack, TalkBackAsk, TalkBackFacts,
    TalkBackRequest, TalkMessage, TalkPhrase, TalkValue,
};
