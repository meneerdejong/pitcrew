//! Port of `Coaching/SessionWatches.cs`: four watches over a session, each speaking once.
//!
//! [`is_lmu`] is `SetupCatalog.IsLmu` (`crate::setup::setup_catalog`), re-exported here.

use std::collections::VecDeque;

use crate::championship::dotnet::to_upper_invariant;
use crate::models::{PitMode, TelemetryData};

use super::race_awareness::RaceAwareness;

pub use crate::setup::setup_catalog::is_lmu;

/// Carlo: the car bottoming out, lap after lap. A lap counts when the car runs with a wheel under
/// [`BOTTOM_CM`](Self::BOTTOM_CM) of ride height on [`BOTTOM_SHARE`](Self::BOTTOM_SHARE) or more of its frames at
/// speed; two such laps in a row, and Carlo says so once in the session ("suspension_bottoming": raise the ride
/// height).
///
/// A single frame near zero is a kerb or a bump (Sebring, 15 October: 0.1 % of the time, the right rear touched 0
/// once): that is not it. The check was in the app since March but never called (removed 17 October), and it would
/// have spoken on the first kerb. Ride height is in cm as the readers store it (AMS2 gives cm, the LMU reader
/// converts). Pure, one frame at a time, replayable.
#[derive(Debug, Clone)]
pub struct BottomingWatch {
    lap: i32,
    at_speed: i32,
    bottomed: i32,
    bad_laps: i32,
    said: bool,
    last_lap_share: f32,
}

impl Default for BottomingWatch {
    fn default() -> Self {
        Self::new()
    }
}

impl BottomingWatch {
    /// 5 mm.
    pub const BOTTOM_CM: f32 = 0.5;
    /// 3 % of the frames at speed.
    pub const BOTTOM_SHARE: f32 = 0.03;
    /// m/s, 80 km/h.
    pub const MIN_SPEED: f32 = 22.0;
    pub const LAPS_IN_A_ROW: i32 = 2;

    pub fn new() -> Self {
        BottomingWatch { lap: -1, at_speed: 0, bottomed: 0, bad_laps: 0, said: false, last_lap_share: 0.0 }
    }

    /// The share of frames at speed bottomed out in the last finished lap (for the log).
    pub fn last_lap_share(&self) -> f32 {
        self.last_lap_share
    }

    pub fn reset(&mut self) {
        *self = Self::new();
    }

    /// True on the frame Carlo should say it (once a session).
    pub fn update(&mut self, t: &TelemetryData) -> bool {
        if self.said {
            return false;
        }
        let rh = &t.ride_height;
        if t.pit_mode != PitMode::None {
            self.at_speed = 0;
            self.bottomed = 0;
            return false;
        }
        // A game that gives no ride height (all zero) or something else than cm: nothing to judge
        if rh.iter().all(|&h| h == 0.0) || rh.iter().any(|&h| h > 50.0) {
            return false;
        }

        if t.laps_completed != self.lap {
            let finished = self.lap >= 0 && t.laps_completed == self.lap + 1 && self.at_speed > 100;
            if finished {
                self.last_lap_share = self.bottomed as f32 / self.at_speed as f32;
                self.bad_laps = if self.last_lap_share >= Self::BOTTOM_SHARE { self.bad_laps + 1 } else { 0 };
            }
            self.lap = t.laps_completed;
            self.at_speed = 0;
            self.bottomed = 0;
            if self.bad_laps >= Self::LAPS_IN_A_ROW {
                self.said = true;
                return true;
            }
        }
        if t.speed < Self::MIN_SPEED {
            return false;
        }
        self.at_speed += 1;
        if rh.iter().any(|&h| h < Self::BOTTOM_CM) {
            self.bottomed += 1;
        }
        false
    }
}

/// Jack: not driving to the wet. In the rain ([`MIN_RAIN`](Self::MIN_RAIN)) a lap counts against the driver with
/// [`LOCKUPS_PER_LAP`](Self::LOCKUPS_PER_LAP) or more lock-ups, or a spin or an off; two such laps within three, and
/// Jack says it once in the session ("wet_adaptation": brake earlier and lighter, smooth inputs).
///
/// A lock-up is an event, not a frame: a wheel nearly stopped under braking at speed (under 30 % of the fastest
/// wheel), or the ABS working hard (on and the brake past 80 %), counted once until the brakes are released. The old
/// check (in the app since March, never called) counted frames, so one long lock-up was thirty. Pure, one frame at a
/// time, replayable.
#[derive(Debug, Clone)]
pub struct WetAdaptationWatch {
    lap: i32,
    lockups: i32,
    incident: bool,
    in_lockup: bool,
    in_incident: bool,
    recent_laps: VecDeque<bool>,
    said: bool,
    last_lap: String,
}

impl Default for WetAdaptationWatch {
    fn default() -> Self {
        Self::new()
    }
}

impl WetAdaptationWatch {
    pub const MIN_RAIN: f32 = 0.1;
    pub const LOCKUPS_PER_LAP: i32 = 4;
    /// m/s.
    pub const MIN_SPEED: f32 = 15.0;

    pub fn new() -> Self {
        WetAdaptationWatch {
            lap: -1,
            lockups: 0,
            incident: false,
            in_lockup: false,
            in_incident: false,
            recent_laps: VecDeque::new(),
            said: false,
            last_lap: String::new(),
        }
    }

    /// What the last finished lap had (for the log).
    pub fn last_lap(&self) -> &str {
        &self.last_lap
    }

    pub fn reset(&mut self) {
        *self = Self::new();
    }

    pub fn update(&mut self, t: &TelemetryData) -> bool {
        if self.said {
            return false;
        }
        if t.laps_completed != self.lap {
            if self.lap >= 0 && t.laps_completed == self.lap + 1 {
                let bad = self.lockups >= Self::LOCKUPS_PER_LAP || self.incident;
                self.last_lap = format!(
                    "lap {}: {} lock-ups{}",
                    self.lap + 1,
                    self.lockups,
                    if self.incident { ", spin or off" } else { "" }
                );
                self.recent_laps.push_back(bad);
                while self.recent_laps.len() > 3 {
                    self.recent_laps.pop_front();
                }
            }
            self.lap = t.laps_completed;
            self.lockups = 0;
            self.incident = false;
            if self.recent_laps.iter().filter(|&&b| b).count() >= 2 {
                self.said = true;
                return true;
            }
        }
        if t.rain_density < Self::MIN_RAIN || t.pit_mode != PitMode::None {
            return false;
        }

        // Spins and offs as RaceAwareness sees them
        let incident = RaceAwareness::is_spinning(t) || RaceAwareness::is_off(t);
        if incident && !self.in_incident {
            self.incident = true;
        }
        self.in_incident = incident;

        let braking = t.brake > 0.5 && t.speed > Self::MIN_SPEED;
        let locked = braking && ((t.abs_active && t.brake > 0.8) || Self::wheel_locked(&t.tyre_rps));
        if locked && !self.in_lockup {
            self.lockups += 1;
        }
        if !braking {
            self.in_lockup = false;
        } else if locked {
            self.in_lockup = true;
        }
        false
    }

    /// One wheel turning at less than 30 % of the fastest one: locked or locking (recorded GT3 races with ABS: never
    /// below 89 %).
    fn wheel_locked(rps: &[f32; 4]) -> bool {
        let fastest = rps.iter().map(|r| r.abs()).fold(f32::NEG_INFINITY, f32::max);
        if fastest < 5.0 {
            return false;
        }
        rps.iter().any(|r| r.abs() < fastest * 0.3)
    }
}

/// Carlo: a Hypercar in Le Mans Ultimate that keeps locking its front wheels. Hypercars have no ABS, so the ABS-based
/// lock-up check never sees them; here a lock-up is a front wheel turning at less than
/// [`FRONT_SHARE`](Self::FRONT_SHARE) of the fastest rear under braking at speed (front and rear tyres share one
/// diameter, 710 mm, in both LMH and LMDh). A lap counts with [`LOCKUPS_PER_LAP`](Self::LOCKUPS_PER_LAP) or more; two
/// such laps within three and Carlo says it once in the session ("brake_bias_front_lockup": bias a click or two
/// rearward, or less brake migration). The research behind it: Docs/research/web-tips.md, Le Mans Ultimate.
///
/// Rears locking as well is not this (no fast rear to compare with). Not counted: cold fronts (core under
/// [`COLD_FRONT_C`](Self::COLD_FRONT_C): more bias forward is the cold-tyre advice, the opposite), the rain (the wet
/// watch is about technique) and the pit lane. Pure, one frame at a time, replayable.
#[derive(Debug, Clone)]
pub struct HypercarLockupWatch {
    active: bool,
    lap: i32,
    lockups: i32,
    regen_lockups: i32,
    in_lockup: bool,
    recent_laps: VecDeque<bool>,
    said: bool,
    last_lap: String,
    front_bias_percent: f32,
    migration: f32,
}

impl Default for HypercarLockupWatch {
    fn default() -> Self {
        Self::new()
    }
}

impl HypercarLockupWatch {
    pub const FRONT_SHARE: f32 = 0.7;
    pub const LOCKUPS_PER_LAP: i32 = 2;
    /// m/s, 72 km/h.
    pub const MIN_SPEED: f32 = 20.0;
    pub const MIN_BRAKE: f32 = 0.3;
    pub const COLD_FRONT_C: f32 = 70.0;
    pub const MAX_RAIN: f32 = 0.1;
    /// `TelemetryData::electric_motor_state` while the hybrid regenerates.
    pub const REGENERATING: i32 = 3;

    pub fn new() -> Self {
        HypercarLockupWatch {
            active: false,
            lap: -1,
            lockups: 0,
            regen_lockups: 0,
            in_lockup: false,
            recent_laps: VecDeque::new(),
            said: false,
            last_lap: String::new(),
            front_bias_percent: 0.0,
            migration: -1.0,
        }
    }

    /// What the last finished lap had (for the log): the lock-ups, and how many came while the hybrid regenerated. On
    /// a Hypercar with the motor on the front axle the regen brakes the fronts too; tools/lockup-regen holds that
    /// against the share of all braking in regen, before Carlo says anything about it.
    pub fn last_lap(&self) -> &str {
        &self.last_lap
    }

    /// The front brake bias in percent when Carlo speaks (the game gives the rear share).
    pub fn front_bias_percent(&self) -> f32 {
        self.front_bias_percent
    }

    /// The brake migration when Carlo speaks, 0 to 2.5; -1 when the game gives none (a replay from before it was
    /// recorded). Above 0 he names it with the bias: it moves the bias forward at full pedal, where the fronts lock.
    pub fn migration(&self) -> f32 {
        self.migration
    }

    /// Only a Hypercar in Le Mans Ultimate is watched.
    pub fn applies(game: &str, car_class: &str) -> bool {
        let c = to_upper_invariant(car_class);
        is_lmu(game) && (c.contains("HYPER") || c.contains("LMH") || c.contains("LMDH"))
    }

    pub fn reset(&mut self, game: &str, car_class: &str) {
        *self = Self::new();
        self.active = Self::applies(game, car_class);
    }

    /// True on the frame Carlo should say it (once a session).
    pub fn update(&mut self, t: &TelemetryData) -> bool {
        if !self.active || self.said {
            return false;
        }
        if t.laps_completed != self.lap {
            if self.lap >= 0 && t.laps_completed == self.lap + 1 {
                self.last_lap =
                    format!("lap {}: {} front lock-ups, {} in regen", self.lap + 1, self.lockups, self.regen_lockups);
                self.recent_laps.push_back(self.lockups >= Self::LOCKUPS_PER_LAP);
                while self.recent_laps.len() > 3 {
                    self.recent_laps.pop_front();
                }
            }
            self.lap = t.laps_completed;
            self.lockups = 0;
            self.regen_lockups = 0;
            if self.recent_laps.iter().filter(|&&b| b).count() >= 2 {
                self.said = true;
                self.front_bias_percent =
                    if t.brake_bias > 0.0 && t.brake_bias < 1.0 { (1.0 - t.brake_bias) * 100.0 } else { 0.0 };
                self.migration = t.brake_migration;
                return true;
            }
        }
        let (braking, locked) = Self::look(t);
        if !braking {
            self.in_lockup = false;
            return false;
        }
        if locked && !self.in_lockup {
            self.lockups += 1;
            if t.electric_motor_state == Self::REGENERATING {
                self.regen_lockups += 1;
            }
            self.in_lockup = true;
        }
        false
    }

    /// The frame as the watch sees it: braking hard at speed, out of the pits and dry; and a front wheel locked in it
    /// on warm fronts. One lock-up runs over several frames: count where it starts.
    pub fn look(t: &TelemetryData) -> (bool, bool) {
        if t.pit_mode != PitMode::None || t.rain_density >= Self::MAX_RAIN {
            return (false, false);
        }
        if !(t.brake > Self::MIN_BRAKE && t.speed > Self::MIN_SPEED) {
            return (false, false);
        }
        let warm = (t.tyre_temp[0] + t.tyre_temp[1]) / 2.0 >= Self::COLD_FRONT_C;
        (true, warm && Self::front_locked(&t.tyre_rps))
    }

    /// A front wheel under `FRONT_SHARE` of the fastest rear, the rears still turning.
    fn front_locked(rps: &[f32; 4]) -> bool {
        let rear = f32::max(rps[2].abs(), rps[3].abs());
        if rear < 5.0 {
            return false;
        }
        f32::min(rps[0].abs(), rps[1].abs()) < rear * Self::FRONT_SHARE
    }
}

/// Carlo: a hybrid in Le Mans Ultimate that arrives at its braking zones with a full battery. Full, the motor can't
/// regenerate, so the braking loses that help and the energy that could have been harvested is gone; the fix is to
/// deploy more (a stronger motor map). A braking zone is one brake application past [`MIN_BRAKE`](Self::MIN_BRAKE) at
/// speed; it counts as full when the battery is at [`FULL_AT`](Self::FULL_AT) or more as it starts. A lap counts with
/// [`FULL_ZONES_PER_LAP`](Self::FULL_ZONES_PER_LAP) or more full zones and at least half of its zones full; two such
/// laps in a row and Carlo says it once in the session ("hybrid_battery_full"). Research: Docs/research/web-tips.md,
/// Le Mans Ultimate.
///
/// Only cars with a hybrid motor (the game gives its state; LMP2, LMP3 and GT3 have none). The pit lane doesn't count.
/// Pure, one frame at a time, replayable.
#[derive(Debug, Clone)]
pub struct BatteryFullWatch {
    active: bool,
    lap: i32,
    zones: i32,
    full_zones: i32,
    bad_laps: i32,
    in_zone: bool,
    said: bool,
    last_lap_zones: i32,
    last_lap_full_zones: i32,
    motor_map: i32,
}

impl Default for BatteryFullWatch {
    fn default() -> Self {
        Self::new()
    }
}

impl BatteryFullWatch {
    pub const FULL_AT: f32 = 0.97;
    pub const FULL_ZONES_PER_LAP: i32 = 3;
    pub const MIN_BRAKE: f32 = 0.5;
    /// m/s, 108 km/h.
    pub const MIN_SPEED: f32 = 30.0;
    pub const LAPS_IN_A_ROW: i32 = 2;

    pub fn new() -> Self {
        BatteryFullWatch {
            active: false,
            lap: -1,
            zones: 0,
            full_zones: 0,
            bad_laps: 0,
            in_zone: false,
            said: false,
            last_lap_zones: 0,
            last_lap_full_zones: 0,
            motor_map: -1,
        }
    }

    /// The last finished lap: braking zones in all and with a full battery (for the log and the line).
    pub fn last_lap_zones(&self) -> i32 {
        self.last_lap_zones
    }

    pub fn last_lap_full_zones(&self) -> i32 {
        self.last_lap_full_zones
    }

    /// The motor map when Carlo speaks, as the car shows it; -1 when the game gives none (a replay from before it was
    /// recorded). He names it: a map that deploys more empties the battery on the straights.
    pub fn motor_map(&self) -> i32 {
        self.motor_map
    }

    pub fn reset(&mut self, game: &str) {
        *self = Self::new();
        self.active = is_lmu(game);
    }

    /// True on the frame Carlo should say it (once a session).
    pub fn update(&mut self, t: &TelemetryData) -> bool {
        if !self.active || self.said {
            return false;
        }
        if t.laps_completed != self.lap {
            if self.lap >= 0 && t.laps_completed == self.lap + 1 {
                self.last_lap_zones = self.zones;
                self.last_lap_full_zones = self.full_zones;
                let full = self.full_zones >= Self::FULL_ZONES_PER_LAP && self.full_zones * 2 >= self.zones;
                self.bad_laps = if full { self.bad_laps + 1 } else { 0 };
            }
            self.lap = t.laps_completed;
            self.zones = 0;
            self.full_zones = 0;
            if self.bad_laps >= Self::LAPS_IN_A_ROW {
                self.said = true;
                self.motor_map = t.motor_map;
                return true;
            }
        }
        if t.electric_motor_state == 0 || t.battery_charge < 0.0 {
            return false;
        }
        if t.pit_mode != PitMode::None {
            self.zones = 0;
            self.full_zones = 0;
            self.in_zone = false;
            return false;
        }

        let braking = t.brake > Self::MIN_BRAKE && t.speed > Self::MIN_SPEED;
        if braking && !self.in_zone {
            self.zones += 1;
            if t.battery_charge >= Self::FULL_AT {
                self.full_zones += 1;
            }
        }
        self.in_zone = braking || (self.in_zone && t.brake > 0.1);
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // The scenarios of tools/loc-test ("Carlo and Jack: the watches"): six laps of 200 frames each.

    fn frame(lap: i32, i: i32, ride_height: f32, rain: f32, brake: f32, rps: Option<[f32; 4]>) -> TelemetryData {
        TelemetryData {
            laps_completed: lap,
            lap_distance: (i * 20) as f32,
            speed: 50.0,
            brake,
            rain_density: rain,
            ride_height: [ride_height, 5.0, 5.0, 5.0],
            tyre_rps: rps.unwrap_or([150.0; 4]),
            terrain: [0; 4],
            local_velocity: [0.0, 0.0, -50.0],
            ..Default::default()
        }
    }

    fn said_at_lap(lap_frame: impl Fn(i32, i32) -> TelemetryData, mut watch: impl FnMut(&TelemetryData) -> bool) -> i32 {
        for lap in 0..6 {
            for i in 0..200 {
                if watch(&lap_frame(lap, i)) {
                    return lap + 1;
                }
            }
        }
        0
    }

    #[test]
    fn bottoming_is_two_laps_in_a_row_not_a_kerb_and_not_one_bad_lap() {
        let mut w = BottomingWatch::new();
        let bottomed =
            said_at_lap(|lap, i| frame(lap, i, if lap >= 1 && i % 20 == 0 { 0.2 } else { 4.5 }, 0.0, 0.0, None), |t| w.update(t));
        assert_eq!(bottomed, 4);
        assert!((w.last_lap_share() - 0.05).abs() < 1e-6);
        w.reset();
        let kerbs = said_at_lap(|lap, i| frame(lap, i, if i == 7 { 0.0 } else { 4.5 }, 0.0, 0.0, None), |t| w.update(t));
        w.reset();
        let one_lap =
            said_at_lap(|lap, i| frame(lap, i, if lap == 1 && i % 10 == 0 { 0.2 } else { 4.5 }, 0.0, 0.0, None), |t| w.update(t));
        assert_eq!((kerbs, one_lap), (0, 0));

        // No ride height from the game, or not in cm: nothing to judge; and said once only
        let mut w = BottomingWatch::new();
        let none = said_at_lap(
            |lap, i| TelemetryData { ride_height: [0.0; 4], ..frame(lap, i, 0.0, 0.0, 0.0, None) },
            |t| w.update(t),
        );
        let mm = said_at_lap(
            |lap, i| TelemetryData { ride_height: [0.2, 60.0, 60.0, 60.0], ..frame(lap, i, 0.0, 0.0, 0.0, None) },
            |t| w.update(t),
        );
        assert_eq!((none, mm), (0, 0));
    }

    #[test]
    fn wet_is_four_lockups_a_lap_in_the_rain_and_a_long_lockup_is_one() {
        let locked = [10.0, 150.0, 150.0, 150.0];
        let mut w = WetAdaptationWatch::new();
        let rain = said_at_lap(
            |lap, i| {
                frame(lap, i, 4.5, 0.4, if i % 50 < 5 { 0.9 } else { 0.0 }, if i % 50 < 5 && lap >= 1 { Some(locked) } else { None })
            },
            |t| w.update(t),
        );
        assert_eq!(rain, 4);
        assert_eq!(w.last_lap(), "lap 3: 4 lock-ups");
        w.reset();
        let dry = said_at_lap(
            |lap, i| frame(lap, i, 4.5, 0.0, if i % 50 < 5 { 0.9 } else { 0.0 }, if i % 50 < 5 { Some(locked) } else { None }),
            |t| w.update(t),
        );
        w.reset();
        let long_lock = said_at_lap(
            |lap, i| frame(lap, i, 4.5, 0.4, if i < 60 { 0.9 } else { 0.0 }, if i < 60 { Some(locked) } else { None }),
            |t| w.update(t),
        );
        assert_eq!((dry, long_lock), (0, 0));
        assert_eq!(w.last_lap(), "lap 5: 1 lock-ups");

        // A spin or an off in the rain counts against the lap too
        let mut w = WetAdaptationWatch::new();
        let offs = said_at_lap(
            |lap, i| TelemetryData { terrain: if i == 50 { [7; 4] } else { [0; 4] }, ..frame(lap, i, 4.5, 0.4, 0.0, None) },
            |t| w.update(t),
        );
        assert_eq!(offs, 3);
        assert_eq!(w.last_lap(), "lap 2: 0 lock-ups, spin or off");
    }

    fn hyper_frame(lap: i32, i: i32, locked: [f32; 4], twice_a_lap: bool, front_c: f32, migration: f32) -> TelemetryData {
        let braking = if twice_a_lap { i % 100 < 5 } else { i < 60 };
        TelemetryData {
            tyre_temp: [front_c, front_c, 85.0, 85.0],
            brake_bias: 0.44,
            brake_migration: migration,
            ..frame(lap, i, 4.5, 0.0, if braking { 0.9 } else { 0.0 }, if braking && lap >= 1 { Some(locked) } else { None })
        }
    }

    fn hyper_said(game: &str, class: &str, lap_frame: impl Fn(i32, i32) -> TelemetryData) -> (i32, f32, f32) {
        let mut w = HypercarLockupWatch::new();
        w.reset(game, class);
        let at = said_at_lap(lap_frame, |t| w.update(t));
        (at, w.front_bias_percent(), w.migration())
    }

    #[test]
    fn hypercar_front_lockups_are_carlos_after_two_laps_with_two() {
        let (front, all) = ([20.0, 150.0, 150.0, 150.0], [20.0; 4]);
        let lmu = "Le Mans Ultimate";
        let (at, bias, unknown_migration) = hyper_said(lmu, "Hypercar", |lap, i| hyper_frame(lap, i, front, true, 85.0, -1.0));
        assert_eq!(at, 4);
        assert!((bias - 56.0).abs() < 0.01 && unknown_migration < 0.0);
        let (with_migration, _, migration) = hyper_said(lmu, "Hypercar", |lap, i| hyper_frame(lap, i, front, true, 85.0, 1.5));
        assert_eq!((with_migration, migration), (4, 1.5));
        assert_eq!(hyper_said(lmu, "GT3", |lap, i| hyper_frame(lap, i, front, true, 85.0, -1.0)).0, 0);
        assert_eq!(hyper_said("Automobilista 2", "Hypercars", |lap, i| hyper_frame(lap, i, front, true, 85.0, -1.0)).0, 0);
        assert_eq!(hyper_said(lmu, "Hypercar", |lap, i| hyper_frame(lap, i, front, true, 55.0, -1.0)).0, 0);
        assert_eq!(hyper_said(lmu, "Hypercar", |lap, i| hyper_frame(lap, i, all, true, 85.0, -1.0)).0, 0);
        assert_eq!(hyper_said(lmu, "Hypercar", |lap, i| hyper_frame(lap, i, front, false, 85.0, -1.0)).0, 0);

        assert!(HypercarLockupWatch::applies("LMU", "lmdh") && HypercarLockupWatch::applies("le mans ultimate", "LMH"));
        assert!(!HypercarLockupWatch::applies("", "Hypercar") && !HypercarLockupWatch::applies("LMU 2", "Hypercar"));

        // The log line counts the lock-ups that came while the hybrid regenerated
        let mut w = HypercarLockupWatch::new();
        w.reset(lmu, "Hypercar");
        said_at_lap(
            |lap, i| TelemetryData {
                electric_motor_state: if i < 100 { HypercarLockupWatch::REGENERATING } else { 2 },
                ..hyper_frame(lap, i, front, true, 85.0, -1.0)
            },
            |t| w.update(t),
        );
        assert_eq!(w.last_lap(), "lap 3: 2 front lock-ups, 1 in regen");
    }

    fn hybrid_frame(lap: i32, i: i32, charge: f32, motor: i32, full_zones: i32, motor_map: i32) -> TelemetryData {
        TelemetryData {
            electric_motor_state: motor,
            motor_map,
            battery_charge: if i / 50 < full_zones { charge } else { 0.5 },
            ..frame(lap, i, 4.5, 0.0, if i % 50 < 5 { 0.9 } else { 0.0 }, None)
        }
    }

    fn battery_said(game: &str, lap_frame: impl Fn(i32, i32) -> TelemetryData) -> (i32, i32, i32, i32) {
        let mut w = BatteryFullWatch::new();
        w.reset(game);
        let at = said_at_lap(lap_frame, |t| w.update(t));
        (at, w.last_lap_full_zones(), w.last_lap_zones(), w.motor_map())
    }

    #[test]
    fn a_full_battery_in_the_braking_zones_is_carlos_after_two_laps() {
        let lmu = "Le Mans Ultimate";
        let charge = |lap: i32| if lap >= 1 { 0.99 } else { 0.5 };
        assert_eq!(battery_said(lmu, |lap, i| hybrid_frame(lap, i, charge(lap), 2, 4, -1)), (4, 4, 4, -1));
        let with_map = battery_said(lmu, |lap, i| hybrid_frame(lap, i, charge(lap), 2, 4, 3));
        assert_eq!((with_map.0, with_map.3), (4, 3));
        assert_eq!(battery_said(lmu, |lap, i| hybrid_frame(lap, i, 0.99, 0, 4, -1)).0, 0);
        assert_eq!(battery_said(lmu, |lap, i| hybrid_frame(lap, i, 0.8, 2, 4, -1)).0, 0);
        assert_eq!(battery_said("Automobilista 2", |lap, i| hybrid_frame(lap, i, 0.99, 2, 4, -1)).0, 0);
        assert_eq!(battery_said(lmu, |lap, i| hybrid_frame(lap, i, if lap == 1 { 0.99 } else { 0.5 }, 2, 4, -1)).0, 0);
        assert_eq!(battery_said(lmu, |lap, i| hybrid_frame(lap, i, 0.99, 2, 2, -1)).0, 0);
    }
}
