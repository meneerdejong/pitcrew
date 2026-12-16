//! Port of `Replay/ReplayDrivingReview.cs`.

use std::collections::VecDeque;

use pitcrew_core::models::{PitMode, TelemetryData};

/// A line the review has for a coach: who says it and which one.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Line {
    pub persona: &'static str,
    pub trigger: &'static str,
}

/// Small retrospective observations, never live coaching or a source of learned corner/setup data. Wheel-speed scale
/// is measured while rolling freely: AMS2 exposes rotations, not a reliable loaded tyre radius. No observation
/// before that calibration, on another camera, in a turn, in the pits, or while ABS is working.
#[derive(Debug)]
pub struct ReplayDrivingReview {
    scale: [f64; 4],
    calibration: f32,
    lock_time: [f32; 2],
    observed: [bool; 2],
    occurrences: [i32; 2],
    last_jack: [f64; 2],
    last_carlo: [f64; 2],
    pending: VecDeque<(Line, f64)>,
    other_camera: bool,
    focus_id: String,
    time: f64,
}

impl Default for ReplayDrivingReview {
    fn default() -> Self {
        Self::new()
    }
}

impl ReplayDrivingReview {
    pub fn new() -> Self {
        ReplayDrivingReview {
            scale: [0.0; 4],
            calibration: 0.0,
            lock_time: [0.0; 2],
            observed: [false; 2],
            occurrences: [0; 2],
            last_jack: [-9999.0; 2],
            last_carlo: [-9999.0; 2],
            pending: VecDeque::new(),
            other_camera: false,
            focus_id: String::new(),
            time: 0.0,
        }
    }

    pub fn observe(&mut self, t: &TelemetryData, seconds: f32) {
        if let Some(evidence) = &t.replay {
            if !evidence.vehicle_telemetry_available
                || !evidence.inputs_available
                || !evidence.wheel_telemetry_available
            {
                self.reset();
                return;
            }
        }
        let focus = t.replay.as_ref().map(|r| r.focus_id.as_str()).unwrap_or_default();
        if focus != self.focus_id {
            self.reset();
            self.focus_id = focus.to_string();
        }
        if t.viewing_other_car != self.other_camera {
            self.reset();
            self.other_camera = t.viewing_other_car;
        }
        self.time += f64::from(seconds);
        if t.brake < 0.1 {
            self.observed = [false; 2];
        }
        let wheels = t.tyre_rps;
        let measured = t.replay.as_ref().is_some_and(|r| r.vehicle_telemetry_available);
        // (`seconds is <= 0 or > 0.3f`: a NaN is neither, as in the C#)
        if t.viewing_other_car && !measured
            || seconds <= 0.0
            || seconds > 0.3
            || t.pit_mode != PitMode::None
            || t.speed_kph() < 60.0
            || !t.speed.is_finite()
            || t.steering.abs() > 0.06
            || wheels.iter().any(|w| !w.is_finite())
        {
            self.end_braking();
            return;
        }

        if t.brake < 0.01
            && t.throttle > 0.15
            && t.throttle < 0.85
            && wheels.iter().all(|w| w.abs() > 1.0)
        {
            for (w, wheel) in wheels.iter().enumerate() {
                self.scale[w] += f64::from(wheel.abs() / t.speed * seconds);
            }
            self.calibration += seconds;
        }
        if self.calibration < 2.0 || t.brake < 0.4 || t.abs_active {
            self.end_braking();
            return;
        }

        let locked = |w: usize| {
            f64::from(wheels[w].abs() / t.speed)
                < self.scale[w] / f64::from(self.calibration) * 0.55
        };
        let (front, rear) = (locked(0) && locked(1), locked(2) && locked(3));
        // Both axles slowing together can be a shared-memory car change or a frame with absent wheel data. An
        // axle-specific diagnosis is justified only when the other axle is still rotating normally.
        if front == rear {
            self.end_braking();
            return;
        }
        let axle = if front { 0 } else { 1 };
        self.lock_time[1 - axle] = 0.0;
        self.lock_time[axle] += seconds;
        if self.lock_time[axle] < 0.35 || self.observed[axle] {
            return;
        }
        self.observed[axle] = true;
        self.occurrences[axle] += 1;
        if self.time - self.last_jack[axle] >= 90.0 {
            let trigger = if front {
                "replay_lock_front"
            } else {
                "replay_lock_rear"
            };
            self.pending.push_back((
                Line {
                    persona: "Jack",
                    trigger,
                },
                self.time,
            ));
            self.last_jack[axle] = self.time;
        }
        // A setup hypothesis needs repeated observations, separate braking zones, and a slow cadence.
        let bias = t.brake_bias;
        let bias_known = bias.is_finite() && (bias > 0.3 && bias < 0.8 || bias > 30.0 && bias < 80.0);
        if self.occurrences[axle] >= 3 && self.time - self.last_carlo[axle] >= 300.0 && bias_known {
            let trigger = if front {
                "replay_bias_front"
            } else {
                "replay_bias_rear"
            };
            self.pending.push_back((
                Line {
                    persona: "Carlo",
                    trigger,
                },
                self.time,
            ));
            self.last_carlo[axle] = self.time;
        }
        while self.pending.len() > 2 {
            self.pending.pop_front();
        }
    }

    pub fn take(&mut self) -> Option<Line> {
        while let Some((line, at)) = self.pending.pop_front() {
            if self.time - at <= 4.0 {
                return Some(line);
            }
        }
        None
    }

    pub fn clear_pending(&mut self) {
        self.pending.clear();
    }

    pub fn reset(&mut self) {
        self.scale = [0.0; 4];
        self.occurrences = [0; 2];
        self.observed = [false; 2];
        self.last_jack = [-9999.0; 2];
        self.last_carlo = [-9999.0; 2];
        self.calibration = 0.0;
        self.time = 0.0;
        self.pending.clear();
        self.end_braking();
    }

    fn end_braking(&mut self) {
        self.lock_time = [0.0; 2];
    }
}
