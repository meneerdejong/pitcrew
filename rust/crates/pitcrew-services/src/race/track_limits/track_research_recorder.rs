//! Port of `TrackLimits/TrackResearchRecorder.cs`.
//!
//! The Rust frame has no time stamp of its own (`TelemetryData.Timestamp`): the caller gives it with the frame.

use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::mpsc::{sync_channel, Receiver, SyncSender};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use serde::Serialize;

use pitcrew_core::championship::json;
use pitcrew_core::models::{TelemetryData, TrackLimitTelemetryCodec};

use crate::storage::dotnet::new_guid_n;
use crate::storage::DateTime;

/// At 20 Hz, at most six hours of observations.
const MAX_ROWS: i32 = 432_000;

/// A `DateTime` as `System.Text.Json` writes it: the fraction without its trailing zeros.
fn json_time(at: &DateTime) -> String {
    let text = at.to_o();
    let (body, zone) = match text.strip_suffix('Z') {
        Some(body) => (body, "Z"),
        None => (text.as_str(), ""),
    };
    let body = match body.split_once('.') {
        Some((whole, fraction)) => {
            let fraction = fraction.trim_end_matches('0');
            if fraction.is_empty() {
                whole.to_string()
            } else {
                format!("{whole}.{fraction}")
            }
        }
        None => body.to_string(),
    };
    format!("{body}{zone}")
}

#[derive(Serialize)]
struct Header {
    kind: &'static str,
    schema: i32,
    utc: String,
    target_hz: i32,
    max_rows: i32,
    local_only: bool,
    note: &'static str,
}

#[derive(Serialize)]
struct Footer {
    kind: &'static str,
    attempted: i32,
    dropped: i64,
    elapsed_seconds: f64,
}

#[derive(Serialize)]
struct Frame<'a> {
    kind: &'static str,
    utc: String,
    elapsed_seconds: f64,
    game: &'a str,
    connected: bool,
    replay: bool,
    geometry_status: Option<&'a str>,
    source_time: Option<String>,
    sequence: Option<u32>,
    version: Option<u32>,
    state: Option<String>,
    session: Option<String>,
    viewing_other_car: Option<bool>,
    track: Option<&'a str>,
    layout: Option<&'a str>,
    car: Option<&'a str>,
    lap: Option<i32>,
    laps_completed: Option<i32>,
    lap_distance_m: Option<f32>,
    track_length_m: Option<f32>,
    lap_time_s: Option<f32>,
    speed_m_s: Option<f32>,
    world_position: Option<Vec<Option<f32>>>,
    orientation: Option<Vec<Option<f32>>>,
    tyres_out: Option<i32>,
    lap_validity_known: Option<bool>,
    lap_invalidated: Option<bool>,
    previous_lap_valid: Option<bool>,
    track_limit_warnings: Option<i32>,
    penalty: Option<String>,
    penalty_reason: Option<i32>,
}

fn finite(x: f32) -> Option<f32> {
    x.is_finite().then_some(x)
}

fn vector(a: &[f32; 3]) -> Vec<Option<f32>> {
    a.iter().map(|x| finite(*x)).collect()
}

/// A bounded, local-only research stream. Each row is an observation, not a legal-boundary verdict.
pub struct TrackResearchRecorder {
    rows: Option<SyncSender<String>>,
    clock: Instant,
    worker: Option<JoinHandle<()>>,
    dropped: Arc<AtomicI64>,
    attempted: Arc<Mutex<i32>>,
    stopped: bool,
    path: PathBuf,
    failures: Arc<Mutex<Vec<String>>>,
    /// Told when the recording fails or reaches its limit (the C# `Failed` event), on the caller's thread.
    pub failed: Option<Box<dyn FnMut(&str)>>,
}

impl TrackResearchRecorder {
    pub fn new(directory: &Path) -> std::io::Result<Self> {
        std::fs::create_dir_all(directory)?;
        let now = DateTime::utc_now();
        let stamp = now
            .to_seconds_text()
            .replace(['-', ':'], "")
            .replace('T', "-");
        let path = directory.join(format!("track-research-{stamp}-{}.jsonl", new_guid_n()));
        let file = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&path)?;
        let (rows, incoming) = sync_channel::<String>(1024);
        let clock = Instant::now();
        let dropped = Arc::new(AtomicI64::new(0));
        let attempted = Arc::new(Mutex::new(0));
        let failures = Arc::new(Mutex::new(Vec::new()));
        let worker = {
            let (dropped, attempted, failures) = (dropped.clone(), attempted.clone(), failures.clone());
            std::thread::spawn(move || {
                if let Err(e) = write_rows(file, incoming, clock, &dropped, &attempted) {
                    failures
                        .lock()
                        .unwrap_or_else(|p| p.into_inner())
                        .push(e.to_string());
                }
            })
        };
        let recorder = TrackResearchRecorder {
            rows: Some(rows),
            clock,
            worker: Some(worker),
            dropped,
            attempted,
            stopped: false,
            path,
            failures,
            failed: None,
        };
        recorder.enqueue(json::to_string(&Header {
            kind: "header",
            schema: 1,
            utc: json_time(&now),
            target_hz: 20,
            max_rows: MAX_ROWS,
            local_only: true,
            note: "Measurements and game verdicts are separate; missing fields are unknown.",
        }));
        Ok(recorder)
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    fn enqueue(&self, row: String) {
        let sent = self.rows.as_ref().is_some_and(|rows| rows.try_send(row).is_ok());
        if !sent {
            self.dropped.fetch_add(1, Ordering::SeqCst);
        }
    }

    fn tell_failures(&mut self) {
        let failures: Vec<String> =
            std::mem::take(&mut *self.failures.lock().unwrap_or_else(|p| p.into_inner()));
        if let Some(heard) = &mut self.failed {
            for failure in failures {
                heard(&failure);
            }
        }
    }

    /// One observation. `source_time`: when the reader made the frame (`TelemetryData.Timestamp`).
    pub fn record(
        &mut self,
        game: &str,
        t: Option<&TelemetryData>,
        source_time: Option<DateTime>,
        geometry_status: Option<&str>,
        replay: bool,
    ) {
        self.tell_failures();
        if self.stopped {
            return;
        }
        let attempted = {
            let mut attempted = self.attempted.lock().unwrap_or_else(|p| p.into_inner());
            *attempted += 1;
            *attempted
        };
        if attempted > MAX_ROWS {
            self.stop();
            if let Some(heard) = &mut self.failed {
                heard("Track research recording reached its six-hour sample limit.");
            }
            return;
        }
        let limits = t.and_then(|t| TrackLimitTelemetryCodec::serialize(t.track_limits.as_deref()));
        let known = t.is_some_and(|t| t.lap_validity_known == Some(true));
        let row = Frame {
            kind: "frame",
            utc: json_time(&DateTime::utc_now()),
            elapsed_seconds: self.clock.elapsed().as_secs_f64(),
            game,
            connected: t.is_some(),
            replay,
            geometry_status,
            source_time: t.and(source_time.as_ref().map(json_time)),
            sequence: t.map(|t| t.sequence_number),
            version: t.map(|t| t.version),
            state: t.map(|t| format!("{:?}", t.game_state)),
            session: t.map(|t| format!("{:?}", t.session_state)),
            viewing_other_car: t.map(|t| t.viewing_other_car),
            track: t.map(|t| t.track_name.as_str()),
            layout: t.map(|t| t.track_variation.as_str()),
            car: t.map(|t| t.car_name.as_str()),
            lap: t.map(|t| t.current_lap),
            laps_completed: t.map(|t| t.laps_completed),
            lap_distance_m: t.and_then(|t| finite(t.lap_distance)),
            track_length_m: t.and_then(|t| finite(t.track_length)),
            lap_time_s: t.and_then(|t| finite(t.current_lap_time)),
            speed_m_s: t.and_then(|t| finite(t.speed)),
            world_position: t.map(|t| vector(&t.world_position)),
            orientation: t.map(|t| vector(&t.orientation)),
            tyres_out: t.map(|t| t.tyres_out).filter(|n| (0..=4).contains(n)),
            lap_validity_known: t.and_then(|t| t.lap_validity_known),
            lap_invalidated: t.filter(|_| known).map(|t| t.lap_invalidated),
            previous_lap_valid: t.and_then(|t| t.previous_lap_valid),
            track_limit_warnings: t.map(|t| t.track_limit_warnings).filter(|n| *n >= 0),
            penalty: t.map(|t| format!("{:?}", t.open_penalty)),
            penalty_reason: t.map(|t| t.penalty_reason).filter(|n| *n >= 0),
        };
        // the track limits last, as the codec wrote them
        let mut text = json::to_string(&row);
        text.pop();
        text.push_str(",\"track_limits\":");
        text.push_str(limits.as_deref().unwrap_or("null"));
        text.push('}');
        self.enqueue(text);
    }

    pub fn stop(&mut self) {
        if self.stopped {
            return;
        }
        self.stopped = true;
        self.rows = None;
    }

    /// `Dispose`: stops, and waits up to five seconds for the file to be written.
    pub fn dispose(&mut self) {
        self.stop();
        if let Some(worker) = self.worker.take() {
            let until = Instant::now() + Duration::from_secs(5);
            while !worker.is_finished() && Instant::now() < until {
                std::thread::sleep(Duration::from_millis(5));
            }
            if worker.is_finished() {
                let _ = worker.join();
            } else if let Some(heard) = &mut self.failed {
                heard("Track research recording is still being written.");
            }
        }
        self.tell_failures();
    }
}

impl Drop for TrackResearchRecorder {
    fn drop(&mut self) {
        self.dispose();
    }
}

fn write_rows(
    file: std::fs::File,
    rows: Receiver<String>,
    clock: Instant,
    dropped: &AtomicI64,
    attempted: &Mutex<i32>,
) -> std::io::Result<()> {
    let mut writer = std::io::BufWriter::with_capacity(65536, file);
    let new_line = if cfg!(windows) { "\r\n" } else { "\n" };
    let mut last_flush = Instant::now();
    for row in rows {
        writer.write_all(row.as_bytes())?;
        writer.write_all(new_line.as_bytes())?;
        if last_flush.elapsed() >= Duration::from_secs(1) {
            writer.flush()?;
            last_flush = Instant::now();
        }
    }
    let footer = json::to_string(&Footer {
        kind: "footer",
        attempted: *attempted.lock().unwrap_or_else(|p| p.into_inner()),
        dropped: dropped.load(Ordering::SeqCst),
        elapsed_seconds: clock.elapsed().as_secs_f64(),
    });
    writer.write_all(footer.as_bytes())?;
    writer.write_all(new_line.as_bytes())?;
    writer.flush()
}
