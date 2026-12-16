//! Watching a replay, and replaying a recording.
//!
//! | C# (`PitCrew.Services/Replay`) | Rust |
//! |---|---|
//! | `RecordedSessionReader.cs` | [`recorded_session_reader`] |
//! | `ReplayCoachSession.cs` | [`replay_coach_session`] |
//! | `ReplayDrivingReview.cs` | [`replay_driving_review`] |
//! | `ReplayFrameClock.cs` | [`replay_frame_clock`] |
//! | `ReplayGames.cs` | [`replay_games`] |
//! | `ReplayMode.cs` | [`replay_mode`] |
//! | `ReplaySoloCommentary.cs` | [`replay_solo_commentary`] |

pub mod recorded_session_reader;
pub mod replay_coach_session;
pub mod replay_driving_review;
pub mod replay_frame_clock;
pub mod replay_games;
pub mod replay_mode;
pub mod replay_solo_commentary;

pub use recorded_session_reader::RecordedSessionReader;
pub use replay_coach_session::ReplayCoachSession;
pub use replay_driving_review::ReplayDrivingReview;
pub use replay_frame_clock::ReplayFrameClock;
pub use replay_games::ReplayGames;
pub use replay_mode::ReplayMode;
pub use replay_solo_commentary::ReplaySoloCommentary;