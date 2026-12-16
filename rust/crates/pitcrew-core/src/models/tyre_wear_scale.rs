//! Port of `Models/TyreWearScale.cs`.
//!
//! Tyre wear as PitCrew works with it: the worn fraction, 0 new and 1 finished (what AMS2 and LMU give).
//!
//! Assetto Corsa reports something else: the grip left on the tyre's wear curve, in percent: 100 when new, falling as
//! the tyre wears (a road car on road tyres lost about one point in five laps of Magione). That went through as it
//! was: Carlo called an AC tyre "10000% worn", and where it was divided by 100 an AC tyre never wore at all
//! (28 September 2026). A tyre with 94 % of its grip left is finished: that is about the grip loss at which drivers
//! pit. Older AC recordings hold the raw value too; [`to_worn_fraction`] recognises it (a fraction never exceeds 1).

/// AC's grip percentage at which a tyre counts as finished (worn fraction 1).
pub const AC_FINISHED_GRIP: f32 = 94.0;

/// AC's grip left (100 new) as the worn fraction. 0 (no car loaded) and nonsense count as new.
pub fn from_ac_grip(grip: f32) -> f32 {
    if grip <= 0.0 || grip > 100.5 || grip.is_nan() {
        0.0
    } else {
        ((100.0 - grip) / (100.0 - AC_FINISHED_GRIP)).clamp(0.0, 1.0)
    }
}

/// [`from_ac_grip`] for the four tyres.
pub fn from_ac_grips(grip: [f32; 4]) -> [f32; 4] {
    grip.map(from_ac_grip)
}

/// A recorded value, either already a fraction or AC's raw grip percentage.
pub fn to_worn_fraction(value: f32) -> f32 {
    if value.is_nan() {
        0.0
    } else if value > 1.5 {
        from_ac_grip(value)
    } else {
        value.clamp(0.0, 1.0)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn grip_left_becomes_the_worn_fraction() {
        assert_eq!(from_ac_grip(100.0), 0.0);
        assert_eq!(from_ac_grip(97.0), 0.5);
        assert_eq!(from_ac_grip(94.0), 1.0);
        assert_eq!(from_ac_grip(80.0), 1.0);
        // No car loaded and nonsense count as new.
        assert_eq!(from_ac_grip(0.0), 0.0);
        assert_eq!(from_ac_grip(-3.0), 0.0);
        assert_eq!(from_ac_grip(101.0), 0.0);
        assert_eq!(from_ac_grip(f32::NAN), 0.0);
        // Just above 100 is still a tyre: clamped to new.
        assert_eq!(from_ac_grip(100.4), 0.0);
        assert_eq!(from_ac_grips([100.0, 97.0, 94.0, 0.0]), [0.0, 0.5, 1.0, 0.0]);
    }

    #[test]
    fn a_recorded_value_is_a_fraction_or_the_raw_grip() {
        assert_eq!(to_worn_fraction(0.25), 0.25);
        assert_eq!(to_worn_fraction(1.2), 1.0);
        assert_eq!(to_worn_fraction(-0.1), 0.0);
        assert_eq!(to_worn_fraction(97.0), 0.5);
        assert_eq!(to_worn_fraction(f32::NAN), 0.0);
    }
}
