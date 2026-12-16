//! Coaching with captions and no audio output (for replays and headless sessions).
//! The engine still emits its normal coach events. It never waits for a silent audio device.

use std::path::Path;

use super::stand_ins::TtsService;
use crate::phrases::{CoachSpeech, L};

#[derive(Default)]
pub struct TextOnlySpeech;

impl CoachSpeech for TextOnlySpeech {
    fn voice_key(&self, _coach: &str) -> String {
        String::new()
    }
    fn language(&self) -> String {
        L::lang()
    }
    fn volume(&self) -> f32 {
        0.0
    }
    fn device_number(&self) -> i32 {
        -1
    }
    fn speech_available(&self) -> bool {
        false
    }
    fn running(&self) -> bool {
        false
    }
    fn is_busy(&self) -> bool {
        false
    }
    fn render_wav(&self, _text: &str, _coach: &str) -> Option<Vec<u8>> {
        None
    }
    fn interrupt_current(&self) {}
    fn hold_for(&self, _seconds: f64) {}
    fn speak(&self, _text: &str, _coach: &str, _interrupt: bool) {}
    fn speak_queued(&self, _text: &str, _coach: &str, _max_wait: Option<f64>) {}
    fn set_queue_held(&self, _held: bool) {}
}

impl TtsService for TextOnlySpeech {
    fn seconds_since_speech_ended(&self) -> f64 {
        f64::INFINITY
    }
    fn speak_line(&self, _text: &str, _voice: &str, _max_wait: Option<f64>, _trigger: &str) {}
    fn speak_pre_recorded(&self, _audio_path: &Path, _voice: &str) {}
    fn speak_reply(&self, _text: &str, _voice: &str) {}
    fn speak_urgent(&self, _text: &str, _voice: &str, _max_wait: Option<f64>) {}
    fn speak_spotter(
        &self,
        _text: &str,
        _voice: &str,
        _replace_waiting: bool,
        _max_wait: Option<f64>,
    ) {
    }
    fn cut_voice(&self, _voice: &str) {}
    fn stop(&self) {}
    fn spotter_hold(&self) -> bool {
        false
    }
    fn set_spotter_hold(&self, _hold: bool) {}
    fn uses_pack_audio(&self, _coach: &str) -> bool {
        false
    }
}
