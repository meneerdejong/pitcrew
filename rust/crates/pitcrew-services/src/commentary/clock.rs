//! The clock as the C# reads it: `DateTime` ticks of 100 ns.
//!
//! The commentary's clock gives seconds (`f64`, forward only). Inside, a moment in time is a whole number of ticks,
//! made the way `DateTime.AddSeconds` makes one, and a span is `TimeSpan.TotalSeconds` of the difference. With plain
//! `f64` seconds a threshold that is hit exactly in the C# (fourteen seconds of quiet on a clock that steps a tenth)
//! falls a hair short or over, and the commentary comes a frame apart.

/// A moment, or a span: 100 ns ticks.
pub(super) type Ticks = i64;

/// `DateTime.MinValue`: never. Far enough back that "since then" is always long, without overflow.
pub(super) const NEVER: Ticks = i64::MIN / 4;

const TICKS_PER_SECOND: f64 = 10_000_000.0;

/// Seconds as ticks, as `DateTime.AddSeconds` (and `TimeSpan.FromSeconds`) count them: the whole seconds, plus the
/// fraction cut off at the tick.
pub(super) fn ticks(seconds: f64) -> Ticks {
    let whole = seconds.trunc();
    let fraction = seconds - whole;
    (whole as i64) * 10_000_000 + (fraction * TICKS_PER_SECOND) as i64
}

/// `TimeSpan.TotalSeconds`.
pub(super) fn seconds(span: Ticks) -> f64 {
    span as f64 / TICKS_PER_SECOND
}

/// `TimeSpan.TotalMinutes`.
pub(super) fn minutes(span: Ticks) -> f64 {
    span as f64 / (TICKS_PER_SECOND * 60.0)
}

/// `TimeSpan.TotalHours`.
pub(super) fn hours(span: Ticks) -> f64 {
    span as f64 / (TICKS_PER_SECOND * 3600.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn seconds_become_ticks_as_add_seconds_does() {
        assert_eq!(ticks(0.0), 0);
        assert_eq!(ticks(12.0), 120_000_000);
        // a tenth added three times is a hair over 0.3: still three million ticks
        assert_eq!(ticks(0.1 + 0.1 + 0.1), 3_000_000);
        // and a hair under 0.8 is one tick short of it, as in .NET
        assert_eq!(ticks(0.7999999999999999), 7_999_999);
        assert_eq!(seconds(ticks(14.0) - ticks(0.0)), 14.0);
        assert!(seconds(0 - NEVER) > 1e9);
    }
}
