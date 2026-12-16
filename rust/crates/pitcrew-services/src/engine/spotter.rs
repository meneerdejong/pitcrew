//! Port of `CoachingEngine.Spotter.cs`: Carlo as the spotter (`RaceSpotter` in the core): "car left", "three wide",
//! "clear", slow and stopped cars and accidents ahead, and the rivals going in and out of the pits.
//!
//! The calls go before everyone:
//!  - the fixed lines are spoken once per session into clips (Carlo's voice, the coaching language) and played on the
//!    cue player the moment they are called, cutting whatever sounds; until a clip is ready, or for a line with a
//!    name, the speech queue takes it first (`speak_spotter`);
//!  - while a car is alongside nobody else talks: the queue holds, Fred, Carlo and Jack's general tips wait, and
//!    Jack's countdown words are left out. At most [`MAX_HOLD_SECONDS`] at a time;
//!  - what the spotter has said is said: a rival he called into the pits is not called again by Fred, Carlo or Jack's
//!    coaching, and a slow car he called is not called again as a flag (`SpeechTopics`, both ways);
//!  - one switch under Carlo in the Coaches tab, apart from his race-engineer one and his sliders. A driver's "quiet"
//!    for Carlo does not quiet them. The spotter claims topics as "Spotter", not as Carlo.

use std::collections::HashMap;
use std::sync::{Arc, LazyLock, Mutex, PoisonError};

use pitcrew_core::coaching::{DriverNames, MirrorCar, RaceAwareness, SpeechTopics, SpotterCall, SpotterCalls, SpotterKind};
use pitcrew_core::models::{GameState, TelemetryData};

use crate::phrases::{CueClip, L};

use super::core::{fixed, safe_format, EngineEvent};
pub use super::core::MAX_HOLD_SECONDS;
use super::corner_coach::ghosts_only;
use super::CoachingEngine;

const SPOTTER_VOICE: &str = RaceAwareness::SPOTTER_VOICE;
const SPOTTER_TOPIC_OWNER: &str = "Spotter";

/// The spotter's clips, per voice, language and text: one set for the process, as in the C#.
static SPOTTER_CLIPS: LazyLock<Mutex<HashMap<String, CueClip>>> = LazyLock::new(|| Mutex::new(HashMap::new()));

fn clips() -> std::sync::MutexGuard<'static, HashMap<String, CueClip>> {
    SPOTTER_CLIPS.lock().unwrap_or_else(PoisonError::into_inner)
}

/// The triggers of the spotter, in the order of the editor.
pub const SPOTTER_TRIGGERS: [&str; 17] = [
    "spot_car_left",
    "spot_car_right",
    "spot_three_wide_middle",
    "spot_three_wide_left",
    "spot_three_wide_right",
    "spot_still_there",
    "spot_clear_left",
    "spot_clear_right",
    "spot_clear",
    "spot_slow_car_ahead",
    "spot_stopped_ahead",
    "spot_accident_ahead",
    "spot_pit_in",
    "spot_pit_out_ahead",
    "spot_pit_out_behind",
    "spot_faster_behind",
    "spot_faster_class_behind",
];

impl CoachingEngine {
    fn spotter_clip_set(&self) -> String {
        format!("{}|{}", self.tts.voice_key(SPOTTER_VOICE), self.responses.current_language())
    }

    /// The spotter watches the cars around you (the setting): his calls and the glow.
    pub fn spotter_enabled(&self) -> bool {
        self.core().spotter_enabled
    }

    pub fn set_spotter_enabled(&mut self, on: bool) {
        self.core().spotter_enabled = on;
    }

    /// Carlo says the spotter's calls. Off (the test tools): the window glows, nothing is said and nobody waits.
    pub fn spotter_spoken(&self) -> bool {
        self.core().spotter_spoken
    }

    pub fn set_spotter_spoken(&mut self, on: bool) {
        self.core().spotter_spoken = on;
    }

    /// Which calls he makes (the setting).
    pub fn spotter_calls(&self) -> SpotterCalls {
        self.spotter.enabled
    }

    pub fn set_spotter_calls(&mut self, calls: SpotterCalls) {
        self.spotter.enabled = calls;
        self.core().spotter_calls = calls;
    }

    /// The cars around you this frame, where they are and how close: the window's glow.
    pub fn spotter_mirror(&self) -> &[MirrorCar] {
        if self.spotter_live {
            self.spotter.mirror()
        } else {
            &[]
        }
    }

    /// Where a car at that place shows on the HUD's edge (for this car's size).
    pub fn spotter_mirror_point(&self, lon: f32, lat: f32) -> (f32, f32) {
        self.spotter.mirror_point(lon, lat)
    }

    fn spotter_log(&self, line: String) {
        self.core().emit(EngineEvent::Spotter(line));
    }

    /// Every frame of the player's own live driving, as early in the tick as possible: the spotter is the one thing
    /// that may not wait.
    pub fn update_spotter(&mut self, t: &TelemetryData) {
        self.pump();
        let enabled = self.spotter_enabled();
        let live = enabled
            && t.game_state == GameState::IngamePlaying
            && !t.viewing_other_car
            && t.is_racing()
            && !self.drift_mode
            && !self.rally_mode
            && !ghosts_only(t); // a ghost in a time trial is not a car alongside
        self.spotter_live = live;
        if !live {
            if self.spotter.alongside() {
                self.spotter.reset();
            }
            self.release_hold();
            self.sync();
            return;
        }

        if !self.spotter_field_noted {
            // Once a session, for a report of a quiet spotter: did he see any cars at all?
            self.spotter_field_noted = true;
            let others = (t.participants.iter().filter(|p| p.is_active).count() as i32 - 1).max(0);
            let voices = if self.core().tts_enabled { "on" } else { "off" };
            self.spotter_log(format!(
                "Spotter: watching, {others} other cars in the game's field, {} by position only, voices {voices}",
                t.other_cars.len()
            ));
        }

        let now = self.coach_now();
        let calls = self.spotter.update(t, now);
        self.sync();
        for call in calls {
            self.say_spotter(&call, now);
        }

        let alongside = self.spotter.alongside();
        let holding = {
            let mut core = self.core();
            core.spotter_alongside = alongside;
            if alongside {
                if core.alongside_since.is_nan() {
                    core.alongside_since = now;
                }
            } else {
                core.alongside_since = f64::NAN;
            }
            core.spotter_holding()
        };
        self.tts.set_spotter_hold(holding);
    }

    pub(super) fn release_hold(&mut self) {
        self.core().alongside_since = f64::NAN;
        if self.tts.spotter_hold() {
            self.tts.set_spotter_hold(false);
        }
    }

    /// A new session: the spotter forgets the field, the car size is the new car's, his lines are made ready.
    pub(super) fn reset_spotter(&mut self, t: &TelemetryData) {
        self.spotter.reset();
        self.spotter_audio.reset();
        self.spotter.for_car(Self::is_kart(&t.car_class));
        self.spotter_field_noted = false;
        if !self.spotter_enabled() {
            self.spotter_log("Spotter: off (the setting)".to_string());
        }
        self.core().topics.reset();
        self.release_hold();
        self.prepare_spotter_clips();
    }

    /// The spotter's fixed lines, spoken into clips in the background (a few seconds, once per voice and language).
    pub fn prepare_spotter_clips(&mut self) {
        let Some(cues) = self.spotter_cues.clone() else {
            return;
        };
        if !self.tts.speech_available() || !self.spotter_spoken() {
            return;
        }
        cues.ensure_started(self.tts.device_number());
        let clip_set = self.spotter_clip_set();
        self.spotter_clips_for = clip_set.clone();
        // Stored under the text as it is spoken (after L.Agree), the way say_spotter looks it up
        let mut texts: Vec<String> = Vec::new();
        for trigger in SPOTTER_TRIGGERS {
            for text in self.responses.get_all_responses(SPOTTER_VOICE, trigger) {
                if text.is_empty() || text.contains('{') {
                    continue;
                }
                let text = L::agree(&text);
                if !texts.contains(&text) {
                    texts.push(text);
                }
            }
        }
        let (tts, responses) = (self.tts.clone(), self.responses.clone());
        (self.background.run)(Box::new(move || {
            let current = || format!("{}|{}", tts.voice_key(SPOTTER_VOICE), responses.current_language());
            for text in texts {
                // Rendering runs in the background while the player can change language or voice. Never label a clip
                // made under the new settings as one of the old set.
                if current() != clip_set {
                    return;
                }
                let key = format!("{clip_set}|{text}");
                if clips().contains_key(&key) {
                    continue;
                }
                let wav = tts.render_wav(&text, SPOTTER_VOICE);
                if current() != clip_set {
                    return;
                }
                if let Some(clip) = wav.and_then(|wav| cues.load(&wav)) {
                    clips().insert(key, clip);
                }
            }
        }));
    }

    fn say_spotter(&mut self, call: &SpotterCall, now: f64) {
        if !self.spotter_spoken() {
            self.spotter_log(format!("Spotter {}: not said, spoken calls are off ({})", call.trigger, call.why));
            return;
        }
        // Drop reminders and pit-entry news while a clip is playing, before claiming its topic. Side changes,
        // hazards, faster cars and pit exits still interrupt immediately.
        let audio_now = self.wall_now();
        if !self.spotter_audio.should_speak(call, audio_now) {
            self.spotter_log(format!("Spotter {}: not said, another spotter clip is playing ({})", call.trigger, call.why));
            return;
        }
        // Whoever says it first owns it: a rival Fred or Carlo has just called into the pits is not called again
        let topic = match (call.kind, &call.driver) {
            (SpotterKind::Pit, Some(driver)) => {
                Some(if call.trigger == "spot_pit_in" { SpeechTopics::pit_in(driver) } else { SpeechTopics::pit_out(driver) })
            }
            (SpotterKind::Hazard, _) => Some(SpeechTopics::HAZARD_AHEAD.to_string()),
            (SpotterKind::Behind, _) => Some(SpeechTopics::FASTER_BEHIND.to_string()),
            _ => None,
        };
        let lag = (now - call.since) * 1000.0;
        // The blue flag he just called is the same car
        if call.kind == SpotterKind::Behind && self.core().topics.said_within(SpeechTopics::FASTER_BEHIND, now, 20.0) {
            self.spotter_log(format!("Spotter {}: not said, the blue flag was just called ({})", call.trigger, call.why));
            return;
        }
        if let Some(topic) = &topic {
            let window = if call.kind == SpotterKind::Hazard { 20.0 } else { SpeechTopics::TOPIC_SECONDS };
            if !self.core().topics.try_claim(topic, SPOTTER_TOPIC_OWNER, now, window) {
                self.spotter_log(format!("Spotter {}: not said, already said by another coach ({})", call.trigger, call.why));
                return;
            }
        }

        let mut text = self.response(SPOTTER_VOICE, call.trigger);
        // {0}: the surname of a driver, or the class of the faster car (as the game names it)
        if let Some(driver) = call.driver.as_ref().filter(|_| text.contains("{0}")) {
            let name = if call.kind == SpotterKind::Behind { driver.clone() } else { DriverNames::surname(driver) };
            text = safe_format(&text, &[name.into()]).unwrap_or_default();
        }
        if text.is_empty() || text.contains('{') {
            self.spotter_log(format!("Spotter {}: no line ({})", call.trigger, call.why));
            return;
        }
        let text = L::agree(&text);

        let mut how = "not spoken";
        if self.core().tts_enabled && self.tts.speech_available() {
            // Not counted as "a coach just spoke" for the others' pacing: in traffic the spotter calls every few
            // seconds. While a car is alongside they hold anyway.
            let clip = clips().get(&format!("{}|{}", self.spotter_clip_set(), text)).cloned();
            match (self.spotter_cues.clone().filter(|cues| cues.ready()), clip) {
                (Some(cues), Some(clip)) => {
                    // The clip at once: what sounds is cut (said again after), a side call cuts the one before it
                    self.tts.interrupt_current();
                    cues.stop_all();
                    cues.set_volume(self.tts.volume());
                    self.tts.hold_for(f64::from(clip.duration) + 0.15);
                    cues.play(&clip);
                    self.spotter_audio.started(audio_now, f64::from(clip.duration));
                    how = "clip";
                }
                _ => {
                    // No clip: the language or Carlo's voice changed since the session began; make them for the next
                    // call
                    if self.spotter_clips_for != self.spotter_clip_set() {
                        self.prepare_spotter_clips();
                    }
                    let side = call.kind == SpotterKind::Side;
                    self.tts.speak_spotter(&text, SPOTTER_VOICE, side, if side { None } else { Some(6.0) });
                    how = "speech";
                }
            }
        }
        // The sides are not written in the chat (dozens a race); the hazards and the pits are news
        if call.kind != SpotterKind::Side {
            self.core().coach_message(&text, SPOTTER_VOICE);
        }
        self.spotter_log(format!("Spotter {} ({how}, {} ms after the moment): {}", call.trigger, fixed(lag, "F0"), call.why));
    }
}

/// `Arc<dyn CuePlayer>` as the engine keeps it.
pub(super) type SpotterCues = Arc<dyn super::stand_ins::CuePlayer>;
