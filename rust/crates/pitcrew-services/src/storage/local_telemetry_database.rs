//! Port of `LocalTelemetryDatabase.cs`: the one way a connection to an existing telemetry.db is made, next to the
//! store's own writer.
//!
//! The C# has two SQLite providers and takes care that all Linux connections use the same native library (two
//! implementations on one file can unlink the live writer's -wal and -shm files). Here there is one SQLite, built
//! into the program, so that care is kept by construction. `LocalTelemetryParameters.AddWithValue` (the same named
//! parameters with either provider) has no counterpart: the port's commands take their parameters one way.

use super::dotnet::{StoreError, StoreResult};
use rusqlite::{Connection, OpenFlags};
use std::time::Duration;

/// `DefaultTimeout` of the C# connection strings: how long a command waits for a locked database, in seconds.
pub const DEFAULT_TIMEOUT_SECONDS: u64 = 30;

/// What every connection of the port sets after opening.
///
/// - The wait for a lock: the C# providers retry a busy statement until the command's timeout; SQLite's own busy
///   handler does the same here.
/// - Foreign keys off: both C# providers leave SQLite's default, which is off (the schema declares foreign keys that
///   were never enforced: a session row is deleted after its telemetry, pulled rows go in for sessions as they
///   come). The SQLite built into this program is compiled with them on by default, so they are switched off again.
pub(crate) fn prepare(conn: &Connection, timeout_seconds: u64) -> rusqlite::Result<()> {
    conn.busy_timeout(Duration::from_secs(timeout_seconds))?;
    conn.execute_batch("PRAGMA foreign_keys=OFF")
}

/// `LocalTelemetryDatabase.CreateConnection(path, readOnly, pooling, timeout)` and `Open()`: a connection to a
/// database that exists (a missing file is an error in both modes, never a new empty database). There is no pool
/// here, so the C# `pooling` has no counterpart and `ClearPool` is not needed: dropping the connection closes it.
pub fn create_connection(path: &str, read_only: bool, timeout_seconds: u64) -> StoreResult<Connection> {
    let mode = if read_only { OpenFlags::SQLITE_OPEN_READ_ONLY } else { OpenFlags::SQLITE_OPEN_READ_WRITE };
    let flags = mode | OpenFlags::SQLITE_OPEN_NO_MUTEX;
    let conn = Connection::open_with_flags(path, flags).map_err(StoreError::Sqlite)?;
    prepare(&conn, timeout_seconds)?;
    Ok(conn)
}
