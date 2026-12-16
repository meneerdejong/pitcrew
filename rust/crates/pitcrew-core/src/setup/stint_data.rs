//! Port of `Setup/StintData.cs`.

use super::grip_envelope::GripEnvelope;
use super::setup_model::{named_enum, Axle};
use super::tyre_grip_stats::TyreGripStats;
use crate::championship::dotnet::clamp_f32;
use crate::strategy::{maxf, minf, EngineerSample, PitPhase};
use std::collections::BTreeMap;

named_enum! {
    /// Part of the corner: turning in (braking), the middle, coming out (throttle).
    pub enum CornerPart { Entry, Mid, Exit }
}

const LOW_RIDE_CM: f32 = 0.3;
const SPOT_BUCKET: f32 = 50.0;

/// What Carlo gathers over a stint to get setup advice out of it afterwards.
///
/// Only on the track and at speed, with the time as weight (a moment of measurement counts for as long as it lasted).
/// What it measures:
///  - tyre temperature inside/centre/outside per tyre (pressure, camber) and front against rear (balance);
///  - locking and wheelspin from the wheel speeds: a wheel that turns much slower under braking than the car drives
///    is locking, a rear wheel that turns much faster under full throttle is spinning;
///  - countersteering (oversteer) per part of the corner: steering and the car's rotation the wrong way round against
///    ordinary cornering. Which way is "ordinary" it learns from the stint itself, because that differs per game;
///  - ride height (on the floor), brake temperatures per lap, water temperature, the limiter in top gear;
///  - how much of the lap is full throttle: says whether this is a track for little or much downforce.
#[derive(Debug, Clone, PartialEq)]
pub struct StintData {
    seconds: f32,
    laps: i32,
    max_speed: f32,
    full_throttle_seconds: f32,

    // Tyres
    tyre: [f64; 4],
    inner: [f64; 4],
    centre: [f64; 4],
    outer: [f64; 4],
    tyre_weight: f64,

    // Brakes: the highest temperature per lap, per wheel
    lap_peak: [f32; 4],
    lap_peaks: Vec<[f32; 4]>,
    lap: i32,

    // Ride height: time on the floor per axle
    front_low_seconds: f32,
    rear_low_seconds: f32,
    front_min_ride: f32,
    rear_min_ride: f32,

    // Where in the lap the car touches the ground, per stretch of 50 m, per axle (seconds).
    front_low_at: BTreeMap<i32, f32>,
    rear_low_at: BTreeMap<i32, f32>,

    // Ride height at speed, straight on: when that changes between two stints, the car has been worked on.
    front_ride_sum: f64,
    rear_ride_sum: f64,
    ride_weight: f64,

    // Engine
    water_max: f32,
    water_sum: f64,
    water_weight: f64,

    // Gears
    limiter_top_gear_seconds: f32,
    top_gear_used: i32,
    num_gears: i32,
    top_gear_max_rpm_fraction: f32,

    // Wheel speeds: what is normal (straight on, a little throttle)
    k_front: f64,
    k_rear: f64,
    k_count: i32,
    braking_seconds: f32,
    front_lock_seconds: f32,
    rear_lock_seconds: f32,
    power_seconds: f32,
    wheelspin_seconds: f32,

    // Countersteering: time with steering and rotation the same / opposite, per part and speed
    same: [[f32; 2]; 3],
    opposite: [[f32; 2]; 3],
    corner: [[f32; 2]; 3],
    mismatch_run: f32,
    match_run: f32,

    // Conditions
    rain_sum: f64,
    track_sum: f64,
    cond_weight: f64,

    // The last settings from the telemetry
    brake_bias: f32,
    wing_front: f32,
    wing_rear: f32,
    tc: i32,
    abs: i32,

    last_time: f32,

    grip: GripEnvelope,
    tyres: TyreGripStats,
}

impl Default for StintData {
    fn default() -> Self {
        Self {
            seconds: 0.0,
            laps: 0,
            max_speed: 0.0,
            full_throttle_seconds: 0.0,
            tyre: [0.0; 4],
            inner: [0.0; 4],
            centre: [0.0; 4],
            outer: [0.0; 4],
            tyre_weight: 0.0,
            lap_peak: [0.0; 4],
            lap_peaks: Vec::new(),
            lap: -1,
            front_low_seconds: 0.0,
            rear_low_seconds: 0.0,
            front_min_ride: f32::MAX,
            rear_min_ride: f32::MAX,
            front_low_at: BTreeMap::new(),
            rear_low_at: BTreeMap::new(),
            front_ride_sum: 0.0,
            rear_ride_sum: 0.0,
            ride_weight: 0.0,
            water_max: 0.0,
            water_sum: 0.0,
            water_weight: 0.0,
            limiter_top_gear_seconds: 0.0,
            top_gear_used: 0,
            num_gears: 0,
            top_gear_max_rpm_fraction: 0.0,
            k_front: 0.0,
            k_rear: 0.0,
            k_count: 0,
            braking_seconds: 0.0,
            front_lock_seconds: 0.0,
            rear_lock_seconds: 0.0,
            power_seconds: 0.0,
            wheelspin_seconds: 0.0,
            same: [[0.0; 2]; 3],
            opposite: [[0.0; 2]; 3],
            corner: [[0.0; 2]; 3],
            mismatch_run: 0.0,
            match_run: 0.0,
            rain_sum: 0.0,
            track_sum: 0.0,
            cond_weight: 0.0,
            brake_bias: 0.0,
            wing_front: 0.0,
            wing_rear: 0.0,
            tc: -1,
            abs: -1,
            last_time: f32::NAN,
            grip: GripEnvelope::new(),
            tyres: TyreGripStats::new(),
        }
    }
}

impl StintData {
    /// The tread counts as one temperature when inside, centre and outside are within this (°C) of each other.
    pub const FLAT_TREAD_DEGREES: f32 = 1.0;

    pub fn new() -> Self {
        Self::default()
    }

    pub fn seconds(&self) -> f32 {
        self.seconds
    }
    pub fn laps(&self) -> i32 {
        self.laps
    }
    pub fn max_speed(&self) -> f32 {
        self.max_speed
    }
    pub fn full_throttle_seconds(&self) -> f32 {
        self.full_throttle_seconds
    }
    pub fn front_low_seconds(&self) -> f32 {
        self.front_low_seconds
    }
    pub fn rear_low_seconds(&self) -> f32 {
        self.rear_low_seconds
    }
    pub fn front_min_ride(&self) -> f32 {
        self.front_min_ride
    }
    pub fn rear_min_ride(&self) -> f32 {
        self.rear_min_ride
    }
    pub fn front_ride_at_speed(&self) -> f32 {
        if self.ride_weight > 1.0 {
            (self.front_ride_sum / self.ride_weight) as f32
        } else {
            0.0
        }
    }
    pub fn rear_ride_at_speed(&self) -> f32 {
        if self.ride_weight > 1.0 {
            (self.rear_ride_sum / self.ride_weight) as f32
        } else {
            0.0
        }
    }
    pub fn water_max(&self) -> f32 {
        self.water_max
    }
    pub fn limiter_top_gear_seconds(&self) -> f32 {
        self.limiter_top_gear_seconds
    }
    pub fn top_gear_used(&self) -> i32 {
        self.top_gear_used
    }
    pub fn num_gears(&self) -> i32 {
        self.num_gears
    }
    pub fn top_gear_max_rpm_fraction(&self) -> f32 {
        self.top_gear_max_rpm_fraction
    }
    pub fn braking_seconds(&self) -> f32 {
        self.braking_seconds
    }
    pub fn front_lock_seconds(&self) -> f32 {
        self.front_lock_seconds
    }
    pub fn rear_lock_seconds(&self) -> f32 {
        self.rear_lock_seconds
    }
    pub fn power_seconds(&self) -> f32 {
        self.power_seconds
    }
    pub fn wheelspin_seconds(&self) -> f32 {
        self.wheelspin_seconds
    }
    pub fn brake_bias(&self) -> f32 {
        self.brake_bias
    }
    pub fn wing_front(&self) -> f32 {
        self.wing_front
    }
    pub fn wing_rear(&self) -> f32 {
        self.wing_rear
    }
    pub fn tc(&self) -> i32 {
        self.tc
    }
    pub fn abs(&self) -> i32 {
        self.abs
    }

    /// The car's grip lap by lap (corners by speed, braking), from the second lap of the stint: to compare stints.
    pub fn grip(&self) -> &GripEnvelope {
        &self.grip
    }

    /// Slip angle, load and camber per wheel where the game gives them, for the camber and balance advice to come.
    pub fn tyres(&self) -> &TyreGripStats {
        &self.tyres
    }

    pub fn add(&mut self, s: &EngineerSample) {
        let dt = if self.last_time.is_nan() { 0.0 } else { clamp_f32(s.time - self.last_time, 0.0, 0.25) };
        self.last_time = s.time;
        if !s.in_car || s.pit != PitPhase::None || s.speed < 8.0 {
            return;
        }

        // Count laps and keep the peak of the lap before.
        if self.lap != s.laps_completed {
            if self.lap >= 0 && self.lap_peak.iter().any(|p| *p > 0.0) {
                self.lap_peaks.push(self.lap_peak);
                self.laps += 1;
            }
            self.lap_peak = [0.0; 4];
            self.lap = s.laps_completed;
        }
        if dt <= 0.0 {
            return;
        }

        self.seconds += dt;
        self.max_speed = maxf(self.max_speed, s.speed);
        if s.throttle > 0.95 {
            self.full_throttle_seconds += dt;
        }

        self.brake_bias = s.brake_bias;
        self.wing_front = s.wing_front;
        self.wing_rear = s.wing_rear;
        self.tc = s.tc;
        self.abs = s.abs;
        self.rain_sum += f64::from(s.rain * dt);
        self.track_sum += f64::from(s.track_temp * dt);
        self.cond_weight += f64::from(dt);

        // Tyre temperatures only after the first lap of the stint: the out-lap on cold tyres pulled the average to
        // 75 degrees while they ran at 90 after it.
        if self.laps >= 1 {
            self.add_tyres(s, dt);
        }
        if self.laps >= 1 {
            self.grip.add(s.laps_completed, s.speed, s.lateral_accel, s.longitudinal_accel, s.brake);
        }
        if self.laps >= 1 {
            self.tyres.add(
                s.tyre_slip_angle.as_ref().map(|v| &v[..]),
                s.tyre_load.as_ref().map(|v| &v[..]),
                s.tyre_camber.as_ref().map(|v| &v[..]),
                s.lateral_accel,
                s.steering,
                s.throttle,
                s.brake,
                dt,
            );
        }
        for w in 0..4 {
            self.lap_peak[w] = maxf(self.lap_peak[w], s.brake_temp[w]);
        }
        self.add_ride_height(s, dt);
        self.add_engine(s, dt);
        self.add_wheel_speeds(s, dt);
        self.add_cornering(s, dt);
    }

    fn add_tyres(&mut self, s: &EngineerSample, dt: f32) {
        if s.tyre_temp.iter().all(|t| *t <= 1.0) {
            return;
        }
        for w in 0..4 {
            // Left/right is the car's. On the left tyres the right is the inside.
            let left_wheel = w == 0 || w == 2;
            let inner = if left_wheel { s.tyre_temp_right[w] } else { s.tyre_temp_left[w] };
            let outer = if left_wheel { s.tyre_temp_left[w] } else { s.tyre_temp_right[w] };
            self.tyre[w] += f64::from(s.tyre_temp[w] * dt);
            self.inner[w] += f64::from(inner * dt);
            self.centre[w] += f64::from(s.tyre_temp_centre[w] * dt);
            self.outer[w] += f64::from(outer * dt);
        }
        self.tyre_weight += f64::from(dt);
    }

    fn add_ride_height(&mut self, s: &EngineerSample, dt: f32) {
        let rh = &s.ride_height;
        if rh[0] + rh[1] + rh[2] + rh[3] <= 0.01 {
            return; // the game does not give it
        }
        self.front_min_ride = minf(self.front_min_ride, minf(rh[0], rh[1]));
        self.rear_min_ride = minf(self.rear_min_ride, minf(rh[2], rh[3]));
        let bucket = if s.track_length > 0.0 { (s.lap_distance / SPOT_BUCKET) as i32 } else { -1 };
        if minf(rh[0], rh[1]) < LOW_RIDE_CM {
            self.front_low_seconds += dt;
            if bucket >= 0 {
                *self.front_low_at.entry(bucket).or_insert(0.0) += dt;
            }
        }
        if minf(rh[2], rh[3]) < LOW_RIDE_CM {
            self.rear_low_seconds += dt;
            if bucket >= 0 {
                *self.rear_low_at.entry(bucket).or_insert(0.0) += dt;
            }
        }
        if s.speed > 42.0 && s.steering.abs() < 0.03 && s.brake < 0.05 {
            self.front_ride_sum += f64::from((rh[0] + rh[1]) / 2.0 * dt);
            self.rear_ride_sum += f64::from((rh[2] + rh[3]) / 2.0 * dt);
            self.ride_weight += f64::from(dt);
        }
    }

    /// Where the car touches the ground (metres from the line), with how many seconds (over the stint) it happened at
    /// each place; the worst first.
    pub fn low_spot_times(&self, axle: Axle) -> Vec<(f32, f32)> {
        let at = if axle == Axle::Front { &self.front_low_at } else { &self.rear_low_at };
        let min_per_spot = 0.05 * self.laps.max(1) as f32;
        let mut spots: Vec<(f32, f32)> = Vec::new();
        for (b, seconds) in at {
            let b = *b as f32;
            if *seconds < min_per_spot * 0.5 {
                continue;
            }
            match spots.last_mut() {
                Some(last) if b * SPOT_BUCKET - last.0 <= 1.5 * SPOT_BUCKET => {
                    let sec = last.1 + seconds;
                    *last = ((last.0 * last.1 + (b + 0.5) * SPOT_BUCKET * seconds) / sec, sec);
                }
                _ => spots.push(((b + 0.5) * SPOT_BUCKET, *seconds)),
            }
        }
        spots.retain(|x| x.1 >= min_per_spot);
        spots.sort_by(|a, b| b.1.total_cmp(&a.1));
        spots
    }

    fn add_engine(&mut self, s: &EngineerSample, dt: f32) {
        if s.water_temp > 1.0 {
            self.water_max = maxf(self.water_max, s.water_temp);
            self.water_sum += f64::from(s.water_temp * dt);
            self.water_weight += f64::from(dt);
        }
        // Real gears only: a stray reading ("gear 36") does not count.
        if s.num_gears <= 0 || s.max_rpm <= 0.0 || s.gear < 1 || s.gear > s.num_gears {
            return;
        }
        self.num_gears = s.num_gears;
        self.top_gear_used = self.top_gear_used.max(s.gear);
        if s.gear == s.num_gears {
            self.top_gear_max_rpm_fraction = maxf(self.top_gear_max_rpm_fraction, s.rpm / s.max_rpm);
            if s.rpm >= 0.985 * s.max_rpm && s.throttle > 0.9 {
                self.limiter_top_gear_seconds += dt;
            }
        }
    }

    fn add_wheel_speeds(&mut self, s: &EngineerSample, dt: f32) {
        let r = &s.tyre_rps;
        if r[0] == 0.0 && r[2] == 0.0 {
            return;
        }
        let v = s.speed;

        // Straight on, without braking, with a little throttle: that is how a wheel turns normally.
        if s.brake < 0.01 && s.throttle > 0.15 && s.throttle < 0.85 && s.steering.abs() < 0.03 && v > 20.0 {
            self.k_front += f64::from((r[0].abs() + r[1].abs()) / 2.0 / v);
            self.k_rear += f64::from((r[2].abs() + r[3].abs()) / 2.0 / v);
            self.k_count += 1;
        }
        if self.k_count < 40 || v < 15.0 {
            return;
        }
        let kf = self.k_front / f64::from(self.k_count);
        let kr = self.k_rear / f64::from(self.k_count);

        if s.brake > 0.3 {
            self.braking_seconds += dt;
            if f64::from(minf(r[0].abs(), r[1].abs()) / v) < 0.8 * kf {
                self.front_lock_seconds += dt;
            }
            if f64::from(minf(r[2].abs(), r[3].abs()) / v) < 0.8 * kr {
                self.rear_lock_seconds += dt;
            }
        } else if s.throttle > 0.7 && s.gear >= 1 {
            self.power_seconds += dt;
            if f64::from(maxf(r[2].abs(), r[3].abs()) / v) > 1.10 * kr {
                self.wheelspin_seconds += dt;
            }
        }
    }

    fn add_cornering(&mut self, s: &EngineerSample, dt: f32) {
        if s.speed < 15.0 || (s.lateral_accel.abs() < 4.0 && s.yaw_rate.abs() < 0.1) {
            self.mismatch_run = 0.0;
            self.match_run = 0.0;
            return;
        }

        let part = if s.brake > 0.1 {
            0
        } else if s.throttle > 0.5 {
            2
        } else {
            1
        };
        let band = if s.speed * 3.6 > 140.0 { 1 } else { 0 };
        self.corner[part][band] += dt;

        if s.steering.abs() < 0.03 || s.yaw_rate.abs() < 0.25 {
            self.mismatch_run = 0.0;
            self.match_run = 0.0;
            return;
        }
        let same = (s.steering > 0.0) == (s.yaw_rate > 0.0);

        // A change from left to right (a chicane) gives the wrong side for a moment; countersteering lasts. Only after
        // 0.2 s does it count - for both sides, because which side is "ordinary" differs per game.
        if same {
            self.mismatch_run += dt;
            self.match_run = 0.0;
            if self.mismatch_run >= 0.2 {
                self.same[part][band] += dt;
            }
        } else {
            self.match_run += dt;
            self.mismatch_run = 0.0;
            if self.match_run >= 0.2 {
                self.opposite[part][band] += dt;
            }
        }
    }

    // ── Outcomes ──

    pub fn has_tyres(&self) -> bool {
        self.tyre_weight > 5.0
    }
    pub fn tyre_avg(&self, w: usize) -> f32 {
        (self.tyre[w] / self.tyre_weight.max(1e-6)) as f32
    }
    pub fn inner(&self, w: usize) -> f32 {
        (self.inner[w] / self.tyre_weight.max(1e-6)) as f32
    }
    pub fn centre(&self, w: usize) -> f32 {
        (self.centre[w] / self.tyre_weight.max(1e-6)) as f32
    }
    pub fn outer(&self, w: usize) -> f32 {
        (self.outer[w] / self.tyre_weight.max(1e-6)) as f32
    }

    /// The tread is one temperature across every tyre, all stint long: the game gives no real profile, so the
    /// pressures and the camber cannot be read from it. Assetto Corsa EVO has inner, centre and outer within 0.6 °C at
    /// every wheel over the whole Spa weekend (22 October 2026), and Carlo asked for more negative camber after every
    /// stint.
    pub fn flat_tread(&self) -> bool {
        self.has_tyres()
            && (0..4).all(|w| {
                (self.inner(w) - self.outer(w)).abs() < Self::FLAT_TREAD_DEGREES
                    && (self.centre(w) - (self.inner(w) + self.outer(w)) / 2.0).abs() < Self::FLAT_TREAD_DEGREES
            })
    }

    /// The average of the highest brake temperature per lap.
    pub fn brake_peak(&self, w: usize) -> f32 {
        if self.lap_peaks.is_empty() {
            return 0.0;
        }
        let sum: f64 = self.lap_peaks.iter().map(|p| f64::from(p[w])).sum();
        (sum / self.lap_peaks.len() as f64) as f32
    }
    pub fn brake_laps(&self) -> usize {
        self.lap_peaks.len()
    }

    pub fn water_avg(&self) -> f32 {
        if self.water_weight > 0.0 {
            (self.water_sum / self.water_weight) as f32
        } else {
            0.0
        }
    }
    pub fn rain_avg(&self) -> f32 {
        if self.cond_weight > 0.0 {
            (self.rain_sum / self.cond_weight) as f32
        } else {
            0.0
        }
    }
    pub fn full_throttle_fraction(&self) -> f32 {
        if self.seconds > 0.0 {
            self.full_throttle_seconds / self.seconds
        } else {
            0.0
        }
    }
    pub fn wheel_speeds_known(&self) -> bool {
        self.k_count >= 40
    }

    /// Part of the cornering time that was countersteered, per part of the corner (and optionally only fast or slow
    /// corners). "Ordinary" is the side that occurs most; the other is countersteering.
    pub fn countersteer_share(&self, part: CornerPart, fast: Option<bool>) -> f32 {
        // Which side is normal? Seen over the whole stint.
        let (mut all_same, mut all_opp) = (0f32, 0f32);
        for p in 0..3 {
            for b in 0..2 {
                all_same += self.same[p][b];
                all_opp += self.opposite[p][b];
            }
        }
        if all_same + all_opp < 5.0 {
            return 0.0;
        }
        let normal_is_opposite = all_opp >= all_same;

        let (mut minority, mut corner) = (0f32, 0f32);
        let part = part as usize;
        for b in 0..2 {
            if fast.is_some_and(|fast| (b == 1) != fast) {
                continue;
            }
            minority += if normal_is_opposite { self.same[part][b] } else { self.opposite[part][b] };
            corner += self.corner[part][b];
        }
        if corner > 2.0 {
            minority / corner
        } else {
            0.0
        }
    }

    pub fn corner_seconds(&self, part: CornerPart) -> f32 {
        self.corner[part as usize][0] + self.corner[part as usize][1]
    }

    pub fn fast_corner_share(&self) -> f32 {
        let (mut fast, mut all) = (0f32, 0f32);
        for p in 0..3 {
            fast += self.corner[p][1];
            all += self.corner[p][0] + self.corner[p][1];
        }
        if all > 0.0 {
            fast / all
        } else {
            0.0
        }
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::setup::grip_envelope::tests::Lcg;
    use crate::setup::grip_envelope::GripBand;
    use crate::setup::text::round_trip_f32 as r;
    use crate::setup::text::tests::assert_lines;

    /// A made-up stint, the same one the C# generator drives (testdata/GoldenGenerator.cs): laps of 60 s at 20 frames
    /// a second with a straight, a braking zone, a corner and its exit, and a stretch of part throttle. `variant`
    /// picks the car's troubles: 0 a clean car, 1 everything wrong (locking fronts, wheelspin, oversteer, bottoming,
    /// hot brakes and water, on the limiter), 2 a wet stint with a flat tread and a cold engine, 3 rear trouble
    /// (rear locking, hot rears, low rear ride height in one place).
    pub(crate) fn stint(seed: u32, variant: i32, laps: i32) -> StintData {
        let mut rng = Lcg(seed);
        let mut d = StintData::new();
        let frames = laps * 1200 + 300;
        for n in 0..frames {
            let phase = n % 1200;
            let noise = rng.next();
            let mut s = EngineerSample {
                time: n as f32 * 0.05,
                in_car: true,
                laps_completed: n / 1200,
                track_length: 4000.0,
                lap_distance: phase as f32 * 4000.0 / 1200.0,
                num_gears: 6,
                max_rpm: 8000.0,
                brake_bias: 0.56,
                wing_front: 3.0,
                wing_rear: 7.0,
                tc: if variant == 0 { 4 } else { -1 },
                abs: 2,
                track_temp: 28.5,
                rain: if variant == 2 { 0.4 + 0.2 * noise } else { 0.0 },
                ..Default::default()
            };
            let k = 0.35; // wheel turns per metre
            if phase < 400 {
                // the straight: full throttle, top gear
                s.speed = 55.0 + phase as f32 * 0.05;
                s.throttle = 1.0;
                s.gear = if variant == 3 && phase > 100 { 5 } else { 6 };
                s.rpm = if variant == 1 { 7950.0 } else { 6500.0 + phase as f32 };
                s.lateral_accel = 0.5 * noise;
                s.longitudinal_accel = -1.0;
            } else if phase < 520 {
                // braking
                s.speed = 75.0 - (phase - 400) as f32 * 0.35;
                s.brake = 0.9;
                s.gear = 4;
                s.rpm = 6000.0;
                s.steering = if phase > 480 { 0.12 } else { 0.0 };
                s.yaw_rate = if phase > 480 { 0.3 } else { 0.0 };
                s.lateral_accel = if phase > 480 { 6.0 } else { 0.3 };
                s.longitudinal_accel = 14.0 + 4.0 * noise;
            } else if phase < 760 {
                // the middle of the corner
                s.speed = if variant == 0 { 42.0 } else { 33.0 };
                s.throttle = 0.3;
                s.gear = 3;
                s.rpm = 5500.0;
                s.steering = 0.25;
                s.yaw_rate = 0.45;
                s.lateral_accel = 13.0 + 3.0 * noise;
                s.longitudinal_accel = 0.2;
                if variant == 1 && phase % 40 < 12 {
                    s.steering = -0.2; // catching the rear
                }
            } else if phase < 900 {
                // out of the corner
                s.speed = 35.0 + (phase - 760) as f32 * 0.1;
                s.throttle = 0.8;
                s.gear = 3;
                s.rpm = 6500.0;
                s.steering = 0.15;
                s.yaw_rate = 0.3;
                s.lateral_accel = 8.5;
                s.longitudinal_accel = -3.0;
                if variant == 1 && phase % 30 < 10 {
                    s.steering = -0.1;
                }
            } else {
                // part throttle, straight on: where the wheel speeds are learnt
                s.speed = 49.0 + (phase - 900) as f32 * 0.02;
                s.throttle = 0.5;
                s.gear = 5;
                s.rpm = 6000.0;
                s.lateral_accel = 0.2;
                s.longitudinal_accel = 0.0;
            }
            for w in 0..4 {
                s.tyre_rps[w] = s.speed * k;
            }
            if s.brake > 0.3 && variant == 1 && phase % 6 < 2 {
                s.tyre_rps[0] = s.speed * k * 0.5;
            }
            if s.brake > 0.3 && variant == 3 && phase % 5 < 2 {
                s.tyre_rps[3] = -s.speed * k * 0.6;
            }
            if phase >= 760 && phase < 900 && variant == 1 && phase % 4 == 0 {
                s.tyre_rps[2] = s.speed * k * 1.3;
            }
            for w in 0..4 {
                let front = w < 2;
                let base = match variant {
                    2 => 58.0,
                    3 => if front { 80.0 } else { 91.0 },
                    1 => if front { 96.0 } else { 84.0 },
                    _ => 86.0,
                } + 2.0 * noise;
                let spread = match variant {
                    2 => 0.25,
                    1 => if front { 16.0 } else { 0.5 },
                    3 => 7.0,
                    _ => 6.0,
                };
                let left_wheel = w == 0 || w == 2;
                let (inner, outer) = (base + spread / 2.0, base - spread / 2.0);
                s.tyre_temp[w] = base;
                s.tyre_temp_centre[w] = base + if variant == 1 && !front { 7.0 } else if variant == 3 && front { -6.5 } else { 0.5 };
                s.tyre_temp_left[w] = if left_wheel { outer } else { inner };
                s.tyre_temp_right[w] = if left_wheel { inner } else { outer };
                let heat = if s.brake > 0.3 { (phase - 400) as f32 * 3.0 } else { 0.0 };
                s.brake_temp[w] = match variant {
                    1 => if front { 560.0 } else { 520.0 },
                    2 => 120.0,
                    3 => if front { 420.0 } else { 610.0 },
                    _ => if front { 380.0 } else { 300.0 },
                } + heat;
                s.ride_height[w] = if front { 4.5 } else { 6.5 };
            }
            if variant == 1 && (phase % 150 < 9 || (300..330).contains(&phase)) {
                s.ride_height[0] = 0.1;
            }
            if variant == 1 && (300..312).contains(&phase) {
                s.ride_height[3] = 0.2;
            }
            if variant == 3 && (640..690).contains(&phase) {
                s.ride_height[2] = 0.25;
            }
            s.water_temp = match variant {
                1 => 108.0 + 8.0 * noise,
                2 => 66.0 + 5.0 * noise,
                _ => 92.0,
            };
            if variant == 0 {
                s.tyre_slip_angle = Some([3.0 * noise, -3.5 * noise, 2.0, -2.5]);
                s.tyre_load = Some([4200.0, 3800.0 + 900.0 * noise, 4600.0, 4400.0]);
                s.tyre_camber = Some([-3.25, -3.0, -1.75, -1.5 - noise]);
            }
            // A visit to the pits and a stand-still in the third lap: not measured.
            if n / 1200 == 2 && phase < 60 {
                s.pit = PitPhase::InBox;
            }
            if n / 1200 == 2 && (60..80).contains(&phase) {
                s.speed = 5.0;
            }
            d.add(&s);
        }
        d
    }

    pub(crate) fn dump(name: &str, d: &StintData) -> Vec<String> {
        let wheels = |f: &dyn Fn(usize) -> f32| (0..4).map(|w| r(f(w))).collect::<Vec<_>>().join(" ");
        let parts = |f: &dyn Fn(CornerPart) -> f32| CornerPart::ALL.iter().map(|p| r(f(*p))).collect::<Vec<_>>().join(" ");
        let spots = |axle| d.low_spot_times(axle).iter().map(|(c, s)| format!("{}@{}", r(*s), r(*c))).collect::<Vec<_>>().join(" ");
        let grip: Vec<String> = GripBand::ALL.iter().map(|b| format!("{} {}", d.grip().laps(*b), r(d.grip().value(*b)))).collect();
        vec![
            format!(
                "{name}: seconds {} laps {} max {} full {} fraction {}",
                r(d.seconds()), d.laps(), r(d.max_speed()), r(d.full_throttle_seconds()), r(d.full_throttle_fraction())
            ),
            format!(
                "  tyres {} flat {} avg {} | inner {} | centre {} | outer {}",
                d.has_tyres(), d.flat_tread(), wheels(&|w| d.tyre_avg(w)), wheels(&|w| d.inner(w)), wheels(&|w| d.centre(w)),
                wheels(&|w| d.outer(w))
            ),
            format!("  brakes {} peaks {}", d.brake_laps(), wheels(&|w| d.brake_peak(w))),
            format!(
                "  ride low {} {} min {} {} at speed {} {} | front {} | rear {}",
                r(d.front_low_seconds()), r(d.rear_low_seconds()), r(d.front_min_ride()), r(d.rear_min_ride()),
                r(d.front_ride_at_speed()), r(d.rear_ride_at_speed()), spots(Axle::Front), spots(Axle::Rear)
            ),
            format!(
                "  engine water {} {} limiter {} top {} of {} rpm {}",
                r(d.water_max()), r(d.water_avg()), r(d.limiter_top_gear_seconds()), d.top_gear_used(), d.num_gears(),
                r(d.top_gear_max_rpm_fraction())
            ),
            format!(
                "  wheels {} braking {} lock {} {} power {} spin {}",
                d.wheel_speeds_known(), r(d.braking_seconds()), r(d.front_lock_seconds()), r(d.rear_lock_seconds()),
                r(d.power_seconds()), r(d.wheelspin_seconds())
            ),
            format!(
                "  corners {} | counter {} | fast {} | slow {} | fast share {}",
                parts(&|p| d.corner_seconds(p)), parts(&|p| d.countersteer_share(p, None)),
                parts(&|p| d.countersteer_share(p, Some(true))), parts(&|p| d.countersteer_share(p, Some(false))),
                r(d.fast_corner_share())
            ),
            format!(
                "  rain {} bias {} wings {} {} tc {} abs {} grip {} | {}",
                r(d.rain_avg()), r(d.brake_bias()), r(d.wing_front()), r(d.wing_rear()), d.tc(), d.abs(), grip.join(" "),
                d.tyres().describe()
            ),
        ]
    }

    #[test]
    fn a_stint_gathers_what_the_csharp_gathers() {
        let mut ours = Vec::new();
        for (name, seed, variant, laps) in [("clean", 11, 0, 6), ("troubled", 23, 1, 6), ("wet", 5, 2, 4), ("rear", 31, 3, 5), ("short", 3, 1, 0)] {
            ours.extend(dump(name, &stint(seed, variant, laps)));
        }
        assert_lines(&ours, "stint data");
    }

    #[test]
    fn nothing_is_measured_in_the_pits_or_at_walking_pace() {
        let mut d = StintData::new();
        for n in 0..200 {
            let mut s = EngineerSample { time: n as f32 * 0.1, in_car: true, speed: 40.0, throttle: 1.0, ..Default::default() };
            match n % 4 {
                0 => s.in_car = false,
                1 => s.pit = PitPhase::Garage,
                2 => s.speed = 7.9,
                _ => s.pit = PitPhase::Entering,
            }
            d.add(&s);
        }
        assert_eq!((d.seconds(), d.laps(), d.max_speed()), (0.0, 0, 0.0));
        assert!(!d.has_tyres() && !d.flat_tread() && !d.wheel_speeds_known());
        assert_eq!((d.tc(), d.abs()), (-1, -1));
        assert_eq!(d.brake_peak(0), 0.0);
        assert_eq!(d.countersteer_share(CornerPart::Mid, None), 0.0);
        assert!(d.low_spot_times(Axle::Front).is_empty());
    }

    #[test]
    fn a_gap_in_the_clock_counts_for_a_quarter_of_a_second_at_most() {
        let mut d = StintData::new();
        for time in [0.0, 0.1, 5.0, 4.0, 4.2] {
            d.add(&EngineerSample { time, in_car: true, speed: 30.0, ..Default::default() });
        }
        // 0.1, then the gap capped at 0.25, a step back counts for nothing, then 0.2
        assert!((d.seconds() - 0.55).abs() < 1e-5, "{}", d.seconds());
    }
}
