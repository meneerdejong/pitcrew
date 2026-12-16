//! Port of `Championship/DifficultyMapper.cs`.
//!
//! Manages the 10 difficulty bands and generates fresh, random skill values for a driver within them. There is no
//! separate "raw" versus "effective" value: what is generated IS the final value, directly in the range 0.0001-0.9999
//! that AMS2 expects (always 4 decimals, in the table and in the export).
//!
//! ```text
//! Level 1: 0.0001 - 0.1000    Level 6:  0.5001 - 0.6000
//! Level 2: 0.1001 - 0.2000    Level 7:  0.6001 - 0.7000
//! Level 3: 0.2001 - 0.3000    Level 8:  0.7001 - 0.8000
//! Level 4: 0.3001 - 0.4000    Level 9:  0.8001 - 0.9000
//! Level 5: 0.4001 - 0.5000    Level 10: 0.9001 - 0.9999 (1.0000 is never used)
//! ```
//!
//! Aggression and defending are deliberately outside this: they are ALWAYS generated at random between 0.8000 and
//! 0.9999, whatever the level: those are traits of character, not skill.

use super::dotnet::DotNetRandom;
use super::driver_fields::{self, SkillBand};
use super::Driver;

pub const MIN_LEVEL: i32 = 1;
pub const MAX_LEVEL: i32 = 10;

const LEVELS: [(f32, f32); 10] = [
    (0.0001, 0.1000),
    (0.1001, 0.2000),
    (0.2001, 0.3000),
    (0.3001, 0.4000),
    (0.4001, 0.5000),
    (0.5001, 0.6000),
    (0.6001, 0.7000),
    (0.7001, 0.8000),
    (0.8001, 0.9000),
    (0.9001, 0.9999),
];

pub const AGGRESSION_DEFENDING_LOW: f32 = 0.8000;
pub const AGGRESSION_DEFENDING_HIGH: f32 = 0.9999;

/// The (low, high) band of a level (1-10), among other things for display.
pub fn get_band(level: i32) -> (f32, f32) {
    let level = level.clamp(MIN_LEVEL, MAX_LEVEL);
    LEVELS[(level - 1) as usize]
}

/// Generates fresh, random skill values for this driver within the band of the given difficulty level. Called when a
/// championship starts and when a driver is added; not recalculated all the time, so the values stay until they are
/// generated again.
pub fn randomize_skills(driver: &mut Driver, level: i32, rng: &mut DotNetRandom) {
    let (low, high) = get_band(level);

    for f in driver_fields::randomised() {
        let (lo, hi) = if f.band == SkillBand::AggressionDefending { (AGGRESSION_DEFENDING_LOW, AGGRESSION_DEFENDING_HIGH) } else { (low, high) };
        f.set_float(driver, (lo as f64 + rng.next_double() * (hi - lo) as f64) as f32);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bands_per_level() {
        assert_eq!(get_band(1), (0.0001, 0.1000));
        assert_eq!(get_band(5), (0.4001, 0.5000));
        assert_eq!(get_band(10), (0.9001, 0.9999));
        assert_eq!(get_band(0), get_band(1));
        assert_eq!(get_band(99), get_band(10));
    }

    #[test]
    fn random_skills_stay_in_their_bands() {
        let mut rng = DotNetRandom::new(3);
        for level in MIN_LEVEL..=MAX_LEVEL {
            let (low, high) = get_band(level);
            let mut d = Driver::new();
            randomize_skills(&mut d, level, &mut rng);
            for f in driver_fields::randomised() {
                let v = f.get_float(&d);
                let (lo, hi) = if f.band == SkillBand::AggressionDefending { (0.8, 0.9999) } else { (low, high) };
                assert!(v >= lo && v <= hi, "{} {v} at level {level}", f.prop);
            }
            // Not a skill: left alone
            assert_eq!(d.vehicle_reliability(), 0.90);
        }
    }
}
