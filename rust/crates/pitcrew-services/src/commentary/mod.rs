//! Fred, the race commentator.
//!
//! | C# (`PitCrew.Services`) | Rust (this module) |
//! |---|---|
//! | `RaceCommentary.cs`: the class, the moments, `StartSession`, `Observe`, `SpeakNext`, the opening, the dedicated server's events | [`race_commentary`] |
//! | `RaceCommentary.cs`: "De race" (start, leader, lap one, final lap, finish, podium, wrap, the player's finish) | [`race`] |
//! | `RaceCommentary.cs`: "Het veld" (passes, fights, fastest laps, retirements, pit stops, incidents, the race order, the timesheet) | [`field`] |
//! | `RaceCommentary.cs`: "De speler" (places, pit stops, offs, contact, personal best) | [`player`] |
//! | `RaceCommentary.cs`: "Quiet spells" and "The AI's line in a quiet spell" | [`quiet`] |
//! | `RaceCommentary.cs`: "Vlaggen" | [`flags`] |
//! | `RaceCommentary.cs`: "Spreken" (`Line`, `Fred`, `Ed`, names, the track's label, `StatusLine`, `FastestLine`) | [`speaking`] |
//! | `RaceCommentary.Narrative.cs` | [`narrative`] |
//! | `RaceCommentary.Story.cs` | [`story`] |
//! | `CommentaryDelivery.cs` | [`delivery`] |
//! | `CoachingEngine.Commentary.cs` (the rule of `IsClear`; the rest passes on to the engine) | [`engine_air`] |
//! | `DateTime`, `TimeSpan` | [`clock`] |
//! | `string.Format`, the whitespace regex, `CapitalizeSentences`, number formats | [`text`] |
//! | `IAir`, `ResponseManager`, `L`, `ParticipantTracker`, `CalmMoments.RaceFacts`, the AI delegate, `Random` | [`stand_ins`] |
//!
//! Time is seconds on a forward clock ([`RaceCommentary::clock`]). The moments' closures of the C# are values here
//! (`Deliver`), run by `RaceCommentary::speak_next`. The tracker's events come in through
//! [`RaceCommentary::on_overtake`] and the other `on_` methods, called by whoever updates the tracker.
//!
//! `testdata/` holds the C# generator of the golden files and the files themselves; `tests` replays them.

mod clock;
pub mod delivery;
pub mod engine_air;
mod field;
mod flags;
mod narrative;
mod player;
mod quiet;
mod race;
mod race_commentary;
mod speaking;
pub mod stand_ins;
mod story;
pub mod text;

#[cfg(test)]
mod tests;

pub use delivery::CommentaryDelivery;
pub use engine_air::{air_is_clear, AirState};
pub use player::PlayerResult;
pub use race_commentary::{
    AiLog, PendingMoment, RaceCommentary, ServerEvent, TrackRecord, WatchIntro,
};
pub use stand_ins::{
    AiAnswer, AiCancel, AiColour, AiPoll, Air, BattleEvent, CommentaryRandom, Driver, DriverEvent,
    FastestLapEvent, FieldTracker, FinishEvent, IncidentEvent, OvertakeEvent, PhraseBook,
    PhraseValue, RaceCar, RaceFacts,
};
