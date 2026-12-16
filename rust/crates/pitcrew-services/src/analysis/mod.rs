//! Post-session analysis, corners, benchmarks, ratings and reports.
//!
//! What PitCrew makes of a session once it is driven, from the local database: the figures (`PostSessionAnalyzer`),
//! the corners as Jack measures them (`SessionCorners`), the benchmarks, the Safety Rating and XP, Carlo's setup
//! advice and his picture of the car, and the coaches' write-ups. `testdata/` holds what the C# gave for a database
//! of made-up sessions (written by the C# store itself) and the program that made it; `parity_tests` holds the port
//! to that, line for line.
//!
//! | C# (`PitCrew.Services`) | Rust |
//! |---|---|
//! | `PostSessionAnalyzer.cs` (the analyzer and its result types) | [`post_session_analyzer`] |
//! | `SessionCorners.cs` | [`session_corners`] |
//! | `CornerDetectionService.cs` | [`corner_detection_service`] |
//! | `CornerAnalysisEngine.cs`, and `CornerAnalysis` of `CornerModels.cs` | [`corner_analysis_engine`] |
//! | `LocalBenchmarkEngine.cs` | [`local_benchmark_engine`] |
//! | `LocalRatingCalculator.cs` | [`local_rating_calculator`] |
//! | `LocalSetupAdvisor.cs` | [`local_setup_advisor`] |
//! | `CoachReportFormatter.cs` | [`coach_report_formatter`] |
//! | `NightProposals.cs` | [`night_proposals`] |
//! | `CarSetupPicture.cs` | [`car_setup_picture`] |
//! | `SetupValueDisplay.cs` | [`setup_value_display`] |
//! | `ReferenceLap.cs` (`Load`, `LoadIdeal`, `LoadCombined`, `LoadTrackVerdicts`, `MatchLayout`, `ReferenceLap`, `RivalLap`; the rest is `api::reference_lap`) | [`reference_lap`] |
//! | `Localization.L`, `KnowledgeBase`, `ResponseManager.CurrentCoach` (stand-ins until they are ported) | [`stand_ins`] |
//! | (.NET itself: `string.Format`, number formats, LINQ over floats, `List.Sort`) | [`text`] |

pub mod car_setup_picture;
pub mod coach_report_formatter;
pub mod corner_analysis_engine;
pub mod corner_detection_service;
pub mod local_benchmark_engine;
pub mod local_rating_calculator;
pub mod local_setup_advisor;
pub mod night_proposals;
pub mod post_session_analyzer;
pub mod reference_lap;
pub mod session_corners;
pub mod setup_value_display;
pub mod stand_ins;
pub mod text;

#[cfg(test)]
mod parity_tests;

pub use car_setup_picture::{CarSetupMark, CarSetupPicture, CarSetupWheel};
pub use coach_report_formatter::{CoachReport, CoachReportFormatter};
pub use corner_analysis_engine::{CornerAnalysis, CornerAnalysisEngine};
pub use corner_detection_service::CornerDetectionService;
pub use local_benchmark_engine::{
    CommunityBenchmark, CommunityCornerBenchmark, CommunitySetupBenchmark, LocalBenchmarkEngine, MergedBenchmark,
    PersonalBenchmark, PersonalCornerBenchmark,
};
pub use local_rating_calculator::{LocalDriverRatings, LocalRatingCalculator, LocalRatingHistoryEntry, PersonalBestsData};
pub use local_setup_advisor::{
    LocalSetupAdvisor, SetupAdjustment, SetupAdviceResult, SetupCategory, SetupRecommendation, SetupValue,
};
pub use night_proposals::{NightDecision, NightPoint, NightProposal, NightProposalSet, NightProposalStore};
pub use post_session_analyzer::{PostSessionAnalyzer, SessionAnalysis};
pub use reference_lap::{ReferenceLap, RivalLap};
pub use session_corners::SessionCorners;
pub use stand_ins::{KnowledgeSource, Texts};
pub use text::TextArg;
