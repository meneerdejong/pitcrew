//! Port of `Recording/LapTracker.cs`.

use crate::models::{GameState, TelemetryData};
use std::fmt;

/// Why a lap that just ended is not a lap the player drove.
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum NotDriven {
    Jumped,
    NotSeen,
    /// The lap took clearly more game time than real time: a replay or fast-forward.
    FasterThanRealTime { lap_time: f32, real_seconds: f32 },
}

impl fmt::Display for NotDriven {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            NotDriven::Jumped => f.write_str("the car jumped during the lap"),
            NotDriven::NotSeen => f.write_str("the app did not see the lap being driven"),
            NotDriven::FasterThanRealTime { lap_time, real_seconds } => {
                write!(f, "lap time {lap_time:.2} s in {real_seconds:.1} s of real time (a replay or fast-forward)")
            }
        }
    }
}

/// What is saved for a completed lap besides the time: whether the game counted it, the sector times, and whether the
/// player really drove it.
///
/// Per tick: first the lap-completed check of the caller (it reads [`valid`](Self::valid),
/// [`sectors`](Self::sectors) and [`not_driven`](Self::not_driven), then calls
/// [`lap_completed`](Self::lap_completed)), then [`track`](Self::track) with the same frame.
#[derive(Debug, Clone)]
pub struct LapTracker {
    /// The game's verdict on the lap its timer is running.
    invalid_seen: bool,
    unknown_validity_seen: bool,
    prev_clock: f32,
    prev_sector1: f32,
    prev_sector2: f32,
    /// Real time the game's lap timer was seen running, for that lap.
    real_seconds: f32,
    real_tick_at: Option<f64>,
    jumped: bool,

    // LMU restarts its lap timer a few frames before the lap count goes up. The lap that ended at that restart is
    // kept aside until the count follows; by then the timer runs the new lap, and so do the verdict and the real time.
    ended_early: bool,
    ended_invalid: bool,
    ended_unknown_validity: bool,
    ended_real: f32,
    ended_jumped: bool,
    /// AMS2 restarts the timer on the frame the count goes up, after the completion was handled: that restart just
    /// begins the next lap.
    restart_belongs_to_completion: bool,
}

impl Default for LapTracker {
    fn default() -> Self {
        Self {
            invalid_seen: false,
            unknown_validity_seen: false,
            prev_clock: -1.0,
            prev_sector1: 0.0,
            prev_sector2: 0.0,
            real_seconds: 0.0,
            real_tick_at: None,
            jumped: false,
            ended_early: false,
            ended_invalid: false,
            ended_unknown_validity: false,
            ended_real: 0.0,
            ended_jumped: false,
            restart_belongs_to_completion: false,
        }
    }
}

impl LapTracker {
    pub fn new() -> Self {
        Self::default()
    }

    /// The game's verdict on the lap that is ending.
    pub fn valid(&self) -> bool {
        if self.ended_early {
            !self.ended_invalid
        } else {
            !self.invalid_seen
        }
    }

    pub fn validity_known(&self) -> bool {
        !(if self.ended_early { self.ended_unknown_validity } else { self.unknown_validity_seen })
    }

    pub fn reset(&mut self) {
        *self = Self::default();
    }

    /// A replay or another car on screen: the live lap's real time stands still meanwhile.
    pub fn hold(&mut self) {
        self.real_tick_at = None;
    }

    /// After the caller handled a lap completion on this tick.
    pub fn lap_completed(&mut self) {
        if self.ended_early {
            self.ended_early = false; // the timer already runs the next lap
        } else {
            self.restart_belongs_to_completion = true;
        }
    }

    /// Every tick after the lap-completed check; `now` in seconds on a clock that only runs forward.
    ///
    /// The game's validity only counts while its lap timer runs: AMS2 stops it (-1) in the pit lane, the garage and
    /// on the grid and flags those parts invalid; a timed lap that starts after the timer stood still begins with the
    /// game's flag at that moment, so a cut in-lap does not taint the flying lap after a garage visit. While the timer
    /// runs forward the game's own flag counts (AMS2 raises it at a race start while the car is still behind the line
    /// and clears it once it crosses); when the timer jumps back before the lap count goes up (LMU resets it a few
    /// ticks early) the flag of the lap that is ending is kept.
    ///
    /// Also the real time of the lap: every fresh frame adds the time since the previous one while the game's clock
    /// runs (playing, or a menu with the time ticking, as at a pit stop in a race); a pause, a replay or a stall of
    /// more than a few seconds adds nothing.
    pub fn track(&mut self, t: &TelemetryData, fresh: bool, teleport: bool, now: f64) {
        let clock = t.current_lap_time;
        let starts_after_still = clock >= 0.0 && clock < 5.0 && self.prev_clock < 0.0;
        let jumped_back = clock >= 0.0 && self.prev_clock >= 0.0 && clock < self.prev_clock - 1.0;
        let validity_unknown = t.lap_validity_known == Some(false);

        if jumped_back {
            // A new lap on the timer. Before the lap count went up (LMU): keep what the ended lap was.
            if !self.restart_belongs_to_completion {
                self.ended_early = true;
                self.ended_invalid = self.invalid_seen;
                self.ended_unknown_validity = self.unknown_validity_seen;
                self.ended_real = self.real_seconds;
                self.ended_jumped = self.jumped;
            }
            self.restart_belongs_to_completion = false;
            self.invalid_seen = t.lap_invalidated;
            self.unknown_validity_seen = validity_unknown;
            self.real_seconds = clock;
            self.jumped = false;
        } else if starts_after_still {
            // A timed lap after the garage or the grid starts clean; what came before it was no timed lap.
            self.restart_belongs_to_completion = false;
            self.ended_early = false;
            self.invalid_seen = t.lap_invalidated;
            self.unknown_validity_seen = validity_unknown;
            self.real_seconds = clock;
            self.jumped = false;
        } else if clock >= 0.0 {
            self.unknown_validity_seen |= validity_unknown;
            // Running forward: the game's own flag counts (AMS2 clears it after the line at a race start).
            if clock >= self.prev_clock {
                self.invalid_seen = t.lap_invalidated;
            } else if t.lap_invalidated {
                self.invalid_seen = true;
            }
            if clock > 5.0 {
                // No restart came after the completion. And LMU's count follows its restart within a few frames: a
                // restart the count never followed was the start of a timed lap, not the end of one (ACC sets its
                // clock to zero at the green flag after the formation lap, with the count still at 0).
                self.restart_belongs_to_completion = false;
                self.ended_early = false;
            }
        }

        let game_clock_runs = clock >= 0.0
            && !t.viewing_other_car
            && matches!(t.game_state, GameState::IngamePlaying | GameState::IngameInMenuTimeTicking);
        if !jumped_back && !starts_after_still && game_clock_runs && fresh {
            if let Some(at) = self.real_tick_at {
                let dt = (now - at) as f32;
                if dt <= 2.5 {
                    self.real_seconds += dt;
                }
            }
        }
        if game_clock_runs && fresh {
            self.real_tick_at = Some(now);
        } else if !game_clock_runs {
            self.real_tick_at = None;
        }
        if teleport && clock >= 0.0 {
            self.jumped = true;
        }

        self.prev_clock = clock;
        self.prev_sector1 = t.sector1_time;
        self.prev_sector2 = t.sector2_time;
    }

    /// The sector times of the lap that just ended: sectors 1 and 2 from the tick before the line, sector 3 from the
    /// lap time. On the tick the lap count goes up AMS2 already shows the new lap's sector 1 and LMU still the
    /// finished lap's; both still show the finished lap's sector 3, which is the check. `None` when the game gives no
    /// sectors or they do not add up.
    pub fn sectors(&self, t: &TelemetryData) -> Option<(f32, f32, f32)> {
        let (s1, s2) = (self.prev_sector1, self.prev_sector2);
        let s3 = t.last_lap_time - s1 - s2;
        // Written so that a NaN anywhere gives no sectors, as the C# comparison does.
        if s1 <= 0.0 || s2 <= 0.0 || s3 <= 0.0 || t.sector3_time <= 0.0 || (s3 - t.sector3_time).abs() > 0.05 {
            return None;
        }
        Some((s1, s2, s3))
    }

    /// Why the lap that just ended is not a lap the player drove, or `None`. The game's lap time is compared with the
    /// real time its timer was seen running: a lap that took clearly more game time than real time was not driven
    /// live (a replay at double speed shows a 125-second lap in 62 seconds). A slower wall clock (a stall, a menu) is
    /// normal and not refused.
    pub fn not_driven(&self, t: &TelemetryData) -> Option<NotDriven> {
        if if self.ended_early { self.ended_jumped } else { self.jumped } {
            return Some(NotDriven::Jumped);
        }
        let real = if self.ended_early { self.ended_real } else { self.real_seconds };
        if real <= 0.0 {
            return Some(NotDriven::NotSeen);
        }
        if t.last_lap_time > real * 1.15 + 1.0 {
            return Some(NotDriven::FasterThanRealTime { lap_time: t.last_lap_time, real_seconds: real });
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn frame(clock: f32, invalid: bool) -> TelemetryData {
        TelemetryData {
            game_state: GameState::IngamePlaying,
            current_lap_time: clock,
            lap_invalidated: invalid,
            ..Default::default()
        }
    }

    /// Runs the lap timer from `from` to `to` seconds at 20 frames a second of real time times `speed`.
    fn run(tracker: &mut LapTracker, now: &mut f64, from: f32, to: f32, invalid_from: Option<f32>, speed: f64) {
        let mut clock = from;
        while clock < to {
            tracker.track(&frame(clock, invalid_from.is_some_and(|at| clock >= at)), true, false, *now);
            clock += 0.05;
            *now += 0.05 / speed;
        }
    }

    #[test]
    fn ams2_restart_on_the_count_keeps_the_verdict_of_the_ended_lap() {
        let mut tracker = LapTracker::new();
        let mut now = 100.0;
        run(&mut tracker, &mut now, 0.0, 90.0, Some(40.0), 1.0);
        // The count goes up: the caller reads the verdict, then reports the completion, then tracks the frame.
        let done = TelemetryData { last_lap_time: 90.0, ..frame(0.0, false) };
        assert!(!tracker.valid());
        assert_eq!(tracker.not_driven(&done), None);
        tracker.lap_completed();
        tracker.track(&done, true, false, now);
        run(&mut tracker, &mut now, 0.05, 90.0, None, 1.0);
        assert!(tracker.valid(), "the cut of the lap before does not taint this one");
    }

    #[test]
    fn lmu_restart_before_the_count_keeps_the_ended_lap_aside() {
        let mut tracker = LapTracker::new();
        let mut now = 0.0;
        run(&mut tracker, &mut now, 0.0, 90.0, Some(10.0), 1.0);
        // The timer restarts three frames before the count follows; the new lap is clean.
        run(&mut tracker, &mut now, 0.0, 0.15, None, 1.0);
        let done = TelemetryData { last_lap_time: 90.0, ..frame(0.15, false) };
        assert!(!tracker.valid(), "the verdict is the ended lap's");
        assert_eq!(tracker.not_driven(&done), None);
        tracker.lap_completed();
        tracker.track(&done, true, false, now);
        assert!(tracker.valid());
    }

    #[test]
    fn a_lap_played_back_at_double_speed_was_not_driven() {
        let mut tracker = LapTracker::new();
        let mut now = 0.0;
        run(&mut tracker, &mut now, 0.0, 125.0, None, 2.0);
        let done = TelemetryData { last_lap_time: 125.0, ..frame(0.0, false) };
        match tracker.not_driven(&done) {
            Some(NotDriven::FasterThanRealTime { real_seconds, .. }) => assert!((real_seconds - 62.5).abs() < 0.5),
            other => panic!("expected a replay verdict, got {other:?}"),
        }
        assert!(tracker.not_driven(&done).unwrap().to_string().starts_with("lap time 125.00 s in 62."));
    }

    #[test]
    fn a_jump_or_an_unseen_lap_is_not_driven() {
        let mut tracker = LapTracker::new();
        let done = TelemetryData { last_lap_time: 80.0, ..frame(0.0, false) };
        assert_eq!(tracker.not_driven(&done), Some(NotDriven::NotSeen));
        let mut now = 0.0;
        run(&mut tracker, &mut now, 0.0, 40.0, None, 1.0);
        tracker.track(&frame(40.0, false), true, true, now);
        assert_eq!(tracker.not_driven(&done), Some(NotDriven::Jumped));
    }

    #[test]
    fn sectors_come_from_the_tick_before_the_line() {
        let mut tracker = LapTracker::new();
        let before = TelemetryData { sector1_time: 30.0, sector2_time: 35.0, ..frame(89.9, false) };
        tracker.track(&before, true, false, 0.0);
        let done = TelemetryData { last_lap_time: 90.0, sector3_time: 25.0, sector1_time: 0.0, ..frame(0.0, false) };
        assert_eq!(tracker.sectors(&done), Some((30.0, 35.0, 25.0)));
        let wrong = TelemetryData { sector3_time: 24.0, ..done.clone() };
        assert_eq!(tracker.sectors(&wrong), None);
    }
}
