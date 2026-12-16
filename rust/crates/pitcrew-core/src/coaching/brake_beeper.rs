//! Timing of the four countdown beeps and the pressure tone (Coaching/BrakeBeeper.cs).
use super::{BrakeMeterPhase, BrakeMeterState};

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct BrakeCountBeep {
    pub count: i32,
    pub delay: f32,
}

pub struct BrakeBeeper {
    pub latency: f32,
    turn: Option<i32>,
    gap: f32,
    seen_at: f32,
    done: i32,
}

impl Default for BrakeBeeper {
    fn default() -> Self {
        Self {
            latency: 0.15,
            turn: None,
            gap: f32::NAN,
            seen_at: 0.0,
            done: 0,
        }
    }
}

impl BrakeBeeper {
    pub const COUNTS: i32 = 4;
    const COUNT_SPACING: f32 = 0.5;
    const FRAME_AHEAD: f32 = 0.15;
    const MOST_LATE: f32 = 0.1;
    const BRAKING_ALREADY: f32 = 0.30;

    pub fn reset(&mut self) {
        self.turn = None;
        self.gap = f32::NAN;
        self.done = 0;
    }

    pub fn count(
        &mut self,
        next: Option<(i32, f32)>,
        speed: f32,
        brake: f32,
        hold: bool,
        now: f32,
    ) -> Vec<BrakeCountBeep> {
        let Some((turn, gap)) = next else {
            self.reset();
            return Vec::new();
        };
        if self.turn != Some(turn) || gap > self.gap + 20.0 {
            self.reset();
            self.turn = Some(turn);
        }
        // LMU can repeat the distance for several ticks. Predict only until the next sample.
        let remaining = if gap == self.gap {
            (gap - speed * (now - self.seen_at).clamp(0.0, 0.5)).max(0.0)
        } else {
            self.gap = gap;
            self.seen_at = now;
            gap
        };
        let mut due = Vec::new();
        if speed < 5.0 || !speed.is_finite() {
            return due;
        }
        while self.done < Self::COUNTS {
            let k = self.done + 1;
            let delay = remaining / speed
                - ((Self::COUNTS - k) as f32 * Self::COUNT_SPACING + self.latency);
            if delay > Self::FRAME_AHEAD {
                break;
            }
            // Consume held or late counts so that they never catch up in a burst.
            self.done = k;
            if delay >= -Self::MOST_LATE && !hold && brake < Self::BRAKING_ALREADY {
                due.push(BrakeCountBeep {
                    count: k,
                    delay: delay.max(0.0),
                });
            }
        }
        due
    }

    pub fn interval(meter: Option<BrakeMeterState>) -> Option<f32> {
        let m = meter.filter(|m| m.phase == BrakeMeterPhase::Braking)?;
        Self::interval_for(m.target)
    }

    /// Seconds between pulses. Zero is continuous and None is silence.
    pub fn interval_for(target: f32) -> Option<f32> {
        if !target.is_finite() || target < 0.08 {
            None
        } else if target >= 0.975 {
            Some(0.0)
        } else {
            let f = ((target - 0.10) / (0.95 - 0.10)).clamp(0.0, 1.0);
            Some(0.5 * (0.08_f32 / 0.5).powf(f))
        }
    }

    pub fn pulse_length(interval: f32) -> f32 {
        (interval * 0.45).clamp(0.025, 0.06)
    }
}
