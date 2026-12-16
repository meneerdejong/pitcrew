//! What the coaching engine uses of the parts of `PitCrew.Services` that are not ported yet, as traits: exactly what
//! is called, nothing more. The real types implement these when they are ported.
//!
//! | C# | here |
//! |---|---|
//! | `TtsService` (the speech queue: speak, queue, reply, urgent, spotter, holds, cut) | [`TtsService`], on top of the corner coach's [`CoachSpeech`] |
//! | `CuePlayer` as the spotter uses it (`StopAll` besides what the corner coach uses) | [`CuePlayer`], on top of [`CuePlayback`] |
//! | `ScreenshotService` (`CaptureAndSaveGameWindow`, `LoadScreenshotBytes`, `WindowTitleFor`) | [`Screenshots`] |
//! | `ForceFeedbackDevices.Attached()` (DirectInput) | [`ForceFeedbackProbe`] |
//! | `SetupCapabilityService` (`IsSignedIn`, `Revision`, `Apply`, `Touch`, `SetAsync`) | [`SetupCapabilityService`] |
//! | `Ocr.SetupScreenWatcher` (`Memory`, `Tick`, `Learned`) | [`SetupScreenWatcher`] |
//! | `DateTime.Now`, `DateTime.UtcNow`, `Stopwatch`, `Environment.TickCount64` | [`EngineClock`] |
//! | `Task.Run` (the screenshot question to the AI) | [`Background`](crate::phrases::Background), the corner coach's |
//!
//! The game audio ducker, the voice chat and the VR and HUD sinks are not called by the engine: they read its public
//! surface (`spotter_mirror`, `upshift_rpm`, the events).

use std::path::Path;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use pitcrew_core::setup::setup_capabilities::SetupCapabilityCar;
use pitcrew_core::setup::screen::SetupScreenMemory;
use pitcrew_core::setup::{Axle, CarSetupProfile, SetupCapabilityState, SetupParam};

use crate::phrases::{CoachSpeech, CuePlayback};

/// The speech service as the engine uses it (`TtsService`), besides what the corner coach uses of it.
pub trait TtsService: CoachSpeech {
    /// `SecondsSinceSpeechEnded`.
    fn seconds_since_speech_ended(&self) -> f64;
    /// `Speak(text, voice, maxWait: .., trigger: ..)`: the ordinary line, at the back of the queue.
    fn speak_line(&self, text: &str, voice: &str, max_wait: Option<f64>, trigger: &str);
    /// `SpeakPreRecorded(path, voice)`: a recorded line of the language pack.
    fn speak_pre_recorded(&self, audio_path: &Path, voice: &str);
    /// The resolved phrase belongs to this exact pack recording.
    fn speak_pack_line(&self, audio_path: &Path, voice: &str, _text: &str) {
        self.speak_pre_recorded(audio_path, voice);
    }
    /// `SpeakReply(text, voice)`: an answer, before the lines that wait.
    fn speak_reply(&self, text: &str, voice: &str);
    /// `SpeakUrgent(text, voice, maxWait)`: before the commentary, cutting it short.
    fn speak_urgent(&self, text: &str, voice: &str, max_wait: Option<f64>);
    /// `SpeakSpotter(text, voice, replaceWaiting, maxWait)`: before everything.
    fn speak_spotter(&self, text: &str, voice: &str, replace_waiting: bool, max_wait: Option<f64>);
    /// `CutVoice(voice)`: what this voice says fades out, gone.
    fn cut_voice(&self, voice: &str);
    /// `Stop()`.
    fn stop(&self);
    /// `SpotterHold`.
    fn spotter_hold(&self) -> bool;
    fn set_spotter_hold(&self, hold: bool);
    /// `UsesPackAudio(coach)`: the coach has the voice the language pack was recorded with.
    fn uses_pack_audio(&self, coach: &str) -> bool;
}

/// The cue player as the spotter uses it (`CuePlayer`).
pub trait CuePlayer: CuePlayback {
    /// `StopAll()`.
    fn stop_all(&self);
}

/// `ScreenshotService` as the screenshot question to the AI uses it.
pub trait Screenshots: Send + Sync {
    /// `ScreenshotService.WindowTitleFor(gameName)`.
    fn window_title_for(&self, game: &str) -> String;
    /// `CaptureAndSaveGameWindow(title)`: the id of the picture, or `None`.
    fn capture_and_save_game_window(&self, title: &str) -> Option<String>;
    /// `LoadScreenshotBytes(id)`.
    fn load_screenshot_bytes(&self, id: &str) -> Option<Vec<u8>>;
}

/// `ForceFeedbackDevices.Attached()`: is a force feedback wheel attached? `None` where that cannot be asked (Linux).
pub type ForceFeedbackProbe = Box<dyn Fn() -> Option<bool>>;

/// `SetupCapabilityService`: what the other drivers know of a car's setup screen.
pub trait SetupCapabilityService {
    fn is_signed_in(&self) -> bool;
    fn revision(&self) -> i32;
    fn apply(&self, profile: &mut CarSetupProfile, car: &SetupCapabilityCar, own: bool);
    fn touch(&self, car: &SetupCapabilityCar);
    /// `SetAsync(identity, param, axle, state)`: not awaited by the engine.
    fn set(&self, car: &SetupCapabilityCar, param: SetupParam, axle: Axle, state: SetupCapabilityState);
}

/// `Ocr.SetupScreenWatcher`: reads the setup screen of AMS2 and RaceRoom.
pub trait SetupScreenWatcher {
    /// `Memory`.
    fn memory(&self) -> &SetupScreenMemory;
    /// `Tick(car, driving)`; true when it raised `Learned` (something new about a car).
    fn tick(&self, car: &SetupCapabilityCar, driving: bool) -> bool;
}

/// The wall clock: seconds since 1970 (UTC). The engine takes `DateTime.Now`, `DateTime.UtcNow`, its stopwatches and
/// `Environment.TickCount64` from it; only differences are used, and the time of day for a proef's week.
pub trait EngineClock: Send + Sync {
    fn now(&self) -> f64;
}

/// The computer's clock.
pub struct SystemClock;

impl EngineClock for SystemClock {
    fn now(&self) -> f64 {
        SystemTime::now().duration_since(UNIX_EPOCH).map_or(0.0, |d| d.as_secs_f64())
    }
}

impl<F: Fn() -> f64 + Send + Sync> EngineClock for F {
    fn now(&self) -> f64 {
        self()
    }
}

pub type SharedClock = Arc<dyn EngineClock>;
