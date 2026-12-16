//! Port of `CoachingEngine.Memory.cs`: the coaches' memory of earlier sessions on this track (`SessionRecall`).
//!
//!  - Jack: the one thing worth knowing from before, a lap that beats every earlier session, today against before at
//!    the end (the corner coach's memory);
//!  - Carlo: in a practice, the setup step he advised last time with this car;
//!  - Fred: in a quiet spell of the race, how the player did here last time.
//!
//! At the end of a session the engine notes what the telemetry does not keep (the place in the class, Carlo's last
//! step), for the next time ([`MemoryNote`]).

use pitcrew_core::coaching::{CommunityCorner, SessionRecall};
use pitcrew_core::models::SessionState;
use pitcrew_core::setup::{Adjust, Axle, SetupChange, SetupParam, Symptom};

use super::core::safe_format;
use super::CoachingEngine;

/// Carlo's memory line waits this long into the session: his own opening lines come first.
const CARLO_MEMORY_AFTER_SECONDS: f64 = 45.0;
const CARLO_MEMORY_UNTIL_SECONDS: f64 = 240.0;

/// `new SetupChange(param, axle, direction, why, 0, 1)`.
pub(super) fn setup_change(param: SetupParam, axle: Axle, direction: Adjust, why: Symptom) -> SetupChange {
    SetupChange { param, axle, direction, why, evidence: 0.0, severity: 1, current: None, verified: false, spots: Vec::new() }
}

/// What the engine notes at the end of a session, for the next time here.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct MemoryNote {
    pub finish_rank: Option<i32>,
    pub grid_rank: Option<i32>,
    pub field_size: Option<i32>,
    pub class_name: Option<String>,
    pub setup_step: Option<String>,
}

impl CoachingEngine {
    /// What the app read of the earlier sessions on this track; set after the session started (`None`: none).
    pub fn set_session_recall(&mut self, recall: Option<SessionRecall>) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_recall(recall.clone());
        }
        self.commentary.borrow_mut().set_player_history(recall.as_ref().and_then(|r| r.last_race().cloned()));
        self.carlo_memory_pending = recall
            .as_ref()
            .and_then(|r| r.last_same_car())
            .and_then(|s| s.setup_step.as_ref())
            .is_some_and(|step| !step.is_empty())
            && matches!(self.session_type, SessionState::Practice | SessionState::Test | SessionState::Qualify);
        self.recall = recall;
    }

    pub fn recall(&self) -> Option<&SessionRecall> {
        self.recall.as_ref()
    }

    /// What the other PitCrew drivers find hard on this circuit; set when the server answered.
    pub fn set_community_insights(&mut self, corners: Option<Vec<CommunityCorner>>) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.set_community(corners);
        }
    }

    pub(super) fn reset_memory(&mut self) {
        self.recall = None;
        self.carlo_memory_pending = false;
        self.memory_started_at = f64::NAN;
    }

    /// Every tick: Carlo's memory line at a free moment early in the session.
    pub(super) fn update_memory(&mut self) {
        if !self.carlo_memory_pending {
            return;
        }
        let now = self.coach_now();
        if self.memory_started_at.is_nan() {
            self.memory_started_at = now;
        }
        let since = now - self.memory_started_at;
        if since > CARLO_MEMORY_UNTIL_SECONDS {
            self.carlo_memory_pending = false;
            return;
        }
        if since < CARLO_MEMORY_AFTER_SECONDS || !self.carlo_enabled() || !self.can_speak("mem_carlo_setup") {
            return;
        }
        let step = self.recall.as_ref().and_then(|r| r.last_same_car()).and_then(|s| s.setup_step.clone());
        let (Some(change), Some(phrases)) = (step.as_deref().and_then(Self::parse_setup_step), self.carlo_phrases.clone()) else {
            self.carlo_memory_pending = false;
            return;
        };
        // The car must still have that adjustment, and it must be possible: not on the limit the driver told him about
        if let Some(car) = self.engineer.as_ref().and_then(|e| e.car()) {
            if !car.has(change.param) || car.blocked(change.param, change.axle, change.direction) {
                self.carlo_memory_pending = false;
                return;
            }
        }
        let template = self.response("Carlo", "mem_carlo_setup");
        if template.is_empty() {
            self.carlo_memory_pending = false;
            return;
        }
        let line = safe_format(&template, &[phrases.describe(&change).into()]).unwrap_or(template);
        if self.speak(&line, "Carlo", "mem_carlo_setup") {
            self.carlo_memory_pending = false;
        }
    }

    /// "AntiRollBar|Rear|Down|ExitOversteer" as Carlo noted it ([`Self::format_setup_step`]).
    pub fn parse_setup_step(step: &str) -> Option<SetupChange> {
        let parts: Vec<&str> = step.split('|').collect();
        if parts.len() < 4 {
            return None;
        }
        Some(setup_change(
            SetupParam::parse(parts[0], false)?,
            Axle::parse(parts[1], false)?,
            Adjust::parse(parts[2], false)?,
            Symptom::parse(parts[3], false)?,
        ))
    }

    pub fn format_setup_step(c: &SetupChange) -> String {
        format!("{}|{}|{}|{}", c.param, c.axle, c.direction, c.why)
    }

    /// At the end of a session, for the next time here: the place in the race (in the class in a multiclass race),
    /// the grid place and the field, and Carlo's last setup step. `None` for what the session did not have.
    pub fn memory_note(&self) -> MemoryNote {
        let mut note = MemoryNote::default();
        if self.session_type == SessionState::Race {
            if let Some(result) = self.commentary.borrow().player_result() {
                note.finish_rank = Some(result.rank);
                note.grid_rank = (result.grid > 0).then_some(result.grid);
                note.field_size = result.field;
                note.class_name = result.class;
            }
        }
        note.setup_step = self.engineer.as_ref().and_then(|e| e.last_advised()).map(Self::format_setup_step);
        note
    }
}
