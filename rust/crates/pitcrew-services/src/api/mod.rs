//! The PitCrew server connection.
//!
//! A port of the C# client of the Flask API (`PitCrew.Services`), request for request: the same methods, paths,
//! queries, headers and JSON bodies, the same timeouts, retries and treatment of each status code. The C# is async on
//! `HttpClient`; this is blocking on `ureq`, for callers that run it on a worker thread. Where the C# takes a
//! `CancellationToken`, a call here takes a [`Cancel`] flag it looks at between its steps.
//!
//! | C# | here |
//! |---|---|
//! | `PitCrewApiClient.cs`: client, login, account, credentials, generic calls | [`client`] |
//! | `PitCrewApiClient.cs`: sessions, telemetry, sync, corner passes, bug report; `SessionDeletion.cs` (the client's part) | [`client_sync`] |
//! | `PitCrewApiClient.cs`: update check, ratings, dashboard, benchmarks, translations, leaderboards, quiz | [`client_data`] |
//! | `PitCrewApiClient.cs`: voice chat, messaging, relationships; `PitCrewApiClient.SetupCapabilities.cs` | [`client_voice`] |
//! | `PitCrewApiClient.cs`: the DTOs; the `Sync*` rows of `LocalTelemetryStore.cs`; `CornerModels.cs` (`CornerPassData`) | [`dto`] |
//! | `ApiRateLimiter.cs` | [`rate_limiter`] |
//! | `SocialClient.cs` | [`social`] |
//! | `ProfileSyncGate.cs` | [`profile_sync_gate`] |
//! | `UpdateDownloadPolicy.cs` | [`update_download`] |
//! | `ApiKeyProtector.cs` | [`key_protector`] |
//! | `CornerPassUpload.cs` | [`corner_pass_upload`] |
//! | `CornerCoachPayload.cs` | [`corner_coach_payload`] |
//! | `SessionDeletion.cs` (the class `SessionDeletion`) | [`session_deletion`] |
//! | `BugReport.cs` | [`bug_report`] |
//! | `TeamRoomMemory.cs` | [`team_room_memory`] |
//! | `ReferenceLap.cs` (`ReferenceLapStore`: index, `SyncAsync`, `SyncCarLimitsAsync`) | [`reference_lap`] |
//!
//! Not from the C#: [`host`] (what the client needs of the rest of the app, cancellation, `JsonElement`-like
//! reading), [`wire`] (JSON written as .NET writes it, gzip, base64, SHA-256), [`url`] (the little of `System.Uri`
//! used) and [`zip`] (the little of `System.IO.Compression` used).
//!
//! # What differs on the wire
//!
//! * `ureq` always sends a `User-Agent` (`PitCrew-Rust/<version>`); the C#'s `HttpClient` sends none.
//! * A body goes with its `Content-Length`; the C#'s `PostAsJsonAsync` sends some bodies chunked.
//! * `ureq` asks for `Accept-Encoding: gzip`; the C# does not.
//! * A request that is on its way cannot be called back: a login or logout does not cancel the requests of the
//!   previous account, and a cancel flag is looked at before and after a request, not during it.
//!
//! # Suspected bugs of the C#, kept or noted
//!
//! * `GetPlayerPercentileAsync` writes the lap time in the language of Windows (`lap_time=83,457` on a Dutch PC).
//!   Not kept: a point here.
//! * `DownloadUpdateAsync` takes a file name it never uses. Kept (the parameter is there and unused).
//! * `DeleteAccountAsync` reads `completed` of an answer that may be no object outside its `catch`: the server has
//!   deleted the account and the app is told it failed. Kept as a failure with that exception's message.
//! * `GetTrackLapsAsync` gives no answer for JSON that is no object only because its debug line reads it. Kept.
//! * Several paths and queries take their text unescaped (`persona`, `lang`, `laps`, `lapSpec`, `countryCode`,
//!   the language of the audio pack). Kept.
//! * `SocialClient.AskToJoinAsync` and `JoinTeamAsync` are the same request. Kept.

pub mod bug_report;
pub mod client;
pub mod client_data;
pub mod client_sync;
pub mod client_voice;
pub mod corner_coach_payload;
pub mod corner_pass_upload;
pub mod dto;
pub mod host;
pub mod key_protector;
pub mod profile_sync_gate;
pub mod rate_limiter;
pub mod reference_lap;
pub mod session_deletion;
pub mod social;
pub mod team_room_memory;
pub mod update_download;
pub mod url;
pub mod wire;
pub mod zip;

#[cfg(test)]
pub(crate) mod test_server;
#[cfg(test)]
mod tests;
#[cfg(test)]
mod tour;

pub use bug_report::{
    BugReportAreas, BugReportBuilder, BugReportInput, BugReportKinds, BugReportPayload, BugReportSendError, BugReportSendResult,
    CrashInfo, LogRedactor, PendingCrash,
};
pub use client::{ApiEvent, PitCrewApiClient, SetupCapabilityAuth};
pub use client_sync::{iso_utc, CornerUpload, ScreenshotLoader};
pub use client_voice::{RoomAccess, SetupCapabilityEdit, SetupCapabilityResponse, SetupCapabilityVote, VoiceRoomResult};
pub use corner_coach_payload::{CornerCoachFigures, CornerCoachPayload, CornerCoachStore};
pub use corner_pass_upload::{CornerPassStore, CornerPassUpload};
pub use dto::*;
pub use host::{ApiHost, Cancel, Cancelled, DefaultHost};
pub use key_protector::{ApiKeyProtector, ProtectError};
pub use profile_sync_gate::{Lease, ProfileSyncGate};
pub use rate_limiter::{ApiRateLimiter, Limited, RateLimitError};
pub use reference_lap::{ReferenceLapInfo, ReferenceLapStore};
pub use session_deletion::{DeletionResult, Outcome, SessionDeletion, SessionDeletionStore};
pub use social::SocialClient;
pub use team_room_memory::TeamRoomMemory;
pub use update_download::UpdateDownloadPolicy;
