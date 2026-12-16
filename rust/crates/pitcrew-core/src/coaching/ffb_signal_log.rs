//! Port of FfbSignalLog.cs. A raw force-feedback signal is measured for diagnostics
//! until a driving test has established a clipping threshold for that simulator.

use super::FfbClipping;
use crate::models::{PitMode, TelemetryData};

#[derive(Debug, PartialEq)]
pub struct FfbSignalLap {
    pub number: i32,
    pub peak: f32,
    pub at_peak: f64,
    pub past_one: f64,
    pub driving: f64,
}

impl std::fmt::Display for FfbSignalLap {
    fn fmt(&self, out: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(out, "FFB signal lap {}: peak {:.3}, {:.1} s at the peak ({:.1} %), {:.1} s past 1 ({:.1} %) of {:.0} s driving",
            self.number, self.peak, self.at_peak, self.at_peak / self.driving * 100.0,
            self.past_one, self.past_one / self.driving * 100.0, self.driving)
    }
}

pub struct FfbSignalLog {
    lap: i32,
    last_time: Option<f64>,
    samples: Vec<(f32, f64)>,
}

impl Default for FfbSignalLog {
    fn default() -> Self {
        Self {
            lap: -1,
            last_time: None,
            samples: Vec::new(),
        }
    }
}

impl FfbSignalLog {
    pub fn reset(&mut self) {
        self.lap = -1;
        self.last_time = None;
        self.samples.clear();
    }

    pub fn update(&mut self, frame: &TelemetryData, now: f64) -> Option<FfbSignalLap> {
        let old_lap = self.lap;
        let done = if old_lap >= 0 && frame.laps_completed.checked_sub(1) == Some(old_lap) {
            self.finish()
        } else {
            None
        };
        if frame.laps_completed != old_lap {
            self.samples.clear();
            self.lap = frame.laps_completed;
        }
        let dt = self
            .last_time
            .replace(now)
            .map_or(0.0, |time| (now - time).clamp(0.0, 0.25));
        if frame.steering_force_raw.is_finite()
            && frame.pit_mode == PitMode::None
            && frame.speed >= FfbClipping::MIN_SPEED
            && self.samples.len() < 100_000
        {
            self.samples.push((frame.steering_force_raw.abs(), dt));
        }
        done
    }

    fn finish(&self) -> Option<FfbSignalLap> {
        let peak = self
            .samples
            .iter()
            .map(|(value, _)| *value)
            .fold(0.0, f32::max);
        let driving = self.samples.iter().map(|(_, dt)| dt).sum::<f64>();
        if driving < FfbClipping::MIN_LAP_SECONDS || peak <= 0.0 {
            return None;
        }
        let mut lap = FfbSignalLap {
            number: self.lap + 1,
            peak,
            driving,
            at_peak: 0.0,
            past_one: 0.0,
        };
        for &(value, dt) in &self.samples {
            if value >= peak * 0.98 {
                lap.at_peak += dt;
            }
            if value > 1.0 {
                lap.past_one += dt;
            }
        }
        Some(lap)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_complete_driving_lap_reports_the_unscaled_signal() {
        let mut log = FfbSignalLog::default();
        let mut frame = TelemetryData {
            speed: 20.0,
            steering_force_raw: 0.1,
            ..Default::default()
        };
        for i in 0..=120 {
            frame.pit_mode = if i > 100 {
                PitMode::InPit
            } else {
                PitMode::None
            };
            frame.steering_force_raw = if i <= 80 { -0.5 } else { 1.125 };
            assert!(log.update(&frame, i as f64 * 0.25).is_none());
        }
        frame.laps_completed = 1;
        let lap = log.update(&frame, 30.25).unwrap();
        assert_eq!(lap.to_string(),
            "FFB signal lap 1: peak 1.125, 5.0 s at the peak (20.0 %), 5.0 s past 1 (20.0 %) of 25 s driving");
        frame.laps_completed = 4;
        assert!(log.update(&frame, 30.5).is_none());
        log.reset();
        assert!(log.update(&frame, 0.0).is_none());
    }
}
