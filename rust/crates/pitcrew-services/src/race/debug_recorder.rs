//! Port of `DebugRecorder.cs`.
//!
//! Differences: the wall clock is written in UTC (`...Z`), where the C# writes local time with its offset; the track
//! limits of a frame are written as the recording's own codec writes them; the upload has no timer of its own:
//! [`DebugRecorder::record_frame`] sends what is waiting once thirty seconds have gone by (and
//! [`DebugRecorder::flush_to_server`] can be called), on the caller's thread. The folder of a recording is the
//! caller's or the fallback folder: there is no "Documents" folder to ask for outside Windows.

use std::path::{Path, PathBuf};
use std::rc::Rc;

use serde::Serialize;

use pitcrew_core::championship::json;
use pitcrew_core::models::{TelemetryData, TrackLimitTelemetryCodec};

use crate::race::stand_ins::{DebugUploadApi, Localizer};
use crate::storage::DateTime;

/// Record at 2 Hz (every 500 ms) to keep files small.
const RECORD_INTERVAL_MS: f64 = 500.0;
/// Max frames before auto-flushing to disk (about 30 minutes at 2 Hz).
const MAX_FRAMES: usize = 3600;
/// Upload interval: send buffered frames to the server every 30 seconds.
const UPLOAD_INTERVAL_MS: f64 = 30_000.0;

/// JSON with its properties in the order they were written (the track limits of a frame, as their codec wrote them).
#[derive(Debug, Clone, PartialEq)]
pub enum OrderedJson {
    Null,
    Bool(bool),
    Int(i64),
    UInt(u64),
    Real(f64),
    Text(String),
    List(Vec<OrderedJson>),
    Object(Vec<(String, OrderedJson)>),
}

impl Serialize for OrderedJson {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        use serde::ser::{SerializeMap, SerializeSeq};
        match self {
            OrderedJson::Null => serializer.serialize_unit(),
            OrderedJson::Bool(b) => serializer.serialize_bool(*b),
            OrderedJson::Int(n) => serializer.serialize_i64(*n),
            OrderedJson::UInt(n) => serializer.serialize_u64(*n),
            OrderedJson::Real(x) => serializer.serialize_f64(*x),
            OrderedJson::Text(s) => serializer.serialize_str(s),
            OrderedJson::List(items) => {
                let mut seq = serializer.serialize_seq(Some(items.len()))?;
                for item in items {
                    seq.serialize_element(item)?;
                }
                seq.end()
            }
            OrderedJson::Object(entries) => {
                let mut map = serializer.serialize_map(Some(entries.len()))?;
                for (key, value) in entries {
                    map.serialize_entry(key, value)?;
                }
                map.end()
            }
        }
    }
}

impl<'de> serde::Deserialize<'de> for OrderedJson {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Reader;

        impl<'de> serde::de::Visitor<'de> for Reader {
            type Value = OrderedJson;

            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("JSON")
            }
            fn visit_unit<E>(self) -> Result<OrderedJson, E> {
                Ok(OrderedJson::Null)
            }
            fn visit_bool<E>(self, v: bool) -> Result<OrderedJson, E> {
                Ok(OrderedJson::Bool(v))
            }
            fn visit_i64<E>(self, v: i64) -> Result<OrderedJson, E> {
                Ok(OrderedJson::Int(v))
            }
            fn visit_u64<E>(self, v: u64) -> Result<OrderedJson, E> {
                Ok(OrderedJson::UInt(v))
            }
            fn visit_f64<E>(self, v: f64) -> Result<OrderedJson, E> {
                Ok(OrderedJson::Real(v))
            }
            fn visit_str<E>(self, v: &str) -> Result<OrderedJson, E> {
                Ok(OrderedJson::Text(v.to_string()))
            }
            fn visit_seq<A: serde::de::SeqAccess<'de>>(self, mut seq: A) -> Result<OrderedJson, A::Error> {
                let mut items = Vec::new();
                while let Some(item) = seq.next_element()? {
                    items.push(item);
                }
                Ok(OrderedJson::List(items))
            }
            fn visit_map<A: serde::de::MapAccess<'de>>(self, mut map: A) -> Result<OrderedJson, A::Error> {
                let mut entries = Vec::new();
                while let Some(entry) = map.next_entry()? {
                    entries.push(entry);
                }
                Ok(OrderedJson::Object(entries))
            }
        }

        deserializer.deserialize_any(Reader)
    }
}

/// Internal app state for diagnostics.
#[derive(Debug, Clone, PartialEq, Default, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct AppDiagnostics {
    pub current_session_id: i32,
    pub local_record_count: i32,
    pub shared_memory_connected: bool,
    pub tts_available: bool,
    pub tts_speaking: bool,
    pub db_initialized: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub db_path: Option<String>,
    pub db_size_bytes: i64,
    pub db_total_records: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub last_coach_message: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub last_error: Option<String>,
}

/// A single frame in the debug recording.
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "PascalCase")]
pub struct DebugFrame {
    pub lap_invalidated: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub lap_validity_known: Option<bool>,
    pub tyres_out: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub track_limits: Option<OrderedJson>,

    // Frame metadata: header, telemetry, event, footer, continuation
    pub frame_type: String,
    pub wall_clock: String,
    pub elapsed_seconds: f64,

    // Telemetry snapshot (None when the frame is not telemetry)
    #[serde(skip_serializing_if = "Option::is_none")]
    pub game_state: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub session_state: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub race_state: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub track_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub car_name: Option<String>,
    pub speed_kph: f32,
    #[serde(rename = "RPM")]
    pub rpm: f32,
    #[serde(rename = "MaxRPM")]
    pub max_rpm: f32,
    pub gear: i32,
    pub throttle: f32,
    pub brake: f32,
    pub steering: f32,
    pub laps_completed: i32,
    pub lap_distance: f32,
    pub current_lap_time: f32,
    pub last_lap_time: f32,
    pub best_lap_time: f32,
    pub position: i32,
    pub num_participants: i32,
    pub fuel_level: f32,
    pub fuel_capacity: f32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tyre_temp: Option<Vec<f32>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tyre_wear: Option<Vec<f32>>,
    pub is_racing: bool,
    pub version: u32,

    // App diagnostics (None when the frame is not telemetry)
    #[serde(skip_serializing_if = "Option::is_none")]
    pub diag: Option<AppDiagnostics>,

    // Event data (None when the frame is not an event)
    #[serde(skip_serializing_if = "Option::is_none")]
    pub diag_event_type: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub diag_message: Option<String>,
}

impl Default for DebugFrame {
    fn default() -> Self {
        DebugFrame {
            lap_invalidated: false,
            lap_validity_known: None,
            tyres_out: -1,
            track_limits: None,
            frame_type: "telemetry".to_string(),
            wall_clock: String::new(),
            elapsed_seconds: 0.0,
            game_state: None,
            session_state: None,
            race_state: None,
            track_name: None,
            car_name: None,
            speed_kph: 0.0,
            rpm: 0.0,
            max_rpm: 0.0,
            gear: 0,
            throttle: 0.0,
            brake: 0.0,
            steering: 0.0,
            laps_completed: 0,
            lap_distance: 0.0,
            current_lap_time: 0.0,
            last_lap_time: 0.0,
            best_lap_time: 0.0,
            position: 0,
            num_participants: 0,
            fuel_level: 0.0,
            fuel_capacity: 0.0,
            tyre_temp: None,
            tyre_wear: None,
            is_racing: false,
            version: 0,
            diag: None,
            diag_event_type: None,
            diag_message: None,
        }
    }
}

/// Records telemetry data and internal app state to a JSON debug file. Optionally uploads frames to the server for
/// remote diagnostics. Records at reduced rate (2 Hz instead of 20 Hz) to keep file sizes manageable. Recording
/// continues until manually stopped or the app closes.
pub struct DebugRecorder {
    frames: Vec<DebugFrame>,
    upload_buffer: Vec<DebugFrame>,
    api: Option<Rc<dyn DebugUploadApi>>,
    l: Rc<dyn Localizer>,
    is_recording: bool,
    output_path: Option<PathBuf>,
    session_key: Option<String>,
    last_record_time: Option<DateTime>,
    recording_start_time: DateTime,
    last_upload: DateTime,
    dropped_frames: i32,
    file_segment: i32,
    /// When true, debug frames are also uploaded to the server.
    pub upload_to_server: bool,
    pub on_status_message: Option<Box<dyn FnMut(&str)>>,
    /// Where a recording goes when no folder is given, or the folder given refuses it.
    pub fallback_directory: PathBuf,
    /// The clock (`DateTime.Now`); a test sets its own.
    pub now: Box<dyn Fn() -> DateTime>,
    /// The app's version for the header ("unknown" when not set).
    pub app_version: String,
}

fn file_name(path: &Path) -> String {
    path.file_name()
        .map(|name| name.to_string_lossy().into_owned())
        .unwrap_or_default()
}

impl DebugRecorder {
    pub fn new(
        api: Option<Rc<dyn DebugUploadApi>>,
        localizer: Rc<dyn Localizer>,
        fallback_directory: PathBuf,
    ) -> Self {
        DebugRecorder {
            frames: Vec::new(),
            upload_buffer: Vec::new(),
            api,
            l: localizer,
            is_recording: false,
            output_path: None,
            session_key: None,
            last_record_time: None,
            recording_start_time: DateTime::MIN_VALUE,
            last_upload: DateTime::MIN_VALUE,
            dropped_frames: 0,
            file_segment: 0,
            upload_to_server: false,
            on_status_message: None,
            fallback_directory,
            now: Box::new(DateTime::utc_now),
            app_version: "unknown".to_string(),
        }
    }

    pub fn is_recording(&self) -> bool {
        self.is_recording
    }

    pub fn output_path(&self) -> Option<&Path> {
        self.output_path.as_deref()
    }

    pub fn session_key(&self) -> Option<&str> {
        self.session_key.as_deref()
    }

    fn status(&mut self, key: &str, arg: String) {
        let message = self.l.get(key, &[arg]);
        if let Some(heard) = &mut self.on_status_message {
            heard(&message);
        }
    }

    fn uploading(&self) -> bool {
        self.upload_to_server && self.api.is_some()
    }

    fn elapsed(&self, now: &DateTime) -> f64 {
        now.seconds_since(&self.recording_start_time)
    }

    /// Start recording debug data to a file (and optionally to the server).
    pub fn start_recording(&mut self, output_directory: Option<&Path>) -> std::io::Result<()> {
        if self.is_recording {
            return Ok(());
        }

        let mut directory = output_directory
            .map(Path::to_path_buf)
            .unwrap_or_else(|| self.fallback_directory.clone());
        if std::fs::create_dir_all(&directory).is_err() {
            directory = self.fallback_directory.clone();
            std::fs::create_dir_all(&directory)?;
        }

        let now = (self.now)();
        let timestamp = now.to_seconds_text().replace('T', "_").replace(':', "-");
        let session_key = format!("debug_{timestamp}");
        let path = directory.join(format!("pitcrew_{session_key}.json"));
        self.session_key = Some(session_key);
        self.output_path = Some(path.clone());

        self.frames.clear();
        self.upload_buffer.clear();
        self.dropped_frames = 0;
        self.file_segment = 0;
        self.is_recording = true;
        self.recording_start_time = now;
        self.last_record_time = None;
        self.last_upload = now;

        // Add a header frame with system info
        let header = DebugFrame {
            frame_type: "header".to_string(),
            wall_clock: now.to_o(),
            diag_message: Some(format!(
                "PitCrew Debug Recording started | AppVersion: {} | OS: {} | CLR: {} | BaseDir: {}",
                self.app_version,
                std::env::consts::OS,
                "rust",
                std::env::current_exe()
                    .ok()
                    .and_then(|exe| exe.parent().map(|dir| dir.display().to_string()))
                    .unwrap_or_default()
            )),
            ..DebugFrame::default()
        };
        self.queue_upload(&header);
        self.frames.push(header);

        let key = if self.uploading() {
            "ui.debug.rec_upload"
        } else {
            "ui.debug.rec_local"
        };
        self.status(key, file_name(&path));
        Ok(())
    }

    /// Record a telemetry frame + internal state.
    pub fn record_frame(&mut self, telemetry: Option<&TelemetryData>, diag: AppDiagnostics) {
        if !self.is_recording {
            return;
        }

        // Throttle to 2 Hz
        let now = (self.now)();
        if self
            .last_record_time
            .is_some_and(|last| now.seconds_since(&last) * 1000.0 < RECORD_INTERVAL_MS)
        {
            self.dropped_frames += 1;
            return;
        }
        self.last_record_time = Some(now);

        let t = telemetry;
        let limits = t
            .and_then(|t| TrackLimitTelemetryCodec::serialize(t.track_limits.as_deref()))
            .filter(|text| TrackLimitTelemetryCodec::deserialize(Some(text)).is_some())
            .and_then(|text| serde_json::from_str(&text).ok());
        let frame = DebugFrame {
            frame_type: "telemetry".to_string(),
            wall_clock: now.to_o(),
            elapsed_seconds: self.elapsed(&now),

            // Telemetry snapshot
            game_state: t.map(|t| format!("{:?}", t.game_state)),
            session_state: t.map(|t| format!("{:?}", t.session_state)),
            race_state: t.map(|t| format!("{:?}", t.race_state)),
            track_name: t.map(|t| t.track_name.clone()),
            car_name: t.map(|t| t.car_name.clone()),
            speed_kph: t.map_or(0.0, |t| t.speed_kph()),
            rpm: t.map_or(0.0, |t| t.rpm),
            max_rpm: t.map_or(0.0, |t| t.max_rpm),
            gear: t.map_or(0, |t| t.gear),
            throttle: t.map_or(0.0, |t| t.throttle),
            brake: t.map_or(0.0, |t| t.brake),
            steering: t.map_or(0.0, |t| t.steering),
            laps_completed: t.map_or(0, |t| t.laps_completed),
            lap_distance: t.map_or(0.0, |t| t.lap_distance),
            current_lap_time: t.map_or(0.0, |t| t.current_lap_time),
            last_lap_time: t.map_or(0.0, |t| t.last_lap_time),
            best_lap_time: t.map_or(0.0, |t| t.best_lap_time),
            position: t.map_or(0, |t| t.position),
            num_participants: t.map_or(0, |t| t.num_participants),
            fuel_level: t.map_or(0.0, |t| t.fuel_level),
            fuel_capacity: t.map_or(0.0, |t| t.fuel_capacity),
            tyre_temp: t.map(|t| t.tyre_temp.to_vec()),
            tyre_wear: t.map(|t| t.tyre_wear.to_vec()),
            is_racing: t.is_some_and(|t| t.is_racing()),
            version: t.map_or(0, |t| t.version),
            lap_invalidated: t.is_some_and(|t| t.lap_invalidated),
            lap_validity_known: t.and_then(|t| t.lap_validity_known),
            tyres_out: t.map_or(-1, |t| t.tyres_out),
            track_limits: limits,

            // App diagnostics
            diag: Some(diag),
            ..DebugFrame::default()
        };

        self.queue_upload(&frame);
        self.frames.push(frame);

        // Auto-flush to disk when the buffer is full, but keep recording
        if self.frames.len() >= MAX_FRAMES {
            self.file_segment += 1;
            self.flush_to_disk();
            self.frames.clear();

            // Add a continuation marker so the new segment is recognizable
            let now = (self.now)();
            self.frames.push(DebugFrame {
                frame_type: "continuation".to_string(),
                wall_clock: now.to_o(),
                elapsed_seconds: self.elapsed(&now),
                diag_message: Some(format!(
                    "Segment {} \u{2014} recording continues",
                    self.file_segment
                )),
                ..DebugFrame::default()
            });

            self.status("ui.debug.segment_saved", self.file_segment.to_string());
        }

        if self.uploading() && now.seconds_since(&self.last_upload) * 1000.0 >= UPLOAD_INTERVAL_MS {
            self.flush_to_server();
        }
    }

    /// Record a diagnostic event (TTS, session change, error, etc.).
    pub fn record_event(&mut self, event_type: &str, message: &str) {
        if !self.is_recording {
            return;
        }

        let now = (self.now)();
        let frame = DebugFrame {
            frame_type: "event".to_string(),
            wall_clock: now.to_o(),
            elapsed_seconds: self.elapsed(&now),
            diag_event_type: Some(event_type.to_string()),
            diag_message: Some(message.to_string()),
            ..DebugFrame::default()
        };
        self.queue_upload(&frame);
        self.frames.push(frame);
    }

    /// Stop recording and save the remaining data to disk (and the server).
    pub fn stop_recording(&mut self) -> Option<PathBuf> {
        if !self.is_recording {
            return None;
        }

        self.is_recording = false;

        // Add footer
        let now = (self.now)();
        let footer = DebugFrame {
            frame_type: "footer".to_string(),
            wall_clock: now.to_o(),
            elapsed_seconds: self.elapsed(&now),
            diag_message: Some(format!(
                "Recording stopped | {} segments | {} dropped (throttled)",
                self.file_segment, self.dropped_frames
            )),
            ..DebugFrame::default()
        };
        self.queue_upload(&footer);
        self.frames.push(footer);

        // A completed segment already owns its number; the remaining frames need a new file.
        if self.file_segment > 0 {
            self.file_segment += 1;
        }
        let path = self.flush_to_disk();

        // Final server upload of the remaining buffer
        if self.uploading() {
            self.flush_to_server();
        }

        if let Some(path) = &path {
            self.status("ui.debug.saved_file", file_name(path));
        }

        self.frames.clear();
        path
    }

    /// Flush the current frames to disk.
    fn flush_to_disk(&mut self) -> Option<PathBuf> {
        let mut path = self.output_path.clone()?;
        let text = json::to_string_indented(&self.frames);

        // If we have segments, append the segment number to the file name
        if self.file_segment > 0 {
            let name = path
                .file_stem()
                .map(|stem| stem.to_string_lossy().into_owned())
                .unwrap_or_default();
            path = path
                .parent()
                .unwrap_or(Path::new(""))
                .join(format!("{name}_seg{}.json", self.file_segment));
        }

        match std::fs::write(&path, text) {
            Ok(()) => Some(path),
            Err(e) => {
                self.status("ui.debug.write_failed", e.to_string());
                None
            }
        }
    }

    /// Flush the buffered frames to the server.
    pub fn flush_to_server(&mut self) {
        self.last_upload = (self.now)();
        let (Some(api), Some(key)) = (self.api.clone(), self.session_key.clone()) else {
            return;
        };
        if self.upload_buffer.is_empty() {
            return;
        }
        let batch = std::mem::take(&mut self.upload_buffer);
        let frames: Vec<serde_json::Value> = batch
            .iter()
            .filter_map(|frame| serde_json::to_value(frame).ok())
            .collect();

        if !api.send_debug_batch(&key, &frames) {
            self.status("ui.debug.upload_failed", batch.len().to_string());
            // Put the frames back so they're retried next cycle
            self.retry_upload(batch);
        }
    }

    /// Local-only recordings never retain a second copy of every segment.
    fn queue_upload(&mut self, frame: &DebugFrame) {
        if !self.uploading() {
            return;
        }
        if self.upload_buffer.len() >= MAX_FRAMES {
            self.upload_buffer.remove(0);
        }
        self.upload_buffer.push(frame.clone());
    }

    fn retry_upload(&mut self, mut batch: Vec<DebugFrame>) {
        if !self.uploading() {
            self.upload_buffer.clear();
            return;
        }
        batch.append(&mut self.upload_buffer);
        self.upload_buffer = batch;
        if self.upload_buffer.len() > MAX_FRAMES {
            let over = self.upload_buffer.len() - MAX_FRAMES;
            self.upload_buffer.drain(..over);
        }
    }
}

impl Drop for DebugRecorder {
    fn drop(&mut self) {
        if self.is_recording {
            self.stop_recording();
        }
    }
}
