//! The clock as the C# reads it, the same way `commentary/clock.rs` does (that module is private to the commentary,
//! and the tracker shares its time with Fred): a clock gives seconds (`f64`, forward only); inside, a moment is a
//! whole number of `DateTime` ticks of 100 ns, made the way `DateTime.AddSeconds` makes one, and a span is
//! `TimeSpan.TotalSeconds` of the difference.

/// A moment, or a span: 100 ns ticks.
pub type Ticks = i64;

/// `DateTime.MinValue`: never. Far enough back that "since then" is always long, without overflow.
pub const NEVER: Ticks = i64::MIN / 4;

const TICKS_PER_SECOND: f64 = 10_000_000.0;

/// Seconds as ticks, as `DateTime.AddSeconds` (and `TimeSpan.FromSeconds`) count them: the whole seconds, plus the
/// fraction cut off at the tick.
pub fn ticks(seconds: f64) -> Ticks {
    let whole = seconds.trunc();
    let fraction = seconds - whole;
    (whole as i64) * 10_000_000 + (fraction * TICKS_PER_SECOND) as i64
}

/// `TimeSpan.TotalSeconds`.
pub fn seconds(span: Ticks) -> f64 {
    span as f64 / TICKS_PER_SECOND
}

/// A clock: seconds, forward only (`Func<DateTime>` in the C#).
pub type Clock = std::rc::Rc<dyn Fn() -> f64>;

/// `() => DateTime.Now` (or `UtcNow`): the seconds since the Unix epoch. Only differences are used, so the time zone
/// does not matter; a change of the wall clock (summer time) is not followed, where the C# `DateTime.Now` jumps.
pub fn wall_clock() -> Clock {
    std::rc::Rc::new(wall_seconds)
}

/// The seconds since the Unix epoch, now.
pub fn wall_seconds() -> f64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs_f64())
        .unwrap_or(0.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn seconds_become_ticks_as_add_seconds_does() {
        assert_eq!(ticks(0.0), 0);
        assert_eq!(ticks(12.0), 120_000_000);
        assert_eq!(ticks(0.1 + 0.1 + 0.1), 3_000_000);
        assert_eq!(ticks(0.7999999999999999), 7_999_999);
        assert_eq!(seconds(ticks(14.0) - ticks(0.0)), 14.0);
        assert!(seconds(0 - NEVER) > 1e9);
    }
}
