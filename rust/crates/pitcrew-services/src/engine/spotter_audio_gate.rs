//! Port of `SpotterAudioGate.cs`.

use pitcrew_core::coaching::SpotterCall;

/// Protect a spotter clip from less urgent calls. Safety updates must never wait for audio.
#[derive(Debug, Default)]
pub struct SpotterAudioGate {
    playing_until: f64,
}

impl SpotterAudioGate {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn should_speak(&self, call: &SpotterCall, now: f64) -> bool {
        now >= self.playing_until || (call.trigger != "spot_still_there" && call.trigger != "spot_pit_in")
    }

    pub fn started(&mut self, now: f64, duration: f64) {
        self.playing_until = now + duration.max(0.0);
    }

    pub fn reset(&mut self) {
        self.playing_until = 0.0;
    }
}
