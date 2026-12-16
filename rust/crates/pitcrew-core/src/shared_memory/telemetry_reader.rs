//! Port of `SharedMemory/ITelemetryReader.cs` and `IVehicleStateSource.cs`: what every game reader is.

use crate::destruction::StuntFrame;
use crate::models::{TelemetryData, VehicleDamage};

/// What a reader calls when it connects to its game (`true`) or loses it (`false`): the C# `ConnectionChanged` event.
pub type ConnectionChanged = Box<dyn FnMut(bool) + Send>;

/// The process check a reader asks before it tries to connect; tests replace it.
pub type GameRunningCheck = Box<dyn Fn() -> bool + Send>;

/// A game telemetry reader. Allows switching between different sim racing games (AMS2, AC, BeamNG, etc.).
///
/// How a reader is built: a platform-neutral parser (the game's bytes to [`TelemetryData`], in AMS2's form and
/// units) and a thin layer that gets the bytes ([`SharedMemoryMap`](super::SharedMemoryMap) or
/// [`UdpLatestReceiver`](super::UdpLatestReceiver)). The parser is what the tests pin.
///
/// The C# readers lock inside every call. Here every call that changes the reader takes `&mut self`: whoever shares
/// a reader between threads puts it behind a `Mutex`. A reader is `Send`, so the telemetry loop can own it on its own
/// thread. Dropping a reader disconnects it (the C# `Dispose`).
pub trait TelemetryReader: Send {
    /// Display name of the game (e.g. "Automobilista 2", "Assetto Corsa").
    fn game_name(&self) -> &'static str;

    /// Whether the reader is currently connected to the game's shared memory / data source.
    fn is_connected(&self) -> bool;

    /// Who is told when the connection status changes (connected/disconnected); `None` to tell nobody.
    /// [`ConnectionState`] does the bookkeeping for an implementation.
    fn set_connection_changed(&mut self, handler: Option<ConnectionChanged>);

    /// Try to connect to the game's data source (shared memory, UDP, etc.). `true` when connected, also when it
    /// already was.
    fn try_connect(&mut self) -> bool;

    /// Disconnect from the game's data source.
    fn disconnect(&mut self);

    /// Read current telemetry data from the game. Returns `None` if not connected or data unavailable.
    /// Handles stale data detection and auto-disconnect internally. Called about 20 times a second.
    fn read_telemetry(&mut self) -> Option<TelemetryData>;
}

/// Supported sim racing games.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum SimGame {
    AMS2,
    AssettoCorsaOG,
    LeMansUltimate,
    BeamNG,
}

/// The connected flag of a reader and who to tell when it changes: the handler is called only on a change.
#[derive(Default)]
pub struct ConnectionState {
    connected: bool,
    handler: Option<ConnectionChanged>,
}

impl ConnectionState {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn is_connected(&self) -> bool {
        self.connected
    }

    pub fn set_handler(&mut self, handler: Option<ConnectionChanged>) {
        self.handler = handler;
    }

    /// Sets the flag and tells the handler when it changed. Returns whether it changed.
    pub fn set(&mut self, connected: bool) -> bool {
        if self.connected == connected {
            return false;
        }
        self.connected = connected;
        if let Some(handler) = self.handler.as_mut() {
            handler(connected);
        }
        true
    }
}

/// What a game tells about the car itself besides the ordinary telemetry: damage per part, which wheels touch the
/// ground and how large the wheels are. Only the BeamNG link gives this (PCB3); the drift count, the destruction mode
/// and the choice of the mode read it here.
pub trait VehicleStateSource {
    /// Damage from the last packet; `None` when the game does not know it per part.
    fn damage(&self) -> Option<&VehicleDamage>;

    /// The state of the car for the destruction count; `None` without PCB3.
    fn stunt(&self) -> Option<&StuntFrame>;

    /// Largest wheel radius (m), 0 when unknown. Monster trucks run on about 0.8 m.
    fn wheel_radius(&self) -> f32;
}

/// A frame the parser refuses: counts or ids that disagree, or a copy shorter than the layout (the C#
/// `InvalidDataException`). The reader keeps its connection and gives no frame for this tick.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct InvalidFrame(pub &'static str);

impl std::fmt::Display for InvalidFrame {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.0)
    }
}

impl std::error::Error for InvalidFrame {}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{Arc, Mutex};

    #[test]
    fn the_handler_hears_changes_only() {
        let heard = Arc::new(Mutex::new(Vec::new()));
        let sink = heard.clone();
        let mut state = ConnectionState::new();
        state.set_handler(Some(Box::new(move |connected| sink.lock().unwrap().push(connected))));
        assert!(!state.set(false));
        assert!(state.set(true));
        assert!(!state.set(true));
        assert!(state.is_connected());
        assert!(state.set(false));
        assert_eq!(*heard.lock().unwrap(), [true, false]);
    }
}
