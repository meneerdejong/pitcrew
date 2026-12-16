//! Port of `Replay/ReplayFrameClock.cs`.

use pitcrew_core::models::{PitMode, TelemetryData};

use crate::commentary::text::fixed_f32;
use crate::race::clock::{self, Ticks, NEVER};

/// What a frame did to the replay's clock.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Change {
    Baseline,
    Advanced,
    Waiting,
    Paused,
    Seek,
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Step {
    pub kind: Change,
    pub seconds: f32,
}

impl Step {
    fn new(kind: Change, seconds: f32) -> Step {
        Step { kind, seconds }
    }
}

/// A `Dictionary` that is only added to and overwritten: the entries in the order they came.
#[derive(Debug, Clone, Default)]
struct Ordered<V> {
    entries: Vec<(String, V)>,
}

impl<V: Copy> Ordered<V> {
    fn set(&mut self, key: String, value: V) {
        match self.entries.iter_mut().find(|(k, _)| *k == key) {
            Some(entry) => entry.1 = value,
            None => self.entries.push((key, value)),
        }
    }

    fn get(&self, key: &str) -> Option<V> {
        self.entries.iter().find(|(k, _)| k == key).map(|(_, v)| *v)
    }
}

type Cars = Ordered<(f64, f32)>;

/// Uses a native replay cursor when available, otherwise the same field cars' progress. Anonymous picture movement
/// is a speech-presence clock only: it cannot establish gaps, lap times or race hours. Packet counters alone never
/// prove that pictures are playing. Discontinuities start a fresh observation segment, without manufacturing race
/// events.
#[derive(Debug)]
pub struct ReplayFrameClock {
    cars: Cars,
    session: String,
    last_frame: Ticks,
    last_movement: Ticks,
    remaining: f32,
    source: &'static str,
    position: f64,
    motion: Ordered<(f32, f32, f32)>,
    elapsed_seconds: f64,
}

impl Default for ReplayFrameClock {
    fn default() -> Self {
        Self::new()
    }
}

fn since(now: Ticks, then: Ticks) -> f64 {
    clock::seconds(now - then)
}

impl ReplayFrameClock {
    pub fn new() -> Self {
        ReplayFrameClock {
            cars: Cars::default(),
            session: String::new(),
            last_frame: NEVER,
            last_movement: NEVER,
            remaining: 0.0,
            source: "",
            position: 0.0,
            motion: Ordered::default(),
            elapsed_seconds: 0.0,
        }
    }

    pub fn elapsed_seconds(&self) -> f64 {
        self.elapsed_seconds
    }

    /// `now`: the wall clock, in seconds.
    pub fn read(&mut self, frame: &TelemetryData, now: f64) -> Step {
        let now = clock::ticks(now);
        let replay = frame.replay.as_ref();
        let session = format!(
            "{}|{}|{:?}|{}|{}",
            frame.track_name,
            frame.track_variation,
            frame.session_state,
            fixed_f32(frame.track_length, 0, 1),
            replay.map(|r| r.timeline_id.as_str()).unwrap_or_default()
        );
        if let Some(position) = replay.and_then(|r| r.position_seconds) {
            if position.is_finite() && position >= 0.0 {
                return self.read_position(frame, now, session, position);
            }
        }
        let current = Self::cars(frame);
        if current.entries.is_empty() {
            return self.read_motion(frame, now, session);
        }
        if self.source != "field" || self.cars.entries.is_empty() || session != self.session {
            self.source = "field";
            self.baseline(current, frame, session, now);
            return Step::new(Change::Baseline, 0.0);
        }

        let wall = since(now, self.last_frame).max(0.0);
        let mut estimates: Vec<f64> = Vec::new();
        let (mut backwards, mut compared) = (0, 0);
        for (name, car) in &current.entries {
            let Some(previous) = self.cars.get(name) else {
                continue;
            };
            compared += 1;
            let distance = car.0 - previous.0;
            if distance < -3.0 {
                backwards += 1;
                continue;
            }
            let speed = (car.1 + previous.1) * 0.5;
            if distance > 0.01 && speed > 2.0 {
                estimates.push(distance / f64::from(speed));
            }
        }
        estimates.sort_by(f64::total_cmp);
        let mut seconds = if estimates.is_empty() {
            0.0
        } else {
            estimates[estimates.len() / 2]
        };

        // No matching cars, going backwards, a skipped section, or returning after a long missing feed: build a
        // baseline, never manufacture overtakes, finishers or lap records across that gap. Up to four-times
        // playback is continuous.
        if compared == 0
            || backwards > compared / 2
            || seconds > (wall * 4.0 + 0.15).max(0.5)
            || wall > 2.0
        {
            self.baseline(current, frame, session, now);
            return Step::new(Change::Seek, 0.0);
        }

        // An actual game clock is more precise, where it agrees with the cars. Some replay feeds keep the live
        // event countdown ticking while the pictures are frozen, so a countdown on its own must never advance this
        // clock.
        let countdown = self.remaining - frame.session_time_remaining;
        if seconds > 0.0
            && self.remaining > 0.0
            && frame.session_time_remaining > 0.0
            && countdown > 0.0
            && (f64::from(countdown) - seconds).abs() < (seconds * 0.5).max(0.03)
        {
            seconds = f64::from(countdown);
        }
        self.remember(current, frame, now);
        if seconds <= 0.0 {
            return Step::new(
                if since(now, self.last_movement) >= 0.35 {
                    Change::Paused
                } else {
                    Change::Waiting
                },
                0.0,
            );
        }

        self.last_movement = now;
        self.elapsed_seconds += seconds;
        Step::new(Change::Advanced, seconds as f32)
    }

    pub fn reset(&mut self) {
        self.cars.entries.clear();
        self.session.clear();
        self.elapsed_seconds = 0.0;
        self.motion.entries.clear();
        self.source = "";
        self.position = 0.0;
        self.last_frame = NEVER;
        self.last_movement = NEVER;
    }

    fn baseline(&mut self, cars: Cars, frame: &TelemetryData, session: String, now: Ticks) {
        self.session = session;
        self.last_movement = now;
        self.remember(cars, frame, now);
    }

    fn remember(&mut self, cars: Cars, frame: &TelemetryData, now: Ticks) {
        self.cars = cars;
        self.remaining = frame.session_time_remaining;
        self.last_frame = now;
    }

    fn cars(frame: &TelemetryData) -> Cars {
        let mut cars = Cars::default();
        if frame.replay.as_ref().is_some_and(|r| !r.field_available) {
            return cars;
        }
        if !frame.track_length.is_finite() || frame.track_length < 100.0 {
            return cars;
        }
        for p in &frame.participants {
            if p.is_active
                && !p.name.is_empty()
                && p.current_lap_distance.is_finite()
                && p.speed.is_finite()
                && p.current_lap_distance >= 0.0
                && p.current_lap_distance <= frame.track_length
                && p.pit_mode == PitMode::None
            {
                let key = if p.vehicle_id.is_empty() {
                    p.name.clone()
                } else {
                    format!("vehicle:{}", p.vehicle_id)
                };
                cars.set(
                    key,
                    (
                        f64::from(p.laps_completed) * f64::from(frame.track_length)
                            + f64::from(p.current_lap_distance),
                        p.speed,
                    ),
                );
            }
        }
        cars
    }

    fn read_position(
        &mut self,
        frame: &TelemetryData,
        now: Ticks,
        session: String,
        position: f64,
    ) -> Step {
        if self.source != "position" || self.session != session {
            self.source = "position";
            self.session = session;
            self.position = position;
            self.last_frame = now;
            self.last_movement = now;
            return Step::new(Change::Baseline, 0.0);
        }
        let wall = since(now, self.last_frame).max(0.0);
        let seconds = position - self.position;
        self.position = position;
        self.last_frame = now;
        let rate = frame.replay.as_ref().and_then(|r| r.playback_speed);
        let speed = match rate {
            Some(rate) if rate.is_finite() && rate > 0.0 => rate,
            _ => 4.0,
        };
        if seconds < -0.002
            || seconds > (wall * f64::from(speed.max(4.0)) + 0.15).max(0.5)
            || wall > 2.0
        {
            self.last_movement = now;
            return Step::new(Change::Seek, 0.0);
        }
        if rate == Some(0.0) || seconds <= 0.0 {
            return Step::new(
                if rate == Some(0.0) || since(now, self.last_movement) >= 0.35 {
                    Change::Paused
                } else {
                    Change::Waiting
                },
                0.0,
            );
        }
        self.last_movement = now;
        self.elapsed_seconds += seconds;
        Step::new(Change::Advanced, seconds as f32)
    }

    fn read_motion(&mut self, frame: &TelemetryData, now: Ticks, session: String) -> Step {
        let replay = frame.replay.as_ref();
        let mut points: Ordered<(f32, f32, f32)> = Ordered::default();
        match replay.and_then(|r| r.focus_world_position.map(|p| (r, p))) {
            Some((r, p)) if p.iter().all(|v| v.is_finite()) => {
                points.set(format!("focus:{}", r.focus_id), (p[0], p[1], p[2]));
            }
            _ => {
                for car in &frame.other_cars {
                    if car.x.is_finite() && car.y.is_finite() && car.z.is_finite() {
                        points.set(car.id.clone(), (car.x, car.y, car.z));
                    }
                }
            }
        }
        let baseline = self.source != "motion" || self.session != session;
        let wall = since(now, self.last_frame).max(0.0);
        let mut moved: Vec<f64> = Vec::new();
        for (id, p2) in &points.entries {
            if let Some(p1) = self.motion.get(id) {
                moved.push(
                    (f64::from(p2.0 - p1.0).powf(2.0)
                        + f64::from(p2.1 - p1.1).powf(2.0)
                        + f64::from(p2.2 - p1.2).powf(2.0))
                    .sqrt(),
                );
            }
        }
        let any_points = !points.entries.is_empty();
        self.motion = points;
        self.source = "motion";
        self.session = session;
        self.last_frame = now;
        if baseline {
            self.last_movement = now;
            return Step::new(Change::Baseline, 0.0);
        }
        let rate = replay.and_then(|r| r.playback_speed);
        if moved.is_empty() {
            return Step::new(
                if any_points {
                    Change::Seek
                } else if since(now, self.last_movement) >= 0.35 {
                    Change::Paused
                } else {
                    Change::Waiting
                },
                0.0,
            );
        }
        let mut moving: Vec<f64> = moved.iter().copied().filter(|d| *d > 0.005).collect();
        moving.sort_by(f64::total_cmp);
        let distance = if moving.is_empty() {
            0.0
        } else {
            moving[moving.len() / 2]
        };
        let measured = replay.is_some_and(|r| r.vehicle_telemetry_available);
        let top_speed: f32 = if measured && frame.speed.is_finite() {
            frame.speed.max(0.0)
        } else {
            150.0
        };
        let plausible = (f64::from(top_speed) * wall * 8.0 + 5.0).max(25.0);
        if wall > 2.0 || distance > plausible {
            self.last_movement = now;
            return Step::new(Change::Seek, 0.0);
        }
        if rate == Some(0.0) || distance <= 0.005 {
            return Step::new(
                if rate == Some(0.0) || since(now, self.last_movement) >= 0.35 {
                    Change::Paused
                } else {
                    Change::Waiting
                },
                0.0,
            );
        }
        // With no native clock or coherent speed this is a speech/presence clock only. It must never create lap
        // times, gaps or race-hour claims; no field is available on this path.
        let seconds = match rate {
            Some(rate) if rate.is_finite() && rate > 0.0 => wall * f64::from(rate),
            _ if measured && frame.speed > 2.0 => distance / f64::from(frame.speed),
            _ => wall,
        };
        self.last_movement = now;
        self.elapsed_seconds += seconds;
        Step::new(Change::Advanced, seconds as f32)
    }
}
