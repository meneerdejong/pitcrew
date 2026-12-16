//! The game readers (port of PitCrew.Core/SharedMemory).
//!
//! The foundation every reader stands on:
//! - [`TelemetryReader`]: what a reader is (connect, read a frame, tell when the connection changes), with
//!   [`ConnectionState`] for the bookkeeping, and [`VehicleStateSource`] for the extra a game tells about the car.
//! - [`SharedMemoryMap`]: a game's named shared memory, read-only; [`MapBytes`] to copy bytes out of it (or out of a
//!   slice in a test).
//! - [`UdpLatestReceiver`]: the last packet on a UDP port of this computer.
//! - [`process_check`]: is the game running; [`online_lobby`]: the online server as a hash, for the voice rooms.
//! - [`bytes`] and [`enum_cast`]: little-endian numbers, C strings and the game's numbers as the shared enums.
//!
//! A reader is two parts: a parser from bytes to `TelemetryData` that runs on any system, and a thin layer that
//! gets the bytes. Ported so far: Automobilista 2 ([`ams2`]) and Le Mans Ultimate ([`lmu`]).

pub mod ams2;
pub mod bytes;
pub mod enum_cast;
pub mod lmu;
pub mod online_lobby;
pub mod process_check;
mod shared_memory_map;
mod telemetry_reader;
mod udp_latest_receiver;

pub use ams2::{Ams2FrameParser, Ams2SharedMemoryReader};
pub use lmu::{LmuFrameParser, LmuSharedMemoryReader};
pub use shared_memory_map::{MapBytes, MapError, SharedMemoryMap};
pub use telemetry_reader::{
    ConnectionChanged, ConnectionState, GameRunningCheck, InvalidFrame, SimGame, TelemetryReader, VehicleStateSource,
};
pub use udp_latest_receiver::UdpLatestReceiver;

// RaceRoom (API 3.6), BeamNG.drive (the PitCrew bridge's UDP packets), DiRT Rally 2.0 and Richard Burns Rally.
pub mod beamng;
pub mod beamng_packet;
pub mod dirt_rally2;
pub mod raceroom;
pub mod rbr;

pub use beamng::BeamNgUdpReader;
pub use beamng_packet::BeamNgPacket;
pub use dirt_rally2::{DirtRally2UdpReader, RallyCodriverSource, RallyStageSource};
pub use raceroom::{InvalidRaceRoomFrame, RaceRoomFrameParser, RaceRoomNames, RaceRoomSharedMemoryReader};
pub use rbr::{RbrStageState, RbrUdpReader};

// The Assetto Corsa family: Assetto Corsa (with the CSP app's WebSocket link), ACC (with Broadcasting), AC EVO and
// AC Rally. `tyre_wear_scale` is the C# Models/TyreWearScale.cs, here until `crate::models` takes it.
pub mod ac;
pub mod ac_content_names;
pub mod ac_evo;
pub mod ac_lap_validity;
pub mod ac_live_field;
pub mod ac_online_lobby;
mod ac_pages;
pub mod ac_proximity_server;
pub mod ac_replay_field;
mod ac_track_limit;
mod ac_websocket;
pub mod acc;
pub mod acc_broadcast;
pub mod acr;
/// `Models/TyreWearScale.cs`, first ported here with the Assetto Corsa reader; it lives in [`crate::models`].
pub use crate::models::tyre_wear_scale;

pub use ac::{AcFrameParser, AcSharedMemoryReader};
pub use ac_evo::{AcEvoSharedMemoryReader, EvoState};
pub use ac_lap_validity::{AcLapValidityJoiner, AcLapValidityObservation};
pub use ac_live_field::{AcLiveFieldCar, AcLiveFieldSnapshot};
pub use ac_proximity_server::{AcProximityMessage, AcProximityServer};
pub use ac_replay_field::{AcReplayFieldCar, AcReplayFieldSnapshot};
pub use acc::AcCompetizioneSharedMemoryReader;
pub use acc_broadcast::AccBroadcastClient;
pub use acr::{AcrSharedMemoryReader, AcrStageState};
