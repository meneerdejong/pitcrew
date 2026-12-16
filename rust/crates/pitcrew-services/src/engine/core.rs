//! The part of `CoachingEngine.cs` that everything else speaks through: `Speak`, `CanSpeak`, the switches per coach,
//! the clocks, and what the engine raises as events.
//!
//! In the C# the corner coach's voice, the race engineer's output and Fred's air time all hold the engine itself and
//! call back into it. Here they hold this [`Core`] behind a lock instead: the engine keeps the coaches, the core
//! keeps what a line needs to be said (who is on, who is quiet, the gaps between lines, the topics already claimed).
//! The lock is only ever held for one call: nothing that can call back (a coach, the commentary) is called under it.
//!
//! The C# events are values here ([`EngineEvent`]), taken with `CoachingEngine::take_events` in the order they were
//! raised.

use std::collections::{HashMap, HashSet, VecDeque};
use std::path::PathBuf;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};

use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::coaching::{FindingKind, RaceAwareness, SkillRung, SpeechTopics, SpotterCalls, TrackCornerMap};
use pitcrew_core::experiments::{ExperimentEvent, ExperimentOutcome};
use pitcrew_core::models::SessionState;
use pitcrew_core::setup::SetupAdvice;
use pitcrew_core::strategy::{EngineerHistory, EngineerMessage, StrategySnapshot};

use crate::phrases::dotnet::{self, FmtArg};
use crate::phrases::{CarloPhrases, ResponseManager, L};

use super::stand_ins::{SharedClock, TtsService};

/// What the C# engine raises as events, in the order they were raised.
#[derive(Debug, Clone)]
pub enum EngineEvent {
    /// `OnCoachMessage`: a line for the chat window and the log.
    CoachMessage { message: String, persona: String },
    /// `OnPitSetupAdvice`: (trigger, message) pairs for the dashboard.
    PitSetupAdvice(Vec<(String, String)>),
    /// `OnCarloSetupAdvice`.
    CarloSetupAdvice(SetupAdvice),
    /// `OnCarloStrategy`.
    CarloStrategy(StrategySnapshot),
    /// `OnCarloMeasurement`.
    CarloMeasurement(EngineerHistory),
    /// `OnCornerMapReady`.
    CornerMapReady(Arc<TrackCornerMap>),
    /// `OnAwareness`: every call, also the ones not spoken, for the log.
    Awareness(String),
    /// `OnSpotter`.
    Spotter(String),
    /// `OnExperimentEvent`.
    Experiment(ExperimentEvent),
    /// `OnExperimentDone`.
    ExperimentDone(ExperimentOutcome),
    /// `OnCoachFocus`.
    CoachFocus { turn: i32, kind: FindingKind, rung: SkillRung },
    /// A line for sync.log (`AppLog.Sync.Append`), without the C#'s `[HH:mm:ss.fff] ` in front and the line end
    /// behind: the app's log adds them.
    SyncLog(String),
}

/// Minimum time between any two messages (s).
pub(super) const MIN_MESSAGE_INTERVAL: f64 = 12.0;
/// Minimum time between two messages of the same type.
const MIN_SAME_TYPE_INTERVAL: f64 = 60.0;
const MAX_RECENT_MESSAGES: usize = 6;
/// The same tip not within two and a half minutes.
const RECENT_MESSAGE_COOLDOWN: f64 = 150.0;
const GREETING_MAX_WAIT_SECONDS: f64 = 6.0;
const QUIET_SECONDS_WITHOUT_LAPS: f64 = 90.0;
const QUIET_MAX_SECONDS: f64 = 600.0;
/// `CoachingEngine.MaxHoldSeconds`.
pub const MAX_HOLD_SECONDS: f64 = 8.0;

const KART_SILENT: [&str; 23] = [
    "fuel", "pit", "stint", "ce_plan", "ce_prerace", "ce_stop", "tyres_cold", "tyres_optimal", "tyres_hot",
    "tyres_critical", "tyres_rear", "tyres_front", "tyre_temp", "tyre_compound", "brake_temp", "brake_bias", "wing",
    "ride_height", "setup", "ce_why_topgear", "ce_do_gearratios", "ce_do_brakepressure", "ce_ok_tyres",
];

/// `string.Contains(part, StringComparison.OrdinalIgnoreCase)` for the ASCII keys of the triggers.
fn contains_ignore_case(text: &str, part: &str) -> bool {
    text.to_ascii_lowercase().contains(&part.to_ascii_lowercase())
}

/// What the last frame gave for the talk-back's lap count (`_talkBackTick`, the part `TalkBackProgress` reads).
#[derive(Debug, Clone, Copy)]
pub(super) struct TickProgress {
    pub track_length: f32,
    pub laps_completed: i32,
    pub lap_distance: f32,
    pub at: f64,
}

/// The pre-recorded lines of the language pack as `Speak` uses them (`LanguagePackManager.CurrentLanguage` and
/// `GetAudioPath`).
pub(super) struct PackAudio {
    pub current_language: Box<dyn Fn() -> String + Send>,
    pub audio_path: Box<dyn Fn(&str, &str, i32) -> Option<PathBuf> + Send>,
}

pub(super) struct Core {
    pub responses: Arc<ResponseManager>,
    pub tts: Arc<dyn TtsService>,
    pub pack_audio: Option<PackAudio>,
    pub wall: SharedClock,
    /// When the engine was made: its two stopwatches (`_cornerClock`, `_engineerClock`) start there.
    pub created_at: f64,
    /// `SpeechClock`.
    pub speech_clock: Option<Box<dyn Fn() -> f64 + Send>>,
    /// `CornerClock`.
    pub corner_clock: Option<Box<dyn Fn() -> f32 + Send>>,
    pub random: DotNetRandom,

    pub tts_enabled: bool,
    pub jack_enabled: bool,
    pub carlo_enabled: bool,
    pub fred_enabled: bool,
    pub session_frequency: HashMap<String, i32>,
    pub session_type: SessionState,
    pub is_kart: bool,
    pub single_gear: bool,

    /// `ReplayWatching || ReplayViewingOverride`, kept by the engine.
    pub replay_silences: bool,

    pub last_coach_message: f64,
    /// When Jack or Carlo last said something (not Fred's commentary, which fills every quiet moment).
    pub last_instruction_at: f64,
    pub last_message_type: String,
    recent_messages: VecDeque<(String, f64)>,
    /// The last line each coach said through `speak`: its trigger and time.
    pub last_spoken: Vec<(String, String, f64)>,
    pub muted: HashSet<String>,
    pub quiet: Vec<(String, f32, f64)>,
    pub tick: Option<TickProgress>,
    pub topics: SpeechTopics,

    // What the engine keeps up to date of its coaches, for the lines said from inside them.
    pub cue_window_active: bool,
    pub has_corner_voice: bool,
    pub spotter_enabled: bool,
    pub spotter_spoken: bool,
    pub spotter_calls: SpotterCalls,
    pub spotter_alongside: bool,
    pub alongside_since: f64,
    pub hold_race_tips: bool,
    pub hold_new_work: bool,
    /// `_raceTipAt`: when Jack last gave a race tip (the coaches' clock).
    pub race_tip_at: f64,

    // Carlo's queue (CoachingEngine.Carlo.cs).
    pub carlo_queue: Vec<(EngineerMessage, f32)>,
    pub engineer_silent: bool,
    pub carlo_phrases: Option<Arc<CarloPhrases>>,

    events: Vec<EngineEvent>,
}

pub(super) type SharedCore = Arc<Mutex<Core>>;

pub(super) fn lock(core: &SharedCore) -> MutexGuard<'_, Core> {
    core.lock().unwrap_or_else(PoisonError::into_inner)
}

/// The corner map the coaches name places from, shared with Carlo's phrases and Fred.
pub(super) type MapShare = Arc<Mutex<Option<Arc<TrackCornerMap>>>>;

impl Core {
    pub fn new(responses: Arc<ResponseManager>, tts: Arc<dyn TtsService>, wall: SharedClock, random: DotNetRandom) -> Self {
        let created_at = wall.now();
        Core {
            responses,
            tts,
            pack_audio: None,
            wall,
            created_at,
            speech_clock: None,
            corner_clock: None,
            random,
            tts_enabled: true,
            jack_enabled: true,
            carlo_enabled: true,
            fred_enabled: true,
            session_frequency: HashMap::new(),
            session_type: SessionState::default(),
            is_kart: false,
            single_gear: false,
            replay_silences: false,
            last_coach_message: f64::NEG_INFINITY,
            last_instruction_at: f64::NEG_INFINITY,
            last_message_type: String::new(),
            recent_messages: VecDeque::new(),
            last_spoken: Vec::new(),
            muted: HashSet::new(),
            quiet: Vec::new(),
            tick: None,
            topics: SpeechTopics::new(),
            cue_window_active: false,
            has_corner_voice: false,
            spotter_enabled: true,
            spotter_spoken: true,
            spotter_calls: SpotterCalls::default(),
            spotter_alongside: false,
            alongside_since: f64::NAN,
            hold_race_tips: false,
            hold_new_work: false,
            race_tip_at: f64::NEG_INFINITY,
            carlo_queue: Vec::new(),
            engineer_silent: false,
            carlo_phrases: None,
            events: Vec::new(),
        }
    }

    // ── Events ──

    pub fn emit(&mut self, event: EngineEvent) {
        // Events nobody takes are not kept without end.
        if self.events.len() >= 16384 {
            self.events.drain(..8192);
        }
        self.events.push(event);
    }

    pub fn coach_message(&mut self, message: &str, persona: &str) {
        self.emit(EngineEvent::CoachMessage { message: message.to_string(), persona: persona.to_string() });
    }

    pub fn awareness(&mut self, line: String) {
        self.emit(EngineEvent::Awareness(line));
    }

    pub fn sync_log(&mut self, line: String) {
        self.emit(EngineEvent::SyncLog(line));
    }

    pub fn take_events(&mut self) -> Vec<EngineEvent> {
        std::mem::take(&mut self.events)
    }

    // ── Clocks ──

    /// `SpeechNow`: the clock of the gaps between spoken lines.
    pub fn speech_now(&self) -> f64 {
        self.speech_clock.as_ref().map_or_else(|| self.wall.now(), |clock| clock())
    }

    /// `CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds`: the coaches' clock (`PracticeNow`,
    /// `SpotterClock`).
    pub fn coach_now(&self) -> f64 {
        self.corner_clock.as_ref().map_or_else(|| self.wall.now() - self.created_at, |clock| f64::from(clock()))
    }

    /// The same clock as the corner coach is given it: `CornerClock?.Invoke() ?? (float)_cornerClock.Elapsed.TotalSeconds`.
    pub fn coach_now_f32(&self) -> f32 {
        self.corner_clock.as_ref().map_or_else(|| (self.wall.now() - self.created_at) as f32, |clock| clock())
    }

    // ── Who may talk ──

    /// `GetSessionFrequency`.
    pub fn frequency(&self, coach: &str, session_key: &str) -> i32 {
        self.session_frequency.get(&format!("{coach}_{session_key}")).copied().unwrap_or(100)
    }

    /// `GetCurrentFrequency`.
    pub fn current_frequency(&self, coach: &str) -> i32 {
        let key = match self.session_type {
            SessionState::Practice | SessionState::Test => "Practice",
            SessionState::Qualify => "Qualify",
            // the formation lap used the practice slider
            SessionState::Race | SessionState::FormationLap => "Race",
            SessionState::TimeAttack => "TimeAttack",
            _ => "Practice",
        };
        self.frequency(coach, key)
    }

    pub fn coach_on(&self, coach: &str) -> bool {
        match coach {
            "Jack" => self.jack_enabled,
            "Carlo" => self.carlo_enabled,
            "Fred" => self.fred_enabled,
            _ => false,
        }
    }

    /// `TalkBackProgress`: laps driven as a number (12.4), or -1 without a lap distance.
    pub fn talk_back_progress(&self) -> f32 {
        match self.tick {
            Some(t) if t.track_length > 0.0 && self.wall.now() - t.at <= 5.0 => {
                t.laps_completed as f32 + (t.lap_distance / t.track_length).clamp(0.0, 0.999)
            }
            _ => -1.0,
        }
    }

    /// `IsQuiet`: the driver asked this coach to keep quiet, and the lap is not over yet.
    pub fn is_quiet(&mut self, voice: &str) -> bool {
        let Some(index) = self.quiet.iter().position(|(coach, _, _)| coach == voice) else {
            return false;
        };
        let (_, progress, since) = self.quiet[index];
        let age = self.wall.now() - since;
        let now = self.talk_back_progress();
        let over = age > QUIET_MAX_SECONDS
            || if progress >= 0.0 && now >= 0.0 { now >= progress + 1.0 || now < progress } else { age > QUIET_SECONDS_WITHOUT_LAPS };
        if !over {
            return true;
        }
        self.quiet.remove(index);
        self.sync_log(format!("TalkBack: {voice} may talk again"));
        false
    }

    /// `CornerCoachVoice.CanTalk` as the engine sets it.
    pub fn jack_can_talk(&mut self) -> bool {
        self.tts_enabled && self.jack_enabled && self.current_frequency("Jack") > 0 && !self.is_quiet("Jack")
    }

    /// `CueWindowHolds`: Jack counts down to a corner and nobody talks through it. Not when Jack cannot talk: then
    /// the count-down is silent and holds nobody.
    pub fn cue_window_holds(&mut self) -> bool {
        self.cue_window_active && (!self.has_corner_voice || self.jack_can_talk())
    }

    /// `SpotterHolding`: a car is alongside and the spotter has the air.
    pub fn spotter_holding(&self) -> bool {
        if !self.spotter_enabled
            || !self.spotter_spoken
            || !self.tts_enabled
            || !self.spotter_alongside
            || !self.spotter_calls.has_flag(SpotterCalls::Sides)
        {
            return false;
        }
        self.alongside_since.is_nan() || self.coach_now() - self.alongside_since < MAX_HOLD_SECONDS
    }

    /// `SilencedForThisCar`: lines that make no sense for this car (a kart has no fuel strategy, a car with one gear
    /// gets no shift advice). Carlo's race-engineer lines come as "carlo_" + their key.
    pub fn silenced_for_this_car(&self, message_type: &str) -> bool {
        let key = message_type.strip_prefix("carlo_").unwrap_or(message_type);
        if self.single_gear && contains_ignore_case(key, "gear") {
            return true;
        }
        if !self.is_kart {
            return false;
        }
        KART_SILENT.iter().any(|part| contains_ignore_case(key, part))
    }

    pub fn is_muted(&self, key: &str) -> bool {
        self.muted.contains(key)
    }

    /// `CanSpeak`: has enough time passed since the last message?
    pub fn can_speak(&mut self, message_type: &str) -> bool {
        // Jack counts down to a corner, or a car is alongside: nobody talks through it.
        if self.cue_window_holds() || self.spotter_holding() {
            return false;
        }
        let now = self.speech_now();
        let since_last = now - self.last_coach_message;
        if since_last < MIN_MESSAGE_INTERVAL {
            return false;
        }
        if self.last_message_type == message_type && since_last < MIN_SAME_TYPE_INTERVAL {
            return false;
        }
        !self.recent_messages.iter().any(|(kind, at)| kind == message_type && now - at < RECENT_MESSAGE_COOLDOWN)
    }

    fn remember_recent(&mut self, message_type: &str, now: f64) {
        self.recent_messages.push_back((message_type.to_string(), now));
        while self.recent_messages.len() > MAX_RECENT_MESSAGES {
            self.recent_messages.pop_front();
        }
    }

    /// `Speak`. `essential`: a line the driver asked for (the proef of the week): the per-session frequency of the
    /// coach does not drop it at random; at 0% it stays silent as always.
    pub fn speak(&mut self, message: &str, voice: &str, message_type: &str, essential: bool) -> bool {
        if self.replay_silences || !self.tts_enabled {
            return false;
        }
        let message = L::agree(message);

        // Check if this persona is enabled (any other voice has no switch)
        if matches!(voice, "Jack" | "Carlo" | "Fred") && !self.coach_on(voice) {
            return false;
        }
        if self.silenced_for_this_car(message_type) {
            return false;
        }
        // the driver asked not to hear it again (CoachingEngine.Chat)
        if self.is_muted(message_type) {
            return false;
        }
        // The driver asked for a quiet lap (TalkBack). Carlo's race-engineer lines ("carlo_...") are sorted in his
        // own queue: the stop calls still go.
        if !message_type.starts_with("carlo_") && self.is_quiet(voice) {
            return false;
        }

        // Per-session frequency gate (0 = silent in this session, 100 = always)
        let freq = self.current_frequency(voice);
        if freq <= 0 {
            return false;
        }
        if freq < 100 && !essential && self.random.next_max(100) >= freq {
            return false;
        }

        // Another coach said these very words a moment ago
        let spotter_clock = self.coach_now();
        if !self.topics.try_claim_text(&message, voice, spotter_clock) {
            return false;
        }

        let now = self.speech_now();
        self.last_coach_message = now;
        if matches!(voice, "Jack" | "Carlo") {
            self.last_instruction_at = now;
        }
        self.last_message_type = message_type.to_string();
        match self.last_spoken.iter_mut().find(|(coach, _, _)| coach == voice) {
            Some(entry) => *entry = (voice.to_string(), message_type.to_string(), now),
            None => self.last_spoken.push((voice.to_string(), message_type.to_string(), now)),
        }
        self.remember_recent(message_type, now);

        // Visual notification with persona info
        self.coach_message(&message, voice);

        // Audio - hybrid playback: pre-recorded audio from the language pack for a coach with a Piper voice (it was
        // made with one), else the line spoken now
        if self.tts.speech_available() || self.pack_audio.is_some() {
            let mut audio_path: Option<PathBuf> = None;
            if let Some(pack) = &self.pack_audio {
                let r = &self.responses;
                if self.tts.uses_pack_audio(voice)
                    && r.last_chosen_has_audio()
                    && r.last_chosen_is_static()
                    && r.last_chosen_coach() == voice
                    && r.last_chosen_trigger() == message_type
                    && r.last_chosen_text() == message
                    && r.last_chosen_language() == (pack.current_language)()
                {
                    audio_path = (pack.audio_path)(voice, message_type, r.last_chosen_variant_index());
                }
            }
            self.responses.forget_last_choice();

            if let Some(path) = audio_path {
                // Fast path: play pre-recorded audio directly
                self.tts.speak_pack_line(&path, voice, &message);
            } else if self.tts.speech_available() {
                // A greeting is chit-chat: when it cannot be said within a few seconds it goes.
                let max_wait = is_greeting(message_type).then_some(GREETING_MAX_WAIT_SECONDS);
                self.tts.speak_line(&message, voice, max_wait, message_type);
            }
        }
        true
    }

    /// `ClaimTopic`: may another coach say this, or did someone (the spotter) say it already? Claims it when they may.
    pub fn claim_topic(&mut self, topic: &str, coach: &str, window: f64) -> bool {
        let now = self.coach_now();
        self.topics.try_claim(topic, coach, now, window)
    }

    /// `ClaimOnce`: nobody (the same coach included) said this in the last 20 s: claimed.
    fn claim_once(&mut self, topic: &str, coach: &str) -> bool {
        let now = self.coach_now();
        if self.topics.said_within(topic, now, 20.0) {
            return false;
        }
        self.topics.try_claim(topic, coach, now, 20.0)
    }

    /// `SpeakAwareness`: like `speak`, without the waiting between lines: a flag is said when it is shown. The coach
    /// must be on and not silenced for this session; the "how often" setting does not drop it.
    pub fn speak_awareness(&mut self, message: &str, voice: &str, message_type: &str, urgent: bool) -> bool {
        if !self.tts_enabled {
            return false;
        }
        let flag = RaceAwareness::is_spotter_flag(message_type);
        if flag && (!self.spotter_enabled || !self.spotter_spoken || !self.spotter_calls.has_flag(SpotterCalls::Flags)) {
            return false;
        }
        // A spotter flag is Carlo's voice, but his switch as spotter decides it, not his race-engineer switch
        if !flag && voice == "Jack" && !self.jack_enabled {
            return false;
        }
        if !flag && voice == "Carlo" && !self.carlo_enabled {
            return false;
        }
        if !flag && self.current_frequency(voice) <= 0 {
            return false;
        }
        if self.silenced_for_this_car(message_type) {
            return false;
        }
        // a quiet lap the driver asked for (TalkBack); flags still come
        if !urgent && self.is_quiet(voice) {
            return false;
        }
        // The white flag for a slow car: the spotter may just have called it. The blue flag right after his "faster
        // car behind" says it twice.
        if message_type == "aw_flag_slow_car" && !self.claim_once(SpeechTopics::HAZARD_AHEAD, voice) {
            return false;
        }
        if message_type == "aw_flag_blue" && !self.claim_once(SpeechTopics::FASTER_BEHIND, voice) {
            return false;
        }
        let message = L::agree(message);
        let spotter_clock = self.coach_now();
        if !self.topics.try_claim_text(&message, voice, spotter_clock) {
            return false;
        }

        let now = self.speech_now();
        self.last_coach_message = now;
        if matches!(voice, "Jack" | "Carlo") {
            self.last_instruction_at = now;
        }
        self.last_message_type = message_type.to_string();
        self.remember_recent(message_type, now);

        self.coach_message(&message, voice);
        if self.tts.speech_available() {
            // A penalty is still to serve laps later: it waits its turn longer than a flag.
            if urgent {
                self.tts.speak_urgent(&message, voice, message_type.starts_with("aw_penalty_").then_some(30.0));
            } else {
                self.tts.speak_queued(&message, voice, None);
            }
        }
        true
    }

    /// `SayReply`: an answer, shown and logged like any line, spoken before the lines that wait.
    pub fn say_reply(&mut self, text: &str, voice: &str) -> bool {
        if dotnet::is_blank(text) {
            return false;
        }
        let text = L::agree(text);
        self.last_coach_message = self.speech_now();
        self.coach_message(&text, voice);
        if self.tts_enabled && self.tts.speech_available() {
            self.tts.speak_reply(&text, voice);
        }
        true
    }

    /// `GetRandomResponse` and, when there is a line, `Speak`.
    pub fn say_line(&mut self, voice: &str, trigger: &str) -> bool {
        let message = self.responses.get_random_response(voice, trigger);
        !message.is_empty() && self.speak(&message, voice, trigger, false)
    }
}

fn is_greeting(message_type: &str) -> bool {
    contains_ignore_case(message_type, "intro") || message_type == "startup"
}

/// `SafeFormat`: fills in a coach text, or `None` when the text does not fit its values (more placeholders than
/// values): the coach is silent that once.
pub(super) fn safe_format(template: &str, values: &[FmtArg]) -> Option<String> {
    dotnet::format(L::culture(), template, values).ok()
}

/// `string.Format(L.Culture, ...)` where the C# does not catch a text that does not fit: the engine would throw
/// there; here the text is left as it is.
pub(super) fn format_or_template(template: &str, values: &[FmtArg]) -> String {
    safe_format(template, values).unwrap_or_else(|| template.to_string())
}

/// A number as an interpolated string writes it in the logs (`{value:F1}`): in the current culture, which the app
/// sets to its language (`LocalizationService.SetLanguage`), so "1,5" in Dutch.
pub(super) fn fixed(value: f64, spec: &str) -> String {
    dotnet::f64_to_string(value, spec, L::culture()).unwrap_or_default()
}

/// `{value:F1}` of a float.
pub(super) fn fixed32(value: f32, spec: &str) -> String {
    dotnet::f32_to_string(value, spec, L::culture()).unwrap_or_default()
}

/// `{value:P0}` or `{value:P1}` in the current culture: "12%" in English and Dutch, "12 %" in German (and in the
/// invariant culture of a tool).
pub(super) fn percent(value: f64, decimals: usize) -> String {
    let invariant = format!(
        "{} %",
        dotnet::f64_to_string(value * 100.0, &format!("F{decimals}"), dotnet::Culture::of("en")).unwrap_or_default()
    );
    pitcrew_core::dotnet::current_culture::localize(&invariant)
}

/// `Math.Round(value, digits)` of a double: to the nearest, halves to even.
pub(super) fn round_to(value: f64, digits: i32) -> f64 {
    let power = 10f64.powi(digits);
    (value * power).round_ties_even() / power
}
