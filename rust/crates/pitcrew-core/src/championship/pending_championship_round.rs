//! Port of `Championship/PendingChampionshipRound.cs`.
//!
//! Dates are kept as the text the C# `DateTime` has in the file ("2026-10-22T18:00:00Z"; "0001-01-01T00:00:00" for
//! one never set).

use super::driver_feed::DriverFeedEntry;
use super::json::dto;
use super::{Driver, PlayerProfile, SeasonRound};

dto! {
    /// A locally captured round, retained until a future synchronizer can safely acknowledge it.
    pub struct PendingChampionshipRound {
        pub schema_version: i32 = 1,
        pub season_id: String = String::new(),
        pub round_number: i32 = 0,
        pub local_session_id: i32 = 0,
        pub game: String = String::new(),
        pub track: String = String::new(),
        pub variation: String = String::new(),
        pub player_name: String = String::new(),
        /// Stable local event identity; older outbox entries have none and must not be reconstructed.
        pub event_id: String = String::new(),
        /// Shared-memory observations, not independent proof of who actually started the race.
        pub start_observation: Option<ChampionshipStartObservation> = None,
        /// Immutable copies made immediately before and after locally applying this result.
        pub before_result: Option<ChampionshipSeasonSnapshot> = None,
        pub after_result: Option<ChampionshipSeasonSnapshot> = None,
        /// False if the captured order does not account for every participant and the player exactly once.
        pub classification_complete: bool = false,
        pub captured_order: Vec<ChampionshipCapturedParticipant> = Vec::new(),
        pub results: Vec<ChampionshipRoundResult> = Vec::new(),
        pub feed: Vec<DriverFeedEntry> = Vec::new(),
        /// How far the server has this round; see [`championship_round_sync`].
        pub sync_state: String = championship_round_sync::WAITING.to_string(),
        /// Why a person has to look at this round; empty otherwise.
        pub review_reason: String = String::new(),
    }
}

/// A round leaves the outbox only once its book is paid or it never had one.
pub mod championship_round_sync {
    pub const WAITING: &str = "";
    pub const UPLOADED: &str = "uploaded";
    pub const REVIEW: &str = "review";
    pub const HELD: &str = "held";
}

dto! {
    /// What the server knows of this season. Kept with the season, so a restart resumes where it was.
    pub struct ChampionshipServerLedger {
        /// Only a season registered as protected can have its results stored and its books settled.
        pub protected: bool = false,
        /// The exact registration body: a retry after a lost answer must hash the same on the server.
        pub registration_json: String = String::new(),
        /// The player's name on record; the server compares each result's name with it.
        pub player_name: String = String::new(),
        pub book_round: i32 = 0,
        pub title_round: i32 = 0,
        pub title_settled: bool = false,
    }
}

dto! {
    /// A copy of the season without its outbox, so snapshots cannot recursively include themselves.
    pub struct ChampionshipSeasonSnapshot {
        pub season_id: String = String::new(),
        pub server_season_id: i32 = 0,
        pub vehicle_class_name: String = String::new(),
        pub current_round: i32 = 0,
        pub difficulty_level: i32 = 0,
        pub fixed_level: Option<i32> = None,
        pub drivers: Vec<Driver> = Vec::new(),
        pub calendar: Vec<SeasonRound> = Vec::new(),
        pub feed: Vec<DriverFeedEntry> = Vec::new(),
        pub player: PlayerProfile = PlayerProfile::default(),
    }
}

/// `default(DateTime)` as it stands in a file.
pub const DATE_NEVER_SET: &str = "0001-01-01T00:00:00";

dto! {
    /// Two AMS2 telemetry samples straddling the observed transition to racing.
    pub struct ChampionshipStartObservation {
        pub schema_version: i32 = 1,
        pub source: String = "ams2_shared_memory".to_string(),
        pub season_id: String = String::new(),
        pub round_number: i32 = 0,
        pub local_session_id: i32 = 0,
        pub game: String = String::new(),
        pub track: String = String::new(),
        pub variation: String = String::new(),
        pub car_class: String = String::new(),
        pub player_name: String = String::new(),
        pub observed_utc: String = DATE_NEVER_SET.to_string(),
        pub before_reported_count: i32 = 0,
        pub racing_reported_count: i32 = 0,
        pub before_frame_complete: bool = false,
        pub racing_frame_complete: bool = false,
        pub same_mapped_field: bool = false,
        pub matches_championship_field: bool = false,
        pub before: Vec<ChampionshipStartParticipant> = Vec::new(),
        pub racing: Vec<ChampionshipStartParticipant> = Vec::new(),
        pub season_at_observation: Option<ChampionshipSeasonSnapshot> = None,
    }
}

dto! {
    pub struct ChampionshipStartParticipant {
        pub name: String = String::new(),
        pub position: i32 = 0,
        pub is_active: bool = false,
        pub race_state: String = String::new(),
        pub driver_ref: Option<String> = None,
    }
}

dto! {
    /// The raw order is kept even when a name could not be matched to the championship field.
    pub struct ChampionshipCapturedParticipant {
        pub name: String = String::new(),
        pub position: i32 = 0,
        pub dnf: bool = false,
        /// `None` means the participant could not safely be matched to a known championship driver or player.
        pub driver_ref: Option<String> = None,
    }
}

dto! {
    pub struct ChampionshipRoundResult {
        pub driver_ref: String = String::new(),
        pub name: String = String::new(),
        pub position: i32 = 0,
        pub dnf: bool = false,
        /// `None` if ambiguous duplicate matches prevent attribution of a points delta to this entry.
        pub points_awarded: Option<i32> = None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::json;

    #[test]
    fn defaults_are_the_csharp_initialisers() {
        let round = PendingChampionshipRound::default();
        assert_eq!((round.schema_version, round.sync_state.as_str(), round.classification_complete), (1, championship_round_sync::WAITING, false));
        assert!(round.start_observation.is_none() && round.before_result.is_none() && round.captured_order.is_empty());
        let observation = ChampionshipStartObservation::default();
        assert_eq!((observation.schema_version, observation.source.as_str(), observation.observed_utc.as_str()), (1, "ams2_shared_memory", "0001-01-01T00:00:00"));
        assert_eq!(ChampionshipSeasonSnapshot::default().player.name, "Speler");
        assert_eq!([championship_round_sync::UPLOADED, championship_round_sync::REVIEW, championship_round_sync::HELD], ["uploaded", "review", "held"]);
    }

    #[test]
    fn what_is_not_there_is_not_written() {
        let captured = ChampionshipCapturedParticipant { name: "B".into(), position: 2, dnf: true, driver_ref: None };
        assert_eq!(json::to_string(&captured), r#"{"Name":"B","Position":2,"Dnf":true}"#);
        let result = ChampionshipRoundResult { driver_ref: "d1".into(), name: "A".into(), position: 1, dnf: false, points_awarded: Some(25) };
        assert_eq!(json::to_string(&result), r#"{"DriverRef":"d1","Name":"A","Position":1,"Dnf":false,"PointsAwarded":25}"#);
        assert_eq!(
            json::to_string(&ChampionshipServerLedger { protected: true, book_round: 3, ..Default::default() }),
            r#"{"Protected":true,"RegistrationJson":"","PlayerName":"","BookRound":3,"TitleRound":0,"TitleSettled":false}"#
        );
        // An older outbox entry: no event id, no observation, a null where a newer app writes nothing
        let old: PendingChampionshipRound = json::from_str(r#"{"SeasonId":"s","RoundNumber":2,"StartObservation":null,"Results":[{"DriverRef":"p","PointsAwarded":null}]}"#).unwrap();
        assert_eq!((old.season_id.as_str(), old.round_number, old.event_id.as_str(), old.schema_version), ("s", 2, "", 1));
        assert_eq!(old.results[0], ChampionshipRoundResult { driver_ref: "p".into(), ..Default::default() });
    }
}
