//! Port of `PitCrewApiClient.cs`, the regions Sessions, Telemetry and Sync, with the corner passes, the bug report
//! and the client's part of `SessionDeletion.cs`: everything that carries a recorded session to the server and back.

use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde::Deserialize;
use serde::Serialize;
use serde_json::Value;

use super::bug_report::{BugReportPayload, BugReportSendError, BugReportSendResult};
use super::client::{Body, PitCrewApiClient, Reply};
use super::dto::*;
use super::host::{self, check, Cancel, Cancelled, Obj, Thrown, CANCELLED_MESSAGE};
use super::wire::{self, base64_encode, sha256_hex};

/// What became of a batch of corner passes.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CornerUpload {
    Sent,
    Refused,
    Failed,
}

/// The screenshots of the corner passes, read from disk by their id (`ScreenshotService.LoadScreenshotBytes`).
pub trait ScreenshotLoader {
    fn load_screenshot_bytes(&self, id: &str) -> Option<Vec<u8>>;
}

#[derive(Deserialize)]
struct SessionResponse {
    #[serde(default)]
    session_id: i32,
}

#[derive(Deserialize)]
struct BugReportReply {
    #[serde(default)]
    reference: Option<String>,
}

/// Days since 1970-01-01 of a date (proleptic Gregorian).
pub(crate) fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let y = if month <= 2 { year - 1 } else { year };
    let era = y.div_euclid(400);
    let yoe = y.rem_euclid(400);
    let doy = (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + day - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146097 + doe - 719468
}

/// The date of a day number: year, month, day.
pub(crate) fn civil_from_days(days: i64) -> (i64, i64, i64) {
    let z = days + 719468;
    let era = z.div_euclid(146097);
    let doe = z.rem_euclid(146097);
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    (yoe + era * 400 + i64::from(month <= 2), month, day)
}

/// A stored time as milliseconds since 1970 in UTC. Reads what the local database writes (.NET's round-trip form
/// "2026-10-15T15:18:49.6930000Z") and its plain relatives: a date, a date and a time with `T` or a space between,
/// seconds and a fraction optional, `Z` or an offset (`+02:00`) optional; without a zone it is UTC.
fn parse_utc_millis(text: &str) -> Option<i64> {
    let text = text.trim();
    let digits = |part: &str, len: usize| -> Option<i64> {
        (part.len() == len && part.bytes().all(|b| b.is_ascii_digit())).then(|| part.parse().ok()).flatten()
    };
    let (date, rest) = match text.find(['T', 't', ' ']) {
        Some(at) => (&text[..at], text[at + 1..].trim_start()),
        None => (text, ""),
    };
    let mut ymd = date.split('-');
    let (year, month, day) = (digits(ymd.next()?, 4)?, digits(ymd.next()?, 2)?, digits(ymd.next()?, 2)?);
    if ymd.next().is_some() || !(1..=12).contains(&month) || day < 1 || year < 1 {
        return None;
    }
    let days_in_month = days_from_civil(if month == 12 { year + 1 } else { year }, if month == 12 { 1 } else { month + 1 }, 1)
        - days_from_civil(year, month, 1);
    if day > days_in_month {
        return None;
    }
    let mut millis = days_from_civil(year, month, day) * 86_400_000;
    if rest.is_empty() {
        return Some(millis);
    }
    // The zone: Z, or an offset after the time
    let (clock, offset_minutes) = if let Some(clock) = rest.strip_suffix(['Z', 'z']) {
        (clock.trim_end(), 0)
    } else if let Some(at) = rest.rfind(['+', '-']) {
        let zone = &rest[at + 1..];
        let (hours, minutes) = match zone.split_once(':') {
            Some((h, m)) => (digits(h, 2)?, digits(m, 2)?),
            None if zone.len() == 4 => (digits(&zone[..2], 2)?, digits(&zone[2..], 2)?),
            None => (digits(zone, 2)?, 0),
        };
        if hours > 14 || minutes > 59 {
            return None;
        }
        let sign = if rest.as_bytes()[at] == b'-' { -1 } else { 1 };
        (rest[..at].trim_end(), sign * (hours * 60 + minutes))
    } else {
        (rest, 0)
    };
    let (hms, fraction) = match clock.split_once('.') {
        Some((hms, fraction)) => (hms, fraction),
        None => (clock, ""),
    };
    let mut parts = hms.split(':');
    let hour = digits(parts.next()?, 2)?;
    let minute = digits(parts.next()?, 2)?;
    let second = match parts.next() {
        Some(second) => digits(second, 2)?,
        None => 0,
    };
    if parts.next().is_some() || hour > 23 || minute > 59 || second > 59 || !fraction.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    if fraction.is_empty() && clock.contains('.') {
        return None;
    }
    // "fff" cuts the fraction off after the milliseconds, it does not round
    let ms: i64 = format!("{fraction:0<3}")[..3].parse().ok()?;
    millis += ((hour * 60 + minute) * 60 + second) * 1000 + ms - offset_minutes * 60_000;
    Some(millis)
}

/// A stored session time as UTC ISO ("2026-10-15T15:18:49.693Z"), or `None` when it cannot be read.
/// The local database writes UTC round-trip times; one without a zone is taken as UTC.
///
/// The C# reads with `DateTime.TryParse` of the invariant culture, which also takes forms like "10/15/2026 3:18 PM";
/// this reads the ISO forms only (see `parse_utc_millis`), which is what the database holds.
pub fn iso_utc(time: Option<&str>) -> Option<String> {
    let time = time.filter(|t| !t.trim().is_empty())?;
    let millis = parse_utc_millis(time)?;
    let (year, month, day) = civil_from_days(millis.div_euclid(86_400_000));
    let of_day = millis.rem_euclid(86_400_000);
    Some(format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}.{:03}Z",
        of_day / 3_600_000,
        of_day / 60_000 % 60,
        of_day / 1000 % 60,
        of_day % 1000
    ))
}

/// `Retry-After` as a date ("Wed, 21 Oct 2015 07:28:00 GMT"): seconds since 1970.
fn parse_http_date(text: &str) -> Option<i64> {
    let mut parts = text.split_whitespace();
    let _weekday = parts.next()?;
    let day: i64 = parts.next()?.parse().ok()?;
    let month = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"]
        .iter()
        .position(|m| parts.clone().next().is_some_and(|p| p.eq_ignore_ascii_case(m)))? as i64
        + 1;
    parts.next();
    let year: i64 = parts.next()?.parse().ok()?;
    let mut clock = parts.next()?.split(':');
    let (h, m, s): (i64, i64, i64) = (clock.next()?.parse().ok()?, clock.next()?.parse().ok()?, clock.next()?.parse().ok()?);
    Some(days_from_civil(year, month, day) * 86400 + h * 3600 + m * 60 + s)
}

impl PitCrewApiClient {
    /// How many telemetry rows go in one request.
    ///
    /// The limit is not the database but the body: nginx on the Pi allows 10 MB. Unpacked a record is ~3.7 kB, so
    /// 5000 records are ~18 MB and that gave a 413 - which is why this was once put back to 500.
    ///
    /// With gzip about 1.4 MB of 2000 records goes over the line. That is four times fewer requests than five
    /// hundred, with a wide margin to the limit, also when the compression disappoints once. If this is raised,
    /// reckon with the size sent and not the unpacked one.
    pub const TELEMETRY_BATCH_SIZE: usize = 2000;

    /// The app sends at most this many corner passes in one request (the server takes 2000).
    pub const CORNER_BATCH_SIZE: usize = 500;

    /// The error of a session upload the server refuses because the driver deleted that session.
    pub const SESSION_DELETED: &'static str = "SESSION_DELETED";

    // ── Sessions ──

    /// Create a new race session on the server. The C#'s long list of optional arguments is the session row here:
    /// what a caller leaves at its default is sent as that default (a zero, or left out when it is a name that is
    /// `None`). `client_session_id` is separate, because the row's is never `None`.
    pub fn create_session(&self, s: &SyncSession, client_session_id: Option<&str>, cancel: Cancel) -> SessionResult {
        let failed = |error: String| SessionResult { success: false, session_id: 0, error: Some(error) };
        if !self.is_logged_in() {
            return failed(self.text("ui.api.not_logged_in", &[]));
        }
        let json = Obj::new()
            .put("track", &s.track)
            .put("car", &s.car)
            .put("session_type", &s.session_type)
            .put_some("game_name", &s.game_name)
            .put_some("track_variation", &s.track_variation)
            .put_some("car_class", &s.car_class)
            .put("track_length", &s.track_length)
            .put("setup_brake_bias", &s.setup_brake_bias)
            .put("setup_tyre_pressure_fl", &s.setup_tyre_pressure_fl)
            .put("setup_tyre_pressure_fr", &s.setup_tyre_pressure_fr)
            .put("setup_tyre_pressure_rl", &s.setup_tyre_pressure_rl)
            .put("setup_tyre_pressure_rr", &s.setup_tyre_pressure_rr)
            .put("setup_anti_lock", &s.setup_anti_lock)
            .put("setup_traction_control", &s.setup_traction_control)
            .put("setup_wing_front", &s.setup_wing_front)
            .put("setup_wing_rear", &s.setup_wing_rear)
            .put("setup_fuel_capacity", &s.setup_fuel_capacity)
            .put("setup_fuel_start", &s.setup_fuel_start)
            .put_some("setup_tyre_compound_fl", &s.setup_tyre_compound_fl)
            .put_some("setup_tyre_compound_fr", &s.setup_tyre_compound_fr)
            .put_some("setup_tyre_compound_rl", &s.setup_tyre_compound_rl)
            .put_some("setup_tyre_compound_rr", &s.setup_tyre_compound_rr)
            .put("setup_ride_height_fl", &s.setup_ride_height_fl)
            .put("setup_ride_height_fr", &s.setup_ride_height_fr)
            .put("setup_ride_height_rl", &s.setup_ride_height_rl)
            .put("setup_ride_height_rr", &s.setup_ride_height_rr)
            .put("setup_ers_mode", &s.setup_ers_mode)
            .put("setup_max_rpm", &s.setup_max_rpm)
            .put("setup_num_gears", &s.setup_num_gears)
            .put("weather_ambient_temp", &s.weather_ambient_temp)
            .put("weather_track_temp", &s.weather_track_temp)
            .put("weather_rain_density", &s.weather_rain_density)
            .put("weather_wind_speed", &s.weather_wind_speed)
            .put("weather_avg_rain", &s.weather_avg_rain)
            .put("weather_max_rain", &s.weather_max_rain)
            .put("weather_avg_ambient_temp", &s.weather_avg_ambient_temp)
            .put("weather_min_ambient_temp", &s.weather_min_ambient_temp)
            .put("weather_max_ambient_temp", &s.weather_max_ambient_temp)
            .put("weather_avg_track_temp", &s.weather_avg_track_temp)
            .put("weather_avg_wind_speed", &s.weather_avg_wind_speed)
            // When it was driven (the local session's times); the server otherwise only knows when it arrived
            .put_some("started_at", &iso_utc(Some(&s.started_at)))
            .put_some("ended_at", &iso_utc(s.ended_at.as_deref()))
            .put_some("client_session_id", &client_session_id)
            .finish();

        let reply = match self.post_json(&format!("{}/api/sessions", self.base_url()), &json) {
            Ok(reply) => reply,
            Err(message) => return failed(message),
        };
        if host::is_cancelled(cancel) {
            return failed(CANCELLED_MESSAGE.to_string());
        }
        let response_json = reply.text();
        if reply.ok() {
            return match self.safe_deserialize::<SessionResponse>(&response_json) {
                Ok(Some(result)) => SessionResult { success: true, session_id: result.session_id, error: None },
                Ok(None) => failed(self.text("ui.api.parse_session_failed", &[])),
                Err(parse_err) => failed(parse_err),
            };
        }
        if reply.status == 401 {
            return failed("TOKEN_EXPIRED".to_string());
        }
        // The driver deleted this session on the server (the website): it is not uploaded again (SessionDeletion)
        if reply.status == 410 {
            return failed(Self::SESSION_DELETED.to_string());
        }
        let (error, parse_err) = self.error_of(&response_json);
        failed(error.or(parse_err).unwrap_or_else(|| self.text("ui.api.create_session_failed", &[])))
    }

    // ── Telemetry ──

    /// Send a single telemetry data point.
    pub fn send_telemetry(&self, session_id: i32, telemetry: &mut TelemetryPayload) -> bool {
        if !self.is_logged_in() {
            return false;
        }
        telemetry.session_id = session_id;
        let Ok(json) = wire::to_json(telemetry) else { return false };
        self.post_json(&format!("{}/api/telemetry", self.base_url()), &json).is_ok_and(|r| r.ok())
    }

    /// Send batch telemetry data.
    pub fn send_telemetry_batch(&self, session_id: i32, data: &[TelemetryPayload], cancel: Cancel) -> Result<bool, Cancelled> {
        if !self.is_logged_in() || data.is_empty() {
            self.sync_file_log(&format!(
                "SendTelemetryBatch SKIP: IsLoggedIn={}, data.Count={}",
                if self.is_logged_in() { "True" } else { "False" },
                data.len()
            ));
            return Ok(false);
        }
        // Callers without local frame IDs retain a content-derived key. The recording sync uses a persisted
        // ID-bound snapshot.
        let rows = wire::to_json(data).unwrap_or_else(|_| "[]".to_string());
        let body = Obj::new().put("session_id", &session_id).put_raw("data", &rows).finish();
        let key = sha256_hex(body.as_bytes());
        let json = Obj::new().put("session_id", &session_id).put_raw("data", &rows).put("client_batch_id", &key).finish();
        self.send_telemetry_json(&json, data.len(), cancel, session_id)
    }

    /// A batch of rows of the local database made ready: in the order of their ids, under a key made of the
    /// session and those ids. `Err` is the C#'s ArgumentException.
    pub fn prepare_telemetry_batch(&self, server_id: i32, data: &[SyncTelemetry]) -> Result<TelemetryUploadBatch, String> {
        let mut rows: Vec<&SyncTelemetry> = data.iter().collect();
        rows.sort_by_key(|x| x.local_id);
        let ids: Vec<i32> = rows.iter().map(|x| x.local_id).collect();
        let distinct: std::collections::HashSet<i32> = ids.iter().copied().collect();
        if ids.is_empty() || ids.iter().any(|x| *x <= 0) || distinct.len() != ids.len() {
            return Err("A telemetry batch needs distinct persisted frame IDs".to_string());
        }
        let identity = format!("{server_id}:{}", ids.iter().map(i32::to_string).collect::<Vec<_>>().join(","));
        let key = sha256_hex(identity.as_bytes());
        let payload: Vec<TelemetryPayload> = rows.iter().map(|x| TelemetryPayload::from_row(server_id, x)).collect();
        let json = Obj::new()
            .put("session_id", &server_id)
            .put("data", &payload)
            .put("client_batch_id", &key)
            .finish();
        Ok(TelemetryUploadBatch { server_id, key, row_ids: ids, json })
    }

    pub fn send_prepared_telemetry_batch(&self, batch: &TelemetryUploadBatch, cancel: Cancel) -> Result<bool, Cancelled> {
        self.send_telemetry_json(&batch.json, batch.row_ids.len(), cancel, batch.server_id)
    }

    /// The rows of a session as one batch. `Err(Err(..))` is the C#'s ArgumentException of
    /// [`Self::prepare_telemetry_batch`], `Err(Ok(Cancelled))` its cancellation.
    pub fn send_sync_telemetry_batch(
        &self, session_id: i32, sync_data: &[SyncTelemetry], cancel: Cancel,
    ) -> Result<bool, Result<Cancelled, String>> {
        let batch = self.prepare_telemetry_batch(session_id, sync_data).map_err(Err)?;
        self.send_prepared_telemetry_batch(&batch, cancel).map_err(Ok)
    }

    pub fn complete_session_upload(&self, session_id: i32, cancel: Cancel) -> Result<bool, Cancelled> {
        if !self.is_logged_in() {
            return Ok(false);
        }
        check(cancel)?;
        match self.post_json(&format!("{}/api/sync/session/{session_id}/complete", self.base_url()), "{}") {
            Ok(reply) => {
                check(cancel)?;
                // Older servers have no completion endpoint; their upload and analysis contract remains supported.
                Ok(reply.ok() || reply.status == 404)
            }
            Err(_) => {
                self.sync_file_log("Completion failed: HttpRequestException");
                Ok(false)
            }
        }
    }

    fn send_telemetry_json(&self, json: &str, count: usize, cancel: Cancel, server_session_id: i32) -> Result<bool, Cancelled> {
        if !self.is_logged_in() || count == 0 {
            return Ok(false);
        }
        let packed = wire::gzip(json.as_bytes());
        self.sync_file_log(&format!("POST telemetry/batch: {count} records, {}KB gzip", packed.len() / 1024));
        check(cancel)?;
        let reply = match self.send("POST", &format!("{}/api/telemetry/batch", self.base_url()), Body::GzipJson(&packed)) {
            Ok(reply) => reply,
            Err(message) => {
                self.sync_file_log(&format!("BATCH EXCEPTION: HttpRequestException: {message}"));
                return Ok(false);
            }
        };
        check(cancel)?;
        let body = reply.text();
        if !reply.ok() {
            self.sync_file_log(&format!("BATCH FAILED: HTTP {}", reply.status));
            self.note_gone(reply.status, &body, server_session_id);
            return Ok(false);
        }
        let acknowledged = (|| -> Result<Option<i32>, Thrown> {
            let acknowledgement: Value = serde_json::from_str(&body).map_err(|_| Thrown)?;
            match host::try_prop(&acknowledgement, "count")? {
                Some(count) => Ok(Some(host::int32(count)?)),
                None => Ok(None),
            }
        })();
        match acknowledged {
            Ok(Some(acknowledged)) if acknowledged as i64 != count as i64 => {
                self.sync_file_log("BATCH FAILED: server count differs from the submitted batch");
                Ok(false)
            }
            Ok(_) => Ok(true),
            Err(Thrown) => {
                self.sync_file_log("BATCH EXCEPTION: JsonException: the acknowledgement could not be read");
                Ok(false)
            }
        }
    }

    /// Send debug log frames to the server for remote diagnostics. The frames are written as they serialize (the
    /// C# writes its `DebugFrame` in snake_case and leaves a null out).
    pub fn send_debug_batch<F: Serialize>(&self, session_key: &str, frames: &[F]) -> bool {
        if !self.is_logged_in() || frames.is_empty() {
            return false;
        }
        let json = Obj::new().put("session_key", session_key).put("frames", frames).finish();
        self.post_json(&format!("{}/api/debug/upload", self.base_url()), &json).is_ok_and(|r| r.ok())
    }

    /// Sends a bug report to the server. Never panics: every outcome comes back as a result, so the window can
    /// explain what is the matter (and offer the report as a file) instead of crashing on a report about a crash.
    pub fn submit_bug_report(&self, payload: &BugReportPayload, cancel: Cancel) -> BugReportSendResult {
        let Some(auth) = self.capability_auth() else {
            return BugReportSendResult::failed(BugReportSendError::NotLoggedIn, 0);
        };
        self.submit_bug_report_as(&auth, payload, cancel)
    }

    /// Keep a report and its optional screenshot with the login that approved sending it.
    pub fn submit_bug_report_as(
        &self, auth: &super::SetupCapabilityAuth, payload: &BugReportPayload, cancel: Cancel,
    ) -> BugReportSendResult {
        let abandoned = || host::is_cancelled(cancel)
            || self.capability_auth().as_deref().is_none_or(|current| !std::ptr::eq(current, auth))
            || self.base_url().trim_end_matches('/') != auth.base_url;
        if abandoned() {
            return BugReportSendResult::failed(BugReportSendError::Cancelled, 0);
        }
        let json = wire::to_json(payload).unwrap_or_else(|_| "{}".to_string());
        let packed = wire::gzip(json.as_bytes());
        self.sync_file_log(&format!(
            "POST bug-reports: {}KB -> {}KB gzip, logs={}, screenshot={}",
            json.encode_utf16().count() / 1024,
            packed.len() / 1024,
            payload.logs.len(),
            if payload.screenshot_jpeg.is_some() { "True" } else { "False" }
        ));
        if abandoned() {
            return BugReportSendResult::failed(BugReportSendError::Cancelled, 0);
        }
        let url = format!("{}/api/bug-reports", auth.base_url);
        let reply = match self.send_as(Some(&auth.token), "POST", &url, &[], Body::GzipJson(&packed), None) {
            Ok(reply) => reply,
            // The client's own timeout is a network problem too, and must not look like the user pressing Cancel
            // (the window hides the status for that).
            Err(message) => {
                self.sync_file_log(&format!("BUG REPORT EXCEPTION: HttpRequestException: {message}"));
                return BugReportSendResult::failed(BugReportSendError::Network, 0);
            }
        };
        if host::is_cancelled(cancel) {
            return BugReportSendResult::failed(BugReportSendError::Cancelled, 0);
        }
        let status = reply.status as i32;
        if reply.ok() {
            let reference = self.safe_deserialize::<BugReportReply>(&reply.text()).ok().flatten().and_then(|r| r.reference);
            self.sync_file_log(&format!("BUG REPORT OK: HTTP {status} {}", reference.as_deref().unwrap_or("")));
            return BugReportSendResult::ok(reference.unwrap_or_default(), status);
        }
        self.sync_file_log(&format!("BUG REPORT FAILED: HTTP {status}"));
        let error = match status {
            401 => BugReportSendError::NotLoggedIn,
            // A server that does not know the route yet (not updated yet).
            404 | 405 => BugReportSendError::NotSupported,
            429 => BugReportSendError::RateLimited,
            413 => BugReportSendError::TooLarge,
            _ => BugReportSendError::Server,
        };
        BugReportSendResult::failed(error, status)
    }

    // ── Sync ──

    /// Sync a session to the server - creates the session and uploads all telemetry.
    pub fn sync_session(
        &self, session: &SyncSession, telemetry: &[SyncTelemetry], lap_times: &[SyncLapTime], cancel: Cancel,
    ) -> Result<SyncResult, Cancelled> {
        let failed = |error: Option<String>| SyncResult { success: false, error, ..Default::default() };
        if !self.is_logged_in() {
            return Ok(failed(Some(self.text("ui.api.not_logged_in", &[]))));
        }

        // 1. Create session on server (with all metadata)
        let session_result = self.create_session(session, Some(&session.client_session_id), cancel);
        check(cancel)?;
        if !session_result.success {
            return Ok(failed(session_result.error));
        }

        let server_session_id = session_result.session_id;
        let mut telemetry_synced = 0;
        let mut lap_times_synced = 0;

        // 2. Frames before laps: the server can only judge a lap once its samples have arrived.
        for batch in telemetry.chunks(Self::TELEMETRY_BATCH_SIZE) {
            check(cancel)?;
            let sent = match self.send_sync_telemetry_batch(server_session_id, batch, cancel) {
                Ok(sent) => sent,
                Err(Ok(Cancelled)) => return Err(Cancelled),
                Err(Err(message)) => return Ok(failed(Some(message))),
            };
            if !sent {
                return Ok(SyncResult {
                    success: false,
                    server_session_id,
                    error: Some("Telemetry upload interrupted".to_string()),
                    ..Default::default()
                });
            }
            check(cancel)?;
            telemetry_synced += batch.len() as i32;
        }

        // 3. Upload lap times
        let mut synced_lap_ids = Vec::new();
        for lap in lap_times {
            check(cancel)?;
            let sent = self.send_lap_time(server_session_id, lap);
            check(cancel)?;
            if sent {
                lap_times_synced += 1;
                synced_lap_ids.push(lap.local_id);
            }
        }

        Ok(SyncResult { success: true, server_session_id, telemetry_synced, lap_times_synced, synced_lap_ids, error: None })
    }

    /// Send a lap time to the server.
    pub fn send_lap_time(&self, session_id: i32, lap: &SyncLapTime) -> bool {
        if !self.is_logged_in() {
            return false;
        }
        let json = Obj::new()
            .put("session_id", &session_id)
            .put("lap_number", &lap.lap_number)
            .put("lap_time", &lap.lap_time)
            .put_some("sector1", &lap.sector1)
            .put_some("sector2", &lap.sector2)
            .put_some("sector3", &lap.sector3)
            .put("valid", &lap.valid)
            .finish();
        match self.post_json(&format!("{}/api/laptimes", self.base_url()), &json) {
            Ok(reply) => {
                if !reply.ok() {
                    self.note_gone(reply.status, &reply.text(), session_id);
                }
                reply.ok()
            }
            Err(_) => false,
        }
    }

    // All sync GETs share a request budget. A large history otherwise exceeds the server's 200/minute per-route
    // limit before its small lap summaries have finished. Keep uploads independent of this budget.
    fn get_sync_page(&self, url: &str, cancel: Cancel) -> Result<Result<Reply, String>, Cancelled> {
        let mut attempt = 0;
        loop {
            {
                check(cancel)?;
                let mut last = self.last_sync_read.lock().unwrap_or_else(|e| e.into_inner());
                if let Some(at) = *last {
                    let wait = Duration::from_millis(350).saturating_sub(at.elapsed());
                    if !wait.is_zero() {
                        host::sleep(wait, cancel)?;
                    }
                }
                *last = Some(Instant::now());
            }
            let reply = match self.get(url) {
                Ok(reply) => reply,
                Err(message) => return Ok(Err(message)),
            };
            if reply.status != 429 || attempt >= 2 {
                return Ok(Ok(reply));
            }
            // Retry-After in seconds, or as a date; without one (or one that does not read): 65 s
            let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0.0, |d| d.as_secs_f64());
            let delay = match reply.retry_after.as_deref().map(str::trim) {
                Some(text) if !text.is_empty() && text.bytes().all(|b| b.is_ascii_digit()) => text.parse::<f64>().unwrap_or(65.0),
                Some(text) => parse_http_date(text).map_or(65.0, |date| date as f64 - now),
                None => 65.0,
            };
            if delay > 0.0 {
                host::sleep(Duration::from_secs_f64(delay), cancel)?;
            }
            check(cancel)?;
            attempt += 1;
        }
    }

    /// The common end of the three pulls: no answer, a cancellation and a refusal are all "nothing".
    fn pull(&self, what: &str, url: &str, cancel: Cancel, refused: impl Fn(&Reply) -> String) -> Option<Value> {
        let reply = match self.get_sync_page(url, cancel).and_then(|reply| check(cancel).map(|()| reply)) {
            Ok(Ok(reply)) => reply,
            Ok(Err(message)) => {
                self.sync_file_log(&format!("{what} EXCEPTION: {message}"));
                return None;
            }
            Err(Cancelled) => {
                self.sync_file_log(&format!("{what} EXCEPTION: {CANCELLED_MESSAGE}"));
                return None;
            }
        };
        if !reply.ok() {
            self.sync_file_log(&refused(&reply));
            return None;
        }
        match reply.json() {
            Ok(json) => Some(json),
            Err(Thrown) => {
                self.sync_file_log(&format!("{what} EXCEPTION: the answer is no JSON"));
                None
            }
        }
    }

    /// Pull all sessions from the server for this user.
    pub fn pull_sessions(&self, cancel: Cancel) -> Option<Value> {
        self.pull("PullSessions", &format!("{}/api/sync/sessions", self.base_url()), cancel, |reply| {
            let body = reply.text();
            let units: Vec<u16> = body.encode_utf16().collect();
            let shown = if units.len() > 200 { String::from_utf16_lossy(&units[..200]) } else { body };
            format!("PullSessions FAILED: HTTP {} — {shown}", reply.status)
        })
    }

    /// Pull paginated telemetry data for a server session (the C#'s defaults: offset 0, limit 200, no cursor).
    pub fn pull_telemetry(&self, server_session_id: i32, offset: i32, limit: i32, cancel: Cancel, after_id: Option<i64>) -> Option<Value> {
        let cursor = after_id.map(|id| format!("&after_id={id}")).unwrap_or_default();
        let url = format!("{}/api/sync/session/{server_session_id}/telemetry?offset={offset}&limit={limit}{cursor}", self.base_url());
        self.pull("PullTelemetry", &url, cancel, |reply| {
            format!("PullTelemetry FAILED: HTTP {} session={server_session_id} offset={offset}", reply.status)
        })
    }

    /// Pull all lap times for a server session.
    pub fn pull_lap_times(&self, server_session_id: i32, cancel: Cancel) -> Option<Value> {
        let url = format!("{}/api/sync/session/{server_session_id}/laps", self.base_url());
        self.pull("PullLaps", &url, cancel, |reply| format!("PullLaps FAILED: HTTP {} session={server_session_id}", reply.status))
    }

    // ── Corner passes ──

    /// Upload corner passes with screenshots to the server.
    /// Screenshots are loaded from disk by UUID and sent as base64 JPEG.
    pub fn sync_corner_passes(&self, session_id: i32, passes: &[CornerPassData], screenshots: &dyn ScreenshotLoader) -> bool {
        // Load JPEG files from disk and encode as base64 for the server
        let shot = |id: &Option<String>| -> Option<String> {
            id.as_deref().map(|id| base64_encode(&screenshots.load_screenshot_bytes(id).unwrap_or_default()))
        };
        let corner_data: Vec<String> = passes
            .iter()
            .map(|pass| {
                Obj::new()
                    .put("lap_number", &pass.lap_number)
                    .put("corner_number", &pass.corner_number)
                    .put("entry_time", &pass.entry_time)
                    .put("apex_time", &pass.apex_time)
                    .put("exit_time", &pass.exit_time)
                    .put("brake_point_distance", &pass.brake_point_distance)
                    .put("max_brake_pressure", &pass.max_brake_pressure)
                    .put("entry_speed", &pass.entry_speed)
                    .put("apex_speed", &pass.apex_speed)
                    .put("exit_speed", &pass.exit_speed)
                    .put("min_speed", &pass.min_speed)
                    .put("trail_braking", &pass.trail_braking)
                    .put("throttle_on_apex", &pass.throttle_on_apex)
                    .put("max_steering", &pass.max_steering)
                    .put("coasting_duration", &pass.coasting_duration)
                    .put("screenshot_brake", &shot(&pass.screenshot_brake_id))
                    .put("screenshot_turnin", &shot(&pass.screenshot_turn_in_id))
                    .put("screenshot_throttle", &shot(&pass.screenshot_throttle_id))
                    .put("screenshot_exit", &shot(&pass.screenshot_exit_id))
                    .finish()
            })
            .collect();
        let payload = Obj::new().put("session_id", &session_id).put_raw("data", &host::raw_array(&corner_data)).finish();
        self.post_json(&format!("{}/api/telemetry/corner-batch", self.base_url()), &payload).is_ok_and(|r| r.ok())
    }

    /// A batch of corner passes of a session on the server (/api/telemetry/corner-batch). Refused: the server will
    /// never take them (the session is gone from the server, the request is bad), so they need not be sent again;
    /// Failed: try later (no connection, the server busy). Sending a pass twice replaces it on the server.
    /// Screenshots are not sent: they are off since October 2026.
    pub fn send_corner_passes(&self, server_session_id: i32, passes: &[CornerPassData]) -> CornerUpload {
        let data: Vec<String> = passes
            .iter()
            .map(|p| {
                Obj::new()
                    .put("lap_number", &p.lap_number)
                    .put("corner_number", &p.corner_number)
                    .put("entry_time", &p.entry_time)
                    .put("apex_time", &p.apex_time)
                    .put("exit_time", &p.exit_time)
                    .put("brake_point_distance", &p.brake_point_distance)
                    .put("max_brake_pressure", &p.max_brake_pressure)
                    .put("entry_speed", &p.entry_speed)
                    .put("apex_speed", &p.apex_speed)
                    .put("exit_speed", &p.exit_speed)
                    .put("min_speed", &p.min_speed)
                    .put("trail_braking", &p.trail_braking)
                    .put("throttle_on_apex", &p.throttle_on_apex)
                    .put("max_steering", &p.max_steering)
                    .put("entry_gear", &p.entry_gear)
                    .put("apex_gear", &p.apex_gear)
                    .put("exit_gear", &p.exit_gear)
                    .finish()
            })
            .collect();
        let payload = Obj::new().put("session_id", &server_session_id).put_raw("data", &host::raw_array(&data)).finish();
        match self.post_json(&format!("{}/api/telemetry/corner-batch", self.base_url()), &payload) {
            Ok(reply) if reply.ok() => CornerUpload::Sent,
            Ok(reply) if matches!(reply.status, 400 | 404 | 413) => CornerUpload::Refused,
            _ => CornerUpload::Failed,
        }
    }

    // ── Deleted sessions (SessionDeletion.cs) ──

    /// The server answered "session not found" for this session while its frames or laps were being uploaded: the
    /// driver deleted it (on the website) halfway through the upload. The sync then keeps it on this PC only
    /// (the store's ForgetServerCopy) instead of retrying every round.
    pub fn was_deleted_on_server(&self, server_session_id: i32) -> bool {
        server_session_id > 0 && self.gone_sessions.lock().unwrap_or_else(|e| e.into_inner()).contains(&server_session_id)
    }

    /// A 404 with the route's own JSON error is the session gone; a plain 404 page (no route) or any other failure
    /// is not.
    fn note_gone(&self, status: u16, body: &str, server_session_id: i32) {
        if status == 404 && server_session_id > 0 && self.error_of(body).0.is_some_and(|e| !e.is_empty()) {
            self.gone_sessions.lock().unwrap_or_else(|e| e.into_inner()).insert(server_session_id);
        }
    }

    /// Delete one of the driver's own sessions on the server: 200 (OK), 404 (not theirs, or already gone), or
    /// another status; 501 for a server without session deletion and 503 when it could not be reached.
    pub fn delete_session(&self, server_session_id: i32, cancel: Cancel) -> Result<(u16, Option<String>), Cancelled> {
        check(cancel)?;
        let reply = match self.send("DELETE", &format!("{}/api/sessions/{server_session_id}", self.base_url()), Body::None) {
            Ok(reply) => reply,
            Err(message) => return Ok((503, Some(message))),
        };
        if reply.ok() {
            return Ok((200, None));
        }
        check(cancel)?;
        let error = self.error_of(&reply.text()).0;
        // A 404 without the route's JSON is a server without session deletion (before it was deployed): not
        // "already gone", or this PC would drop its copy while the server keeps its own and sends it back with the
        // next download
        if reply.status == 404 && error.as_deref().unwrap_or("").is_empty() {
            return Ok((501, Some("server".to_string())));
        }
        Ok((reply.status, error))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn iso_utc_reads_what_the_database_writes() {
        assert_eq!(iso_utc(Some("2026-10-15T15:18:49.6930000Z")).as_deref(), Some("2026-10-15T15:18:49.693Z"));
        assert_eq!(iso_utc(Some("2026-10-15T15:18:49.6939999Z")).as_deref(), Some("2026-10-15T15:18:49.693Z"));
        assert_eq!(iso_utc(Some("2026-10-15 15:18:49")).as_deref(), Some("2026-10-15T15:18:49.000Z"));
        assert_eq!(iso_utc(Some("2026-10-15T15:18")).as_deref(), Some("2026-10-15T15:18:00.000Z"));
        assert_eq!(iso_utc(Some("2026-10-15")).as_deref(), Some("2026-10-15T00:00:00.000Z"));
        assert_eq!(iso_utc(Some("2026-10-15T01:18:49.5+02:00")).as_deref(), Some("2026-10-14T23:18:49.500Z"));
        assert_eq!(iso_utc(Some("2024-02-29T23:59:59-01:00")).as_deref(), Some("2024-03-01T00:59:59.000Z"));
        for bad in ["", "   ", "yesterday", "2026-13-01", "2026-02-30", "2026-10-15T25:00:00", "2026-10-15T10:00:00."] {
            assert_eq!(iso_utc(Some(bad)), None, "{bad}");
        }
        assert_eq!(iso_utc(None), None);
    }

    #[test]
    fn http_dates() {
        assert_eq!(parse_http_date("Wed, 21 Oct 2015 07:28:00 GMT"), Some(1_445_412_480));
        assert_eq!(parse_http_date("soon"), None);
        assert_eq!(civil_from_days(days_from_civil(2026, 12, 1)), (2026, 12, 1));
    }

    #[test]
    fn a_prepared_batch_is_ordered_and_keyed_by_its_rows() {
        let client = PitCrewApiClient::new();
        let row = |id: i32| SyncTelemetry { local_id: id, timestamp: format!("t{id}"), ..Default::default() };
        let batch = client.prepare_telemetry_batch(41, &[row(9), row(3), row(5)]).unwrap();
        assert_eq!(batch.row_ids, vec![3, 5, 9]);
        assert_eq!(batch.key, sha256_hex(b"41:3,5,9"));
        assert!(batch.json.starts_with("{\"session_id\":41,\"data\":[{\"session_id\":41,\"timestamp\":\"t3\",\"lap\":0,"));
        assert!(batch.json.ends_with(&format!(",\"client_batch_id\":\"{}\"}}", batch.key)));
        // tyres_out is left out when the game does not give it; every other field of a row is sent
        assert!(!batch.json.contains("tyres_out") && batch.json.contains("\"num_sectors\":0"));
        assert!(client.prepare_telemetry_batch(41, &[]).is_err());
        assert!(client.prepare_telemetry_batch(41, &[row(0)]).is_err());
        assert!(client.prepare_telemetry_batch(41, &[row(2), row(2)]).is_err());
    }
}
