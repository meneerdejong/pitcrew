//! Port of `SharedMemory/AccBroadcastClient.cs`.
//!
//! Read-only subset of Kunos' Broadcasting SDK protocol 4. Only registration, entry-list and track-data requests are
//! sent; camera, replay and game-control commands are deliberately absent. Uses an already enabled local
//! configuration.
//!
//! Live too since 26 October 2026: the names, places and laps of the whole field, the track length and the session
//! phase (formation lap, green flag) for Fred's commentary and the race state. Before, the field came only in a
//! replay, and the configuration was never read at all: ACC writes broadcasting.json as UTF-16 without a byte-order
//! mark, which parsed as UTF-8 into a JSON error on every attempt.
//!
//! Time: `now` is seconds on a clock that only runs forward, where the C# takes a `DateTime`.

use super::ac_pages::documents_folder;
use crate::models::{GameState, ParticipantData, PitMode, RaceState, ReplayTelemetry, SessionState, TelemetryData};
use std::collections::{HashMap, HashSet};
use std::net::{Ipv4Addr, UdpSocket};
use std::path::{Path, PathBuf};

#[derive(Debug, Clone)]
struct Entry {
    drivers: Vec<String>,
    model: i32,
}

#[derive(Debug, Clone)]
struct Car {
    at: f64,
    driver: usize,
    rank: i32,
    laps: i32,
    spline: f32,
    speed: f32,
    x: f32,
    y: f32,
    location: i32,
    best: f32,
    last: f32,
}

/// A datagram that ends early or holds a number or text that cannot be (the C# `EndOfStreamException`/`IOException`).
struct Invalid;

/// The C# `BinaryReader` over one datagram: little-endian, an error past the end.
struct Reader<'a> {
    bytes: &'a [u8],
    at: usize,
}

impl<'a> Reader<'a> {
    fn take(&mut self, count: usize) -> Result<&'a [u8], Invalid> {
        let end = self.at.checked_add(count).filter(|&end| end <= self.bytes.len()).ok_or(Invalid)?;
        let taken = &self.bytes[self.at..end];
        self.at = end;
        Ok(taken)
    }
    fn u8(&mut self) -> Result<u8, Invalid> {
        Ok(self.take(1)?[0])
    }
    fn u16(&mut self) -> Result<u16, Invalid> {
        let b = self.take(2)?;
        Ok(u16::from_le_bytes([b[0], b[1]]))
    }
    fn i32(&mut self) -> Result<i32, Invalid> {
        let b = self.take(4)?;
        Ok(i32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }
    /// A float that must be a number.
    fn finite(&mut self) -> Result<f32, Invalid> {
        let b = self.take(4)?;
        let value = f32::from_le_bytes([b[0], b[1], b[2], b[3]]);
        if value.is_finite() {
            Ok(value)
        } else {
            Err(Invalid) // Invalid broadcast number.
        }
    }
    fn text(&mut self) -> Result<String, Invalid> {
        let bytes = self.u16()? as usize;
        if bytes > 4096 || bytes > self.bytes.len() - self.at {
            return Err(Invalid); // Invalid broadcast text.
        }
        Ok(String::from_utf8_lossy(self.take(bytes)?).into_owned())
    }
    fn lap(&mut self) -> Result<f32, Invalid> {
        let time = self.i32()?;
        self.u16()?;
        self.u16()?;
        let splits = self.u8()?;
        if splits > 8 {
            return Err(Invalid); // Invalid lap splits.
        }
        for _ in 0..splits {
            self.i32()?;
        }
        self.take(4)?;
        Ok(if time > 0 && time < i32::MAX { time as f32 / 1000.0 } else { 0.0 })
    }
}

/// The field, the track and the session phase from ACC's Broadcasting, when the player has it switched on.
pub struct AccBroadcastClient {
    config: Option<PathBuf>,
    entries: HashMap<i32, Entry>,
    /// In the order the cars first reported, as the C# dictionary keeps them.
    cars: Vec<(i32, Car)>,
    entry_ids: HashSet<i32>,
    socket: Option<UdpSocket>,
    /// A send that failed: the next poll starts over (the C# `SocketException` out of `ProcessPacket`).
    broken: bool,
    last_attempt: f64,
    last_update: Option<f64>,
    last_entry_request: f64,
    connection: i32,
    event: i32,
    session: i32,
    focus: i32,
    registered: bool,
    replay: bool,
    replay_seconds: Option<f64>,
    kind: SessionState,
    phase: i32,
    track: String,
    length: f32,
    need_entries: bool,
}

impl AccBroadcastClient {
    /// `config_path`: `None` for Documents\Assetto Corsa Competizione\Config\broadcasting.json.
    pub fn new(config_path: Option<PathBuf>) -> Self {
        let config = config_path.or_else(|| {
            documents_folder().map(|documents| documents.join("Assetto Corsa Competizione").join("Config").join("broadcasting.json"))
        });
        Self {
            config,
            entries: HashMap::new(),
            cars: Vec::new(),
            entry_ids: HashSet::new(),
            socket: None,
            broken: false,
            last_attempt: f64::NEG_INFINITY,
            last_update: None,
            last_entry_request: f64::NEG_INFINITY,
            connection: -1,
            event: 0,
            session: 0,
            focus: -1,
            registered: false,
            replay: false,
            replay_seconds: None,
            kind: SessionState::Invalid,
            phase: 0,
            track: String::new(),
            length: 0.0,
            need_entries: false,
        }
    }

    pub fn poll(&mut self, now: f64) {
        if self.socket.is_none() && now - self.last_attempt >= 5.0 {
            self.last_attempt = now;
            match self.open_socket() {
                Ok(Some((socket, password))) => {
                    self.socket = Some(socket);
                    self.broken = false;
                    self.send(&register(&password));
                }
                Ok(None) => return,
                Err(()) => {
                    self.reset();
                    return;
                }
            }
        }
        if self.socket.is_none() {
            return;
        }
        let mut buffer = vec![0u8; 65536];
        for _ in 0..128 {
            let received = match self.socket.as_ref().map(|socket| socket.recv(&mut buffer)) {
                Some(Ok(length)) => length,
                Some(Err(error)) if error.kind() == std::io::ErrorKind::WouldBlock => break,
                _ => {
                    self.reset();
                    return;
                }
            };
            self.process_packet(&buffer[..received], now);
        }
        if self.registered && self.need_entries && now - self.last_entry_request >= 1.0 {
            self.need_entries = false;
            self.last_entry_request = now;
            self.request(10);
        }
        // A stale subscription must reconnect, not leave old race state in the next replay.
        if self.broken || now - self.last_update.unwrap_or(self.last_attempt) > 10.0 {
            self.reset();
        }
    }

    /// The socket to the game and the connection password from the configuration. `Ok(None)`: no (usable)
    /// configuration, nothing to do; `Err`: the file or the socket failed.
    fn open_socket(&self) -> Result<Option<(UdpSocket, String)>, ()> {
        let Some(config) = self.config.as_deref() else { return Ok(None) };
        match std::fs::metadata(config) {
            Ok(file) if file.is_file() && file.len() <= 65536 => {}
            _ => return Ok(None),
        }
        let text = read_config(config).map_err(|_| ())?;
        let root: serde_json::Value = serde_json::from_str(&text).map_err(|_| ())?;
        let Some(port) = root.get("updListenerPort") else { return Ok(None) };
        if !port.is_number() {
            return Err(()); // the C# TryGetInt32 throws on anything but a number
        }
        let Some(port) = port.as_i64().filter(|port| (1..=65535).contains(port)) else { return Ok(None) };
        let password = root.get("connectionPassword").and_then(|value| value.as_str()).unwrap_or("").to_owned();
        if password.len() > 4096 {
            return Ok(None);
        }
        let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).map_err(|_| ())?;
        socket.connect((Ipv4Addr::LOCALHOST, port as u16)).map_err(|_| ())?;
        socket.set_nonblocking(true).map_err(|_| ())?;
        Ok(Some((socket, password)))
    }

    fn send(&mut self, bytes: &[u8]) {
        if let Some(socket) = &self.socket {
            if socket.send(bytes).is_err() {
                self.broken = true;
            }
        }
    }

    fn request(&mut self, command: u8) {
        if !self.registered {
            return;
        }
        let mut bytes = vec![command];
        bytes.extend_from_slice(&self.connection.to_le_bytes());
        self.send(&bytes);
    }

    /// Protocol decoder exposed for byte-fixture regression tests. Invalid/truncated datagrams are ignored.
    pub fn process_packet(&mut self, packet: &[u8], now: f64) -> bool {
        if packet.is_empty() || packet.len() > 65507 {
            return false;
        }
        self.decode(packet, now).unwrap_or(false)
    }

    fn decode(&mut self, packet: &[u8], now: f64) -> Result<bool, Invalid> {
        let mut reader = Reader { bytes: packet, at: 0 };
        match reader.u8()? {
            1 => {
                let connection = reader.i32()?;
                let success = reader.u8()? != 0;
                reader.u8()?;
                reader.text()?; // read-only status and error are never logged (could contain server text)
                if !success || connection < 0 {
                    return Ok(false);
                }
                self.connection = connection;
                self.registered = true;
                self.request(10);
                self.request(11);
                Ok(true)
            }
            4 => {
                let connection = reader.i32()?;
                let count = reader.u16()?;
                if !self.registered || connection != self.connection || count > 128 {
                    return Ok(false);
                }
                let mut ids = HashSet::new();
                for _ in 0..count {
                    ids.insert(reader.u16()? as i32);
                }
                self.entry_ids = ids;
                self.entries.clear();
                self.cars.clear();
                Ok(true)
            }
            6 => {
                let id = reader.u16()? as i32;
                let model = reader.u8()? as i32;
                reader.text()?;
                let _number = reader.i32()?;
                reader.u8()?;
                reader.u8()?;
                reader.u16()?;
                let count = reader.u8()?;
                if !self.registered || !self.entry_ids.contains(&id) || count > 16 {
                    return Ok(false);
                }
                let mut names = Vec::with_capacity(count as usize);
                for _ in 0..count {
                    let (first, last) = (reader.text()?, reader.text()?);
                    reader.text()?;
                    reader.u8()?;
                    reader.u16()?;
                    names.push(format!("{first} {last}").trim().to_owned());
                }
                self.entries.insert(id, Entry { drivers: names, model });
                Ok(true)
            }
            2 => {
                let (event, session) = (reader.u16()? as i32, reader.u16()? as i32);
                let (kind, phase) = (reader.u8()?, reader.u8()? as i32);
                reader.finite()?;
                reader.finite()?;
                let focus = reader.i32()?;
                reader.text()?;
                reader.text()?;
                reader.text()?;
                let replay = reader.u8()? != 0;
                let position = if replay { Some(reader.finite()? as f64 / 1000.0) } else { None };
                if replay {
                    reader.finite()?;
                }
                reader.finite()?; // time of day is not replay position
                reader.take(5)?;
                if !self.registered || position.is_some_and(|position| position < 0.0) {
                    return Ok(false);
                }
                let jumped = match (position, self.replay_seconds) {
                    (Some(next), Some(previous)) => next < previous - 0.01 || next - previous > 2.0,
                    _ => false,
                };
                let discontinuity = event != self.event || session != self.session || replay != self.replay || jumped;
                if discontinuity {
                    self.cars.clear();
                }
                self.event = event;
                self.session = session;
                self.focus = focus;
                self.replay = replay;
                self.replay_seconds = position;
                self.kind = match kind {
                    4 | 9 => SessionState::Qualify,
                    10 => SessionState::Race,
                    14 => SessionState::Invalid,
                    11..=13 => SessionState::TimeAttack,
                    _ => SessionState::Practice,
                };
                self.phase = phase;
                self.last_update = Some(now);
                Ok(true)
            }
            3 => {
                let (id, driver, driver_count) = (reader.u16()? as i32, reader.u16()? as usize, reader.u8()? as usize);
                reader.u8()?;
                let (x, y) = (reader.finite()?, reader.finite()?);
                reader.finite()?;
                let location = reader.u8()? as i32;
                let speed = reader.u16()? as f32 / 3.6;
                let rank = reader.u16()? as i32;
                reader.u16()?;
                reader.u16()?;
                let spline = reader.finite()?;
                let laps = reader.u16()? as i32;
                reader.i32()?;
                let (best, last) = (reader.lap()?, reader.lap()?);
                reader.lap()?;
                if !self.registered || !(1..=128).contains(&rank) || speed > 200.0 || !(0.0..=1.0).contains(&spline) {
                    return Ok(false);
                }
                let known = self.entries.get(&id).is_some_and(|entry| driver_count == entry.drivers.len() && driver < entry.drivers.len());
                if !known {
                    self.need_entries = true;
                    return Ok(false);
                }
                let car = Car { at: now, driver, rank, laps, spline, speed, x, y, location, best, last };
                match self.cars.iter_mut().find(|(known, _)| *known == id) {
                    Some(slot) => slot.1 = car,
                    None => self.cars.push((id, car)),
                }
                Ok(true)
            }
            5 => {
                let connection = reader.i32()?;
                let track = reader.text()?;
                reader.i32()?;
                let length = reader.i32()?;
                if !self.registered || connection != self.connection || !(100..=100000).contains(&length) || track.is_empty() {
                    return Ok(false);
                }
                if self.track != track {
                    self.cars.clear();
                }
                self.track = track;
                self.length = length as f32;
                Ok(true)
            }
            _ => Ok(false),
        }
    }

    fn fresh(&self, now: f64) -> bool {
        self.last_update.is_some_and(|update| now - update <= 2.0)
    }

    /// The cars heard of in the last two seconds whose entry is known.
    fn fresh_cars(&self, now: f64) -> Vec<(i32, &Car)> {
        self.cars.iter().filter(|(id, car)| now - car.at <= 2.0 && self.entries.contains_key(id)).map(|(id, car)| (*id, car)).collect()
    }

    /// Attach only fresh replay evidence. No field, clock or replay camera is inferred from player physics.
    pub fn apply(&self, frame: &mut TelemetryData, now: f64) -> bool {
        if !self.registered || !self.fresh(now) || !self.replay {
            return false;
        }
        frame.game_state = GameState::IngameReplay;
        // The SDK's session type Replay says nothing about the underlying event. Keep the native kind if one exists.
        if self.phase == 3 {
            frame.session_state = SessionState::FormationLap;
        } else if self.kind != SessionState::Invalid {
            frame.session_state = self.kind;
        }
        frame.race_state = if (5..=7).contains(&self.phase) { RaceState::Racing } else { RaceState::NotStarted };
        if !self.track.is_empty() {
            frame.track_name = self.track.clone();
        }
        if self.length > 0.0 {
            frame.track_length = self.length;
        }
        frame.participants = self.field(&self.fresh_cars(now), self.length);
        frame.num_participants = frame.participants.iter().filter(|p| p.is_active).count() as i32;
        let focus_car = self.cars.iter().find(|(id, car)| *id == self.focus && now - car.at <= 2.0).map(|(_, car)| car);
        frame.replay = Some(ReplayTelemetry {
            active: Some(true),
            position_seconds: self.replay_seconds,
            timeline_id: format!("ACC:{}:{}:{}", self.event, self.session, self.track),
            focus_id: if self.focus >= 0 { format!("ACC:{}", self.focus) } else { String::new() },
            focus_world_position: focus_car.map(|car| [car.x, 0.0, car.y]),
            focus_distance_meters: focus_car
                .filter(|_| self.length > 0.0)
                .map(|car| car.laps as f64 * self.length as f64 + (car.spline * self.length) as f64),
            field_available: frame.num_participants >= 2 && self.length > 0.0,
            vehicle_telemetry_available: false,
            inputs_available: false,
            wheel_telemetry_available: false,
            ..Default::default()
        });
        frame.viewing_other_car = true;
        true
    }

    /// The track length Broadcasting gave, 0 before it did.
    pub fn track_length(&self) -> f32 {
        if self.registered {
            self.length
        } else {
            0.0
        }
    }

    /// While driving: the field around the player and the session phase, from fresh updates only. The player's own
    /// car stays as shared memory has it (physics, laps, place); the frame's length is only filled where the track
    /// was not known.
    pub fn apply_live(&self, frame: &mut TelemetryData, now: f64) -> bool {
        if !self.registered || self.replay || !self.fresh(now) {
            return false;
        }
        let length = if frame.track_length > 0.0 { frame.track_length } else { self.length };
        let cars = self.fresh_cars(now);
        if !cars.is_empty() {
            frame.participants = self.field(&cars, length);
            let active = frame.participants.iter().filter(|p| p.is_active).count() as i32;
            frame.num_participants = frame.num_participants.max(active);
            let me = frame
                .participants
                .iter()
                .find(|p| p.is_active && p.name == frame.player_name)
                .or_else(|| frame.participants.iter().find(|p| p.is_active && p.race_position == frame.position));
            if let Some(me) = me {
                if frame.car_class.is_empty() {
                    frame.car_class = me.car_class.clone();
                }
            }
        }
        if frame.track_length <= 0.0 && self.length > 0.0 {
            frame.track_length = self.length;
        }
        // The phase says what shared memory cannot: the formation lap, and whether the green flag has come.
        if frame.session_state == SessionState::Race && self.kind == SessionState::Race && self.phase == 3 {
            frame.session_state = SessionState::FormationLap;
        }
        if frame.game_state == GameState::IngamePlaying && (1..=4).contains(&self.phase) {
            frame.race_state = RaceState::NotStarted;
        }
        true
    }

    fn field(&self, cars: &[(i32, &Car)], length: f32) -> Vec<ParticipantData> {
        cars.iter()
            .map(|&(id, car)| {
                let entry = &self.entries[&id];
                // An entry that came again with fewer drivers than this car's update named: no name (the C# indexes).
                let name = entry.drivers.get(car.driver).cloned().unwrap_or_default();
                ParticipantData {
                    vehicle_id: format!("ACC:{id}"),
                    is_active: !name.is_empty(),
                    name,
                    car_name: String::new(),
                    car_class: class_of(entry.model).to_owned(),
                    race_position: car.rank,
                    laps_completed: car.laps,
                    current_lap: car.laps + 1,
                    current_lap_distance: if length > 0.0 { car.spline * length } else { -1.0 },
                    world_position: [car.x, 0.0, car.y],
                    speed: car.speed,
                    race_state: RaceState::Racing,
                    pit_mode: if matches!(car.location, 2..=4) { PitMode::InPit } else { PitMode::None },
                    fastest_lap_time: car.best,
                    last_lap_time: car.last,
                    ..Default::default()
                }
            })
            .collect()
    }

    pub fn reset(&mut self) {
        self.socket = None;
        self.broken = false;
        self.registered = false;
        self.connection = -1;
        self.entries.clear();
        self.entry_ids.clear();
        self.cars.clear();
        self.last_update = None;
        self.track.clear();
        self.length = 0.0;
        self.focus = -1;
        self.replay_seconds = None;
        self.replay = false;
    }
}

/// The class of an ACC car model id (Broadcasting's carModelType), for the class battles of a mixed grid: GT4 50-61,
/// GT2 80-86, the one-make cups, GT3 for the rest.
pub fn class_of(model: i32) -> &'static str {
    match model {
        50..=61 => "GT4",
        80..=86 => "GT2",
        9 | 28 => "CUP",
        18 => "ST",
        26 => "CHL",
        27 => "TCX",
        _ => "GT3",
    }
}

/// The configuration as text: ACC writes it as UTF-16 little-endian without a byte-order mark.
pub(crate) fn read_config(path: &Path) -> std::io::Result<String> {
    Ok(decode_config(&std::fs::read(path)?))
}

fn decode_config(bytes: &[u8]) -> String {
    fn utf16(bytes: &[u8], big_endian: bool) -> String {
        let units: Vec<u16> = bytes
            .chunks_exact(2)
            .map(|pair| if big_endian { u16::from_be_bytes([pair[0], pair[1]]) } else { u16::from_le_bytes([pair[0], pair[1]]) })
            .collect();
        String::from_utf16_lossy(&units)
    }
    match bytes {
        [0xFF, 0xFE, rest @ ..] => utf16(rest, false),
        [0xFE, 0xFF, rest @ ..] => utf16(rest, true),
        [0xEF, 0xBB, 0xBF, rest @ ..] => String::from_utf8_lossy(rest).into_owned(),
        [first, 0, ..] if *first != 0 => utf16(bytes, false),
        _ => String::from_utf8_lossy(bytes).into_owned(),
    }
}

fn write_text(bytes: &mut Vec<u8>, value: &str) {
    bytes.extend_from_slice(&(value.len() as u16).to_le_bytes());
    bytes.extend_from_slice(value.as_bytes());
}

fn register(password: &str) -> Vec<u8> {
    let mut bytes = vec![1u8, 4];
    write_text(&mut bytes, "PitCrew replay commentary");
    write_text(&mut bytes, password);
    bytes.extend_from_slice(&250i32.to_le_bytes());
    write_text(&mut bytes, ""); // no command password; no game-control command exists in this client
    bytes
}

#[cfg(test)]
pub(crate) mod test_packets {
    //! Datagrams as the game sends them, for the tests of the client and of the ACC reader.

    pub fn text(bytes: &mut Vec<u8>, value: &str) {
        bytes.extend_from_slice(&(value.len() as u16).to_le_bytes());
        bytes.extend_from_slice(value.as_bytes());
    }

    pub fn registration(connection: i32, success: bool) -> Vec<u8> {
        let mut b = vec![1u8];
        b.extend_from_slice(&connection.to_le_bytes());
        b.extend_from_slice(&[success as u8, 1]);
        text(&mut b, "");
        b
    }

    pub fn entry_list(connection: i32, ids: &[u16]) -> Vec<u8> {
        let mut b = vec![4u8];
        b.extend_from_slice(&connection.to_le_bytes());
        b.extend_from_slice(&(ids.len() as u16).to_le_bytes());
        for id in ids {
            b.extend_from_slice(&id.to_le_bytes());
        }
        b
    }

    pub fn entry(id: u16, model: u8, drivers: &[(&str, &str)]) -> Vec<u8> {
        let mut b = vec![6u8];
        b.extend_from_slice(&id.to_le_bytes());
        b.push(model);
        text(&mut b, "Team");
        b.extend_from_slice(&(100 + id as i32).to_le_bytes());
        b.extend_from_slice(&[0, 0, 0, 0]); // cup category, current driver, nationality
        b.push(drivers.len() as u8);
        for (first, last) in drivers {
            text(&mut b, first);
            text(&mut b, last);
            text(&mut b, "ABC");
            b.extend_from_slice(&[0, 0, 0]); // category, nationality
        }
        b
    }

    /// `replay_ms`: the replay position when the game is in a replay.
    pub fn realtime(event: u16, session: u16, kind: u8, phase: u8, focus: i32, replay_ms: Option<f32>) -> Vec<u8> {
        let mut b = vec![2u8];
        b.extend_from_slice(&event.to_le_bytes());
        b.extend_from_slice(&session.to_le_bytes());
        b.extend_from_slice(&[kind, phase]);
        b.extend_from_slice(&600000f32.to_le_bytes());
        b.extend_from_slice(&1200000f32.to_le_bytes());
        b.extend_from_slice(&focus.to_le_bytes());
        text(&mut b, "cam set");
        text(&mut b, "cam");
        text(&mut b, "hud");
        b.push(replay_ms.is_some() as u8);
        if let Some(position) = replay_ms {
            b.extend_from_slice(&position.to_le_bytes());
            b.extend_from_slice(&0f32.to_le_bytes());
        }
        b.extend_from_slice(&43200f32.to_le_bytes());
        b.extend_from_slice(&[20, 28, 0, 0, 0]);
        b
    }

    fn lap(b: &mut Vec<u8>, ms: i32, splits: u8) {
        b.extend_from_slice(&ms.to_le_bytes());
        b.extend_from_slice(&[0, 0, 0, 0, splits]);
        for _ in 0..splits {
            b.extend_from_slice(&30000i32.to_le_bytes());
        }
        b.extend_from_slice(&[0, 0, 1, 0]);
    }

    #[allow(clippy::too_many_arguments)]
    pub fn car(id: u16, driver: u16, drivers: u8, x: f32, y: f32, location: u8, kmh: u16, rank: u16, spline: f32, laps: u16) -> Vec<u8> {
        let mut b = vec![3u8];
        b.extend_from_slice(&id.to_le_bytes());
        b.extend_from_slice(&driver.to_le_bytes());
        b.extend_from_slice(&[drivers, 4]);
        b.extend_from_slice(&x.to_le_bytes());
        b.extend_from_slice(&y.to_le_bytes());
        b.extend_from_slice(&0.5f32.to_le_bytes());
        b.push(location);
        b.extend_from_slice(&kmh.to_le_bytes());
        b.extend_from_slice(&rank.to_le_bytes());
        b.extend_from_slice(&rank.to_le_bytes());
        b.extend_from_slice(&rank.to_le_bytes());
        b.extend_from_slice(&spline.to_le_bytes());
        b.extend_from_slice(&laps.to_le_bytes());
        b.extend_from_slice(&(-250i32).to_le_bytes());
        lap(&mut b, 104500, 3);
        lap(&mut b, 105250, 3);
        lap(&mut b, i32::MAX, 0);
        b
    }

    pub fn track(connection: i32, name: &str, metres: i32) -> Vec<u8> {
        let mut b = vec![5u8];
        b.extend_from_slice(&connection.to_le_bytes());
        text(&mut b, name);
        b.extend_from_slice(&7i32.to_le_bytes());
        b.extend_from_slice(&metres.to_le_bytes());
        b
    }
}

#[cfg(test)]
mod tests {
    use super::test_packets as packets;
    use super::*;
    use crate::install::test_dir::TestDir;
    use std::time::Duration;

    fn client() -> AccBroadcastClient {
        AccBroadcastClient::new(Some(PathBuf::from("pitcrew-test-no-such-broadcasting.json")))
    }

    /// Registered, two entries (a GT3 with two drivers, a GT4), the track.
    fn registered() -> AccBroadcastClient {
        let mut c = client();
        assert!(c.process_packet(&packets::registration(7, true), 0.0));
        assert!(c.process_packet(&packets::entry_list(7, &[1, 2]), 0.0));
        assert!(c.process_packet(&packets::entry(1, 20, &[("Andre", "de Jong"), ("Jasper", "Hoogendoorn")]), 0.0));
        assert!(c.process_packet(&packets::entry(2, 55, &[("Pete", "Townsend")]), 0.0));
        assert!(c.process_packet(&packets::track(7, "Zandvoort", 4259), 0.0));
        c
    }

    #[test]
    fn the_registration_request_is_protocol_four_and_read_only() {
        let bytes = register("secret");
        assert_eq!(&bytes[..2], &[1, 4]);
        assert_eq!(u16::from_le_bytes([bytes[2], bytes[3]]), 25);
        assert_eq!(&bytes[4..29], b"PitCrew replay commentary");
        assert_eq!(&bytes[29..37], &[6, 0, b's', b'e', b'c', b'r', b'e', b't']);
        // The update interval in ms, and an empty command password.
        assert_eq!(&bytes[37..], &[250, 0, 0, 0, 0, 0]);
    }

    #[test]
    fn the_configuration_is_read_in_the_encoding_acc_writes() {
        let json = r#"{"updListenerPort": 9000, "connectionPassword": "asd"}"#;
        let utf16: Vec<u8> = json.encode_utf16().flat_map(u16::to_le_bytes).collect();
        assert_eq!(decode_config(&utf16), json);
        let with_mark: Vec<u8> = [0xFF, 0xFE].into_iter().chain(utf16.iter().copied()).collect();
        assert_eq!(decode_config(&with_mark), json);
        let big: Vec<u8> = [0xFE, 0xFF].into_iter().chain(json.encode_utf16().flat_map(u16::to_be_bytes)).collect();
        assert_eq!(decode_config(&big), json);
        assert_eq!(decode_config(json.as_bytes()), json);
        let utf8_mark: Vec<u8> = [0xEF, 0xBB, 0xBF].into_iter().chain(json.bytes()).collect();
        assert_eq!(decode_config(&utf8_mark), json);
        assert_eq!(decode_config(&[]), "");
    }

    #[test]
    fn nothing_is_taken_before_registration_or_from_another_connection() {
        let mut c = client();
        assert!(!c.process_packet(&[], 0.0));
        assert!(!c.process_packet(&[99], 0.0));
        assert!(!c.process_packet(&packets::entry_list(7, &[1]), 0.0));
        assert!(!c.process_packet(&packets::realtime(1, 1, 10, 5, 1, None), 0.0));
        assert!(!c.process_packet(&packets::track(7, "Zandvoort", 4259), 0.0));
        assert!(!c.process_packet(&packets::registration(7, false), 0.0));
        assert!(!c.process_packet(&packets::registration(-1, true), 0.0));
        assert_eq!(c.track_length(), 0.0);

        let mut c = registered();
        assert_eq!(c.track_length(), 4259.0);
        assert!(!c.process_packet(&packets::entry_list(8, &[1]), 0.0));
        assert!(!c.process_packet(&packets::track(8, "Spa", 7004), 0.0));
        assert!(!c.process_packet(&packets::track(7, "Spa", 50), 0.0));
        assert!(!c.process_packet(&packets::track(7, "", 7004), 0.0));
        // An entry that is not on the list, and one with too many drivers.
        assert!(!c.process_packet(&packets::entry(3, 20, &[("A", "B")]), 0.0));
        let many: Vec<(&str, &str)> = (0..17).map(|_| ("A", "B")).collect();
        assert!(!c.process_packet(&packets::entry(1, 20, &many), 0.0));
    }

    #[test]
    fn truncated_and_impossible_datagrams_are_ignored() {
        let mut c = registered();
        let whole = packets::car(1, 0, 2, 10.0, 20.0, 1, 180, 1, 0.5, 3);
        assert!(c.process_packet(&whole, 1.0));
        for cut in 1..whole.len() {
            assert!(!c.process_packet(&whole[..cut], 1.0), "{cut}");
        }
        // A rank of 0, a speed no car reaches, a place outside the lap, a number that is none.
        assert!(!c.process_packet(&packets::car(1, 0, 2, 10.0, 20.0, 1, 180, 0, 0.5, 3), 1.0));
        assert!(!c.process_packet(&packets::car(1, 0, 2, 10.0, 20.0, 1, 900, 1, 0.5, 3), 1.0));
        assert!(!c.process_packet(&packets::car(1, 0, 2, 10.0, 20.0, 1, 180, 1, 1.5, 3), 1.0));
        assert!(!c.process_packet(&packets::car(1, 0, 2, f32::NAN, 20.0, 1, 180, 1, 0.5, 3), 1.0));
        // A text that claims more bytes than the datagram has.
        let mut bad = packets::track(7, "Spa", 7004);
        bad[5] = 200;
        assert!(!c.process_packet(&bad, 1.0));
        // A replay position below zero.
        assert!(!c.process_packet(&packets::realtime(1, 1, 10, 5, 1, Some(-5.0)), 1.0));
        // A car whose driver count is not the entry's: the entries are asked for again.
        assert!(!c.need_entries);
        assert!(!c.process_packet(&packets::car(1, 0, 3, 10.0, 20.0, 1, 180, 1, 0.5, 3), 1.0));
        assert!(c.need_entries);
        assert!(!c.process_packet(&packets::car(9, 0, 1, 10.0, 20.0, 1, 180, 1, 0.5, 3), 1.0));
    }

    #[test]
    fn the_live_field_and_the_session_phase() {
        let mut c = registered();
        assert!(c.process_packet(&packets::realtime(1, 2, 10, 3, 1, None), 10.0));
        assert!(c.process_packet(&packets::car(2, 0, 1, 30.0, 40.0, 2, 72, 2, 0.25, 4), 10.0));
        assert!(c.process_packet(&packets::car(1, 1, 2, 10.0, 20.0, 1, 180, 1, 0.5, 5), 10.0));

        let mut frame = TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            player_name: "Jasper Hoogendoorn".to_owned(),
            position: 1,
            num_participants: 1,
            ..Default::default()
        };
        // Live: nothing for a replay.
        assert!(!c.apply(&mut frame, 10.5));
        assert!(c.apply_live(&mut frame, 10.5));
        // The formation lap, and no green flag yet.
        assert_eq!((frame.session_state, frame.race_state), (SessionState::FormationLap, RaceState::NotStarted));
        assert_eq!((frame.track_length, frame.num_participants, frame.car_class.as_str()), (4259.0, 2, "GT3"));
        // In the order the cars first reported.
        let (first, second) = (&frame.participants[0], &frame.participants[1]);
        assert_eq!((first.vehicle_id.as_str(), first.name.as_str(), first.car_class.as_str()), ("ACC:2", "Pete Townsend", "GT4"));
        assert_eq!((first.race_position, first.laps_completed, first.current_lap, first.pit_mode), (2, 4, 5, PitMode::InPit));
        assert_eq!((first.speed, first.world_position, first.current_lap_distance), (20.0, [30.0, 0.0, 40.0], 0.25 * 4259.0));
        assert_eq!((first.fastest_lap_time, first.last_lap_time, first.race_state), (104.5, 105.25, RaceState::Racing));
        assert_eq!((second.vehicle_id.as_str(), second.name.as_str(), second.pit_mode), ("ACC:1", "Jasper Hoogendoorn", PitMode::None));
        assert!(first.is_active && second.is_active);

        // The frame's own track length is kept and used for the field.
        let mut known = TelemetryData { track_length: 4000.0, game_state: GameState::IngamePlaying, ..Default::default() };
        assert!(c.apply_live(&mut known, 10.5));
        assert_eq!((known.track_length, known.participants[0].current_lap_distance), (4000.0, 1000.0));

        // The green flag: the race state is left as shared memory has it.
        assert!(c.process_packet(&packets::realtime(1, 2, 10, 5, 1, None), 11.0));
        let mut green = TelemetryData { game_state: GameState::IngamePlaying, session_state: SessionState::Race, race_state: RaceState::Racing, ..Default::default() };
        assert!(c.apply_live(&mut green, 11.0));
        assert_eq!((green.session_state, green.race_state), (SessionState::Race, RaceState::Racing));

        // Cars not heard of for two seconds are left out; updates older than two seconds give nothing.
        assert!(c.process_packet(&packets::realtime(1, 2, 10, 5, 1, None), 13.5));
        let mut later = TelemetryData::default();
        assert!(c.apply_live(&mut later, 13.5));
        assert!(later.participants.is_empty());
        assert!(!c.apply_live(&mut later, 16.0));
    }

    #[test]
    fn a_replay_gives_the_field_the_clock_and_the_focused_car() {
        let mut c = registered();
        assert!(c.process_packet(&packets::realtime(3, 1, 14, 6, 2, Some(65000.0)), 20.0));
        assert!(c.process_packet(&packets::car(1, 0, 2, 10.0, 20.0, 1, 180, 1, 0.5, 5), 20.0));
        assert!(c.process_packet(&packets::car(2, 0, 1, 30.0, 40.0, 1, 72, 2, 0.25, 4), 20.0));

        let mut frame = TelemetryData { session_state: SessionState::Qualify, track_name: "zandvoort".to_owned(), ..Default::default() };
        assert!(!c.apply_live(&mut frame, 20.5));
        assert!(c.apply(&mut frame, 20.5));
        // The SDK's session type Replay (14) keeps the native kind; phase 6 is racing.
        assert_eq!((frame.game_state, frame.session_state, frame.race_state), (GameState::IngameReplay, SessionState::Qualify, RaceState::Racing));
        assert_eq!((frame.track_name.as_str(), frame.track_length, frame.num_participants), ("Zandvoort", 4259.0, 2));
        assert!(frame.viewing_other_car);
        let replay = frame.replay.unwrap();
        assert_eq!((replay.active, replay.position_seconds), (Some(true), Some(65.0)));
        assert_eq!((replay.timeline_id.as_str(), replay.focus_id.as_str()), ("ACC:3:1:Zandvoort", "ACC:2"));
        assert_eq!(replay.focus_world_position, Some([30.0, 0.0, 40.0]));
        assert_eq!(replay.focus_distance_meters, Some(4.0 * 4259.0 + (0.25f32 * 4259.0) as f64));
        assert!(replay.field_available && !replay.vehicle_telemetry_available);

        // The replay jumps back: the cars of before are gone until they report again.
        assert!(c.process_packet(&packets::realtime(3, 1, 14, 6, 2, Some(30000.0)), 20.6));
        let mut jumped = TelemetryData::default();
        assert!(c.apply(&mut jumped, 20.6));
        assert!(jumped.participants.is_empty());
        let replay = jumped.replay.take().unwrap();
        assert_eq!((replay.focus_world_position, replay.field_available), (None, false));

        // A new entry list empties the field too, and a reset forgets the registration.
        assert!(c.process_packet(&packets::car(1, 0, 2, 10.0, 20.0, 1, 180, 1, 0.5, 5), 20.7));
        assert!(c.process_packet(&packets::entry_list(7, &[1]), 20.7));
        assert!(c.cars.is_empty() && c.entries.is_empty());
        c.reset();
        assert!(!c.apply(&mut jumped, 20.7));
        assert_eq!(c.track_length(), 0.0);
    }

    #[test]
    fn car_models_have_their_class() {
        assert_eq!((class_of(50), class_of(61), class_of(80), class_of(86)), ("GT4", "GT4", "GT2", "GT2"));
        assert_eq!((class_of(9), class_of(28), class_of(18), class_of(26), class_of(27)), ("CUP", "CUP", "ST", "CHL", "TCX"));
        assert_eq!((class_of(0), class_of(49), class_of(62), class_of(87)), ("GT3", "GT3", "GT3", "GT3"));
    }

    #[test]
    fn registers_with_the_game_over_udp_and_asks_for_the_entries_and_the_track() {
        // A stand-in for the game on a port the system picks.
        let game = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        game.set_read_timeout(Some(Duration::from_secs(2))).unwrap();
        let port = game.local_addr().unwrap().port();
        let dir = TestDir::new("acc-broadcast");
        let json = format!("{{\n    \"updListenerPort\": {port},\n    \"connectionPassword\": \"asd\",\n    \"commandPassword\": \"\"\n}}");
        let utf16: Vec<u8> = json.encode_utf16().flat_map(u16::to_le_bytes).collect();
        let config = dir.file("broadcasting.json", &utf16);

        let mut c = AccBroadcastClient::new(Some(config));
        c.poll(100.0);
        let mut buffer = [0u8; 256];
        let (length, from) = game.recv_from(&mut buffer).unwrap();
        assert_eq!(&buffer[..length], register("asd").as_slice());

        game.send_to(&packets::registration(3, true), from).unwrap();
        // The answer is on its way over loopback: polled until it is in, for at most two seconds.
        for _ in 0..200 {
            c.poll(100.5);
            if c.registered {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        assert!(c.registered);
        let mut asked = Vec::new();
        for _ in 0..2 {
            let (length, _) = game.recv_from(&mut buffer).unwrap();
            asked.push(buffer[..length].to_vec());
        }
        assert_eq!(asked, [vec![10, 3, 0, 0, 0], vec![11, 3, 0, 0, 0]]);

        // Nothing heard for more than ten seconds: the client starts over.
        c.poll(111.0);
        assert!(!c.registered && c.socket.is_none());
    }

    #[test]
    fn no_configuration_means_no_socket() {
        let mut c = client();
        c.poll(0.0);
        assert!(c.socket.is_none());
        // A configuration without a usable port.
        let dir = TestDir::new("acc-broadcast-bad");
        let config = dir.file("broadcasting.json", br#"{"updListenerPort": 0}"#);
        let mut c = AccBroadcastClient::new(Some(config));
        c.poll(0.0);
        assert!(c.socket.is_none());
        let config = dir.file("broken.json", b"{ not json");
        let mut c = AccBroadcastClient::new(Some(config));
        c.poll(0.0);
        assert!(c.socket.is_none());
    }
}
