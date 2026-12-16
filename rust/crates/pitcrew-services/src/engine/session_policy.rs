//! Port of `CoachingEngine.SessionPolicy.cs`: what Jack says depends on what the session is for.
//!
//!  - Practice, test and time trial are for learning: the corner work with its count-down, the remarks on the
//!    balance, lock-ups and coasting, the calm-laps drill, praise for what improved, the consistency of the laps.
//!  - Qualifying keeps the corner work and the remarks, without the drill: nobody gives three laps away there.
//!  - A race is for racing. Jack's lessons stay out of it: no balance, lock-up, coasting or wet-driving lesson, no
//!    drill, no consistency verdict.
//!
//! The detectors keep counting in a race: Carlo's setup advice after it uses them.

use pitcrew_core::models::SessionState;

use super::CoachingEngine;

impl CoachingEngine {
    /// A race or its formation lap: no lessons from Jack.
    pub(super) fn racing_now(&self) -> bool {
        matches!(self.session_type, SessionState::Race | SessionState::FormationLap)
    }

    /// A session in which a drill of calm laps makes sense: practice, test, time trial. Not qualifying, not a race.
    pub(super) fn drill_session(&self) -> bool {
        matches!(self.session_type, SessionState::Practice | SessionState::Test | SessionState::TimeAttack)
    }
}
