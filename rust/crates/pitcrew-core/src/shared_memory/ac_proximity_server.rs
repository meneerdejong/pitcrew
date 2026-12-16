//! Port of `SharedMemory/AcProximityServer.cs`.
//!
//! Receives the room around the car and optional, separately labelled CSP wheel and surface observations
//! (PitCrew.Services/Integrations/AssettoCorsa/pitcrew.lua). The basic frame data keeps coming from AC's shared
//! memory.
//!
//! Why a WebSocket and not UDP as with BeamNG: a CSP app may not open a socket, only use web.socket. So PitCrew
//! listens here itself, on 127.0.0.1:4581 and nowhere else.
//!
//! The C# deliberately uses no HttpListener (on Windows that asks for a url reservation, and so for administrator
//! rights, before it may listen) but a plain TcpListener; the WebSocket handshake is one hash, and the wrapping of the
//! messages .NET does after that. Here both are in [`ac_websocket`](super::ac_websocket), on the standard library:
//! one thread accepts, and each connection has its own thread.

use super::ac_live_field::{self, AcLiveFieldSnapshot};
use super::ac_pages::{tick_ms, utf16_len};
use super::ac_replay_field::{self, same_id, AcReplayFieldSnapshot};
use super::ac_track_limit;
use super::ac_websocket::{
    handshake_key, handshake_response, read_frame_head, unmask, write_frame, OP_BINARY, OP_CLOSE, OP_CONTINUATION, OP_PING, OP_PONG,
    OP_TEXT,
};
use crate::drift::{DriftProximity, ProximitySource};
use crate::models::{TelemetryData, TrackLimitTelemetry};
use serde_json::Value;
use std::io::{self, Read, Write};
use std::net::{Ipv4Addr, TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

pub const PORT: u16 = 4581;

/// Without a message within this time we no longer know: then rather nothing than old news.
const STALE_MS: i64 = 500;

/// What the app in AC gets back as soon as the connection stands.
pub const GREETING_TEXT: &str = "{\"m\":\"PITCREW\"}";

/// A message is no longer than this (characters for the JSON, bytes on the wire).
const MAX_MESSAGE: usize = 65536;

/// How long a thread waits on its socket before it looks whether the server was stopped.
const POLL: Duration = Duration::from_millis(100);

/// An unsolicited pong goes out this often, as .NET's keep-alive does.
const KEEP_ALIVE: Duration = Duration::from_secs(30);

/// One "PCA1" message: the room around the car and its optional parts.
#[derive(Debug, Clone, PartialEq)]
pub struct AcProximityMessage {
    pub proximity: DriftProximity,
    /// "tl": old PCA1 messages remain valid; an absent/invalid extension stays `None`.
    pub track_limits: Option<TrackLimitTelemetry>,
    /// "rf": replay-field errors only disable that optional extension, preserving the legacy PCA1/TL1 channel.
    pub replay_field: Option<AcReplayFieldSnapshot>,
    /// "lf": the field while driving is one more optional part: absent in most messages, and in every old one.
    pub live_field: Option<AcLiveFieldSnapshot>,
}

/// Reads one "PCA1" message. Everything that is not right is ignored.
pub fn try_parse(json: &str) -> Option<AcProximityMessage> {
    if json.len() > MAX_MESSAGE && utf16_len(json) > MAX_MESSAGE {
        return None;
    }
    let root: Value = serde_json::from_str(json).ok()?;
    if !root.is_object() || root.get("m").and_then(Value::as_str) != Some("PCA1") {
        return None;
    }

    let single = |name: &str| root.get(name).and_then(Value::as_f64).map(|number| number as f32);
    let f = |name: &str| single(name).filter(|number| number.is_finite()).unwrap_or(0.0);
    // -1 means "nothing measured"; zero would mean "touching the wall". A field that is missing altogether is
    // unknown too - not zero, for that reads as contact.
    let known = |name: &str| single(name).filter(|number| number.is_finite() && *number >= 0.0).unwrap_or(f32::NAN);

    Some(AcProximityMessage {
        proximity: DriftProximity {
            wall_left: known("wl"),
            wall_right: known("wr"),
            wall_nearest: known("wn"),
            wall_bearing_deg: f("wb"),
            other_count: f("oc") as i32,
            other_gap: known("og"),
            other_bearing_deg: f("ob"),
            other_heading_deg: f("oh"),
            other_closing: f("ocl"),
            other_speed: f("os"),
            other_slip_deg: f("osl"),
        },
        track_limits: ac_track_limit::try_parse(&root),
        replay_field: ac_replay_field::try_parse(&root),
        live_field: ac_live_field::try_parse(&root),
    })
}

struct State {
    latest: DriftProximity,
    latest_at: i64,
    track_limits: Option<TrackLimitTelemetry>,
    track_limits_at: i64,
    replay_field: Option<AcReplayFieldSnapshot>,
    replay_field_at: i64,
    // The field while driving comes with every second message: kept until the next one, with the moment it came in
    live_field: Option<AcLiveFieldSnapshot>,
    live_field_at: i64,
    live_field_stamp: Instant,
    connection_counter: i64,
    active_connection: i64,
    messages_received: i64,
}

fn fresh(now: i64, at: i64) -> bool {
    (0..STALE_MS).contains(&(now - at))
}

impl State {
    fn new() -> Self {
        Self {
            latest: DriftProximity::NONE,
            latest_at: 0,
            track_limits: None,
            track_limits_at: 0,
            replay_field: None,
            replay_field_at: 0,
            live_field: None,
            live_field_at: 0,
            live_field_stamp: Instant::now(),
            connection_counter: 0,
            active_connection: 0,
            messages_received: 0,
        }
    }

    fn clear_extensions(&mut self) {
        self.track_limits = None;
        self.track_limits_at = 0;
        self.replay_field = None;
        self.replay_field_at = 0;
        self.live_field = None;
        self.live_field_at = 0;
    }

    fn fresh_track_limits(&self, now: i64) -> Option<&TrackLimitTelemetry> {
        self.track_limits.as_ref().filter(|_| fresh(now, self.track_limits_at))
    }

    fn update_track_limits(&mut self, data: Option<TrackLimitTelemetry>, now: i64) {
        let Some(data) = data else {
            self.track_limits = None;
            self.track_limits_at = 0;
            return;
        };
        if let Some(held) = &self.track_limits {
            if same_id(&data.track_id, &held.track_id) && same_id(&data.layout_id, &held.layout_id) && same_id(&data.car_id, &held.car_id) {
                // Repeated records must not keep a stalled physics state fresh.
                if data.source_time_seconds == held.source_time_seconds {
                    return;
                }
                if data.source_time_seconds < held.source_time_seconds || data.source_sequence <= held.source_sequence {
                    self.track_limits = None;
                    self.track_limits_at = 0;
                    return;
                }
            }
        }
        self.track_limits = Some(data);
        self.track_limits_at = now;
    }

    /// A message of connection `connection`; `false` when that is no longer the active connection.
    fn receive(&mut self, connection: i64, message: AcProximityMessage, now: i64) -> bool {
        if self.active_connection != connection {
            return false;
        }
        self.latest = message.proximity;
        self.latest_at = now;
        self.update_track_limits(message.track_limits, now);
        self.replay_field_at = if message.replay_field.is_some() { now } else { 0 };
        self.replay_field = message.replay_field;
        if self.replay_field.is_some() {
            self.live_field = None;
            self.live_field_at = 0;
        } else if message.live_field.is_some() {
            self.live_field = message.live_field;
            self.live_field_at = now;
            self.live_field_stamp = Instant::now();
        }
        self.messages_received += 1;
        true
    }

    /// A new connection stands: it is the active one, and what the one before sent of the extensions is gone.
    fn connected(&mut self) -> i64 {
        self.connection_counter += 1;
        self.active_connection = self.connection_counter;
        self.clear_extensions();
        self.active_connection
    }

    fn connection_ended(&mut self, connection: i64) {
        if self.active_connection == connection {
            self.clear_extensions();
        }
    }
}

type Shared = Arc<Mutex<State>>;

fn lock(shared: &Shared) -> MutexGuard<'_, State> {
    shared.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

struct Listening {
    port: u16,
    stop: Arc<AtomicBool>,
    accept: Option<JoinHandle<()>>,
}

/// Listens for PitCrew's CSP app in Assetto Corsa and keeps the last of what it sent.
pub struct AcProximityServer {
    shared: Shared,
    listening: Option<Listening>,
    last_error: Option<String>,
}

impl Default for AcProximityServer {
    fn default() -> Self {
        Self::new()
    }
}

impl AcProximityServer {
    pub fn new() -> Self {
        Self { shared: Arc::new(Mutex::new(State::new())), listening: None, last_error: None }
    }

    /// Number of messages since the port was opened.
    pub fn messages_received(&self) -> i64 {
        lock(&self.shared).messages_received
    }

    /// Why there can be no listening (port taken), for a hint in the app.
    pub fn last_error(&self) -> Option<&str> {
        self.last_error.as_deref()
    }

    pub fn is_listening(&self) -> bool {
        self.listening.is_some()
    }

    /// The port that is listened on, `None` while not listening.
    pub fn local_port(&self) -> Option<u16> {
        self.listening.as_ref().map(|listening| listening.port)
    }

    /// `true` as long as fresh messages come in.
    pub fn is_connected(&self) -> bool {
        tick_ms() - lock(&self.shared).latest_at < STALE_MS
    }

    /// Fresh CSP observations. Use [`try_get_track_limits`](Self::try_get_track_limits) to bind them to an AC frame.
    pub fn track_limits(&self) -> Option<TrackLimitTelemetry> {
        lock(&self.shared).fresh_track_limits(tick_ms()).cloned()
    }

    /// Native AC IDs, trimmed and case-insensitive; no display-name or fuzzy matching.
    pub fn try_get_track_limits(&self, track_id: &str, layout_id: &str, car_id: &str) -> Option<TrackLimitTelemetry> {
        if track_id.trim().is_empty() || car_id.trim().is_empty() {
            return None;
        }
        let state = lock(&self.shared);
        state
            .fresh_track_limits(tick_ms())
            .filter(|held| same_id(track_id, &held.track_id) && same_id(layout_id, &held.layout_id) && same_id(car_id, &held.car_id))
            .cloned()
    }

    /// Only fresh, explicitly replay-labelled CSP fields from this native track/layout can enrich a replay.
    pub fn try_enrich_replay(&self, frame: &mut TelemetryData) -> bool {
        let state = lock(&self.shared);
        match &state.replay_field {
            Some(field) if fresh(tick_ms(), state.replay_field_at) => ac_replay_field::try_apply(field, frame),
            _ => false,
        }
    }

    /// The other cars while the player drives (PCA1-LF1), for the spotter, the glow, the gaps and Fred: Assetto
    /// Corsa's own shared memory has the player's car only. Only a fresh field of this track, laid down around the
    /// frame's own position.
    pub fn try_enrich_live(&self, frame: &mut TelemetryData) -> bool {
        let state = lock(&self.shared);
        match &state.live_field {
            Some(field) if fresh(tick_ms(), state.live_field_at) => {
                ac_live_field::try_apply(field, frame, state.live_field_stamp.elapsed().as_secs_f64() as f32)
            }
            _ => false,
        }
    }

    /// How many cars the last fresh live field held (0: none), for the log.
    pub fn live_field_cars(&self) -> usize {
        let state = lock(&self.shared);
        match &state.live_field {
            Some(field) if fresh(tick_ms(), state.live_field_at) => field.cars.len(),
            _ => 0,
        }
    }

    /// Opens the port. Does nothing when it is already open.
    pub fn start(&mut self) -> bool {
        self.start_on(PORT)
    }

    /// As [`start`](Self::start) on another port of this computer; 0 lets the system pick one (the tests).
    pub fn start_on(&mut self, port: u16) -> bool {
        if self.listening.is_some() {
            return true;
        }
        let listener = match TcpListener::bind((Ipv4Addr::LOCALHOST, port)).and_then(|listener| {
            listener.set_nonblocking(true)?;
            Ok(listener)
        }) {
            Ok(listener) => listener,
            Err(error) => {
                self.last_error = Some(format!("Poort {port} is niet beschikbaar ({})", socket_error_name(&error)));
                return false;
            }
        };
        let port = listener.local_addr().map_or(port, |address| address.port());
        let stop = Arc::new(AtomicBool::new(false));
        let (shared, stopped) = (self.shared.clone(), stop.clone());
        let accept = std::thread::spawn(move || accept_loop(listener, stopped, shared));
        self.listening = Some(Listening { port, stop, accept: Some(accept) });
        self.last_error = None;
        true
    }

    pub fn stop(&mut self) {
        if let Some(mut listening) = self.listening.take() {
            listening.stop.store(true, Ordering::SeqCst);
            // The accepting thread looks at the flag every few milliseconds and closes the port as it ends; the
            // threads of the connections end by themselves within their poll time.
            if let Some(accept) = listening.accept.take() {
                let _ = accept.join();
            }
        }
        let mut state = lock(&self.shared);
        state.latest = DriftProximity::NONE;
        state.latest_at = 0;
        state.active_connection = 0;
        state.clear_extensions();
    }
}

impl ProximitySource for AcProximityServer {
    fn proximity(&self) -> DriftProximity {
        let state = lock(&self.shared);
        if tick_ms() - state.latest_at < STALE_MS {
            state.latest
        } else {
            DriftProximity::NONE
        }
    }
}

impl Drop for AcProximityServer {
    fn drop(&mut self) {
        self.stop();
    }
}

/// The name .NET's `SocketError` has for the error, as the C# message shows it.
fn socket_error_name(error: &io::Error) -> String {
    match error.kind() {
        io::ErrorKind::AddrInUse => "AddressAlreadyInUse".to_owned(),
        io::ErrorKind::PermissionDenied => "AccessDenied".to_owned(),
        io::ErrorKind::AddrNotAvailable => "AddressNotAvailable".to_owned(),
        kind => format!("{kind:?}"),
    }
}

fn accept_loop(listener: TcpListener, stop: Arc<AtomicBool>, shared: Shared) {
    while !stop.load(Ordering::SeqCst) {
        match listener.accept() {
            Ok((client, _)) => {
                // A thread of its own per connection: AC connects again after a restart of the game, and an old
                // connection that keeps hanging may not block the new one.
                let (stop, shared) = (stop.clone(), shared.clone());
                std::thread::spawn(move || serve(client, &stop, &shared));
            }
            Err(error) if error.kind() == io::ErrorKind::WouldBlock => std::thread::sleep(Duration::from_millis(10)),
            Err(error) if error.kind() == io::ErrorKind::Interrupted || error.kind() == io::ErrorKind::ConnectionAborted => {}
            Err(_) => return,
        }
    }
}

/// A connection's socket as a reader that waits through its poll time-outs, until the server is stopped; while it
/// waits, the keep-alive goes out.
struct Waiting<'a> {
    stream: &'a TcpStream,
    stop: &'a AtomicBool,
    keep_alive: Option<Instant>,
}

impl Read for Waiting<'_> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        loop {
            if self.stop.load(Ordering::SeqCst) {
                return Err(io::Error::new(io::ErrorKind::ConnectionAborted, "the server was stopped"));
            }
            let mut stream = self.stream;
            match stream.read(buffer) {
                Err(error) if matches!(error.kind(), io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut | io::ErrorKind::Interrupted) => {
                    if let Some(sent) = self.keep_alive {
                        if sent.elapsed() >= KEEP_ALIVE {
                            write_frame(&mut stream, OP_PONG, &[])?;
                            self.keep_alive = Some(Instant::now());
                        }
                    }
                }
                read => return read,
            }
        }
    }
}

fn serve(client: TcpStream, stop: &AtomicBool, shared: &Shared) {
    let mut connection = 0;
    // Game closed, window gone, network hiccup: just wait for the next connection.
    let _ = serve_connection(&client, stop, shared, &mut connection);
    lock(shared).connection_ended(connection);
}

fn serve_connection(client: &TcpStream, stop: &AtomicBool, shared: &Shared, connection: &mut i64) -> io::Result<()> {
    client.set_nonblocking(false)?;
    client.set_read_timeout(Some(POLL))?;
    client.set_nodelay(true)?;
    let mut reader = Waiting { stream: client, stop, keep_alive: None };
    let Some(key) = read_handshake_key(&mut reader)? else { return Ok(()) };
    let mut writer = client;
    writer.write_all(&handshake_response(&key))?;

    // Say hello once. The app in AC thereby really knows whether the connection stands: web.socket() gives an object
    // back at once, also when nobody listens, so without this the window would always report "connected".
    write_frame(&mut writer, OP_TEXT, GREETING_TEXT.as_bytes())?;
    *connection = lock(shared).connected();
    reader.keep_alive = Some(Instant::now());
    receive_loop(&mut reader, client, *connection, shared)
}

/// Reads the HTTP upgrade and gives the Sec-WebSocket-Key back.
fn read_handshake_key(stream: &mut impl Read) -> io::Result<Option<String>> {
    let mut buffer = [0u8; 2048];
    let mut total = 0;
    while total < buffer.len() {
        let read = stream.read(&mut buffer[total..])?;
        if read == 0 {
            return Ok(None);
        }
        total += read;
        let text: String = buffer[..total].iter().map(|&byte| if byte.is_ascii() { byte as char } else { '?' }).collect();
        if !text.contains("\r\n\r\n") {
            continue;
        }
        return Ok(handshake_key(&text)); // a complete request without a key is no WebSocket
    }
    Ok(None)
}

fn receive_loop(reader: &mut impl Read, mut writer: &TcpStream, connection: i64, shared: &Shared) -> io::Result<()> {
    let mut message: Vec<u8> = Vec::new();
    let mut in_message = false;
    loop {
        let head = read_frame_head(reader)?;
        // A client's frames are masked; one that is not is no WebSocket client.
        let Some(mask) = head.mask else { return Ok(()) };
        let payload = |reader: &mut dyn Read, length: u64| -> io::Result<Vec<u8>> {
            let mut payload = vec![0u8; length as usize];
            reader.read_exact(&mut payload)?;
            unmask(&mut payload, mask);
            Ok(payload)
        };
        match head.opcode {
            OP_CLOSE => {
                payload(reader, head.length)?;
                return write_frame(&mut writer, OP_CLOSE, &1000u16.to_be_bytes()); // normal closure
            }
            OP_PING => {
                let body = payload(reader, head.length)?;
                write_frame(&mut writer, OP_PONG, &body)?;
            }
            OP_PONG => {
                payload(reader, head.length)?;
            }
            OP_TEXT | OP_CONTINUATION => {
                // A new text in the middle of one, or a continuation of nothing: not the protocol.
                if (head.opcode == OP_TEXT) == in_message {
                    return Ok(());
                }
                if message.len() as u64 + head.length > MAX_MESSAGE as u64 {
                    return Ok(());
                }
                message.extend_from_slice(&payload(reader, head.length)?);
                in_message = !head.fin;
                if in_message {
                    continue;
                }
                // .NET closes on a text message that is not UTF-8.
                let Ok(text) = std::str::from_utf8(&message) else { return Ok(()) };
                if let Some(parsed) = try_parse(text) {
                    if !lock(shared).receive(connection, parsed, tick_ms()) {
                        return Ok(());
                    }
                }
                message.clear();
            }
            // Binary (OP_BINARY) and anything unknown: the app only sends text.
            OP_BINARY => return Ok(()),
            _ => return Ok(()),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::super::ac_live_field::test_messages::live_field;
    use super::super::ac_replay_field::test_messages::replay_field;
    use super::super::ac_track_limit::test_messages::track_limits;
    use super::super::ac_websocket::{accept_key, encode_frame};
    use super::*;
    use crate::models::GameState;
    use serde_json::json;

    #[test]
    fn a_pca1_message_gives_the_room_around_the_car() {
        let message = try_parse(r#"{"m":"PCA1","wl":1.5,"wr":0,"wn":-1,"wb":-90,"oc":3.9,"og":2.25,"ob":45,"oh":-10,"ocl":3.5,"os":40,"osl":12.5}"#).unwrap();
        let p = message.proximity;
        assert_eq!((p.wall_left, p.wall_right, p.wall_bearing_deg), (1.5, 0.0, -90.0));
        // -1 is "nothing measured", not "touching".
        assert!(p.wall_nearest.is_nan() && !p.has_wall());
        assert_eq!((p.other_count, p.other_gap, p.other_bearing_deg, p.other_heading_deg), (3, 2.25, 45.0, -10.0));
        assert_eq!((p.other_closing, p.other_speed, p.other_slip_deg), (3.5, 40.0, 12.5));
        assert_eq!((message.track_limits, message.replay_field, message.live_field), (None, None, None));

        // A field that is missing or no number is unknown for the distances and zero for the rest.
        let bare = try_parse(r#"{"m":"PCA1","wl":"near","oc":"two"}"#).unwrap().proximity;
        assert!(bare.wall_left.is_nan() && bare.wall_right.is_nan() && bare.other_gap.is_nan());
        assert_eq!((bare.other_count, bare.wall_bearing_deg, bare.other_speed), (0, 0.0, 0.0));
    }

    #[test]
    fn everything_that_is_not_a_pca1_message_is_ignored() {
        assert!(try_parse("").is_none());
        assert!(try_parse("{ not json").is_none());
        assert!(try_parse("[1,2,3]").is_none());
        assert!(try_parse(r#"{"m":"PCB3","wl":1}"#).is_none());
        assert!(try_parse(r#"{"m":5}"#).is_none());
        assert!(try_parse(r#"{"wl":1}"#).is_none());
        let long = format!(r#"{{"m":"PCA1","pad":"{}"}}"#, "x".repeat(MAX_MESSAGE));
        assert!(try_parse(&long).is_none());
    }

    #[test]
    fn the_optional_parts_ride_along_and_fail_alone() {
        let mut message = track_limits(5, 10.0);
        message["rf"] = replay_field()["rf"].clone();
        message["lf"] = live_field()["lf"].clone();
        message["wn"] = json!(0.4);
        let parsed = try_parse(&message.to_string()).unwrap();
        assert_eq!(parsed.proximity.wall_nearest, 0.4);
        assert!(parsed.track_limits.is_some() && parsed.replay_field.is_some() && parsed.live_field.is_some());

        // A broken extension disables itself only.
        message["rf"]["v"] = json!(9);
        message["tl"]["time"] = json!("soon");
        let parsed = try_parse(&message.to_string()).unwrap();
        assert!(parsed.track_limits.is_none() && parsed.replay_field.is_none() && parsed.live_field.is_some());
        assert_eq!(parsed.proximity.wall_nearest, 0.4);
    }

    fn message(value: &Value) -> AcProximityMessage {
        try_parse(&value.to_string()).unwrap()
    }

    #[test]
    fn track_limits_stay_fresh_only_while_the_physics_moves_on() {
        let mut state = State::new();
        let connection = state.connected();
        assert!(state.receive(connection, message(&track_limits(5, 10.0)), 1_000));
        assert_eq!(state.fresh_track_limits(1_100).unwrap().source_sequence, Some(5));
        assert!(state.fresh_track_limits(1_500).is_none());
        // The same physics time again (a stalled game): the record is kept but not refreshed.
        assert!(state.receive(connection, message(&track_limits(6, 10.0)), 1_400));
        assert_eq!(state.track_limits_at, 1_000);
        assert!(state.fresh_track_limits(1_499).is_some() && state.fresh_track_limits(1_500).is_none());
        // Time moves on with a higher sequence: fresh again.
        assert!(state.receive(connection, message(&track_limits(7, 10.5)), 1_450));
        assert_eq!(state.fresh_track_limits(1_900).unwrap().source_time_seconds, Some(10.5));
        // Time going back, or a sequence that does not go up: nothing is known any more.
        assert!(state.receive(connection, message(&track_limits(8, 9.0)), 1_500));
        assert!(state.track_limits.is_none());
        assert!(state.receive(connection, message(&track_limits(8, 11.0)), 1_550));
        assert!(state.receive(connection, message(&track_limits(8, 12.0)), 1_600));
        assert!(state.track_limits.is_none());
        // Another car is a new record whatever its numbers.
        assert!(state.receive(connection, message(&track_limits(9, 13.0)), 1_650));
        let mut other = track_limits(1, 1.0);
        other["tl"]["car"] = json!("ks_porsche_911_gt3_r");
        assert!(state.receive(connection, message(&other), 1_700));
        assert_eq!(state.track_limits.as_ref().unwrap().car_id, "ks_porsche_911_gt3_r");
        // A message without the part: nothing known.
        assert!(state.receive(connection, message(&json!({"m": "PCA1"})), 1_750));
        assert!(state.track_limits.is_none());
        assert_eq!(state.messages_received, 9);
    }

    #[test]
    fn a_replay_field_replaces_the_live_field_and_only_the_active_connection_is_heard() {
        let mut state = State::new();
        let first = state.connected();
        assert!(state.receive(first, message(&live_field()), 1_000));
        assert!(state.live_field.is_some());
        // Most messages carry no field: the last one is kept.
        assert!(state.receive(first, message(&json!({"m": "PCA1", "wn": 2.0})), 1_050));
        assert_eq!((state.live_field.is_some(), state.live_field_at, state.latest.wall_nearest), (true, 1_000, 2.0));
        assert!(state.receive(first, message(&replay_field()), 1_100));
        assert!(state.live_field.is_none() && state.replay_field.is_some());
        // The replay field is of its own message only.
        assert!(state.receive(first, message(&json!({"m": "PCA1"})), 1_150));
        assert_eq!((state.replay_field.is_none(), state.replay_field_at), (true, 0));

        // A new connection: the old one is no longer heard, and its ending clears nothing of the new one.
        assert!(state.receive(first, message(&live_field()), 1_200));
        let second = state.connected();
        assert!(state.live_field.is_none());
        assert!(!state.receive(first, message(&live_field()), 1_250));
        assert!(state.receive(second, message(&live_field()), 1_300));
        state.connection_ended(first);
        assert!(state.live_field.is_some());
        state.connection_ended(second);
        assert!(state.live_field.is_none());
        // The room around the car is kept until it goes stale.
        assert_eq!(state.latest_at, 1_300);
    }

    #[test]
    fn nothing_is_known_before_the_first_message() {
        let server = AcProximityServer::new();
        assert!(!server.is_connected() && !server.is_listening());
        assert!(!server.proximity().has_wall());
        assert_eq!((server.track_limits(), server.live_field_cars(), server.messages_received()), (None, 0, 0));
        assert!(!server.try_enrich_live(&mut TelemetryData::default()));
        assert!(!server.try_enrich_replay(&mut TelemetryData::default()));
        assert_eq!(server.try_get_track_limits("ks_vallelunga", "", "ks_ferrari_488_gt3"), None);
    }

    /// A WebSocket client as the CSP app is one: the upgrade, then masked text frames.
    struct Client(TcpStream);

    impl Client {
        fn connect(port: u16) -> Self {
            let mut stream = TcpStream::connect((Ipv4Addr::LOCALHOST, port)).unwrap();
            stream.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
            stream.write_all(b"GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n").unwrap();
            // The request in two pieces, as a network may deliver it.
            stream.write_all(b"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n").unwrap();
            let mut response = Vec::new();
            let mut byte = [0u8; 1];
            while !response.ends_with(b"\r\n\r\n") && response.len() < 1024 {
                stream.read_exact(&mut byte).unwrap();
                response.push(byte[0]);
            }
            let response = String::from_utf8(response).unwrap();
            assert!(response.starts_with("HTTP/1.1 101 Switching Protocols\r\n"));
            assert!(response.contains(&format!("Sec-WebSocket-Accept: {}\r\n", accept_key("dGhlIHNhbXBsZSBub25jZQ=="))));
            Client(stream)
        }

        fn send(&mut self, opcode: u8, fin: bool, payload: &[u8]) {
            let mut frame = encode_frame(opcode, payload, Some([1, 2, 3, 4]));
            if !fin {
                frame[0] &= 0x7F;
            }
            self.0.write_all(&frame).unwrap();
        }

        fn frame(&mut self) -> (u8, Vec<u8>) {
            let head = read_frame_head(&mut self.0).unwrap();
            assert!(head.mask.is_none() && head.fin);
            let mut payload = vec![0u8; head.length as usize];
            self.0.read_exact(&mut payload).unwrap();
            (head.opcode, payload)
        }
    }

    /// Waits until the server has counted `count` messages; two seconds at most.
    fn wait_for(server: &AcProximityServer, count: i64) {
        for _ in 0..200 {
            if server.messages_received() >= count {
                return;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        panic!("the server counted {} of {count} messages", server.messages_received());
    }

    #[test]
    fn a_csp_app_connects_is_greeted_and_is_heard() {
        let mut server = AcProximityServer::new();
        assert!(server.start_on(0));
        assert!(server.start_on(0) && server.is_listening() && server.last_error().is_none());
        let port = server.local_port().unwrap();

        let mut client = Client::connect(port);
        assert_eq!(client.frame(), (OP_TEXT, GREETING_TEXT.as_bytes().to_vec()));

        client.send(OP_TEXT, true, br#"{"m":"PCA1","wl":1.5,"wr":2.5,"wn":1.5,"oc":1,"og":3.0}"#);
        wait_for(&server, 1);
        assert!(server.is_connected());
        let p = server.proximity();
        assert_eq!((p.wall_left, p.wall_right, p.other_count, p.other_gap), (1.5, 2.5, 1, 3.0));

        // A ping is answered; what is no message of ours is passed over; a message may come in pieces.
        client.send(OP_PING, true, b"hi");
        assert_eq!(client.frame(), (OP_PONG, b"hi".to_vec()));
        client.send(OP_TEXT, true, b"{ not json");
        let mut both = track_limits(5, 10.0);
        both["lf"] = live_field()["lf"].clone();
        let text = both.to_string();
        let (head, tail) = text.as_bytes().split_at(text.len() / 2);
        client.send(OP_TEXT, false, head);
        client.send(OP_CONTINUATION, true, tail);
        wait_for(&server, 2);
        assert_eq!(server.live_field_cars(), 2);
        assert_eq!(server.track_limits().unwrap().car_id, "ks_ferrari_488_gt3");
        assert!(server.try_get_track_limits(" KS_Vallelunga", "extended_circuit", "ks_ferrari_488_gt3").is_some());
        assert!(server.try_get_track_limits("ks_vallelunga", "", "ks_ferrari_488_gt3").is_none());
        assert!(server.try_get_track_limits("", "extended_circuit", "ks_ferrari_488_gt3").is_none());

        // The field around a frame of the same track.
        let mut frame = TelemetryData {
            game_state: GameState::IngamePlaying,
            track_name: "ks_vallelunga".to_owned(),
            track_variation: "extended_circuit".to_owned(),
            world_position: [100.0, 12.0, -250.0],
            ..Default::default()
        };
        assert!(server.try_enrich_live(&mut frame));
        assert_eq!(frame.participants.len(), 2);
        assert!(!server.try_enrich_replay(&mut frame));

        // The app closes: the close is answered, and what it sent of the extensions is gone.
        client.send(OP_CLOSE, true, &1000u16.to_be_bytes());
        assert_eq!(client.frame(), (OP_CLOSE, 1000u16.to_be_bytes().to_vec()));
        for _ in 0..200 {
            if server.live_field_cars() == 0 {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        assert_eq!((server.live_field_cars(), server.track_limits()), (0, None));

        // A second server cannot have the port; stopping forgets everything and frees it.
        let mut second = AcProximityServer::new();
        assert!(!second.start_on(port));
        assert_eq!(second.last_error(), Some(format!("Poort {port} is niet beschikbaar (AddressAlreadyInUse)").as_str()));
        server.stop();
        assert!(!server.is_listening() && !server.is_connected() && !server.proximity().has_other());
        assert!(second.start_on(port));
        assert!(second.last_error().is_none());
    }

    #[test]
    fn a_new_connection_takes_over_and_a_request_that_is_no_websocket_is_dropped() {
        let mut server = AcProximityServer::new();
        assert!(server.start_on(0));
        let port = server.local_port().unwrap();

        // Plain HTTP: no upgrade, the connection is closed without an answer.
        let mut plain = TcpStream::connect((Ipv4Addr::LOCALHOST, port)).unwrap();
        plain.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        plain.write_all(b"GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n").unwrap();
        let mut rest = Vec::new();
        assert_eq!(plain.read_to_end(&mut rest).unwrap_or(0), 0);

        let mut first = Client::connect(port);
        first.frame();
        first.send(OP_TEXT, true, live_field().to_string().as_bytes());
        wait_for(&server, 1);
        assert_eq!(server.live_field_cars(), 2);

        // AC restarted: the new connection is the one that counts, the old one is let go at its next message.
        let mut second = Client::connect(port);
        second.frame();
        // The greeting goes out just before the connection takes over: waited for, two seconds at most.
        for _ in 0..200 {
            if server.live_field_cars() == 0 {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        assert_eq!(server.live_field_cars(), 0);
        first.send(OP_TEXT, true, live_field().to_string().as_bytes());
        second.send(OP_TEXT, true, br#"{"m":"PCA1","wn":0.5}"#);
        wait_for(&server, 2);
        assert_eq!((server.messages_received(), server.live_field_cars(), server.proximity().wall_nearest), (2, 0, 0.5));

        // Binary is not ours: the connection ends.
        second.send(OP_BINARY, true, &[1, 2, 3]);
        let mut rest = Vec::new();
        assert_eq!(second.0.read_to_end(&mut rest).unwrap_or(0), 0);
    }
}
