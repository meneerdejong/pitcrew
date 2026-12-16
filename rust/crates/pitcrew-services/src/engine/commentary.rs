//! Port of `CoachingEngine.Commentary.cs`: Fred (`RaceCommentary`) hung on the coaches. He shares the air time with
//! Jack and Carlo, and gets the field from the `ParticipantTracker`.
//!
//! The C# engine is itself the commentary's `IAir`; here [`EngineAir`] is, on the engine's speech core. The rule of
//! when the air is clear is `commentary::air_is_clear`. [`EnginePhraseBook`] gives the commentary the real
//! `ResponseManager` and `L`.

use std::cell::RefCell;
use std::rc::Rc;
use std::sync::Arc;

use pitcrew_core::coaching::SpeechTopics;

use crate::commentary::{
    air_is_clear, Air, AirState, BattleEvent, DriverEvent, FastestLapEvent, FinishEvent, IncidentEvent, OvertakeEvent, PhraseBook,
    PhraseValue, RaceCommentary,
};
use crate::phrases::dotnet::FmtArg;
use crate::phrases::{CornerCoachPhrases, ResponseManager, L};
use crate::race::{ParticipantTracker, TrackerEvents};

use super::core::{lock, SharedCore, MIN_MESSAGE_INTERVAL};
use super::CoachingEngine;

/// `RaceCommentary.IAir` of the engine: Fred only talks when nobody just said something and Jack is not counting
/// down. An event of another type may come right after an earlier one: the block on the same type (for tips you do
/// not want to hear twice) does not hold for commentary, where "another pass" is simply news.
pub struct EngineAir {
    pub(super) core: SharedCore,
}

impl Air for EngineAir {
    fn is_clear(&self) -> bool {
        let mut core = lock(&self.core);
        let state = AirState {
            cue_window_holds: core.cue_window_holds(),
            spotter_holding: core.spotter_holding(),
            seconds_since_hand_over: core.speech_now() - core.last_coach_message,
            min_message_interval: MIN_MESSAGE_INTERVAL,
            tts_enabled: core.tts_enabled,
            speech_available: core.tts.speech_available(),
            tts_busy: core.tts.is_busy(),
            seconds_since_speech_ended: core.tts.seconds_since_speech_ended(),
        };
        air_is_clear(&state)
    }

    fn say(&self, text: &str, persona: &str, trigger: &str) -> bool {
        lock(&self.core).speak(text, persona, trigger, false)
    }

    fn taken(&self, topic: &str, persona: &str) -> bool {
        let core = lock(&self.core);
        core.topics.taken_by_other(topic, persona, core.coach_now(), SpeechTopics::TOPIC_SECONDS)
    }

    fn claim(&self, topic: &str, persona: &str) {
        lock(&self.core).claim_topic(topic, persona, SpeechTopics::TOPIC_SECONDS);
    }

    fn interrupt(&self, persona: &str) {
        lock(&self.core).tts.cut_voice(persona);
    }
}

/// The lines and the words of the commentary from the real `ResponseManager` and `L`.
pub struct EnginePhraseBook {
    pub responses: Arc<ResponseManager>,
}

impl PhraseBook for EnginePhraseBook {
    fn current_language(&self) -> String {
        self.responses.current_language()
    }

    fn random_response(&self, persona: &str, trigger: &str) -> String {
        self.responses.get_random_response(persona, trigger)
    }

    fn forget_last_choice(&self) {
        self.responses.forget_last_choice();
    }

    fn text(&self, key: &str, args: &[PhraseValue]) -> String {
        let args: Vec<FmtArg> = args
            .iter()
            .map(|a| match a {
                PhraseValue::Text(s) => s.as_str().into(),
                PhraseValue::Int(n) => (*n).into(),
            })
            .collect();
        if args.is_empty() {
            L::get(key)
        } else {
            L::get_args(key, &args)
        }
    }

    fn agree(&self, text: &str) -> String {
        L::agree(text)
    }

    fn seconds_text(&self, seconds: f32) -> String {
        CornerCoachPhrases::seconds_text(seconds)
    }

    fn lap_time_text(&self, seconds: f32) -> String {
        CornerCoachPhrases::lap_time_text(seconds)
    }

    fn whole_number(&self, value: f32) -> String {
        crate::phrases::corner_coach_phrases::whole(value)
    }
}

/// The commentary as the listener of the tracker's events (`RaceCommentary.Attach`'s subscriptions), for whoever
/// updates the tracker: `tracker.update(&frame, &mut engine.tracker_events())`.
pub struct CommentaryEvents(Rc<RefCell<RaceCommentary>>);

impl TrackerEvents for CommentaryEvents {
    fn on_overtake(&mut self, e: &OvertakeEvent) {
        self.0.borrow_mut().on_overtake(e);
    }
    fn on_battle(&mut self, e: &BattleEvent) {
        self.0.borrow_mut().on_battle(e);
    }
    fn on_fastest_lap(&mut self, e: &FastestLapEvent) {
        self.0.borrow_mut().on_fastest_lap(e);
    }
    fn on_driver_retired(&mut self, e: &DriverEvent) {
        self.0.borrow_mut().on_driver_retired(e);
    }
    fn on_driver_pitting(&mut self, e: &DriverEvent) {
        self.0.borrow_mut().on_driver_pitting(e);
    }
    fn on_driver_left_pits(&mut self, e: &DriverEvent) {
        self.0.borrow_mut().on_driver_left_pits(e);
    }
    fn on_incident(&mut self, e: &IncidentEvent) {
        self.0.borrow_mut().on_incident(e);
    }
    fn on_driver_finished(&mut self, e: &FinishEvent) {
        self.0.borrow_mut().on_driver_finished(e);
    }
    fn on_leader_lap(&mut self, lap: i32) {
        self.0.borrow_mut().on_leader_lap(lap);
    }
}

impl CoachingEngine {
    /// `Commentary`.
    pub fn commentary(&self) -> &Rc<RefCell<RaceCommentary>> {
        &self.commentary
    }

    /// Who hears the tracker's events: Fred.
    pub fn tracker_events(&self) -> CommentaryEvents {
        CommentaryEvents(self.commentary.clone())
    }

    /// Set the participant tracker for Fred's multi-driver commentary.
    pub fn set_participant_tracker(&mut self, tracker: Rc<ParticipantTracker>) {
        self.commentary.borrow_mut().attach(tracker.clone());
        self.participant_tracker = Some(tracker);
    }
}
