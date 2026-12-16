//! Port of `Experiments/ExperimentStats.cs`.

use crate::coaching::corner_diagnosis::by_value;

/// The difference between the two variants of a proef (Docs/PROEF-VAN-DE-WEEK.md) in one measure, with the noise it
/// is read against.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct VariantEffect {
    /// Variant B minus variant A (medians), in the unit of the measure.
    pub difference: f32,
    /// The standard error of that difference: two medians from their own spread.
    pub noise: f32,
    pub count_a: i32,
    pub count_b: i32,
}

impl VariantEffect {
    pub fn new(difference: f32, noise: f32, count_a: i32, count_b: i32) -> Self {
        Self { difference, noise, count_a, count_b }
    }

    /// The difference is at least twice its noise, the rule of Carlo's stint comparison (GripEnvelope.Compare), so a
    /// proef never names what the laps cannot carry. The noise of a few passes is itself uncertain, and "twice" then
    /// calls a difference where there is none too often (simulated, 26 Oct: 10% false alarms at 6 passes a variant,
    /// 7% at 13), so [`ExperimentStats::compare`] has already widened the noise for small counts to keep that near
    /// 5%.
    pub fn clear(&self) -> bool {
        self.noise > 0.0 && self.difference.abs() >= 2.0 * self.noise
    }
}

/// The arithmetic behind a proef: medians and their spread (robust against the one pass where something else
/// happened), the difference between two variants, how many passes it takes to see a difference of a given size, and
/// the sign test that decides when a group of drivers points the same way.
pub struct ExperimentStats;

impl ExperimentStats {
    /// The median distance from the median, scaled to a standard deviation (×1.4826).
    pub const MAD_TO_SD: f32 = 1.4826;

    /// The standard error of a median is about this many times that of a mean (√(π/2)).
    pub const MEDIAN_EFFICIENCY: f32 = 1.2533;

    /// Passes of each variant [`compare`](Self::compare) needs.
    pub const MIN_EACH: usize = 3;

    pub fn median(values: &[f32]) -> f32 {
        if values.is_empty() {
            return f32::NAN;
        }
        let mut v = values.to_vec();
        v.sort_by(by_value);
        if v.len() % 2 == 1 {
            v[v.len() / 2]
        } else {
            (v[v.len() / 2 - 1] + v[v.len() / 2]) / 2.0
        }
    }

    /// The spread as a standard deviation, from the median distance to the median. NaN with fewer than two values.
    pub fn spread(values: &[f32]) -> f32 {
        if values.len() < 2 {
            return f32::NAN;
        }
        let m = Self::median(values);
        let distances: Vec<f32> = values.iter().map(|x| (x - m).abs()).collect();
        Self::median(&distances) * Self::MAD_TO_SD
    }

    /// The standard error of the median of these values.
    pub fn median_error(values: &[f32]) -> f32 {
        if values.len() < 2 {
            f32::NAN
        } else {
            Self::MEDIAN_EFFICIENCY * Self::spread(values) / (values.len() as f32).sqrt()
        }
    }

    /// How much wider the noise of a median of `n` passes is taken: 1 + 1.5/n, so that "twice the noise" is about
    /// 2 + 3/n standard errors. Simulated (26 Oct) for normal passes, that keeps false alarms near 5% from four
    /// passes up (2.5 at six, 2.3 at ten, 2.1 at thirty).
    pub fn small_count_widening(n: i32) -> f32 {
        1.0 + 1.5 / n.max(1) as f32
    }

    /// B against A, or `None` when either has fewer than [`MIN_EACH`](Self::MIN_EACH) values. A spread of zero (the
    /// same value every time, or too few distinct values) gives no noise and so never a clear difference.
    pub fn compare(a: &[f32], b: &[f32]) -> Option<VariantEffect> {
        Self::compare_min(a, b, Self::MIN_EACH)
    }

    /// [`compare`](Self::compare) with the least number of values of each variant given.
    pub fn compare_min(a: &[f32], b: &[f32], min_each: usize) -> Option<VariantEffect> {
        if a.len() < min_each || b.len() < min_each {
            return None;
        }
        let (ea, eb) = (Self::median_error(a), Self::median_error(b));
        let noise = (ea * ea + eb * eb).sqrt() * Self::small_count_widening(a.len().min(b.len()) as i32);
        Some(VariantEffect::new(
            Self::median(b) - Self::median(a),
            if noise.is_nan() { 0.0 } else { noise },
            a.len() as i32,
            b.len() as i32,
        ))
    }

    /// Several effects of the same kind (one per corner) as one: weighted by how sure each is (inverse variance).
    /// Effects without noise are left out. `None` when none is left.
    pub fn pool(effects: impl IntoIterator<Item = VariantEffect>) -> Option<VariantEffect> {
        let (mut sum, mut weights) = (0.0f64, 0.0f64);
        let (mut a, mut b) = (0, 0);
        for e in effects {
            if !(e.noise > 0.0) {
                continue;
            }
            let w = 1.0 / f64::from(e.noise * e.noise);
            sum += w * f64::from(e.difference);
            weights += w;
            a += e.count_a;
            b += e.count_b;
        }
        if weights <= 0.0 {
            return None;
        }
        Some(VariantEffect::new((sum / weights) as f32, (1.0 / weights).sqrt() as f32, a, b))
    }

    /// Passes per variant for a difference of `effect` to come out clear about half the time, when one pass varies
    /// by `sd`: n ≥ 2 · (2 · w(n) · 1.25 · sd / effect)², with the widening w(n) of
    /// [`small_count_widening`](Self::small_count_widening). More passes make it clear more often. `i32::MAX` when
    /// there is no spread or no difference to look for.
    pub fn passes_needed(sd: f32, effect: f32) -> i32 {
        if !(sd > 0.0) || !(effect.abs() > 0.0) {
            return i32::MAX;
        }
        let ratio = f64::from(Self::MEDIAN_EFFICIENCY * sd / effect.abs());
        let mut n = 2;
        for _ in 0..30 {
            let need = 2.0 * (2.0 * f64::from(Self::small_count_widening(n)) * ratio).powi(2);
            let next = need.max(2.0).ceil() as i32;
            if next == n {
                break;
            }
            n = next.min(100_000);
        }
        n
    }

    /// The two-sided sign test: the chance that this many drivers or more point one way when the change does nothing
    /// (each driver a coin toss). Drivers without a measurable difference are not counted.
    pub fn sign_test(up: i32, down: i32) -> f64 {
        let n = up + down;
        if n == 0 {
            return 1.0;
        }
        let k = up.max(down);
        let mut tail = 0.0;
        for i in k..=n {
            tail += Self::binomial(n, i);
        }
        (2.0 * tail / 2f64.powi(n)).min(1.0)
    }

    fn binomial(n: i32, k: i32) -> f64 {
        let mut r = 1.0f64;
        for i in 1..=k {
            r = r * f64::from(n - k + i) / f64::from(i);
        }
        r
    }
}

#[cfg(test)]
pub(crate) mod tests {
    //! The arithmetic checks of the C# `tools/experiment-sim --check`, with its own expectations.
    use super::*;
    use crate::championship::DotNetRandom;

    /// A standard normal draw, as the C# tool makes it from `System.Random`.
    fn gauss(rng: &mut DotNetRandom) -> f64 {
        let u1 = 1.0 - rng.next_double();
        let u2 = rng.next_double();
        (-2.0 * u1.ln()).sqrt() * (2.0 * std::f64::consts::PI * u2).cos()
    }

    fn passes(rng: &mut DotNetRandom, mean: f32, spread: f32, n: i32) -> Vec<f32> {
        (0..n).map(|_| mean + spread * gauss(rng) as f32).collect()
    }

    #[test]
    fn medians_and_their_spread() {
        assert_eq!(ExperimentStats::median(&[5.0, 1.0, 3.0, 2.0, 4.0]), 3.0);
        assert_eq!(ExperimentStats::median(&[1.0, 2.0, 3.0, 4.0]), 2.5, "an even count: the middle pair's mean");
        assert!(ExperimentStats::median(&[]).is_nan());
        let sd = ExperimentStats::spread(&[10.0, 11.0, 9.0, 10.0, 12.0, 8.0, 10.0]);
        assert!((sd - 1.4826).abs() < 1e-4, "the median distance x 1.4826: {sd}");
        let outlier = ExperimentStats::spread(&[10.0, 11.0, 9.0, 10.0, 12.0, 8.0, 60.0]);
        assert!((outlier - sd).abs() < 0.01, "one outlier hardly moves the spread: {outlier}");
        assert!(ExperimentStats::spread(&[1.0]).is_nan() && ExperimentStats::median_error(&[1.0]).is_nan());
        assert_eq!(ExperimentStats::small_count_widening(6), 1.25);
        assert_eq!(ExperimentStats::small_count_widening(0), 2.5);
    }

    // Expected: the C# tool with `new Random(7)`: the same draws, the same verdicts.
    #[test]
    fn two_variants_are_compared_against_their_noise() {
        let mut rng = DotNetRandom::new(7);
        // Two variants 0.1 s apart with a spread of 0.05 s, ten passes each: clear. With 0.01 s apart: not clear.
        let (a, b) = (passes(&mut rng, 10.0, 0.05, 10), passes(&mut rng, 10.1, 0.05, 10));
        let big = ExperimentStats::compare(&a, &b).unwrap();
        assert!(big.clear() && big.difference > 0.05, "{} ± {}", big.difference, big.noise);
        assert_eq!((big.count_a, big.count_b), (10, 10));
        let (a, b) = (passes(&mut rng, 10.0, 0.05, 10), passes(&mut rng, 10.01, 0.05, 10));
        let small = ExperimentStats::compare(&a, &b).unwrap();
        assert!(!small.clear(), "{} ± {}", small.difference, small.noise);
        assert_eq!(ExperimentStats::compare(&[1.0, 2.0], &[1.0, 2.0, 3.0]), None, "fewer than three passes");
        assert!(ExperimentStats::compare_min(&[1.0, 2.0], &[1.0, 2.0, 3.0], 2).is_some());
        let same = ExperimentStats::compare(&[1.0, 1.0, 1.0], &[2.0, 2.0, 2.0]).unwrap();
        assert!(!same.clear() && same.noise == 0.0 && same.difference == 1.0, "the same value every pass: no noise, never clear");

        // The rule holds on made-up passes: with that many passes a real difference of that size is clear about half the
        // time or more, and with no difference a false alarm comes about one time in twenty, also with few passes.
        for count in [6, ExperimentStats::passes_needed(0.05, 0.05)] {
            let (mut hits, mut alarms) = (0, 0);
            for _ in 0..1000 {
                let (a, b) = (passes(&mut rng, 5.0, 0.05, count), passes(&mut rng, 5.05, 0.05, count));
                if ExperimentStats::compare(&a, &b).unwrap().clear() {
                    hits += 1;
                }
                let (a, b) = (passes(&mut rng, 5.0, 0.05, count), passes(&mut rng, 5.0, 0.05, count));
                if ExperimentStats::compare(&a, &b).unwrap().clear() {
                    alarms += 1;
                }
            }
            if count > 6 {
                assert!(hits >= 400, "{count} passes each: a difference of one spread is clear about half the time or more: {hits}/1000");
            }
            assert!(alarms <= 70, "{count} passes each, no difference: false alarms at most 7%: {alarms}/1000");
        }
    }

    #[test]
    fn passes_needed_for_a_difference() {
        // spread 0.1, difference 0.1 -> 2 * (2 * w(n) * 1.2533)^2 with w(16) = 1.094 -> 15.03 -> 16.
        // Half the difference: w(54) = 1.028 -> 53.1 -> 54 (a bit under four times, as the widening shrinks).
        assert_eq!(ExperimentStats::passes_needed(0.1, 0.1), 16);
        assert_eq!(ExperimentStats::passes_needed(0.1, 0.05), 54);
        assert_eq!(ExperimentStats::passes_needed(0.0, 0.1), i32::MAX);
        assert_eq!(ExperimentStats::passes_needed(0.1, 0.0), i32::MAX);
        assert_eq!(ExperimentStats::passes_needed(f32::NAN, 0.1), i32::MAX);
        assert_eq!(ExperimentStats::passes_needed(1000.0, 0.001), 100_000, "never more than this");
    }

    #[test]
    fn corners_are_pooled_by_how_sure_each_is() {
        // Two corners with the same difference, one noisy, give that difference with less noise than either.
        let pooled = ExperimentStats::pool([VariantEffect::new(0.1, 0.05, 5, 5), VariantEffect::new(0.1, 0.2, 5, 5)]).unwrap();
        assert!((pooled.difference - 0.1).abs() < 1e-4 && pooled.noise < 0.05, "{} ± {}", pooled.difference, pooled.noise);
        assert_eq!((pooled.count_a, pooled.count_b), (10, 10));
        assert_eq!(ExperimentStats::pool([VariantEffect::new(0.1, 0.0, 5, 5), VariantEffect::new(0.1, f32::NAN, 5, 5)]), None);
        assert_eq!(ExperimentStats::pool([]), None);
    }

    #[test]
    fn the_sign_test() {
        // 6 of 6 the same way is p 0.031, 5 of 6 is not; 9 of 10 is p 0.021, 8 of 10 is not.
        assert_eq!(ExperimentStats::sign_test(6, 0), 0.03125);
        assert!(ExperimentStats::sign_test(5, 1) >= 0.05);
        assert!((ExperimentStats::sign_test(9, 1) - 0.021484375).abs() < 1e-12);
        assert!(ExperimentStats::sign_test(8, 2) >= 0.05);
        assert!(ExperimentStats::sign_test(5, 0) >= 0.05, "five drivers can never decide");
        assert_eq!(ExperimentStats::sign_test(0, 0), 1.0);
        assert_eq!(ExperimentStats::sign_test(3, 3), 1.0);
        assert_eq!(ExperimentStats::sign_test(0, 6), ExperimentStats::sign_test(6, 0));
    }
}
