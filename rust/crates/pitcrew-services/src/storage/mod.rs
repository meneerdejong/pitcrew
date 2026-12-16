//! Local storage: the telemetry database and the user folders.
//!
//! The store opens the same `telemetry.db` the C# app writes: the same schema, the same migrations in the same
//! order, the same texts and units in the columns. `testdata/` holds what the C# store wrote (schema, rows, what its
//! read methods gave) and the program that made it; the tests hold the port to that.
//!
//! | C# (`PitCrew.Services`) | Rust |
//! |---|---|
//! | `LocalTelemetryStore.cs` (the store) | [`local_telemetry_store`] |
//! | `LocalTelemetryStore.cs` (its schema texts) | [`schema`] |
//! | `LocalTelemetryStore.cs` (`TelemetryRecord`, `SessionInfo`, `Sync*`, ...) | [`telemetry_models`] |
//! | `LocalTelemetryStore.cs` (`CornerPass`, `TrackLayout`, ...) | [`corner_models`] |
//! | `LocalTelemetryStore.Modes.cs` | [`modes`] |
//! | `LocalTelemetryStore.Practice.cs` | [`practice`] |
//! | `LocalTelemetryStore.Memory.cs` | [`memory`] |
//! | `LocalTelemetryStore.Drift.cs` | [`drift`] |
//! | `LocalTelemetryStore.Coach.cs` | [`coach`] |
//! | `LocalTelemetryStore.CoachAtomic.cs` | [`coach_atomic`] |
//! | `LocalTelemetryStore.AiLaps.cs` | [`ai_laps`] |
//! | `LocalTelemetryStore.SyncSafety.cs` | [`sync_safety`] |
//! | `LocalTelemetryStore.UploadBatches.cs` | [`upload_batches`] |
//! | `LocalTelemetryStore.Welcome.cs` | [`welcome`] |
//! | `LocalTelemetryStore.DeltaReference.cs` | [`delta_reference`] |
//! | `LocalTelemetryStore.TrackShape.cs` | [`track_shape`] |
//! | `LocalTelemetryStore.Carlo.cs` | [`carlo`] |
//! | `LocalTelemetryStore.ExperimentSettings.cs` | [`experiment_settings`] |
//! | `LocalTelemetryDatabase.cs` | [`local_telemetry_database`] |
//! | `TelemetryRetention.cs` | [`telemetry_retention`] |
//! | `SessionDeletion.cs` | [`session_deletion`] |
//! | `UserFolders.cs` | [`user_folders`] |
//! | `CloudSessionCache.cs` | [`cloud_session_cache`] |
//! | (.NET itself: `DateTime`, the two SQLite providers, `Convert`) | [`dotnet`] |
//! | `Coaching/FocusPoint.cs` (stand-in until the coaching is ported) | [`focus_point`] |

pub mod ai_laps;
pub mod carlo;
pub mod cloud_session_cache;
pub mod coach;
pub mod coach_atomic;
pub mod corner_models;
pub mod delta_reference;
pub mod dotnet;
pub mod drift;
pub mod experiment_settings;
pub mod focus_point;
pub mod local_telemetry_database;
pub mod local_telemetry_store;
pub mod memory;
pub mod modes;
pub mod practice;
mod schema;
pub mod session_deletion;
pub mod sync_safety;
pub mod telemetry_models;
pub mod telemetry_retention;
pub mod track_shape;
pub mod upload_batches;
pub mod user_folders;
pub mod welcome;

#[cfg(test)]
mod parity_tests;

pub use dotnet::{DateTime, StoreError, StoreResult};
pub use local_telemetry_store::LocalTelemetryStore;
