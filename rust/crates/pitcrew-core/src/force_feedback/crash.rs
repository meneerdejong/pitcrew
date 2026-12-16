//! Port of `ForceFeedback/FfbCrash.cs`.

use std::collections::VecDeque;

/// Sees a crash in the car's speed, the one number every game gives. In 545,000 frames of the owner's own driving
/// (6 November 2026) the hardest braking lost 7 m/s in a quarter of a second; 10 m/s or more was only crashes and
/// resets to the pits.
#[derive(Debug, Clone, Default)]
pub struct FfbCrashDetector {
    /// (when, speed) of the steps of the last [`WINDOW_SECONDS`](Self::WINDOW_SECONDS).
    recent: VecDeque<(f64, f64)>,
}

impl FfbCrashDetector {
    pub const WINDOW_SECONDS: f64 = 0.25;
    pub const SPEED_LOSS: f64 = 10.0;

    pub fn new() -> Self {
        Self::default()
    }

    /// `now`: seconds, from any steady clock. `speed`: m/s. True when the car lost [`SPEED_LOSS`](Self::SPEED_LOSS)
    /// or more within the window.
    pub fn step(&mut self, now: f64, speed: f64) -> bool {
        if !speed.is_finite() {
            return false;
        }
        while self.recent.front().is_some_and(|&(at, _)| now - at > Self::WINDOW_SECONDS) {
            self.recent.pop_front();
        }
        // The highest speed of the window before this step; this step's own when the window is empty.
        let highest = if self.recent.is_empty() {
            speed
        } else {
            self.recent.iter().map(|&(_, earlier)| earlier).fold(f64::NEG_INFINITY, f64::max)
        };
        self.recent.push_back((now, speed));
        highest - speed >= Self::SPEED_LOSS
    }
}

/// What a crash does to the force: down at once, held while the car comes to rest, then gently back.
#[derive(Debug, Clone)]
pub struct FfbCrashFade {
    hit_at: f64,
}

impl Default for FfbCrashFade {
    fn default() -> Self {
        Self { hit_at: f64::NEG_INFINITY }
    }
}

impl FfbCrashFade {
    pub const HOLD_SECONDS: f64 = 1.0;
    pub const BACK_SECONDS: f64 = 1.5;

    pub fn new() -> Self {
        Self::default()
    }

    pub fn hit(&mut self, now: f64) {
        self.hit_at = now;
    }

    /// `level`: the share of the force that stays during a crash. Returns what to multiply the force with.
    pub fn scale(&self, now: f64, level: f64) -> f64 {
        let since = now - self.hit_at - Self::HOLD_SECONDS;
        if since <= 0.0 {
            level
        } else if since >= Self::BACK_SECONDS {
            1.0
        } else {
            level + (1.0 - level) * since / Self::BACK_SECONDS
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hard_braking_is_not_a_crash_and_a_wall_is() {
        let mut detector = FfbCrashDetector::new();
        // 7 m/s lost in a quarter of a second: the hardest braking seen.
        let mut hit = false;
        for step in 0..=25 {
            hit |= detector.step(step as f64 * 0.01, 60.0 - step as f64 * 0.28);
        }
        assert!(!hit);
        // 12 m/s gone between two steps.
        assert!(!detector.step(0.30, 53.0));
        assert!(detector.step(0.32, 41.0));
        // Still inside the window of the last high speed.
        assert!(detector.step(0.50, 40.0));
        // The window has passed: 40 is all it remembers.
        assert!(!detector.step(0.60, 39.0));
    }

    #[test]
    fn a_slow_loss_and_a_speed_that_is_not_a_number_do_nothing() {
        let mut detector = FfbCrashDetector::new();
        assert!(!detector.step(0.0, 50.0));
        // The same loss, but over more than the window.
        assert!(!detector.step(0.26, 39.0));
        assert!(!detector.step(0.27, f64::NAN));
        assert!(!detector.step(0.28, f64::INFINITY));
        // Gaining speed is never a crash.
        assert!(!detector.step(0.29, 80.0));
        // Exactly the limit counts.
        assert!(detector.step(0.30, 70.0));
    }

    #[test]
    fn the_force_is_held_down_and_comes_back_gently() {
        let mut fade = FfbCrashFade::new();
        // Never hit: the full force.
        assert_eq!(fade.scale(5.0, 0.2), 1.0);
        fade.hit(10.0);
        assert_eq!(fade.scale(10.0, 0.2), 0.2);
        assert_eq!(fade.scale(11.0, 0.2), 0.2);
        assert!((fade.scale(11.75, 0.2) - 0.6).abs() < 1e-12);
        assert_eq!(fade.scale(12.5, 0.2), 1.0);
        assert_eq!(fade.scale(100.0, 0.0), 1.0);
        // A level of 0 takes the force away.
        assert_eq!(fade.scale(10.5, 0.0), 0.0);
    }
}
