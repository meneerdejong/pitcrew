//! Championships, careers and AI rosters (port of PitCrew.Core/Championship).
//!
//! One file per C# file, plus what the C# gets from .NET: [`dotnet`] (the seeded `System.Random`, text and number
//! rules), [`json`] (files as `System.Text.Json` writes them), [`xml`] (the custom AI file format) and [`data`]
//! (where the catalogues next to the program are read from).
//!
//! Two things come from other modules, and can be passed in instead (for a test): the Steam library folders for
//! [`Ams2Install`] (`install::steam_library`; [`ams2_install::find_install_dir`] wires them in) and the reader of a
//! car's name from `ui_car.json` for [`assetto_corsa_grid::read_cars`] (`shared_memory::ac_content_names`).
//!
//! [`SeasonRound::to_race_plan`] gives the strategy module's `RacePlan`, as the C# does.
//!
//! Text the C# has in the code (the feed's sentences, the verification summaries, error messages) is the same text
//! here; none of it went through the app's languages in the C# either.

pub mod ai_lap_log;
pub mod ams2_install;
pub mod ams2_verification;
pub mod assetto_corsa_grid;
pub mod career;
mod championship_engine;
pub mod data;
pub mod difficulty_mapper;
pub mod dotnet;
mod driver;
pub mod driver_feed;
pub mod driver_fields;
pub mod json;
pub mod livery_database;
pub mod pace_calibration;
pub mod pass_calibration;
pub mod pending_championship_round;
mod player_profile;
mod race_result;
mod retired_race_watch;
pub mod season_round;
pub mod season_store;
pub mod seed_data;
pub mod server_ai_files;
pub mod track_database;
pub mod vehicle_classes;
pub mod xml;
pub mod xml_service;

pub use ai_lap_log::{AiDuelRecord, AiFileEntry, AiLapLog, AiLapRecord};
pub use ams2_install::Ams2Install;
pub use ams2_verification::{PlanMatch, VerificationResult};
pub use assetto_corsa_grid::AssettoCorsaGridCar;
pub use career::{CareerOutcome, CareerPlanProblem, CareerSeason, CareerSeasonPlan, CareerState, CareerStep};
pub use championship_engine::{ChampionshipEngine, FIELD_SPREAD};
pub use dotnet::DotNetRandom;
pub use driver::{Driver, DriverJson};
pub use driver_feed::{DriverFeedEntry, FeedCategory};
pub use driver_fields::{DriverField, FieldGroup, FieldKind, SkillBand};
pub use pace_calibration::PaceLine;
pub use pass_calibration::PassModel;
pub use pending_championship_round::{
    ChampionshipCapturedParticipant, ChampionshipRoundResult, ChampionshipSeasonSnapshot, ChampionshipServerLedger, ChampionshipStartObservation,
    ChampionshipStartParticipant, PendingChampionshipRound,
};
pub use player_profile::{player_rating, PlayerProfile};
pub use race_result::{ClassifiedCar, RaceResult};
pub use retired_race_watch::RetiredRaceWatch;
pub use season_round::{calendar_generator, RaceLength, RoundRacePlan, RoundTrackSource, SeasonRound, SeasonRoundJson, WeatherForecast};
pub use season_store::{SeasonState, SeasonStoreError};
pub use track_database::TrackVariation;
pub use vehicle_classes::VehicleClass;
pub use xml_service::AiXmlError;
