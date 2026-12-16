//! Port of `CoachingEngine.Replay.cs`: watching a replay (or, in commentary mode, another car live). All replay
//! observers and speech cadences are independent of the live coaches.
//!
//! The C# `ReplayAir` reads `_replayCoaches.Playing` and `.Session` while the replay session is in the middle of a
//! frame. Here the session is borrowed then, so [`ReplayAir`] is told the frame's session before the frame is
//! processed, and takes "playing" as given: `ReplayCoachSession::process` only asks the air after it has set it.
//!
//! Not carried over: the AI's line for Fred in a watched replay (`_replayCoaches.AiColour = _commentary.AiColour`).
//! The commentary owns its AI here and cannot lend it; the app gives the replay its own through
//! [`CoachingEngine::replay_coaches_mut`].

use std::cell::{Cell, RefCell};
use std::rc::Rc;

use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::models::{SessionState, TelemetryData};

use crate::commentary::Air;
use crate::phrases::L;
use crate::race::replay::ReplayCoachSession;

use super::commentary::EnginePhraseBook;
use super::core::{lock, SharedCore};
use super::corner_coach::{corner_name_in, fred_corner_name};
use super::CoachingEngine;

fn frequency_session(state: SessionState) -> &'static str {
    match state {
        SessionState::Race | SessionState::FormationLap => "Race",
        SessionState::Qualify => "Qualify",
        SessionState::TimeAttack => "TimeAttack",
        _ => "Practice",
    }
}

/// `CoachingEngine.ReplayAir`.
pub struct ReplayAir {
    core: SharedCore,
    last_replay_speech: Rc<Cell<f64>>,
    session: Rc<Cell<SessionState>>,
    random: RefCell<DotNetRandom>,
}

impl Air for ReplayAir {
    fn is_clear(&self) -> bool {
        let core = lock(&self.core);
        core.tts_enabled
            && !core.tts.is_busy()
            && core.wall.now() - self.last_replay_speech.get() >= if core.tts.speech_available() { 1.0 } else { 8.0 }
    }

    fn say(&self, text: &str, persona: &str, trigger: &str) -> bool {
        if !self.is_clear() {
            return false;
        }
        let mut core = lock(&self.core);
        if matches!(persona, "Jack" | "Carlo" | "Fred") && !core.coach_on(persona) {
            return false;
        }
        let frequency = core.frequency(persona, frequency_session(self.session.get()));
        if frequency <= 0 || (frequency < 100 && self.random.borrow_mut().next_max(100) >= frequency) {
            return false;
        }
        let text = L::agree(text);
        self.last_replay_speech.set(core.wall.now());
        core.coach_message(&text, persona);
        if core.tts.speech_available() {
            core.tts.speak_line(&text, persona, Some(3.0), trigger);
        }
        true
    }
}

impl CoachingEngine {
    pub fn replay_watching(&self) -> bool {
        self.replay_coaches.as_ref().is_some_and(|r| r.watching())
    }

    pub fn replay_coaches(&self) -> Option<&ReplayCoachSession> {
        self.replay_coaches.as_ref()
    }

    pub fn replay_coaches_mut(&mut self) -> Option<&mut ReplayCoachSession> {
        self.replay_coaches.as_mut()
    }

    pub fn replay_viewing_override(&self) -> bool {
        self.replay_viewing_override
    }

    /// The viewer's explicit choice for games whose feed has no native replay flag. Never persisted.
    pub fn set_replay_viewing(&mut self, enabled: bool) {
        if self.replay_viewing_override == enabled {
            return;
        }
        self.replay_viewing_override = enabled;
        if let Some(replay) = self.replay_coaches.as_mut() {
            replay.stop();
        }
        self.commentary.borrow_mut().suspend();
        if let Some(calm) = &self.calm {
            calm.reset();
        }
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.pause();
        }
        self.after_corner_coach();
        self.stop_replay_speech();
    }

    pub fn check_replay_feed(&mut self) {
        if let Some(replay) = self.replay_coaches.as_mut() {
            replay.check_feed();
        }
    }

    /// Before the live pipeline. Returns true when the frame is a replay (or another car) being watched.
    pub fn update_replay_viewing(&mut self, frame: &TelemetryData, game: &str) -> bool {
        self.pump();
        if self.replay_coaches.is_none() {
            let air = Rc::new(ReplayAir {
                core: self.core.clone(),
                last_replay_speech: self.last_replay_speech.clone(),
                session: self.replay_session.clone(),
                random: RefCell::new(self.new_random()),
            });
            let (tts, cues, last) = (self.tts.clone(), self.spotter_cues_share.clone(), self.last_replay_speech.clone());
            let stop = Box::new(move || {
                tts.stop();
                tts.set_queue_held(false);
                tts.set_spotter_hold(false);
                if let Some(cues) = cues.borrow().as_ref() {
                    cues.stop_all();
                }
                last.set(f64::NEG_INFINITY);
            });
            let book = Rc::new(EnginePhraseBook { responses: self.responses.clone() });
            self.replay_coaches = Some(ReplayCoachSession::new(book, air, stop));
        }
        let broadcast = self.broadcast_mode();
        let map = self.corner_coach.as_ref().and_then(|c| c.map()).cloned();
        let same_track = frame.track_name.to_lowercase() == self.track_name.to_lowercase()
            && frame.track_variation.to_lowercase() == self.track_variation.to_lowercase()
            && map.as_ref().is_some_and(|m| (m.track_length - frame.track_length).abs() < 5.0);
        let was_watching = self.replay_watching();
        self.replay_session.set(frame.session_state);
        self.sync();
        let Some(replay) = self.replay_coaches.as_mut() else {
            return false;
        };
        replay.manual_viewing = self.replay_viewing_override;
        // commentary mode: another car on screen live is watched like a replay
        replay.spectating = broadcast;
        replay.continuous = broadcast;
        replay.corner_name = if same_track {
            let map = map.clone();
            Some(Rc::new(move |d| corner_name_in(map.as_ref(), d).unwrap_or_else(|| fred_corner_name(map.as_ref(), d))))
        } else {
            None
        };
        let viewing = replay.process(frame, game);
        if viewing && !was_watching {
            // Delayed AI answers and instructions from the drive may not surface in a broadcast. Pause removes the
            // cue plan, not its learned references; coming back to live driving keeps the live session's measurements.
            self.commentary.borrow_mut().suspend();
            if let Some(calm) = &self.calm {
                calm.reset();
            }
            if let Some(coach) = self.corner_coach.as_mut() {
                coach.pause();
            }
            self.spotter.reset();
            self.release_hold();
            self.stop_replay_speech();
        }
        self.after_corner_coach();
        viewing
    }

    pub(super) fn stop_replay_speech(&mut self) {
        self.tts.stop();
        self.tts.set_queue_held(false);
        self.tts.set_spotter_hold(false);
        if let Some(cues) = self.spotter_cues.as_ref() {
            cues.stop_all();
        }
        self.last_replay_speech.set(f64::NEG_INFINITY);
    }
}
