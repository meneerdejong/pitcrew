//! Port of `SharedMemory/LMUSharedMemoryReader.cs` and `SharedMemory/Lmu`.
//!
//! Reads Le Mans Ultimate through the official shared memory of Studio 397 (LMU_Data). No third-party plugin needed:
//! the game makes the map itself.
//!
//! Structure: this file handles connecting, the lock and copying; [`LmuFrameParser`] turns the copy into
//! `TelemetryData` in AMS2's form; [`layout`] holds the offsets, generated from the SDK headers (tools/lmu-layout).
//!
//! Only what is needed is copied (the general part, the scoring of the cars in the session, the player's telemetry):
//! a good 60 kB instead of the full 325 kB, so that the lock - which the game waits for too - is held as short as
//! possible.

mod frame_parser;
pub mod layout;
mod lock;

pub use frame_parser::LmuFrameParser;

use super::bytes::i32_at;
use super::{
    process_check, ConnectionChanged, ConnectionState, GameRunningCheck, InvalidFrame, MapBytes, MapError,
    SharedMemoryMap, TelemetryReader,
};
use crate::models::TelemetryData;
use layout::{root, scoring_block, scoring_info, telem, telemetry_block, vehicle};
use lock::LmuSharedMemoryLock;
use std::time::{SystemTime, UNIX_EPOCH};

const DATA_MAP_NAME: &str = "LMU_Data";
/// The game's process, without .exe.
pub const PROCESS_NAMES: [&str; 1] = ["Le Mans Ultimate"];

const LOCK_TIMEOUT_MS: u32 = 20;
const STALE_FRAME_THRESHOLD: i32 = 40;

/// Why a snapshot could not be taken.
#[derive(Debug, Clone, PartialEq, Eq)]
enum SnapshotError {
    /// Counts/IDs can briefly disagree while the game loads a vehicle/session.
    Invalid(InvalidFrame),
    /// The map cannot be read (any more).
    Map(MapError),
}

impl From<MapError> for SnapshotError {
    fn from(error: MapError) -> Self {
        SnapshotError::Map(error)
    }
}

/// Copies only the parts the parser reads from `view` into `buffer`, each at its own offset. The caller holds the
/// lock.
fn copy_snapshot(view: &(impl MapBytes + ?Sized), buffer: &mut [u8]) -> Result<(), SnapshotError> {
    fn copy(view: &(impl MapBytes + ?Sized), buffer: &mut [u8], offset: usize, length: usize) -> Result<(), MapError> {
        view.read(offset, &mut buffer[offset..offset + length])
    }

    let generic = root::GENERIC;
    copy(view, buffer, generic, root::GENERIC_SIZE)?;

    let info = root::SCORING + scoring_block::SCORING_INFO;
    copy(view, buffer, info, scoring_info::SIZE)?;

    let vehicles = i32_at(buffer, info + scoring_info::NUM_VEHICLES);
    if vehicles < 0 || vehicles > layout::MAX_VEHICLES as i32 {
        return Err(SnapshotError::Invalid(InvalidFrame("LMU scoring vehicle count outside the verified array")));
    }
    let vehicle_start = root::SCORING + scoring_block::VEHICLE_SCORING;
    if vehicles > 0 {
        copy(view, buffer, vehicle_start, vehicles as usize * vehicle::SIZE)?;
    }

    let telemetry = root::TELEMETRY;
    copy(view, buffer, telemetry, telemetry_block::TELEM_INFO)?;
    let player_idx = buffer[telemetry + telemetry_block::PLAYER_VEHICLE_IDX] as usize;
    if buffer[telemetry + telemetry_block::ACTIVE_VEHICLES] as usize > layout::MAX_VEHICLES {
        return Err(SnapshotError::Invalid(InvalidFrame("LMU telemetry vehicle count outside the verified array")));
    }
    let player_has_vehicle = buffer[telemetry + telemetry_block::PLAYER_HAS_VEHICLE] != 0;
    if player_has_vehicle && player_idx >= layout::MAX_VEHICLES {
        return Err(SnapshotError::Invalid(InvalidFrame("LMU player telemetry index outside the verified array")));
    }
    if player_has_vehicle {
        let player = telemetry + telemetry_block::TELEM_INFO + player_idx * telem::SIZE;
        copy(view, buffer, player, telem::SIZE)?;
    }
    Ok(())
}

/// Reads Le Mans Ultimate from the shared memory "LMU_Data".
pub struct LmuSharedMemoryReader {
    map_name: String,
    is_game_running: GameRunningCheck,
    parser: LmuFrameParser,
    buffer: Vec<u8>,
    map: Option<SharedMemoryMap>,
    lock: Option<LmuSharedMemoryLock>,
    connection: ConnectionState,
    stale_frames: i32,
    last_frame: Option<TelemetryData>,
    last_connect_error: Option<String>,
}

impl Default for LmuSharedMemoryReader {
    fn default() -> Self {
        Self::new()
    }
}

impl LmuSharedMemoryReader {
    pub fn new() -> Self {
        Self::with_game_running_check(Box::new(Self::is_game_process_running))
    }

    /// For tests only: replaces the process check.
    pub fn with_game_running_check(is_game_running: GameRunningCheck) -> Self {
        Self::with_source(DATA_MAP_NAME, is_game_running)
    }

    fn with_source(map_name: &str, is_game_running: GameRunningCheck) -> Self {
        Self {
            map_name: map_name.to_owned(),
            is_game_running,
            parser: LmuFrameParser::new(),
            buffer: vec![0; layout::MAP_SIZE],
            map: None,
            lock: None,
            connection: ConnectionState::new(),
            stale_frames: 0,
            last_frame: None,
            last_connect_error: None,
        }
    }

    /// Why the last attempt to connect failed, for a hint in the app.
    pub fn last_connect_error(&self) -> Option<&str> {
        self.last_connect_error.as_deref()
    }

    pub fn is_game_process_running() -> bool {
        process_check::any_running(PROCESS_NAMES)
    }

    /// Copies under the lock only the parts the parser reads. `false`: the lock did not come free in time.
    fn copy_under_lock(&mut self) -> Result<bool, SnapshotError> {
        let Some(map) = self.map.as_mut() else { return Err(MapError::NotFound.into()) };
        if let Some(lock) = &self.lock {
            if !lock.try_enter(LOCK_TIMEOUT_MS) {
                return Ok(false);
            }
        }
        let copied = match map.refresh() {
            Ok(()) => copy_snapshot(&*map, &mut self.buffer),
            Err(error) => Err(error.into()),
        };
        if let Some(lock) = &self.lock {
            lock.exit();
        }
        copied.map(|()| true)
    }

    fn close_handles(&mut self) {
        self.lock = None;
        self.map = None;
    }
}

impl TelemetryReader for LmuSharedMemoryReader {
    fn game_name(&self) -> &'static str {
        "Le Mans Ultimate"
    }

    fn is_connected(&self) -> bool {
        self.connection.is_connected()
    }

    fn set_connection_changed(&mut self, handler: Option<ConnectionChanged>) {
        self.connection.set_handler(handler);
    }

    fn try_connect(&mut self) -> bool {
        if self.connection.is_connected() {
            return true;
        }
        match SharedMemoryMap::open_read(&self.map_name) {
            Ok(map) => {
                if map.len() < layout::MAP_SIZE {
                    // Smaller than the headers say: another LMU version than the layout was generated for. Rather
                    // nothing than reading nonsense.
                    self.last_connect_error = Some(format!("LMU_Data is {} bytes, verwacht {}", map.len(), layout::MAP_SIZE));
                    self.close_handles();
                    return false;
                }
                self.map = Some(map);
                // Without a lock (none found) the map is read without one.
                self.lock = LmuSharedMemoryLock::try_open();

                self.parser.reset();
                self.stale_frames = 0;
                self.last_frame = None;
                self.last_connect_error = None;
            }
            Err(MapError::NotFound) => {
                self.last_connect_error = Some("LMU_Data bestaat niet (nog)".to_owned());
                self.close_handles();
                return false;
            }
            Err(error) => {
                self.last_connect_error = Some(error.to_string());
                self.close_handles();
                return false;
            }
        }
        self.connection.set(true);
        true
    }

    fn disconnect(&mut self) {
        self.close_handles();
        self.last_frame = None;
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        if !self.connection.is_connected() && (!(self.is_game_running)() || !self.try_connect()) {
            return None;
        }
        self.map.as_ref()?;

        let mut gone = false;
        match self.copy_under_lock() {
            // The lock did not come free in time: the previous frame, not "no connection".
            Ok(false) => return self.last_frame.clone(),
            Ok(true) => {
                let observed_at_utc = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0.0, |since| since.as_secs_f64());
                match self.parser.parse(&self.buffer, observed_at_utc) {
                    Ok(frame) => {
                        if self.parser.advanced() {
                            self.stale_frames = 0;
                        } else {
                            self.stale_frames += 1;
                            if self.stale_frames >= STALE_FRAME_THRESHOLD {
                                // Data standing still is normal when paused or in the garage; only disconnect when
                                // the game is really gone.
                                if !(self.is_game_running)() {
                                    gone = true;
                                } else {
                                    self.stale_frames = STALE_FRAME_THRESHOLD / 2;
                                }
                            }
                        }
                        if !gone {
                            self.last_frame = Some(frame);
                        }
                    }
                    // Counts/IDs can briefly disagree while the game loads a vehicle/session. Keep the connection for
                    // the next bounded snapshot, but do not publish mixed/stale player data.
                    Err(_) => return None,
                }
            }
            Err(SnapshotError::Invalid(_)) => return None,
            // A read error: the map is unreadable.
            Err(SnapshotError::Map(_)) => gone = true,
        }

        if gone {
            // Game gone or map unreadable: connection dropped.
            self.disconnect();
            return None;
        }
        self.last_frame.clone()
    }
}

impl Drop for LmuSharedMemoryReader {
    fn drop(&mut self) {
        self.disconnect();
    }
}

#[cfg(test)]
mod tests {
    use super::frame_parser::tests::{frame, put};
    use super::*;

    const TB: usize = root::TELEMETRY;

    #[test]
    fn only_the_parts_the_parser_reads_are_copied() {
        let mut source = frame();
        // Marks outside what is needed: between the blocks, a third scored car (two are in the session) and another
        // car's telemetry slot.
        let between = root::GENERIC + root::GENERIC_SIZE;
        let third_car = root::SCORING + scoring_block::VEHICLE_SCORING + 2 * vehicle::SIZE;
        let other_slot = TB + telemetry_block::TELEM_INFO + 5 * telem::SIZE;
        for mark in [between, third_car, other_slot] {
            source[mark] = 0xAB;
        }
        let mut buffer = vec![0u8; layout::MAP_SIZE];
        copy_snapshot(&source[..], &mut buffer).unwrap();
        assert_eq!((buffer[between], buffer[third_car], buffer[other_slot]), (0, 0, 0));

        // What was copied parses to the same frame as the whole map.
        let whole = LmuFrameParser::new().parse(&source, 5.0).unwrap();
        let copied = LmuFrameParser::new().parse(&buffer, 5.0).unwrap();
        assert_eq!(copied.player_name, whole.player_name);
        assert_eq!(copied.participants, whole.participants);
        assert_eq!(copied.track_limits, whole.track_limits);
        assert_eq!(copied.sequence_number, whole.sequence_number);
    }

    #[test]
    fn counts_outside_the_arrays_stop_the_copy() {
        let mut buffer = vec![0u8; layout::MAP_SIZE];
        let info = root::SCORING + scoring_block::SCORING_INFO;

        let mut source = frame();
        put(&mut source, info + scoring_info::NUM_VEHICLES, 105i32);
        assert!(matches!(copy_snapshot(&source[..], &mut buffer), Err(SnapshotError::Invalid(_))));
        put(&mut source, info + scoring_info::NUM_VEHICLES, -1i32);
        assert!(matches!(copy_snapshot(&source[..], &mut buffer), Err(SnapshotError::Invalid(_))));

        let mut source = frame();
        source[TB + telemetry_block::ACTIVE_VEHICLES] = 105;
        assert!(matches!(copy_snapshot(&source[..], &mut buffer), Err(SnapshotError::Invalid(_))));

        let mut source = frame();
        source[TB + telemetry_block::PLAYER_VEHICLE_IDX] = 104;
        assert!(matches!(copy_snapshot(&source[..], &mut buffer), Err(SnapshotError::Invalid(_))));
        // The same index without a vehicle is the game's "none": nothing of that slot is read.
        source[TB + telemetry_block::PLAYER_HAS_VEHICLE] = 0;
        assert_eq!(copy_snapshot(&source[..], &mut buffer), Ok(()));

        // The last slot of a full field lies inside the map.
        let mut source = frame();
        put(&mut source, info + scoring_info::NUM_VEHICLES, 104i32);
        source[TB + telemetry_block::PLAYER_VEHICLE_IDX] = 103;
        assert_eq!(copy_snapshot(&source[..], &mut buffer), Ok(()));

        // A map that ends early is a read error, not a frame.
        assert!(matches!(copy_snapshot(&frame()[..130_000], &mut buffer), Err(SnapshotError::Map(_))));
    }

    #[test]
    fn without_a_game_there_is_no_frame_and_a_reason() {
        let name = format!("PitCrewRustTest_{}_no_lmu", std::process::id());
        let mut reader = LmuSharedMemoryReader::with_source(&name, Box::new(|| false));
        assert_eq!(reader.game_name(), "Le Mans Ultimate");
        // Not running: not even an attempt.
        assert!(reader.read_telemetry().is_none());
        assert!(reader.last_connect_error().is_none());
        assert!(!reader.try_connect());
        assert_eq!(reader.last_connect_error(), Some("LMU_Data bestaat niet (nog)"));
        assert!(!reader.is_connected());
    }

    #[cfg(windows)]
    #[test]
    fn a_map_of_another_size_is_refused() {
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        let made = TestMap::create("lmu_small", 5000);
        let mut reader = LmuSharedMemoryReader::with_source(&made.name, Box::new(|| true));
        assert!(reader.read_telemetry().is_none());
        assert_eq!(reader.last_connect_error(), Some("LMU_Data is 8192 bytes, verwacht 324824"));
        assert!(!reader.is_connected());
    }

    #[cfg(windows)]
    #[test]
    fn reads_a_map_and_lets_go_when_the_game_is_gone() {
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::{Arc, Mutex};

        let made = TestMap::create("lmu", layout::MAP_SIZE);
        let mut bytes = frame();
        made.write(0, &bytes);

        let running = Arc::new(AtomicBool::new(true));
        let heard = Arc::new(Mutex::new(Vec::new()));
        let (is_running, sink) = (running.clone(), heard.clone());
        let mut reader = LmuSharedMemoryReader::with_source(&made.name, Box::new(move || is_running.load(Ordering::SeqCst)));
        reader.set_connection_changed(Some(Box::new(move |connected| sink.lock().unwrap().push(connected))));

        let first = reader.read_telemetry().unwrap();
        assert!(reader.is_connected() && reader.last_connect_error().is_none());
        assert_eq!((first.track_name.as_str(), first.num_participants, first.sequence_number), ("Test track", 2, 1));
        assert!(first.track_limits.unwrap().observed_at_utc > 1_700_000_000.0);

        // The game writes a new moment: the next frame has it.
        let t = TB + telemetry_block::TELEM_INFO + 2 * telem::SIZE;
        put(&mut bytes, t + telem::ELAPSED_TIME, 100.05f64);
        put(&mut bytes, t + telem::ENGINE_RPM, 7000f64);
        made.write(0, &bytes);
        let second = reader.read_telemetry().unwrap();
        assert_eq!((second.sequence_number, second.rpm), (2, 7000.0));

        // A frame that disagrees with itself (the game loading): no frame, the connection stays.
        made.write(TB + telemetry_block::ACTIVE_VEHICLES, &[255]);
        assert!(reader.read_telemetry().is_none());
        assert!(reader.is_connected());
        made.write(TB + telemetry_block::ACTIVE_VEHICLES, &[3]);

        // Standing still with the game there (paused, the garage): frames keep coming.
        for _ in 0..3 * STALE_FRAME_THRESHOLD {
            assert!(reader.read_telemetry().is_some());
        }
        // The game gone: the reader lets go within the threshold.
        running.store(false, Ordering::SeqCst);
        let mut frames = 0;
        while reader.read_telemetry().is_some() && frames < 2 * STALE_FRAME_THRESHOLD {
            frames += 1;
        }
        assert!(frames < STALE_FRAME_THRESHOLD, "{frames}");
        assert!(!reader.is_connected());
        assert_eq!(*heard.lock().unwrap(), [true, false]);
    }
}
