//! Port of `Championship/SeasonStore.cs`.

use super::difficulty_mapper;
use super::driver_feed::DriverFeedEntry;
use super::json::{self, dto};
use super::pending_championship_round::{ChampionshipServerLedger, PendingChampionshipRound};
use super::{Driver, PlayerProfile, SeasonRound};
use std::fmt;
use std::path::Path;

dto! {
    /// Serialisable snapshot of a running championship. Holds ALL driver fields (skills and season statistics) plus
    /// the round and the difficulty level, so a season comes back exactly as it was: unlike the XML export, which
    /// deliberately writes only the game's format.
    pub struct SeasonState {
        pub schema_version: i32 = 1,

        /// Stays the same for the whole run of this championship. Forms together with the round number the
        /// external_ref PitCrew recognises a race by.
        pub season_id: String = String::new(),

        /// The id the server gave this season. Zero as long as it has not been registered. Needed to send rounds to
        /// the right season after the app was started again: `season_id` above is its own mark, this is the server's.
        pub server_season_id: i32 = 0,

        pub vehicle_class_name: String = String::new(),
        pub current_round: i32 = 1,
        pub difficulty_level: i32 = difficulty_mapper::MIN_LEVEL,

        /// A field at one level all season (a career season, the engine's fixed level); `None` when the field follows
        /// the player.
        pub fixed_level: Option<i32> = None,
        pub drivers: Vec<Driver> = Vec::new(),
        pub calendar: Vec<SeasonRound> = Vec::new(),
        pub feed: Vec<DriverFeedEntry> = Vec::new(),
        pub player: PlayerProfile = PlayerProfile::default(),
        /// Local round records awaiting a future safe synchronizer; older seasons have none.
        pub pending_rounds: Vec<PendingChampionshipRound> = Vec::new(),
        pub server: ChampionshipServerLedger = ChampionshipServerLedger::default(),
    }
}

/// Why a season file did not load.
#[derive(Debug)]
pub enum SeasonStoreError {
    Io(std::io::Error),
    Json(serde_json::Error),
    /// The file is empty or unreadable, or of a schema version this app does not know (`InvalidDataException`).
    InvalidData(String),
}

impl fmt::Display for SeasonStoreError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            SeasonStoreError::Io(e) => e.fmt(f),
            SeasonStoreError::Json(e) => e.fmt(f),
            SeasonStoreError::InvalidData(message) => f.write_str(message),
        }
    }
}

impl std::error::Error for SeasonStoreError {}

/// Writes a [`SeasonState`] as JSON (whole or not at all, through a .tmp next to it). Indented; what is not there
/// (a null) is not written.
pub fn save(path: &Path, state: &SeasonState) -> std::io::Result<()> {
    let mut tmp = path.as_os_str().to_owned();
    tmp.push(".tmp");
    std::fs::write(&tmp, json::to_string_indented(state))?;
    std::fs::rename(&tmp, path)
}

pub fn load(path: &Path) -> Result<SeasonState, SeasonStoreError> {
    let text = std::fs::read_to_string(path).map_err(SeasonStoreError::Io)?;
    parse(&text)
}

/// The season in the text of a season file.
pub fn parse(text: &str) -> Result<SeasonState, SeasonStoreError> {
    let state = json::from_str::<Option<SeasonState>>(text)
        .map_err(SeasonStoreError::Json)?
        .ok_or_else(|| SeasonStoreError::InvalidData("Het seizoensbestand is leeg of onleesbaar.".to_string()))?;

    if state.schema_version != 1 {
        return Err(SeasonStoreError::InvalidData(format!("Onbekende seizoens-schemaversie {}.", state.schema_version)));
    }

    Ok(state)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::championship_engine::sim::*;
    use crate::championship::dotnet::DotNetRandom;
    use crate::championship::livery_database::get_liveries;
    use crate::championship::pending_championship_round::*;
    use crate::championship::{ChampionshipEngine, FeedCategory, RoundTrackSource};

    /// A season file as the C# app wrote it (SeasonStore.Save, .NET 10): two drivers, two rounds and two posts of the
    /// season of tools/champ-sim with seed 1, a round in the outbox, the server's ledger.
    const CSHARP_FILE: &str = r#"{
  "SchemaVersion": 1,
  "SeasonId": "sim",
  "ServerSeasonId": 12,
  "VehicleClassName": "GT3_Gen2",
  "CurrentRound": 11,
  "DifficultyLevel": 5,
  "FixedLevel": 4,
  "Drivers": [
    {
      "Id": 13,
      "Name": "Matthew Selby",
      "Country": "GBR",
      "LiveryName": "Custom Livery #13",
      "TitleRole": "Ice Cool",
      "Backstory": "Nothing and nobody gets to him. Immune to pressure from behind and always keeps his calm.",
      "BaseSkillLevel": 0.85,
      "Volatility": 0.015,
      "RaceSkill": 0.6414804,
      "QualifyingSkill": 0.64343065,
      "Aggression": 0.89438576,
      "Defending": 0.8579977,
      "Consistency": 0.6298761,
      "AvoidanceOfMistakes": 0.5946168,
      "AvoidanceOfForcedMistakes": 0.6453167,
      "Stamina": 0.47964588,
      "StartReactions": 0.4381497,
      "WetSkill": 0.48005894,
      "TyreManagement": 0.47394657,
      "FuelManagement": 0.45092055,
      "BlueFlagConceding": 0.40786174,
      "WeatherTyreChanges": 0.43390986,
      "VehicleReliability": 0.94,
      "ChampionshipPoints": 144,
      "RaceWins": 3,
      "Podiums": 5,
      "DnfCount": 0,
      "DnfLastRace": false,
      "CurrentMorale": 1.240352
    },
    {
      "Id": 16,
      "Name": "William Ackroyd",
      "Country": "GBR",
      "LiveryName": "Custom Livery #16",
      "TitleRole": "Short Track Specialist",
      "Backstory": "Rock solid on short, technical circuits. Has a very direct steering style.",
      "BaseSkillLevel": 0.83,
      "Volatility": 0.03,
      "RaceSkill": 0.6148912,
      "QualifyingSkill": 0.5534389,
      "Aggression": 0.8471751,
      "Defending": 0.80217963,
      "Consistency": 0.5509028,
      "AvoidanceOfMistakes": 0.60274136,
      "AvoidanceOfForcedMistakes": 0.5804885,
      "Stamina": 0.40994447,
      "StartReactions": 0.49496794,
      "WetSkill": 0.42817202,
      "TyreManagement": 0.41511452,
      "FuelManagement": 0.44953,
      "BlueFlagConceding": 0.45232478,
      "WeatherTyreChanges": 0.4829241,
      "VehicleReliability": 0.9,
      "PowerScalar": 1.05,
      "ChampionshipPoints": 133,
      "RaceWins": 2,
      "Podiums": 6,
      "DnfCount": 0,
      "DnfLastRace": false,
      "CurrentMorale": 1.1600001
    }
  ],
  "Calendar": [
    {
      "RoundNumber": 1,
      "TrackKey": "OultonPark_Classic",
      "Laps": 0,
      "HasPractice": false,
      "HasQualifying": true,
      "HasRace": true,
      "Weather": "Droog",
      "Notes": "",
      "Completed": true,
      "RaceMinutes": 0,
      "FuelMultiplier": 1,
      "TyreWearMultiplier": 1,
      "MandatoryStops": 0,
      "MandatoryTyreChange": false,
      "RefuellingAllowed": true,
      "WeatherChangeLap": 0,
      "TrackSource": 2
    },
    {
      "RoundNumber": 2,
      "TrackKey": "Laguna_Seca_2020",
      "Laps": 0,
      "HasPractice": false,
      "HasQualifying": true,
      "HasRace": true,
      "Weather": "Regen verwacht",
      "Notes": "",
      "Completed": true,
      "RaceMinutes": 30,
      "FuelMultiplier": 1,
      "TyreWearMultiplier": 1,
      "MandatoryStops": 0,
      "MandatoryTyreChange": false,
      "RefuellingAllowed": true,
      "WeatherChangeLap": 0,
      "TrackSource": 3
    }
  ],
  "Feed": [
    {
      "RoundNumber": 1,
      "DriverId": 22,
      "DriverName": "Toby Marsden",
      "IsPlayer": false,
      "Category": 0,
      "Text": "Toby Marsden pakt de zege in ronde 1 op Oulton Park Classic! Alweer overwinning nummer 1 dit seizoen.",
      "PostedAt": "2026-10-22T20:00:00.123+02:00"
    },
    {
      "RoundNumber": 1,
      "DriverId": 13,
      "DriverName": "Matthew Selby",
      "IsPlayer": false,
      "Category": 1,
      "Text": "Sterke race van Matthew Selby: podium in ronde 1 op Oulton Park Classic.",
      "PostedAt": "2026-10-22T18:00:00Z"
    }
  ],
  "Player": {
    "Name": "Speler",
    "Rating": 0.49622285,
    "RatedRaces": 10,
    "Races": 10,
    "Wins": 0,
    "Podiums": 1,
    "DnfCount": 0,
    "ChampionshipPoints": 34,
    "LastPlaceStreak": 0,
    "FinishHistory": [
      3,
      15,
      11,
      7,
      21,
      10,
      5,
      15,
      16,
      9
    ],
    "HasRating": true
  },
  "PendingRounds": [
    {
      "SchemaVersion": 1,
      "SeasonId": "sim",
      "RoundNumber": 3,
      "LocalSessionId": 77,
      "Game": "AMS2",
      "Track": "Spa",
      "Variation": "",
      "PlayerName": "",
      "EventId": "ev1",
      "StartObservation": {
        "SchemaVersion": 1,
        "Source": "ams2_shared_memory",
        "SeasonId": "sim",
        "RoundNumber": 0,
        "LocalSessionId": 0,
        "Game": "",
        "Track": "",
        "Variation": "",
        "CarClass": "",
        "PlayerName": "",
        "ObservedUtc": "2026-10-22T18:00:00Z",
        "BeforeReportedCount": 0,
        "RacingReportedCount": 0,
        "BeforeFrameComplete": false,
        "RacingFrameComplete": false,
        "SameMappedField": false,
        "MatchesChampionshipField": false,
        "Before": [
          {
            "Name": "A",
            "Position": 1,
            "IsActive": true,
            "RaceState": "NotStarted"
          }
        ],
        "Racing": []
      },
      "BeforeResult": {
        "SeasonId": "sim",
        "ServerSeasonId": 0,
        "VehicleClassName": "",
        "CurrentRound": 3,
        "DifficultyLevel": 0,
        "Drivers": [],
        "Calendar": [],
        "Feed": [],
        "Player": {
          "Name": "Speler",
          "Rating": 0,
          "RatedRaces": 0,
          "Races": 0,
          "Wins": 0,
          "Podiums": 0,
          "DnfCount": 0,
          "ChampionshipPoints": 0,
          "LastPlaceStreak": 0,
          "FinishHistory": [],
          "HasRating": false
        }
      },
      "ClassificationComplete": true,
      "CapturedOrder": [
        {
          "Name": "A",
          "Position": 1,
          "Dnf": false,
          "DriverRef": "d1"
        },
        {
          "Name": "B",
          "Position": 2,
          "Dnf": true
        }
      ],
      "Results": [
        {
          "DriverRef": "d1",
          "Name": "A",
          "Position": 1,
          "Dnf": false,
          "PointsAwarded": 25
        },
        {
          "DriverRef": "p",
          "Name": "B",
          "Position": 2,
          "Dnf": false
        }
      ],
      "Feed": [],
      "SyncState": "review",
      "ReviewReason": "why"
    }
  ],
  "Server": {
    "Protected": true,
    "RegistrationJson": "",
    "PlayerName": "",
    "BookRound": 3,
    "TitleRound": 0,
    "TitleSettled": false
  }
}"#;

    #[test]
    fn a_season_file_of_the_csharp_app_loads() {
        let state = parse(CSHARP_FILE).unwrap();
        assert_eq!((state.schema_version, state.season_id.as_str(), state.server_season_id, state.vehicle_class_name.as_str()), (1, "sim", 12, "GT3_Gen2"));
        assert_eq!((state.current_round, state.difficulty_level, state.fixed_level), (11, 5, Some(4)));

        let leader = &state.drivers[0];
        assert_eq!((leader.id(), leader.name(), leader.country(), leader.title_role()), (13, "Matthew Selby", "GBR", "Ice Cool"));
        assert_eq!((leader.race_skill(), leader.volatility(), leader.current_morale(), leader.championship_points()), (0.6414804, 0.015, 1.240352, 144));
        assert_eq!((leader.power_scalar(), state.drivers[1].power_scalar(), state.drivers[1].podiums()), (None, Some(1.05), 6));

        let second_round = &state.calendar[1];
        assert_eq!((second_round.track_key.as_str(), second_round.race_minutes(), second_round.weather.as_str()), ("Laguna_Seca_2020", 30, "Regen verwacht"));
        assert_eq!((state.calendar[0].track_source, second_round.track_source, second_round.completed), (RoundTrackSource::Random, RoundTrackSource::Detected, true));

        assert_eq!((state.feed[0].category, state.feed[1].category, state.feed[0].driver_id), (FeedCategory::Win, FeedCategory::Podium, 22));
        assert_eq!((state.feed[0].posted_at.as_str(), state.feed[1].posted_at.as_str()), ("2026-10-22T20:00:00.123+02:00", "2026-10-22T18:00:00Z"));
        assert_eq!((state.player.rating, state.player.rated_races, state.player.finish_history.len(), state.player.has_rating()), (0.49622285, 10, 10, true));

        let pending = &state.pending_rounds[0];
        assert_eq!((pending.round_number, pending.local_session_id, pending.event_id.as_str(), pending.sync_state.as_str()), (3, 77, "ev1", championship_round_sync::REVIEW));
        let observation = pending.start_observation.as_ref().unwrap();
        assert_eq!((observation.observed_utc.as_str(), observation.before.len(), observation.before[0].race_state.as_str()), ("2026-10-22T18:00:00Z", 1, "NotStarted"));
        assert!(observation.before[0].driver_ref.is_none() && observation.season_at_observation.is_none() && pending.after_result.is_none());
        assert_eq!((pending.before_result.as_ref().unwrap().current_round, pending.before_result.as_ref().unwrap().fixed_level), (3, None));
        assert_eq!((pending.captured_order[0].driver_ref.as_deref(), pending.captured_order[1].driver_ref.as_deref(), pending.captured_order[1].dnf), (Some("d1"), None, true));
        assert_eq!((pending.results[0].points_awarded, pending.results[1].points_awarded), (Some(25), None));
        assert_eq!((state.server.protected, state.server.book_round, state.server.title_settled), (true, 3, false));
    }

    // Written again it is the same file, but for the date with a time zone: a "+" in text is written as + here
    // (the C# writes a date without escaping). Both read the same.
    #[test]
    fn and_is_written_back_the_same() {
        let state = parse(CSHARP_FILE).unwrap();
        let written = json::to_string_indented(&state);
        let expected = CSHARP_FILE.replace("\r\n", "\n").replace('\n', json::NEW_LINE).replace("123+02:00", "123\\u002B02:00");
        assert_eq!(written, expected);
        assert_eq!(parse(&written).unwrap(), state);
    }

    // ── tools/champ-sim: saving and loading in the middle of a season ──
    #[test]
    fn a_season_saved_after_round_five_loads_back_and_drives_on_the_same() {
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(2);
        let mut engine = new_season(GT3, 20, 4, 10, &mut rng);
        for _ in 1..=5 {
            drive_round(&mut engine, 4, liveries, 0.45, &mut rng);
        }
        let state = SeasonState {
            season_id: "sim".into(),
            vehicle_class_name: engine.vehicle_class_name().to_string(),
            current_round: engine.current_round(),
            difficulty_level: 4,
            drivers: engine.drivers().to_vec(),
            calendar: engine.calendar.clone(),
            feed: engine.feed.clone(),
            player: engine.player.clone(),
            fixed_level: Some(4),
            ..Default::default()
        };
        let path = std::env::temp_dir().join(format!("pitcrew_rust_season_{}.json", std::process::id()));
        save(&path, &state).unwrap();
        let loaded = load(&path).unwrap();
        std::fs::remove_file(&path).unwrap();
        assert_eq!(loaded, state);
        assert_eq!((loaded.current_round, loaded.fixed_level, loaded.feed.len()), (6, Some(4), 105));

        // Both go on from the same dice: a field the file forgot would make them part
        let resume = |st: &SeasonState| {
            let mut e = ChampionshipEngine::restore(
                &st.vehicle_class_name,
                st.current_round,
                &st.drivers,
                Some(st.calendar.clone()),
                Some(st.feed.clone()),
                Some(st.player.clone()),
                Some(DotNetRandom::new(9)),
            );
            e.fixed_level = st.fixed_level; // as the app does when it loads a season
            e
        };
        let mut a = resume(&state);
        let mut b = resume(&loaded);
        let mut race_a = DotNetRandom::new(10);
        let mut race_b = DotNetRandom::new(10);
        for _ in 6..=10 {
            // The engines' own dice for the field and the feed, other dice for the race
            for (engine, dice) in [(&mut a, &mut race_a), (&mut b, &mut race_b)] {
                let (grid, _) = engine.build_game_field(4, liveries);
                let race = run_race(&grid, 0.45, dice, 0.03);
                let results = engine.match_results(&race.cars);
                engine.process_race_results(&results, Some(&crate::championship::RaceResult::finished(0, race.player_position)));
            }
        }
        assert_eq!(a.drivers(), b.drivers());
        assert_eq!(a.player, b.player);
        assert!(a.is_finished() && a.player.races == 10);
    }

    /// The other direction: files written here for the C# app to read. Only when `PITCREW_RUST_WRITE_DIR` names a
    /// folder (a C# scratch program then loads rust_season.json, rust_career.json and rust_export.xml from it with
    /// SeasonStore.Load, CareerState.Load and XmlImporter.Import; done by hand on 30 November 2026, all three read).
    #[test]
    fn files_for_the_csharp_app_to_read() {
        let Some(dir) = std::env::var_os("PITCREW_RUST_WRITE_DIR").map(std::path::PathBuf::from) else {
            return;
        };
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(1);
        let mut engine = new_season(GT3, 24, 5, 10, &mut rng);
        for _ in 0..3 {
            drive_round(&mut engine, 5, liveries, 0.5, &mut rng);
        }
        engine.drivers_mut()[1].set_weight_scalar(Some(0.95));
        engine.drivers_mut()[2].set_name("José O'Neil & <Sons>");
        engine.calendar[1].set_race_minutes(30);
        let state = SeasonState {
            season_id: "from-rust".into(),
            vehicle_class_name: engine.vehicle_class_name().to_string(),
            current_round: engine.current_round(),
            difficulty_level: 5,
            fixed_level: Some(4),
            drivers: engine.drivers().to_vec(),
            calendar: engine.calendar.clone(),
            feed: engine.feed.clone(),
            player: engine.player.clone(),
            pending_rounds: vec![PendingChampionshipRound {
                season_id: "from-rust".into(),
                round_number: 3,
                start_observation: Some(ChampionshipStartObservation { observed_utc: "2026-10-22T18:00:00Z".into(), ..Default::default() }),
                results: vec![ChampionshipRoundResult { driver_ref: "d1".into(), points_awarded: Some(25), ..Default::default() }],
                ..Default::default()
            }],
            ..Default::default()
        };
        save(&dir.join("rust_season.json"), &state).unwrap();
        let mut career = crate::championship::CareerState { active: true, step: 3, season: 5, player_rating: 0.42, rated_races: 31, ..Default::default() };
        career.history.push(crate::championship::CareerSeason { step: 2, step_key: "125cc_karts".into(), promoted: true, ..Default::default() });
        career.save(&dir.join("rust_career.json")).unwrap();
        let (field, _) = engine.build_game_field(5, liveries);
        crate::championship::xml_service::export(&field[..3], &dir.join("rust_export.xml")).unwrap();
    }

    #[test]
    fn an_older_file_and_a_wrong_one() {
        // From before the fixed level: a field that follows the player
        let old = parse(r#"{"SchemaVersion":1,"SeasonId":"old","Drivers":[{"Id":1,"Name":"A"}]}"#).unwrap();
        assert_eq!((old.fixed_level, old.current_round, old.difficulty_level, old.drivers.len()), (None, 1, 1, 1));
        assert!(old.pending_rounds.is_empty() && !old.server.protected && old.player.name == "Speler");
        assert_eq!(parse("{}").unwrap(), SeasonState::default());

        assert_eq!(parse("null").unwrap_err().to_string(), "Het seizoensbestand is leeg of onleesbaar.");
        assert_eq!(parse(r#"{"SchemaVersion":2}"#).unwrap_err().to_string(), "Onbekende seizoens-schemaversie 2.");
        assert!(matches!(parse("{ not json"), Err(SeasonStoreError::Json(_))));
        assert!(matches!(load(Path::new("no_such_folder_pitcrew/season.json")), Err(SeasonStoreError::Io(_))));
    }
}
