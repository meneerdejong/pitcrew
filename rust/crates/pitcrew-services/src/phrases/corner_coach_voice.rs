//! Port of `CornerCoachVoice.cs`: where the corner coach talks to in the app.
//!
//! Ordinary messages go as text to the chat window and through the voice into the speech queue. What has to sound on
//! the beat (the count-down words and the instruction just before the corner) is spoken ahead of time and played at
//! once through the cue player. During the count-down the speech queue stands still and what sounds is cut off:
//! nothing talks through the count-down.
//!
//! Not ported yet, and stood in for here by what this file uses of them: the speech service (`TtsService`,
//! [`CoachSpeech`]), the cue player (`CuePlayer`, [`CuePlayback`] and [`CueClip`]), the background work
//! (`Task.Run`, `Task.Delay`: [`Background`]) and the app's log (`AppLog.Sync`: [`CornerCoachVoice::log_sink`]). Times
//! are seconds on the engine's speech clock, as everywhere in the Rust core, where the C# has `DateTime`s.
//!
//! The C# takes phrases out of the message it is given (the caller sees them gone); here the message is not changed
//! and the phrases are left out of what is said.

use super::corner_coach_phrases::CornerCoachPhrases;
use super::dotnet;
use pitcrew_core::coaching::{CoachArg, CoachMessage, CornerCoachOutput, CueWord, TrackCornerMap};
use std::any::Any;
use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, LazyLock, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, Instant};

const COACH: &str = "Jack";
const RACE_MOMENT_MAX_WAIT_SECONDS: f64 = 8.0;
const CUE_WORDS: [CueWord; 8] = [
    CueWord::Three,
    CueWord::Two,
    CueWord::One,
    CueWord::Brake,
    CueWord::TurnIn,
    CueWord::Power,
    CueWord::Flat,
    CueWord::Lift,
];

/// What the corner coach uses of the speech service (`TtsService`).
pub trait CoachSpeech: Send + Sync {
    fn voice_key(&self, coach: &str) -> String;
    fn language(&self) -> String;
    fn volume(&self) -> f32;
    fn device_number(&self) -> i32;
    fn speech_available(&self) -> bool;
    /// Optional voice-note context. Only an audible sample confirms the caption.
    fn watch_cue(&self, _coach: &str, _text: &str) -> Option<Arc<CueStart>> {
        None
    }
    /// The brake trainer's synthesized beeps also work without a speech model.
    fn tones_available(&self) -> bool {
        self.speech_available()
    }
    fn running(&self) -> bool;
    fn is_busy(&self) -> bool;
    /// The text spoken by the coach's voice as a WAV file; `None` when that failed. Takes as long as speaking it.
    fn render_wav(&self, text: &str, coach: &str) -> Option<Vec<u8>>;
    fn interrupt_current(&self);
    /// Nothing from the queue for this long (s).
    fn hold_for(&self, seconds: f64);
    fn speak(&self, text: &str, coach: &str, interrupt: bool);
    /// `max_wait`: said within this many seconds or not at all.
    fn speak_queued(&self, text: &str, coach: &str, max_wait: Option<f64>);
    fn set_queue_held(&self, held: bool);
}

/// Shared by the cue mixer and the voice-note history. A zero offset means
/// no audio yet. The mixer is the sole writer and only marks the first sound.
pub struct CueStart {
    pub(crate) queued: Instant,
    offset: AtomicU64,
}

impl CueStart {
    pub(crate) fn new() -> Self {
        Self { queued: Instant::now(), offset: AtomicU64::new(0) }
    }
    pub(crate) fn mark(&self, now: Instant) {
        let nanos = now.saturating_duration_since(self.queued).as_nanos() as u64;
        self.offset.store(nanos.saturating_add(1), Ordering::Release);
    }
    pub(crate) fn played(&self) -> Option<Instant> {
        let nanos = self.offset.load(Ordering::Acquire).checked_sub(1)?;
        self.queued.checked_add(Duration::from_nanos(nanos))
    }
}

/// A sound ready to play at once (the C# `CueClip`).
#[derive(Clone)]
pub struct CueClip {
    /// How long it sounds (s).
    pub duration: f32,
    /// The player's own form of the sound.
    pub sound: Arc<dyn Any + Send + Sync>,
}

/// What the corner coach uses of the cue player (`CuePlayer`).
pub trait CuePlayback: Send + Sync {
    fn ensure_started(&self, device_number: i32);
    fn set_volume(&self, volume: f32);
    fn ready(&self) -> bool;
    fn play(&self, clip: &CueClip);
    /// Pass the exact text rendered into this clip, when it is known.
    fn play_spoken(&self, clip: &CueClip, _coach: &str, _text: &str) {
        self.play(clip);
    }
    /// `CuePlayer.Load`: a WAV file as a clip; `None` when it cannot be read.
    fn load(&self, wav: &[u8]) -> Option<CueClip>;
}

type Work = Box<dyn FnOnce() + Send>;

/// How work is done off the caller's thread.
#[derive(Clone)]
pub struct Background {
    /// `Task.Run`.
    pub run: Arc<dyn Fn(Work) + Send + Sync>,
    /// `Task.Delay(seconds)` and then the work.
    pub after: Arc<dyn Fn(f64, Work) + Send + Sync>,
}

impl Background {
    /// A thread per piece of work.
    pub fn threads() -> Self {
        Self {
            run: Arc::new(|work| {
                std::thread::spawn(work);
            }),
            after: Arc::new(|seconds, work| {
                std::thread::spawn(move || {
                    std::thread::sleep(std::time::Duration::from_secs_f64(seconds));
                    work();
                });
            }),
        }
    }
}

/// Spoken words per voice: with another voice anew. One for all the coaches of the process, as in the C#.
static CUE_CACHE: LazyLock<Mutex<HashMap<String, CueClip>>> = LazyLock::new(|| Mutex::new(HashMap::new()));

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

#[derive(Default)]
struct Prepared {
    signature: String,
    clips: HashMap<i32, (CueClip, Arc<str>)>,
    preparing: HashSet<i32>,
}

pub struct CornerCoachVoice {
    tts: Arc<dyn CoachSpeech>,
    cues: Arc<dyn CuePlayback>,
    phrases: Arc<CornerCoachPhrases>,
    background: Background,
    prepared: Arc<Mutex<Prepared>>,
    hold_watchdog: Arc<AtomicU64>,

    /// Text on screen (chat) and in the coach log.
    pub show: Option<Box<dyn Fn(&str) + Send>>,
    /// May Jack talk now (speech on, Jack on, not set to zero for this session)?
    pub can_talk: Option<Box<dyn Fn() -> bool + Send>>,
    pub map_ready_handler: Option<Box<dyn Fn(&TrackCornerMap) + Send>>,
    /// Until then Jack's general word after a mistake in the race stays unsaid: RaceAwareness has just named the off
    /// or spin itself, with the corner.
    pub quiet_mistakes_until: f64,
    /// The time for the quiet spells and `last_line`: the engine's speech clock (s), so a replay (faster than real
    /// time) keeps them as long as in a drive.
    pub clock: Box<dyn Fn() -> f64 + Send>,
    /// Until then the corner coach's "that corner has caught you out twice" is cut to its cause: awareness just said
    /// the repeat itself.
    pub quiet_repeat_until: f64,
    /// The corner awareness named (as `CornerCoachPhrases::short_name` says it); `None`: any corner.
    pub quiet_repeat_corner: Option<String>,
    /// While true Jack's race tips wait: he has just asked for calm laps.
    pub hold_tips: Option<Box<dyn Fn() -> bool + Send>>,
    /// A race tip was said.
    pub tip_said: Option<Box<dyn Fn() + Send>>,
    /// A line (mute key) the driver asked not to hear again: not said.
    pub muted: Option<Box<dyn Fn(&str) -> bool + Send>>,
    /// A car is alongside and the spotter has the air: no countdown word through it.
    pub spotter_busy: Option<Box<dyn Fn() -> bool + Send>>,
    /// "{0} went into the pits, that place is yours": false when another coach has just called that driver in; the
    /// line is then left out.
    pub claim_pit: Option<Box<dyn Fn(&str) -> bool + Send>>,
    /// The app's log (sync.log): what Jack chose and why, as "Jack: ...".
    pub log_sink: Option<Box<dyn Fn(&str) + Send>>,

    last_line: f64,
    last_key: Option<String>,
}

impl CornerCoachVoice {
    pub fn new(tts: Arc<dyn CoachSpeech>, cues: Arc<dyn CuePlayback>, phrases: Arc<CornerCoachPhrases>) -> Self {
        Self::with_background(tts, cues, phrases, Background::threads())
    }

    pub fn with_background(
        tts: Arc<dyn CoachSpeech>,
        cues: Arc<dyn CuePlayback>,
        phrases: Arc<CornerCoachPhrases>,
        background: Background,
    ) -> Self {
        Self {
            tts,
            cues,
            phrases,
            background,
            prepared: Arc::new(Mutex::new(Prepared::default())),
            hold_watchdog: Arc::new(AtomicU64::new(0)),
            show: None,
            can_talk: None,
            map_ready_handler: None,
            quiet_mistakes_until: f64::NEG_INFINITY,
            clock: Box::new(|| {
                std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0.0, |d| d.as_secs_f64())
            }),
            quiet_repeat_until: f64::NEG_INFINITY,
            quiet_repeat_corner: None,
            hold_tips: None,
            tip_said: None,
            muted: None,
            spotter_busy: None,
            claim_pit: None,
            log_sink: None,
            last_line: f64::NEG_INFINITY,
            last_key: None,
        }
    }

    /// Jack's words for a message (the engine's talk-back answers use them too).
    pub fn phrases(&self) -> &Arc<CornerCoachPhrases> {
        &self.phrases
    }

    /// When the corner coach last said something (a line or a countdown word); negative infinity: never.
    pub fn last_line(&self) -> f64 {
        self.last_line
    }

    /// The last line said, as mute key (what "stop telling me that" mutes).
    pub fn last_key(&self) -> Option<&str> {
        self.last_key.as_deref()
    }

    fn signature(&self) -> String {
        format!("{}|{}", self.tts.voice_key(COACH), self.tts.language())
    }

    fn ensure_prepared_current(&self) {
        let signature = self.signature();
        let mut prepared = lock(&self.prepared);
        if prepared.signature != signature {
            prepared.signature = signature;
            prepared.clips.clear();
            prepared.preparing.clear();
        }
    }

    fn not(flag: &Option<Box<dyn Fn() -> bool + Send>>) -> bool {
        flag.as_ref().is_some_and(|f| !f())
    }

    fn is(flag: &Option<Box<dyn Fn() -> bool + Send>>) -> bool {
        flag.as_ref().is_some_and(|f| f())
    }

    /// Speak the count-down words with Jack's current voice, in the background. At the start of every session; what
    /// is there already is not done again.
    pub fn prepare_cues(&self) {
        self.ensure_prepared_current();
        self.cues.ensure_started(self.tts.device_number());
        self.cues.set_volume(self.tts.volume());
        if !self.tts.speech_available() {
            return;
        }
        let voice = self.tts.voice_key(COACH);
        let lang = self.tts.language();
        let phrases = Arc::clone(&self.phrases);
        let tts = Arc::clone(&self.tts);
        let cues = Arc::clone(&self.cues);
        (self.background.run)(Box::new(move || {
            for word in CUE_WORDS {
                let text = phrases.cue_text(word);
                let key = format!("{voice}|{lang}|{text}");
                if lock(&CUE_CACHE).contains_key(&key) {
                    continue;
                }
                if let Some(clip) = tts.render_wav(&text, COACH).and_then(|wav| cues.load(&wav)) {
                    lock(&CUE_CACHE).insert(key, clip);
                }
            }
        }));
    }

    /// What "stop telling me that" mutes: the first phrase, at the corner it is about. "Brake later into turn 5"
    /// muted leaves "brake later" at the other corners. (A message without phrases, where the C# throws: nothing.)
    pub fn mute_key(message: &CoachMessage) -> String {
        let Some(first) = message.phrases.first() else {
            return String::new();
        };
        let turn = first.args.iter().find_map(|a| match a {
            CoachArg::Turn(turn) => Some(turn),
            _ => None,
        });
        match turn {
            Some(turn) => format!("{}@{}", first.key, CornerCoachPhrases::short_name(&turn.turn)),
            None => first.key.clone(),
        }
    }
}

impl CornerCoachOutput for CornerCoachVoice {
    fn busy(&self) -> bool {
        self.tts.running() && self.tts.is_busy()
    }

    fn estimate(&mut self, message: &CoachMessage) -> f32 {
        self.ensure_prepared_current();
        let clip = lock(&self.prepared).clips.get(&message.id()).map(|(clip, _)| clip.duration);
        clip.unwrap_or_else(|| CornerCoachPhrases::estimate_seconds(&self.phrases.text(message)))
    }

    fn prepare(&mut self, message: &CoachMessage) {
        self.ensure_prepared_current();
        if !self.tts.speech_available() {
            return;
        }
        let id = message.id();
        let signature = {
            let mut prepared = lock(&self.prepared);
            if prepared.clips.contains_key(&id) || !prepared.preparing.insert(id) {
                return;
            }
            prepared.signature.clone()
        };
        let text = self.phrases.text(message);
        let tts = Arc::clone(&self.tts);
        let cues = Arc::clone(&self.cues);
        let state = Arc::clone(&self.prepared);
        (self.background.run)(Box::new(move || {
            let wav = tts.render_wav(&text, COACH);
            let mut prepared = lock(&state);
            if prepared.signature == signature {
                if let Some(clip) = wav.and_then(|wav| cues.load(&wav)) {
                    prepared.clips.insert(id, (clip, text.into()));
                }
            }
            prepared.preparing.remove(&id);
        }));
    }

    fn say(&mut self, message: &CoachMessage) {
        let now = (self.clock)();
        if message.topic == "race-mistake" && now < self.quiet_mistakes_until {
            return;
        }
        let mut message = message.clone();
        if let Some(claim_pit) = &self.claim_pit {
            if message.phrases.iter().any(|p| p.key == "rc_position_pit") {
                message.phrases.retain(|p| {
                    !(p.key == "rc_position_pit" && matches!(p.args.first(), Some(CoachArg::Text(name)) if !claim_pit(name)))
                });
                if message.phrases.is_empty() {
                    return;
                }
            }
        }
        if message.topic == "incident"
            && (self.clock)() < self.quiet_repeat_until
            && self.quiet_repeat_corner.as_ref().is_none_or(|corner| {
                message.phrases.iter().any(|p| {
                    p.key == "cc_repeat_incident"
                        && matches!(p.args.first(), Some(CoachArg::Turn(r)) if CornerCoachPhrases::short_name(&r.turn) == *corner)
                })
            })
        {
            // Awareness has just named the off at this corner: only the cause is new ("too much throttle too early").
            message.phrases.retain(|p| p.key != "cc_repeat_incident" && p.key != "cc_margin");
            if message.phrases.is_empty() {
                return;
            }
        }
        if message.topic == "race-tip" && Self::is(&self.hold_tips) {
            return;
        }
        // A line the driver asked not to hear again this session (talk-back "stop telling me that")
        if let Some(muted) = &self.muted {
            if !message.phrases.is_empty() && muted(&Self::mute_key(&message)) {
                return;
            }
        }
        // The text is made of the phrases the message has now: one taken out above is not said.
        let text = self.phrases.text(&message);
        if dotnet::is_blank(&text) {
            return;
        }
        self.last_line = (self.clock)();
        self.last_key = Some(Self::mute_key(&message));
        if let Some(show) = &self.show {
            show(&text);
        }
        if Self::not(&self.can_talk) {
            return;
        }
        if message.topic == "race-tip" {
            if let Some(tip_said) = &self.tip_said {
                tip_said();
            }
        }

        if message.timed {
            // a cue said late is wrong; the spotter has the air
            if Self::is(&self.spotter_busy) {
                return;
            }
            self.ensure_prepared_current();
            self.tts.interrupt_current();
            let clip = lock(&self.prepared).clips.get(&message.id()).cloned();
            if let Some((clip, rendered)) = clip.filter(|_| self.cues.ready()) {
                self.cues.set_volume(self.tts.volume());
                // nothing from the queue through the cue
                self.tts.hold_for(f64::from(clip.duration) + 0.3);
                self.cues.play_spoken(&clip, COACH, &rendered);
                return;
            }
            // Not spoken ahead yet: then the ordinary way, a little later.
            self.tts.speak(&text, COACH, true);
            return;
        }

        // A place won or lost is about this moment: queued behind Fred it came 21 s late, when the place had long
        // changed again. Said within a few seconds or not at all.
        self.tts.speak_queued(&text, COACH, (message.topic == "race-position").then_some(RACE_MOMENT_MAX_WAIT_SECONDS));
    }

    fn cue(&mut self, word: CueWord) {
        if Self::not(&self.can_talk) || !self.cues.ready() || Self::is(&self.spotter_busy) {
            return;
        }
        let text = self.phrases.cue_text(word);
        let key = format!("{}|{}|{text}", self.tts.voice_key(COACH), self.tts.language());
        let clip = lock(&CUE_CACHE).get(&key).cloned();
        if let Some(clip) = clip {
            self.last_line = (self.clock)();
            // a countdown word is not a line to mute; "stop telling me that" is then not about the one before
            self.last_key = None;
            self.cues.set_volume(self.tts.volume());
            self.tts.hold_for(f64::from(clip.duration) + 0.3);
            self.cues.play_spoken(&clip, COACH, &text);
        }
    }

    fn cue_window(&mut self, active: bool) {
        // A count-down Jack does not say (quiet for a lap, or 0% this session) holds nobody and cuts nobody off.
        let active = active && !Self::not(&self.can_talk);
        self.tts.set_queue_held(active);
        // The watchdog of the window before lapses
        let mine = self.hold_watchdog.fetch_add(1, Ordering::SeqCst) + 1;
        if !active {
            return;
        }

        self.tts.interrupt_current();

        // Safety net: a count-down never takes longer than a few seconds. If the queue stays held after all (session
        // broken off in the middle of a corner), release it after 15 s: otherwise all coaches fall silent.
        let watchdog = Arc::clone(&self.hold_watchdog);
        let tts = Arc::clone(&self.tts);
        (self.background.after)(
            15.0,
            Box::new(move || {
                if watchdog.load(Ordering::SeqCst) == mine {
                    tts.set_queue_held(false);
                }
            }),
        );
    }

    fn map_ready(&mut self, map: &TrackCornerMap) {
        if let Some(handler) = &self.map_ready_handler {
            handler(map);
        }
    }

    /// Also to the app's log, like Carlo: what Jack chose and why (focus, feedback, off the track, traffic).
    fn log(&mut self, text: &str) {
        if let Some(sink) = &self.log_sink {
            sink(&format!("Jack: {text}"));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::phrases::localization_service::test_guard;
    use crate::phrases::response_manager::ResponseManager;
    use pitcrew_core::championship::DotNetRandom;

    #[derive(Default)]
    struct Speech {
        said: Mutex<Vec<String>>,
        available: bool,
    }

    impl Speech {
        fn note(&self, what: String) {
            lock(&self.said).push(what);
        }
        fn take(&self) -> Vec<String> {
            std::mem::take(&mut *lock(&self.said))
        }
    }

    impl CoachSpeech for Speech {
        fn voice_key(&self, coach: &str) -> String {
            format!("voice-{coach}")
        }
        fn language(&self) -> String {
            "en".to_owned()
        }
        fn volume(&self) -> f32 {
            0.8
        }
        fn device_number(&self) -> i32 {
            -1
        }
        fn speech_available(&self) -> bool {
            self.available
        }
        fn running(&self) -> bool {
            true
        }
        fn is_busy(&self) -> bool {
            false
        }
        fn render_wav(&self, text: &str, _: &str) -> Option<Vec<u8>> {
            Some(text.as_bytes().to_vec())
        }
        fn interrupt_current(&self) {
            self.note("interrupt".to_owned());
        }
        fn hold_for(&self, seconds: f64) {
            self.note(format!("hold {seconds:.1}"));
        }
        fn speak(&self, text: &str, _: &str, interrupt: bool) {
            self.note(format!("speak[{interrupt}] {text}"));
        }
        fn speak_queued(&self, text: &str, _: &str, max_wait: Option<f64>) {
            self.note(format!("queued[{max_wait:?}] {text}"));
        }
        fn set_queue_held(&self, held: bool) {
            self.note(format!("held {held}"));
        }
    }

    struct Cues;

    impl CuePlayback for Cues {
        fn ensure_started(&self, _: i32) {}
        fn set_volume(&self, _: f32) {}
        fn ready(&self) -> bool {
            true
        }
        fn play(&self, clip: &CueClip) {
            let text = clip.sound.downcast_ref::<String>().cloned().unwrap_or_default();
            lock(&PLAYED).push(text);
        }
        fn play_spoken(&self, clip: &CueClip, coach: &str, text: &str) {
            assert_eq!(coach, "Jack");
            assert_eq!(clip.sound.downcast_ref::<String>().unwrap(), text);
            lock(&CAPTIONS).push(text.to_owned());
            self.play(clip);
        }
        fn load(&self, wav: &[u8]) -> Option<CueClip> {
            Some(CueClip { duration: 0.5, sound: Arc::new(String::from_utf8_lossy(wav).into_owned()) })
        }
    }

    static CAPTIONS: Mutex<Vec<String>> = Mutex::new(Vec::new());
    static PLAYED: Mutex<Vec<String>> = Mutex::new(Vec::new());

    /// Background work at once, delayed work kept for the test to run.
    fn inline(later: &Arc<Mutex<Vec<Work>>>) -> Background {
        let later = Arc::clone(later);
        Background { run: Arc::new(|work| work()), after: Arc::new(move |_, work| lock(&later).push(work)) }
    }

    const LINES: &str = r#"{"en": {"Jack": {
        "cc_cue_three": ["three"], "cc_cue_two": ["two"], "cc_cue_one": ["one"], "cc_cue_brake": ["brake"],
        "cc_cue_turnin": ["turn"], "cc_cue_power": ["power"], "cc_cue_flat": ["flat"], "cc_cue_lift": ["lift"],
        "rc_position_pit": ["{0} pitted, that place is yours."],
        "rc_gained": ["up a place."],
        "cc_repeat_incident": ["that corner again."],
        "cc_cause": ["too much throttle."],
        "tip": ["carry more speed."]
    }}}"#;

    fn voice(available: bool) -> (CornerCoachVoice, Arc<Speech>, Arc<Mutex<Vec<Work>>>) {
        let responses = Arc::new(ResponseManager::new(DotNetRandom::new(1)));
        responses.load_built_in(LINES).unwrap();
        let speech = Arc::new(Speech { available, ..Speech::default() });
        let later = Arc::new(Mutex::new(Vec::new()));
        let voice = CornerCoachVoice::with_background(
            Arc::clone(&speech) as Arc<dyn CoachSpeech>,
            Arc::new(Cues),
            Arc::new(CornerCoachPhrases::new(responses)),
            inline(&later),
        );
        (voice, speech, later)
    }

    #[test]
    fn lines_are_queued_cut_muted_or_left_out() {
        let _guard = test_guard();
        let (mut v, speech, _) = voice(false);
        v.clock = Box::new(|| 100.0);
        let shown = Arc::new(Mutex::new(Vec::<String>::new()));
        let sink = Arc::clone(&shown);
        v.show = Some(Box::new(move |t| lock(&sink).push(t.to_owned())));

        v.say(&CoachMessage::with(1, "race-position").add("rc_gained", vec![]));
        assert_eq!(speech.take(), ["queued[Some(8.0)] Up a place."]);
        assert_eq!((v.last_line(), v.last_key()), (100.0, Some("rc_gained")));

        // Another coach called the driver in: that line goes, the rest stays
        v.claim_pit = Some(Box::new(|name| name != "Verstappen"));
        let pit = CoachMessage::with(1, "race-position")
            .add("rc_position_pit", vec!["Verstappen".into()])
            .add("rc_gained", vec![]);
        v.say(&pit);
        assert_eq!(speech.take(), ["queued[Some(8.0)] Up a place."]);
        assert_eq!(pit.phrases.len(), 2);
        v.say(&CoachMessage::with(1, "race-position").add("rc_position_pit", vec!["Verstappen".into()]));
        v.say(&CoachMessage::with(1, "x").add("rc_position_pit", vec!["Norris".into()]));
        assert_eq!(speech.take(), ["queued[None] Norris pitted, that place is yours."]);

        // Awareness named the off: only the cause is said
        v.quiet_repeat_until = 110.0;
        v.say(&CoachMessage::with(1, "incident").add("cc_repeat_incident", vec![]).add("cc_cause", vec![]));
        assert_eq!(speech.take(), ["queued[None] Too much throttle."]);
        v.quiet_repeat_corner = Some("Turn 8".to_owned());
        v.say(&CoachMessage::with(1, "incident").add("cc_repeat_incident", vec![]).add("cc_cause", vec![]));
        assert_eq!(speech.take(), ["queued[None] That corner again. Too much throttle."]);

        v.quiet_mistakes_until = 101.0;
        v.say(&CoachMessage::with(1, "race-mistake").add("cc_cause", vec![]));
        v.hold_tips = Some(Box::new(|| true));
        v.say(&CoachMessage::with(1, "race-tip").add("tip", vec![]));
        v.muted = Some(Box::new(|key| key == "cc_cause"));
        v.say(&CoachMessage::with(1, "x").add("cc_cause", vec![]));
        v.say(&CoachMessage::with(1, "x").add("no_such_line", vec![]));
        assert!(speech.take().is_empty());

        // Shown but not spoken
        let before = lock(&shown).len();
        v.can_talk = Some(Box::new(|| false));
        v.say(&CoachMessage::with(1, "x").add("rc_gained", vec![]));
        assert!(speech.take().is_empty());
        assert_eq!(lock(&shown).len(), before + 1);
        assert_eq!(CornerCoachVoice::mute_key(&CoachMessage::new()), "");
    }

    #[test]
    fn what_belongs_on_the_beat_is_spoken_ahead_and_played_at_once() {
        let _guard = test_guard();
        let (mut v, speech, later) = voice(true);
        v.clock = Box::new(|| 5.0);
        v.prepare_cues();
        lock(&PLAYED).clear();
        lock(&CAPTIONS).clear();
        v.cue(CueWord::Brake);
        assert_eq!(*lock(&PLAYED), ["brake"]);
        assert_eq!(speech.take(), ["hold 0.8"]);
        assert_eq!((v.last_line(), v.last_key()), (5.0, None));

        let mut timed = CoachMessage::with(5, "cue").add("tip", vec![]);
        timed.timed = true;
        let unprepared = timed.clone();
        assert!((v.estimate(&timed) - CornerCoachPhrases::estimate_seconds("Carry more speed.")).abs() < 1e-6);
        v.prepare(&timed);
        v.prepare(&timed);
        assert_eq!(v.estimate(&timed), 0.5);
        v.say(&timed);
        assert_eq!(speech.take(), ["interrupt", "hold 0.8"]);
        assert_eq!(lock(&PLAYED).last().map(String::as_str), Some("Carry more speed."));
        let mut other = CoachMessage::with(5, "cue").add("rc_gained", vec![]);
        other.timed = true;
        v.say(&other);
        assert_eq!(speech.take(), ["interrupt", "speak[true] Up a place."]);
        v.spotter_busy = Some(Box::new(|| true));
        v.say(&unprepared);
        v.cue(CueWord::Brake);
        assert!(speech.take().is_empty());

        assert_eq!(*lock(&CAPTIONS), ["brake", "Carry more speed."]);

        // The count-down holds the queue; a watchdog of a window that has ended does nothing
        v.cue_window(true);
        v.cue_window(false);
        v.cue_window(true);
        assert_eq!(speech.take(), ["held true", "interrupt", "held false", "held true", "interrupt"]);
        let waiting: Vec<Work> = std::mem::take(&mut *lock(&later));
        assert_eq!(waiting.len(), 2);
        for work in waiting {
            work();
        }
        assert_eq!(speech.take(), ["held false"]);
        v.can_talk = Some(Box::new(|| false));
        v.cue_window(true);
        assert_eq!(speech.take(), ["held false"]);
    }
}
