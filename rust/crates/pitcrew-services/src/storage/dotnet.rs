//! What the C# store gets from .NET and its two SQLite providers, written out: the `DateTime` texts in the database,
//! `Guid.NewGuid().ToString("N")`, `Math.Round`, the exceptions the store lets through, and how the two providers
//! turn a column into a number or a text.
//!
//! The writer of the C# store is `System.Data.SQLite` (it checks the type of the value: `GetInt32` on a REAL or a
//! NULL is an `InvalidCastException`); its read connections on Windows are `Microsoft.Data.Sqlite` (it lets SQLite
//! convert, and refuses only NULL). [`SdsRow`] and [`MdsRow`] are those two behaviours.

use rusqlite::types::{Value, ValueRef};
use rusqlite::{Connection, Row, ToSql};
use std::collections::hash_map::RandomState;
use std::fmt;
use std::hash::{BuildHasher, Hasher};
use std::time::{SystemTime, UNIX_EPOCH};

// ── Errors ──────────────────────────────────────────────────────────────────

/// An exception the C# store lets through to its caller. Where the C# catches and logs, the port does the same and
/// this never leaves the store.
#[derive(Debug)]
pub enum StoreError {
    /// `SQLiteException` / `SqliteException`.
    Sqlite(rusqlite::Error),
    /// `InvalidOperationException` (also Microsoft.Data.Sqlite's "the data is NULL").
    InvalidOperation(String),
    /// `InvalidCastException`: a value of another type than the reader was asked for.
    InvalidCast(String),
    /// `FormatException`, `OverflowException`, `KeyNotFoundException`: a value that does not fit.
    Format(String),
    /// `JsonException`.
    Json(String),
    /// `IOException` and its kin.
    Io(String),
    /// `OperationCanceledException`.
    Cancelled,
}

pub type StoreResult<T> = Result<T, StoreError>;

impl StoreError {
    /// The text of `Exception.Message`, as near as the port has it.
    pub fn message(&self) -> String {
        match self {
            StoreError::Sqlite(e) => e.to_string(),
            StoreError::InvalidOperation(m)
            | StoreError::InvalidCast(m)
            | StoreError::Format(m)
            | StoreError::Json(m)
            | StoreError::Io(m) => m.clone(),
            StoreError::Cancelled => "The operation was canceled.".to_string(),
        }
    }

    /// `LocalTelemetryStore.IsBusy`: SQLITE_BUSY (5) or SQLITE_LOCKED (6), also as the low byte of an extended code.
    pub fn is_busy(&self) -> bool {
        match self {
            StoreError::Sqlite(rusqlite::Error::SqliteFailure(e, _)) => matches!(e.extended_code & 0xFF, 5 | 6),
            _ => false,
        }
    }
}

impl fmt::Display for StoreError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.message())
    }
}

impl std::error::Error for StoreError {}

impl From<rusqlite::Error> for StoreError {
    fn from(e: rusqlite::Error) -> Self {
        StoreError::Sqlite(e)
    }
}

impl From<std::io::Error> for StoreError {
    fn from(e: std::io::Error) -> Self {
        StoreError::Io(e.to_string())
    }
}

impl From<serde_json::Error> for StoreError {
    fn from(e: serde_json::Error) -> Self {
        StoreError::Json(e.to_string())
    }
}

/// `System.Diagnostics.Debug.WriteLine`: seen in a debugger and in a debug build's output, nowhere in a release.
pub(crate) fn debug_line(text: &str) {
    if cfg!(debug_assertions) && std::env::var_os("PITCREW_STORE_DEBUG").is_some() {
        eprintln!("{text}");
    }
}

// ── DateTime ────────────────────────────────────────────────────────────────

pub const TICKS_PER_SECOND: i64 = 10_000_000;
const TICKS_PER_DAY: i64 = 86_400 * TICKS_PER_SECOND;
/// The ticks of 1970-01-01T00:00:00 (`DateTime.UnixEpoch.Ticks`).
pub const UNIX_EPOCH_TICKS: i64 = 621_355_968_000_000_000;

/// `DateTimeKind`. A time read with an offset ("+01:00") is kept as its moment in UTC: the C# makes it a local
/// time (`DateTimeKind.Local`) of the same moment, and this port has no time zone of the PC to do that with.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DateTimeKind {
    Unspecified,
    Utc,
}

/// A .NET `DateTime`: ticks of 100 ns since 0001-01-01 and whether that is UTC or not said.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct DateTime {
    pub ticks: i64,
    pub kind: DateTimeKind,
}

impl Default for DateTime {
    /// `default(DateTime)`, which is `DateTime.MinValue`.
    fn default() -> Self {
        DateTime::MIN_VALUE
    }
}

impl DateTime {
    pub const MIN_VALUE: DateTime = DateTime { ticks: 0, kind: DateTimeKind::Unspecified };

    /// `DateTime.UtcNow`.
    pub fn utc_now() -> DateTime {
        let now = SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default();
        DateTime {
            ticks: UNIX_EPOCH_TICKS + now.as_secs() as i64 * TICKS_PER_SECOND + i64::from(now.subsec_nanos() / 100),
            kind: DateTimeKind::Utc,
        }
    }

    pub fn utc(ticks: i64) -> DateTime {
        DateTime { ticks, kind: DateTimeKind::Utc }
    }

    /// A UTC time from year, month, day, hour, minute, second (`new DateTime(..., DateTimeKind.Utc)`).
    pub fn utc_ymd_hms(year: i64, month: i64, day: i64, hour: i64, minute: i64, second: i64) -> DateTime {
        DateTime::utc(
            days_from_civil(year, month, day) * TICKS_PER_DAY
                + (hour * 3600 + minute * 60 + second) * TICKS_PER_SECOND,
        )
    }

    /// Seconds since 1970 (UTC), the clock `pitcrew_core` keeps its times on, as a UTC `DateTime`: the whole seconds
    /// exactly, the fraction cut off at a tick.
    pub fn from_unix_seconds(seconds: f64) -> DateTime {
        let whole = seconds.trunc();
        DateTime::utc(
            UNIX_EPOCH_TICKS + whole as i64 * TICKS_PER_SECOND + ((seconds - whole) * TICKS_PER_SECOND as f64) as i64,
        )
    }

    pub fn unix_seconds(&self) -> f64 {
        (self.ticks - UNIX_EPOCH_TICKS) as f64 / TICKS_PER_SECOND as f64
    }

    /// `DateTime.AddSeconds` (.NET 7 and later: to the tick, the fraction cut off).
    pub fn add_seconds(&self, seconds: f64) -> DateTime {
        let whole = seconds.trunc();
        DateTime {
            ticks: self.ticks + whole as i64 * TICKS_PER_SECOND + ((seconds - whole) * TICKS_PER_SECOND as f64) as i64,
            kind: self.kind,
        }
    }

    /// `DateTime.AddDays`.
    pub fn add_days(&self, days: f64) -> DateTime {
        self.add_seconds(days * 86_400.0)
    }

    /// `(a - b).TotalSeconds`.
    pub fn seconds_since(&self, earlier: &DateTime) -> f64 {
        (self.ticks - earlier.ticks) as f64 / TICKS_PER_SECOND as f64
    }

    fn parts(&self) -> (i64, i64, i64, i64, i64, i64, i64) {
        let days = self.ticks.div_euclid(TICKS_PER_DAY);
        let in_day = self.ticks.rem_euclid(TICKS_PER_DAY);
        let (year, month, day) = civil_from_days(days);
        let seconds = in_day / TICKS_PER_SECOND;
        (year, month, day, seconds / 3600, seconds % 3600 / 60, seconds % 60, in_day % TICKS_PER_SECOND)
    }

    /// `ToString("o")`: "2026-10-22T18:00:00.1234567Z" for UTC, without the Z when the kind is not said. This is the
    /// text of every time the store writes.
    pub fn to_o(&self) -> String {
        let (year, month, day, hour, minute, second, fraction) = self.parts();
        let zone = if self.kind == DateTimeKind::Utc { "Z" } else { "" };
        format!("{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}.{fraction:07}{zone}")
    }

    /// `ToString("yyyy-MM-ddTHH:mm:ss")`.
    pub fn to_seconds_text(&self) -> String {
        let (year, month, day, hour, minute, second, _) = self.parts();
        format!("{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}")
    }

    /// `DateTime.TryParse(text, ..., DateTimeStyles.RoundtripKind)` and plain `DateTime.TryParse(text)`, for the
    /// texts a PitCrew database and the server hold: ISO 8601 ("2026-11-13", "2026-11-13T18:17", "2026-11-13
    /// 18:17:00.25Z", "2026-11-13T19:17:00+01:00") and the HTTP date ("Fri, 13 Nov 2026 18:17:00 GMT"). With a Z or
    /// an offset the result is that moment in UTC (the C# plain `TryParse` gives the same moment as local time);
    /// without, the kind is not said. `None` where .NET would not read it either; .NET reads more forms than this
    /// (a date in the PC's own notation), which no PitCrew writes.
    pub fn try_parse(text: &str) -> Option<DateTime> {
        let text = text.trim();
        parse_iso(text).or_else(|| parse_http_date(text))
    }

    /// `DateTime.TryParse(text, ..., AdjustToUniversal | AssumeUniversal)`: the moment in UTC; a text without a
    /// zone is taken as UTC.
    pub fn try_parse_universal(text: &str) -> Option<DateTime> {
        DateTime::try_parse(text).map(|at| DateTime::utc(at.ticks))
    }

    /// `ToUniversalTime()`. A time whose kind is not said counts as UTC here (the C# takes it as local time; the
    /// store writes every time with a Z, so that is a text some other program put there).
    pub fn to_universal_time(&self) -> DateTime {
        DateTime::utc(self.ticks)
    }
}

/// Days since 0001-01-01 of a date of the Gregorian calendar.
fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let y = if month <= 2 { year - 1 } else { year };
    let (era, yoe) = (y.div_euclid(400), y.rem_euclid(400));
    let doy = (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + day - 1;
    // 719_468 days from 0000-03-01 to 1970-01-01, 719_162 from 0001-01-01 to 1970-01-01
    era * 146_097 + yoe * 365 + yoe / 4 - yoe / 100 + doy - 719_468 + 719_162
}

fn civil_from_days(days: i64) -> (i64, i64, i64) {
    let z = days - 719_162 + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    (yoe + era * 400 + i64::from(month <= 2), month, day)
}

fn valid_date(year: i64, month: i64, day: i64) -> bool {
    let leap = year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
    let month_days = [31, if leap { 29 } else { 28 }, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
    (1..=9999).contains(&year) && (1..=12).contains(&month) && day >= 1 && day <= month_days[month as usize - 1]
}

fn digits(b: &[u8], from: usize, len: usize) -> Option<i64> {
    let part = b.get(from..from + len)?;
    part.iter().all(u8::is_ascii_digit).then(|| part.iter().fold(0i64, |n, d| n * 10 + i64::from(d - b'0')))
}

fn parse_iso(text: &str) -> Option<DateTime> {
    let b = text.as_bytes();
    let (year, month, day) = (digits(b, 0, 4)?, digits(b, 5, 2)?, digits(b, 8, 2)?);
    if b.get(4) != Some(&b'-') || b.get(7) != Some(&b'-') || !valid_date(year, month, day) {
        return None;
    }
    let mut ticks = days_from_civil(year, month, day) * TICKS_PER_DAY;
    if b.len() == 10 {
        return Some(DateTime { ticks, kind: DateTimeKind::Unspecified });
    }
    if !matches!(b.get(10), Some(b'T') | Some(b' ')) || b.get(13) != Some(&b':') {
        return None;
    }
    let (hour, minute) = (digits(b, 11, 2)?, digits(b, 14, 2)?);
    let (mut at, mut second, mut fraction) = (16, 0, 0i64);
    if b.get(at) == Some(&b':') {
        second = digits(b, 17, 2)?;
        at = 19;
        if b.get(at) == Some(&b'.') {
            let len = b[at + 1..].iter().take_while(|c| c.is_ascii_digit()).count();
            if len == 0 {
                return None;
            }
            // Seven digits are a tick; what comes after is cut off
            for i in 0..7 {
                fraction = fraction * 10 + if i < len { i64::from(b[at + 1 + i] - b'0') } else { 0 };
            }
            at += 1 + len;
        }
    }
    if hour > 23 || minute > 59 || second > 59 {
        return None;
    }
    ticks += (hour * 3600 + minute * 60 + second) * TICKS_PER_SECOND + fraction;
    match b.get(at) {
        None => Some(DateTime { ticks, kind: DateTimeKind::Unspecified }),
        Some(b'Z') | Some(b'z') if at + 1 == b.len() => Some(DateTime::utc(ticks)),
        Some(sign @ (b'+' | b'-')) => {
            let (oh, om) = (digits(b, at + 1, 2)?, digits(b, at + 4, 2)?);
            if b.get(at + 3) != Some(&b':') || at + 6 != b.len() || oh > 14 || om > 59 {
                return None;
            }
            let offset = (oh * 3600 + om * 60) * TICKS_PER_SECOND;
            Some(DateTime::utc(if *sign == b'+' { ticks - offset } else { ticks + offset }))
        }
        _ => None,
    }
}

/// "Fri, 13 Nov 2026 18:17:00 GMT" (RFC 1123, what a Flask server writes for a date in JSON).
fn parse_http_date(text: &str) -> Option<DateTime> {
    let rest = text.split_once(", ").map(|(_, rest)| rest)?;
    let mut words = rest.split(' ');
    let day: i64 = words.next()?.parse().ok()?;
    let month_name = words.next()?;
    let month = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"]
        .iter()
        .position(|m| m.eq_ignore_ascii_case(month_name))? as i64
        + 1;
    let year: i64 = words.next()?.parse().ok()?;
    let clock = words.next()?.as_bytes();
    let zone = words.next()?;
    if words.next().is_some() || !(zone == "GMT" || zone == "UTC") || clock.len() != 8 || !valid_date(year, month, day)
    {
        return None;
    }
    let (hour, minute, second) = (digits(clock, 0, 2)?, digits(clock, 3, 2)?, digits(clock, 6, 2)?);
    if clock[2] != b':' || clock[5] != b':' || hour > 23 || minute > 59 || second > 59 {
        return None;
    }
    Some(DateTime::utc_ymd_hms(year, month, day, hour, minute, second))
}

// ── Guid, hash, rounding ────────────────────────────────────────────────────

/// `Guid.NewGuid().ToString("N")`: 32 hex digits of a random (version 4) GUID.
pub fn new_guid_n() -> String {
    // Each RandomState has keys of its own from the operating system's random source
    let mut bytes = [0u8; 16];
    for (i, half) in bytes.chunks_mut(8).enumerate() {
        let mut hasher = RandomState::new().build_hasher();
        hasher.write_u64(DateTime::utc_now().ticks as u64 ^ i as u64);
        half.copy_from_slice(&hasher.finish().to_le_bytes());
    }
    bytes[6] = (bytes[6] & 0x0F) | 0x40; // the version: the 13th digit is a 4
    bytes[8] = (bytes[8] & 0x3F) | 0x80; // the variant: the 17th is 8, 9, a or b
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

/// `Math.Round(value, digits)`: a half goes to the even neighbour.
pub fn math_round(value: f64, digits: i32) -> f64 {
    if value.abs() < 1e16 {
        let power = 10f64.powi(digits);
        (value * power).round_ties_even() / power
    } else {
        value
    }
}

/// `SHA256.HashData`.
pub fn sha256(data: &[u8]) -> [u8; 32] {
    const K: [u32; 64] = [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5, 0xd807aa98,
        0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174, 0xe49b69c1, 0xefbe4786,
        0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8,
        0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967, 0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13,
        0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819,
        0xd6990624, 0xf40e3585, 0x106aa070, 0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a,
        0x5b9cca4f, 0x682e6ff3, 0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7,
        0xc67178f2,
    ];
    let mut h: [u32; 8] =
        [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19];
    let mut message = data.to_vec();
    message.push(0x80);
    while message.len() % 64 != 56 {
        message.push(0);
    }
    message.extend_from_slice(&((data.len() as u64) * 8).to_be_bytes());
    for block in message.chunks(64) {
        let mut w = [0u32; 64];
        for (i, word) in block.chunks(4).enumerate() {
            w[i] = u32::from_be_bytes([word[0], word[1], word[2], word[3]]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16].wrapping_add(s0).wrapping_add(w[i - 7]).wrapping_add(s1);
        }
        let mut v = h;
        for i in 0..64 {
            let s1 = v[4].rotate_right(6) ^ v[4].rotate_right(11) ^ v[4].rotate_right(25);
            let ch = (v[4] & v[5]) ^ (!v[4] & v[6]);
            let t1 = v[7].wrapping_add(s1).wrapping_add(ch).wrapping_add(K[i]).wrapping_add(w[i]);
            let s0 = v[0].rotate_right(2) ^ v[0].rotate_right(13) ^ v[0].rotate_right(22);
            let maj = (v[0] & v[1]) ^ (v[0] & v[2]) ^ (v[1] & v[2]);
            let t2 = s0.wrapping_add(maj);
            v = [t1.wrapping_add(t2), v[0], v[1], v[2], v[3].wrapping_add(t1), v[4], v[5], v[6]];
        }
        for (a, b) in h.iter_mut().zip(v) {
            *a = a.wrapping_add(b);
        }
    }
    let mut out = [0u8; 32];
    for (i, word) in h.iter().enumerate() {
        out[i * 4..i * 4 + 4].copy_from_slice(&word.to_be_bytes());
    }
    out
}

// ── Parameters ──────────────────────────────────────────────────────────────

/// A value as `Parameters.AddWithValue` binds it: a `float` goes in as the double of the same value, a `bool` is
/// never bound as such (the C# writes `? 1 : 0`), `DBNull.Value` is `None`.
pub(crate) trait ToVal {
    fn val(self) -> Value;
}

impl ToVal for Value {
    fn val(self) -> Value {
        self
    }
}
impl ToVal for i32 {
    fn val(self) -> Value {
        Value::Integer(i64::from(self))
    }
}
impl ToVal for i64 {
    fn val(self) -> Value {
        Value::Integer(self)
    }
}
impl ToVal for f32 {
    fn val(self) -> Value {
        Value::Real(f64::from(self))
    }
}
impl ToVal for f64 {
    fn val(self) -> Value {
        Value::Real(self)
    }
}
impl ToVal for &str {
    fn val(self) -> Value {
        Value::Text(self.to_string())
    }
}
impl ToVal for String {
    fn val(self) -> Value {
        Value::Text(self)
    }
}
impl ToVal for &String {
    fn val(self) -> Value {
        Value::Text(self.clone())
    }
}
impl<T: ToVal> ToVal for Option<T> {
    fn val(self) -> Value {
        self.map_or(Value::Null, ToVal::val)
    }
}

/// The named parameters of one command: `p!{"@id" => id, "@name" => name}`.
macro_rules! p {
    ($($name:literal => $value:expr),* $(,)?) => {
        vec![$(($name, $crate::storage::dotnet::ToVal::val($value))),*]
    };
}
pub(crate) use p;

pub(crate) type Params<'a> = [(&'a str, Value)];

fn dyn_params<'a>(params: &'a Params<'a>) -> Vec<(&'a str, &'a dyn ToSql)> {
    params.iter().map(|(name, value)| (*name, value as &dyn ToSql)).collect()
}

/// `ExecuteNonQuery` of one statement: the rows it changed.
pub(crate) fn exec(conn: &Connection, sql: &str, params: &Params) -> StoreResult<usize> {
    let mut stmt = conn.prepare(sql)?;
    Ok(stmt.execute(dyn_params(params).as_slice())?)
}

/// `ExecuteNonQuery` of a command that is kept prepared between calls.
pub(crate) fn exec_cached(conn: &Connection, sql: &str, params: &Params) -> StoreResult<usize> {
    let mut stmt = conn.prepare_cached(sql)?;
    Ok(stmt.execute(dyn_params(params).as_slice())?)
}

/// `ExecuteReader` and a loop over its rows: `each` per row, in order.
pub(crate) fn query(
    conn: &Connection,
    sql: &str,
    params: &Params,
    mut each: impl FnMut(&Row) -> StoreResult<()>,
) -> StoreResult<()> {
    let mut stmt = conn.prepare(sql)?;
    let mut rows = stmt.query(dyn_params(params).as_slice())?;
    while let Some(row) = rows.next()? {
        each(row)?;
    }
    Ok(())
}

/// `ExecuteReader` and one `Read()`: the first row through `first`, or `None` when there is none.
pub(crate) fn query_first<T>(
    conn: &Connection,
    sql: &str,
    params: &Params,
    first: impl FnOnce(&Row) -> StoreResult<T>,
) -> StoreResult<Option<T>> {
    let mut stmt = conn.prepare(sql)?;
    let mut rows = stmt.query(dyn_params(params).as_slice())?;
    match rows.next()? {
        Some(row) => Ok(Some(first(row)?)),
        None => Ok(None),
    }
}

/// `ExecuteScalar`: the first column of the first row; `None` when there is no row (the C# `null`), `Value::Null`
/// for a NULL (the C# `DBNull.Value`).
pub(crate) fn scalar(conn: &Connection, sql: &str, params: &Params) -> StoreResult<Option<Value>> {
    query_first(conn, sql, params, |row| Ok(row.get::<_, Value>(0)?))
}

/// `BeginTransaction()` ... `Commit()`; an error on the way rolls back (the C# `catch { Rollback(); throw; }` or the
/// transaction disposed uncommitted) and goes on to the caller. Both providers begin with `BEGIN IMMEDIATE`.
pub(crate) fn transaction<T>(conn: &Connection, body: impl FnOnce() -> StoreResult<T>) -> StoreResult<T> {
    conn.execute_batch("BEGIN IMMEDIATE")?;
    match body() {
        Ok(value) => {
            if let Err(e) = conn.execute_batch("COMMIT") {
                let _ = conn.execute_batch("ROLLBACK");
                return Err(e.into());
            }
            Ok(value)
        }
        Err(e) => {
            let _ = conn.execute_batch("ROLLBACK");
            Err(e)
        }
    }
}

// ── Convert.ToXxx on what ExecuteScalar gave ────────────────────────────────

fn cast_error(what: &str) -> StoreError {
    StoreError::InvalidCast(format!("Object cannot be cast from DBNull to other types ({what})."))
}

/// `Convert.ToInt64(object)`: 0 for `null` (no row), an exception for DBNull.
pub(crate) fn convert_to_i64(value: Option<Value>) -> StoreResult<i64> {
    match value {
        None => Ok(0),
        Some(Value::Null) => Err(cast_error("Int64")),
        Some(Value::Integer(i)) => Ok(i),
        Some(Value::Real(r)) => {
            let rounded = r.round_ties_even();
            if rounded.is_finite() && rounded >= -9.223_372_036_854_775_8e18 && rounded < 9.223_372_036_854_775_8e18 {
                Ok(rounded as i64)
            } else {
                Err(StoreError::Format("Value was either too large or too small for an Int64.".to_string()))
            }
        }
        Some(Value::Text(t)) => {
            t.trim().parse().map_err(|_| StoreError::Format(format!("The input string '{t}' was not in a correct format.")))
        }
        Some(Value::Blob(_)) => Err(StoreError::InvalidCast("Unable to cast a byte[] to a number.".to_string())),
    }
}

/// `Convert.ToInt32(object)`.
pub(crate) fn convert_to_i32(value: Option<Value>) -> StoreResult<i32> {
    i32::try_from(convert_to_i64(value)?)
        .map_err(|_| StoreError::Format("Value was either too large or too small for an Int32.".to_string()))
}

/// `Convert.ToDouble(object)`.
pub(crate) fn convert_to_f64(value: Option<Value>) -> StoreResult<f64> {
    match value {
        None => Ok(0.0),
        Some(Value::Null) => Err(cast_error("Double")),
        Some(Value::Integer(i)) => Ok(i as f64),
        Some(Value::Real(r)) => Ok(r),
        Some(Value::Text(t)) => {
            t.trim().parse().map_err(|_| StoreError::Format(format!("The input string '{t}' was not in a correct format.")))
        }
        Some(Value::Blob(_)) => Err(StoreError::InvalidCast("Unable to cast a byte[] to a number.".to_string())),
    }
}

// ── Columns, as System.Data.SQLite reads them (the writer's connection) ─────

fn sds_cast(index: usize) -> StoreError {
    StoreError::InvalidCast(format!("Specified cast is not valid (column {index})."))
}

/// A row of the writer's connection: `SQLiteDataReader`, which checks the stored type of the value before it gives it
/// (an integer may be read as a float, nothing else crosses over, and NULL is none of them).
pub(crate) trait SdsRow {
    fn is_null(&self, index: usize) -> StoreResult<bool>;
    /// `GetInt32`: the low 32 bits of an integer.
    fn int32(&self, index: usize) -> StoreResult<i32>;
    fn int64(&self, index: usize) -> StoreResult<i64>;
    /// `GetDouble`.
    fn double(&self, index: usize) -> StoreResult<f64>;
    /// `GetFloat`: the double, rounded to a float.
    fn float(&self, index: usize) -> StoreResult<f32>;
    /// `GetString`.
    fn string(&self, index: usize) -> StoreResult<String>;
    /// `IsDBNull(i) ? null : GetString(i)`.
    fn string_or_null(&self, index: usize) -> StoreResult<Option<String>> {
        if self.is_null(index)? {
            Ok(None)
        } else {
            self.string(index).map(Some)
        }
    }
    /// `IsDBNull(i) ? "" : GetString(i)`.
    fn string_or_empty(&self, index: usize) -> StoreResult<String> {
        Ok(self.string_or_null(index)?.unwrap_or_default())
    }
    /// `IsDBNull(i) ? null : GetFloat(i)`.
    fn float_or_null(&self, index: usize) -> StoreResult<Option<f32>> {
        if self.is_null(index)? {
            Ok(None)
        } else {
            self.float(index).map(Some)
        }
    }
}

impl SdsRow for Row<'_> {
    fn is_null(&self, index: usize) -> StoreResult<bool> {
        Ok(matches!(self.get_ref(index)?, ValueRef::Null))
    }
    fn int32(&self, index: usize) -> StoreResult<i32> {
        match self.get_ref(index)? {
            ValueRef::Integer(i) => Ok(i as i32),
            _ => Err(sds_cast(index)),
        }
    }
    fn int64(&self, index: usize) -> StoreResult<i64> {
        match self.get_ref(index)? {
            ValueRef::Integer(i) => Ok(i),
            _ => Err(sds_cast(index)),
        }
    }
    fn double(&self, index: usize) -> StoreResult<f64> {
        match self.get_ref(index)? {
            ValueRef::Integer(i) => Ok(i as f64),
            ValueRef::Real(r) => Ok(r),
            _ => Err(sds_cast(index)),
        }
    }
    fn float(&self, index: usize) -> StoreResult<f32> {
        self.double(index).map(|v| v as f32)
    }
    fn string(&self, index: usize) -> StoreResult<String> {
        match self.get_ref(index)? {
            ValueRef::Text(t) => Ok(String::from_utf8_lossy(t).into_owned()),
            _ => Err(sds_cast(index)),
        }
    }
}

// ── Columns, as Microsoft.Data.Sqlite reads them (the read connections) ─────

fn mds_null() -> StoreError {
    StoreError::InvalidOperation("The data is NULL at ordinal. This method can't be called on NULL values. Check using IsDBNull before calling.".to_string())
}

/// The number at the start of a text, as SQLite converts a text to a number (0 when there is none).
fn text_to_f64(text: &[u8]) -> f64 {
    let text = String::from_utf8_lossy(text);
    let text = text.trim_start();
    let mut end = 0;
    for (i, _) in text.char_indices().chain(std::iter::once((text.len(), ' '))) {
        if i > 0 && text[..i].parse::<f64>().is_ok() {
            end = i;
        }
    }
    text[..end].parse().unwrap_or(0.0)
}

/// A row of a read connection: `SqliteDataReader`, which lets SQLite convert the value (a REAL read as an integer
/// loses its fraction, a number read as text is its text) and refuses only NULL.
pub(crate) trait MdsRow {
    fn m_is_null(&self, index: usize) -> StoreResult<bool>;
    fn m_int64(&self, index: usize) -> StoreResult<i64>;
    /// `GetInt32`: `checked((int)GetInt64())`.
    fn m_int32(&self, index: usize) -> StoreResult<i32> {
        i32::try_from(self.m_int64(index)?)
            .map_err(|_| StoreError::Format("Arithmetic operation resulted in an overflow.".to_string()))
    }
    fn m_double(&self, index: usize) -> StoreResult<f64>;
    /// `GetFloat`: `(float)GetDouble()`.
    fn m_float(&self, index: usize) -> StoreResult<f32> {
        self.m_double(index).map(|v| v as f32)
    }
    fn m_string(&self, index: usize) -> StoreResult<String>;
}

impl MdsRow for Row<'_> {
    fn m_is_null(&self, index: usize) -> StoreResult<bool> {
        Ok(matches!(self.get_ref(index)?, ValueRef::Null))
    }
    fn m_int64(&self, index: usize) -> StoreResult<i64> {
        match self.get_ref(index)? {
            ValueRef::Null => Err(mds_null()),
            ValueRef::Integer(i) => Ok(i),
            ValueRef::Real(r) => Ok(r as i64),
            ValueRef::Text(t) | ValueRef::Blob(t) => Ok(text_to_f64(t) as i64),
        }
    }
    fn m_double(&self, index: usize) -> StoreResult<f64> {
        match self.get_ref(index)? {
            ValueRef::Null => Err(mds_null()),
            ValueRef::Integer(i) => Ok(i as f64),
            ValueRef::Real(r) => Ok(r),
            ValueRef::Text(t) | ValueRef::Blob(t) => Ok(text_to_f64(t)),
        }
    }
    fn m_string(&self, index: usize) -> StoreResult<String> {
        match self.get_ref(index)? {
            ValueRef::Null => Err(mds_null()),
            ValueRef::Integer(i) => Ok(i.to_string()),
            ValueRef::Real(r) => Ok(if r.is_finite() && r == r.trunc() { format!("{r:.1}") } else { r.to_string() }),
            ValueRef::Text(t) | ValueRef::Blob(t) => Ok(String::from_utf8_lossy(t).into_owned()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_utc_time_is_written_as_dotnet_writes_it() {
        let at = DateTime::utc_ymd_hms(2026, 10, 22, 18, 0, 0);
        assert_eq!(at.to_o(), "2026-10-22T18:00:00.0000000Z");
        assert_eq!(at.add_seconds(1.25).to_o(), "2026-10-22T18:00:01.2500000Z");
        assert_eq!(at.add_seconds(-1.5).to_o(), "2026-10-22T17:59:58.5000000Z");
        assert_eq!(at.to_seconds_text(), "2026-10-22T18:00:00");
        assert_eq!(DateTime::utc(UNIX_EPOCH_TICKS).to_o(), "1970-01-01T00:00:00.0000000Z");
        assert_eq!(DateTime::MIN_VALUE.to_o(), "0001-01-01T00:00:00.0000000");
        assert_eq!(DateTime::from_unix_seconds(86_400.5).to_o(), "1970-01-02T00:00:00.5000000Z");
    }

    #[test]
    fn the_times_in_a_database_read_back() {
        let at = DateTime::utc_ymd_hms(2026, 2, 28, 23, 59, 59).add_seconds(0.1234567);
        assert_eq!(DateTime::try_parse(&at.to_o()), Some(at));
        assert_eq!(DateTime::try_parse("2026-11-13T19:17:00+01:00").unwrap().to_o(), "2026-11-13T18:17:00.0000000Z");
        assert_eq!(DateTime::try_parse("2026-11-13 18:17:00").unwrap().kind, DateTimeKind::Unspecified);
        assert_eq!(DateTime::try_parse_universal("2026-11-13 18:17:00").unwrap().to_o(), "2026-11-13T18:17:00.0000000Z");
        assert_eq!(
            DateTime::try_parse("Fri, 13 Nov 2026 18:17:00 GMT").unwrap().to_o(),
            "2026-11-13T18:17:00.0000000Z"
        );
        assert_eq!(DateTime::try_parse("2026-02-30"), None);
        assert_eq!(DateTime::try_parse(""), None);
        assert_eq!(DateTime::try_parse("yesterday"), None);
    }

    #[test]
    fn a_guid_is_32_hex_digits_and_never_the_same() {
        let (a, b) = (new_guid_n(), new_guid_n());
        assert_eq!(a.len(), 32);
        assert!(a.chars().all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase()));
        assert_ne!(a, b);
    }

    #[test]
    fn sha256_of_known_texts() {
        let hex = |d: &[u8]| sha256(d).iter().map(|b| format!("{b:02x}")).collect::<String>();
        assert_eq!(hex(b""), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        assert_eq!(hex(b"abc"), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        assert_eq!(hex(&[b'a'; 119]).len(), 64);
    }

    #[test]
    fn rounding_takes_a_half_to_the_even_neighbour() {
        assert_eq!(math_round(2.5, 0), 2.0);
        assert_eq!(math_round(3.5, 0), 4.0);
        assert_eq!(math_round(1.25, 1), 1.2);
        assert_eq!(math_round(12.345678, 3), 12.346);
    }
}
