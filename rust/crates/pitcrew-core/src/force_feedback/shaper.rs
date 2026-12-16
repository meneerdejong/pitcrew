//! Port of `ForceFeedback/FfbShaper.cs`.

use super::FfbProfile;

const SOFTEST_KNEE: f64 = 0.4;
const VELOCITY_FOR_FULL_FRICTION: f64 = 0.02;

/// Turns the force a game asks for into the one the player wants: pure logic, one step of the force loop at a time,
/// -1..1 in and out. What leaves here still passes the helper's limiter, so this can make a force smaller or rounder,
/// but it is not what keeps a wheel safe. Velocity is in axis units per second (1 is half the wheel's range per
/// second).
#[derive(Debug, Clone, Default)]
pub struct FfbShaper {
    profile: FfbProfile,
    smoothed: f64,
}

impl FfbShaper {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn profile(&self) -> FfbProfile {
        self.profile
    }

    /// Takes the profile within its limits.
    pub fn set_profile(&mut self, profile: FfbProfile) {
        self.profile = profile.limited();
    }

    /// One step: the force the game wants (`wanted`), how fast the wheel turns (`velocity`) and the seconds since
    /// the last step (`dt`) to the force for the wheel.
    pub fn step(&mut self, wanted: f64, velocity: f64, dt: f64) -> f64 {
        let wanted = if wanted.is_finite() { wanted } else { 0.0 };
        let velocity = if velocity.is_finite() { velocity } else { 0.0 };
        let p = self.profile;

        let shaped = Self::shape(wanted, &p);
        let seconds = p.smoothing_ms / 1000.0;
        self.smoothed =
            if seconds <= 0.0 { shaped } else { self.smoothed + (shaped - self.smoothed) * clamp(dt / (seconds + dt), 0.0, 1.0) };

        let resistance = p.damping * velocity + p.friction * clamp(velocity / VELOCITY_FOR_FULL_FRICTION, -1.0, 1.0);
        clamp(self.smoothed - resistance, -1.0, 1.0)
    }

    /// The curve from the game's force to the player's, without time: also what a graph in the settings shows.
    pub fn shape(wanted: f64, profile: &FfbProfile) -> f64 {
        let mut size = wanted.abs();
        if size <= 0.0 || !size.is_finite() {
            return 0.0;
        }
        size = size.min(1.5).powf(profile.curve) * profile.strength;

        let knee = 1.0 - (1.0 - SOFTEST_KNEE) * profile.soft_clip;
        size = if size <= knee {
            size
        } else if knee < 1.0 {
            knee + (1.0 - knee) * ((size - knee) / (1.0 - knee)).tanh()
        } else {
            1.0
        };

        size = profile.min_force + size * (1.0 - profile.min_force);
        wanted.signum() * size.min(1.0)
    }
}

/// The C# `Math.Clamp`: a value that is not a number stays that.
fn clamp(value: f64, low: f64, high: f64) -> f64 {
    if value < low {
        low
    } else if value > high {
        high
    } else {
        value
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn near(a: f64, b: f64) -> bool {
        (a - b).abs() < 1e-12
    }

    #[test]
    fn the_neutral_profile_passes_the_force_and_cuts_at_full_scale() {
        let neutral = FfbProfile::NEUTRAL;
        for force in [-1.0, -0.5, -0.01, 0.0, 0.01, 0.37, 1.0] {
            assert_eq!(FfbShaper::shape(force, &neutral), force);
        }
        assert_eq!(FfbShaper::shape(1.3, &neutral), 1.0);
        assert_eq!(FfbShaper::shape(-7.0, &neutral), -1.0);
        assert_eq!(FfbShaper::shape(f64::NAN, &neutral), 0.0);
        assert_eq!(FfbShaper::shape(f64::INFINITY, &neutral), 0.0);
    }

    #[test]
    fn strength_curve_soft_clip_and_minimum_force_shape_the_curve() {
        let half = FfbProfile { strength: 0.5, ..FfbProfile::NEUTRAL };
        assert_eq!(FfbShaper::shape(0.8, &half), 0.4);
        // The game's force counts up to 1.5 times full scale, then times the strength.
        assert_eq!(FfbShaper::shape(-3.0, &half), -0.75);

        // A curve under 1 lifts small forces, over 1 lowers them.
        assert!(near(FfbShaper::shape(0.25, &FfbProfile { curve: 0.5, ..FfbProfile::NEUTRAL }), 0.5));
        assert!(near(FfbShaper::shape(0.5, &FfbProfile { curve: 2.0, ..FfbProfile::NEUTRAL }), 0.25));

        // Soft clip 1 rounds off from 40%: under the knee nothing changes, over it the force bends towards 1.
        let soft = FfbProfile { soft_clip: 1.0, ..FfbProfile::NEUTRAL };
        assert!(near(FfbShaper::shape(0.4, &soft), 0.4));
        assert!(near(FfbShaper::shape(1.0, &soft), 0.4 + 0.6 * 1f64.tanh()));
        assert!(FfbShaper::shape(1.5, &soft) < 1.0);
        // Half way: the knee at 70%.
        let softer = FfbProfile { soft_clip: 0.5, ..FfbProfile::NEUTRAL };
        assert!(near(FfbShaper::shape(0.7, &softer), 0.7));
        assert!(near(FfbShaper::shape(-1.0, &softer), -(0.7 + 0.3 * 1f64.tanh())));

        // The minimum force lifts everything but nothing itself.
        let lifted = FfbProfile { min_force: 0.1, ..FfbProfile::NEUTRAL };
        assert_eq!(FfbShaper::shape(0.0, &lifted), 0.0);
        assert!(near(FfbShaper::shape(0.5, &lifted), 0.55));
        assert!(near(FfbShaper::shape(-0.001, &lifted), -(0.1 + 0.001 * 0.9)));
        assert!(near(FfbShaper::shape(1.0, &lifted), 1.0));
        assert!(FfbShaper::shape(1.5, &lifted) <= 1.0);
    }

    #[test]
    fn a_step_smooths_and_resists() {
        let mut shaper = FfbShaper::new();
        assert_eq!(shaper.profile(), FfbProfile::NEUTRAL);
        assert_eq!(shaper.step(0.5, 0.0, 0.002), 0.5);
        assert_eq!(shaper.step(f64::NAN, f64::NAN, 0.002), 0.0);

        // Smoothing of 10 ms at 2 ms steps: a sixth of the way per step.
        shaper.set_profile(FfbProfile { smoothing_ms: 10.0, ..FfbProfile::NEUTRAL });
        let first = shaper.step(0.6, 0.0, 0.002);
        assert!(near(first, 0.1));
        let second = shaper.step(0.6, 0.0, 0.002);
        assert!(near(second, 0.1 + 0.5 / 6.0));
        // A step without time moves nothing.
        assert!(near(shaper.step(1.0, 0.0, 0.0), second));

        // Damping works against the wheel's speed; friction is full from a slow turn on.
        let mut shaper = FfbShaper::new();
        shaper.set_profile(FfbProfile { damping: 0.5, friction: 0.1, ..FfbProfile::NEUTRAL });
        assert!(near(shaper.step(0.0, 0.2, 0.002), -(0.5 * 0.2 + 0.1)));
        assert!(near(shaper.step(0.0, -0.01, 0.002), 0.5 * 0.01 + 0.1 * 0.5));
        // The result stays within -1..1.
        assert_eq!(shaper.step(-1.0, 5.0, 0.002), -1.0);
    }

    #[test]
    fn a_profile_from_outside_is_limited_when_it_is_set() {
        let mut shaper = FfbShaper::new();
        shaper.set_profile(FfbProfile { strength: 4.0, curve: f64::NAN, smoothing_ms: -5.0, ..FfbProfile::NEUTRAL });
        assert_eq!(shaper.profile(), FfbProfile::NEUTRAL);
        assert_eq!(shaper.step(0.8, 0.0, 0.002), 0.8);
    }
}
