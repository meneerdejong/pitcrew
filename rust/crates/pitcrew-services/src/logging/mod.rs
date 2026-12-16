//! The app log and its redaction.
//!
//! | C# (`PitCrew.Services`) | Rust |
//! |---|---|
//! | `AppLog.cs` (`AppLog`, `RotatingLog`) | [`app_log`] |
//! | `LogRedactor.cs` | [`log_redactor`] |

pub mod app_log;
pub mod log_redactor;

pub use app_log::{local_application_data, AppLog, RotatingLog};
pub use log_redactor::LogRedactor;
