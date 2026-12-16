//! The pieces of .NET the championship code leans on, kept the same so both apps give the same answers: the seeded
//! `System.Random`, the invariant text rules (`char.IsLetterOrDigit`, `ToLowerInvariant`, ordinal comparison ignoring
//! case) and number formats and parsing.

use regex::Regex;
use std::cmp::Ordering;
use std::sync::LazyLock;
use std::time::{SystemTime, UNIX_EPOCH};

/// `System.Random` as `new Random(seed)` gives it: the subtractive generator of Knuth that .NET keeps for seeded use
/// (`Net5CompatSeedImpl`), number for number. tools/champ-sim replays seasons with a seed, and a season replayed here
/// must give the same field, races and feed.
///
/// `new Random()` without a seed is another generator in .NET (xoshiro); its numbers cannot be repeated there either,
/// so [`DotNetRandom::from_clock`] uses this one with a seed from the clock.
#[derive(Debug, Clone)]
pub struct DotNetRandom {
    seed_array: [i32; 56],
    inext: usize,
    inextp: usize,
}

impl DotNetRandom {
    pub fn new(seed: i32) -> Self {
        let mut seed_array = [0i32; 56];
        let subtraction = if seed == i32::MIN { i32::MAX } else { seed.abs() };
        let mut mj = 161803398i32.wrapping_sub(subtraction);
        seed_array[55] = mj;
        let mut mk = 1i32;
        let mut ii = 0usize;
        for _ in 1..55 {
            ii += 21;
            if ii >= 55 {
                ii -= 55;
            }
            seed_array[ii] = mk;
            mk = mj.wrapping_sub(mk);
            if mk < 0 {
                mk = mk.wrapping_add(i32::MAX);
            }
            mj = seed_array[ii];
        }
        for _ in 1..5 {
            for i in 1..56 {
                let mut n = i + 30;
                if n >= 55 {
                    n -= 55;
                }
                seed_array[i] = seed_array[i].wrapping_sub(seed_array[1 + n]);
                if seed_array[i] < 0 {
                    seed_array[i] = seed_array[i].wrapping_add(i32::MAX);
                }
            }
        }
        Self { seed_array, inext: 0, inextp: 21 }
    }

    /// Dice nobody asked to repeat (`new Random()`).
    pub fn from_clock() -> Self {
        let nanos = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
        // The address of a local differs between two calls in the same tick of a coarse clock
        let salt = &nanos as *const u128 as usize as u128;
        let mixed = (nanos ^ (nanos >> 32) ^ salt.wrapping_mul(0x9E37_79B9)) as u32;
        Self::new(mixed as i32)
    }

    fn internal_sample(&mut self) -> i32 {
        let mut loc_inext = self.inext + 1;
        if loc_inext >= 56 {
            loc_inext = 1;
        }
        let mut loc_inextp = self.inextp + 1;
        if loc_inextp >= 56 {
            loc_inextp = 1;
        }
        let mut ret = self.seed_array[loc_inext].wrapping_sub(self.seed_array[loc_inextp]);
        if ret == i32::MAX {
            ret -= 1;
        }
        if ret < 0 {
            ret = ret.wrapping_add(i32::MAX);
        }
        self.seed_array[loc_inext] = ret;
        self.inext = loc_inext;
        self.inextp = loc_inextp;
        ret
    }

    fn sample(&mut self) -> f64 {
        self.internal_sample() as f64 * (1.0 / i32::MAX as f64)
    }

    fn sample_for_large_range(&mut self) -> f64 {
        let mut result = self.internal_sample();
        let negative = self.internal_sample() % 2 == 0;
        if negative {
            result = -result;
        }
        let mut d = result as f64;
        d += (i32::MAX - 1) as f64;
        d /= (2u32 * i32::MAX as u32 - 1) as f64;
        d
    }

    /// `Next()`: 0 up to, not including, `i32::MAX`.
    pub fn next(&mut self) -> i32 {
        self.internal_sample()
    }

    /// `Next(maxValue)`: 0 up to, not including, `max_value`.
    pub fn next_max(&mut self, max_value: i32) -> i32 {
        assert!(max_value >= 0, "maxValue must be non-negative");
        (self.sample() * max_value as f64) as i32
    }

    /// `Next(minValue, maxValue)`.
    pub fn next_range(&mut self, min_value: i32, max_value: i32) -> i32 {
        assert!(min_value <= max_value, "minValue must not be greater than maxValue");
        let range = max_value as i64 - min_value as i64;
        if range <= i32::MAX as i64 {
            (self.sample() * range as f64) as i32 + min_value
        } else {
            ((self.sample_for_large_range() * range as f64) as i64 + min_value as i64) as i32
        }
    }

    /// `NextDouble()`: 0.0 up to, not including, 1.0.
    pub fn next_double(&mut self) -> f64 {
        self.sample()
    }
}

static LETTER: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\p{L}$").expect("letter class"));
static LETTER_OR_DIGIT: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^[\p{L}\p{Nd}]$").expect("letter or digit class"));

fn class_match(regex: &Regex, c: char) -> bool {
    // .NET looks at one UTF-16 unit at a time: half of a pair is never a letter
    if c as u32 > 0xFFFF {
        return false;
    }
    let mut buffer = [0u8; 4];
    regex.is_match(c.encode_utf8(&mut buffer))
}

/// `char.IsLetter`: the Unicode letter categories.
pub fn is_letter(c: char) -> bool {
    if c.is_ascii() {
        return c.is_ascii_alphabetic();
    }
    class_match(&LETTER, c)
}

/// `char.IsLetterOrDigit`: the Unicode letter categories and decimal digits (no superscripts, fractions or marks).
pub fn is_letter_or_digit(c: char) -> bool {
    if c.is_ascii() {
        return c.is_ascii_alphanumeric();
    }
    class_match(&LETTER_OR_DIGIT, c)
}

/// `char.ToLowerInvariant`: one character becomes one character (a capital I with a dot stays as it is).
pub fn char_to_lower_invariant(c: char) -> char {
    let mut lower = c.to_lowercase();
    match (lower.next(), lower.next()) {
        (Some(l), None) => l,
        _ => c,
    }
}

/// `char.ToUpperInvariant`: one character becomes one character ("ß" stays "ß").
pub fn char_to_upper_invariant(c: char) -> char {
    let mut upper = c.to_uppercase();
    match (upper.next(), upper.next()) {
        (Some(u), None) => u,
        _ => c,
    }
}

pub fn to_lower_invariant(s: &str) -> String {
    s.chars().map(char_to_lower_invariant).collect()
}

pub fn to_upper_invariant(s: &str) -> String {
    s.chars().map(char_to_upper_invariant).collect()
}

/// Letters and digits only, lower case: how a name or key is compared with what a game reports.
pub fn letters_and_digits_lower(s: &str) -> String {
    s.chars().filter(|c| is_letter_or_digit(*c)).map(char_to_lower_invariant).collect()
}

/// `string.IsNullOrWhiteSpace` for a string that is there.
pub fn is_white(s: &str) -> bool {
    s.trim().is_empty()
}

/// `string.Equals(a, b, StringComparison.OrdinalIgnoreCase)`.
pub fn eq_ignore_case(a: &str, b: &str) -> bool {
    if a.is_ascii() && b.is_ascii() {
        return a.eq_ignore_ascii_case(b);
    }
    a.chars().map(char_to_upper_invariant).eq(b.chars().map(char_to_upper_invariant))
}

/// `StringComparer.OrdinalIgnoreCase.Compare`: by UTF-16 unit of the upper-cased text.
pub fn cmp_ignore_case(a: &str, b: &str) -> Ordering {
    let ua = to_upper_invariant(a);
    let ub = to_upper_invariant(b);
    ua.encode_utf16().cmp(ub.encode_utf16())
}

pub fn starts_with_ignore_case(s: &str, prefix: &str) -> bool {
    let mut chars = s.chars();
    prefix.chars().all(|p| chars.next().is_some_and(|c| char_to_upper_invariant(c) == char_to_upper_invariant(p)))
}

pub fn ends_with_ignore_case(s: &str, suffix: &str) -> bool {
    let mut chars = s.chars().rev();
    suffix.chars().rev().all(|p| chars.next().is_some_and(|c| char_to_upper_invariant(c) == char_to_upper_invariant(p)))
}

pub fn contains_ignore_case(s: &str, part: &str) -> bool {
    to_upper_invariant(s).contains(&to_upper_invariant(part))
}

/// A key for a map that compares its keys ignoring case (`StringComparer.OrdinalIgnoreCase`).
pub fn ignore_case_key(s: &str) -> String {
    to_upper_invariant(s)
}

/// `Math.Clamp` for floats: a NaN stays a NaN.
pub fn clamp_f32(value: f32, min: f32, max: f32) -> f32 {
    if value < min {
        min
    } else if value > max {
        max
    } else {
        value
    }
}

/// `value.ToString("F4", InvariantCulture)`: the exact value rounded to four decimals.
pub fn f4(value: f64) -> String {
    format!("{value:.4}")
}

/// `float.TryParse(text, NumberStyles.Float, InvariantCulture, ...)`: white space around it, a sign, digits with a
/// decimal point, an exponent; "NaN" and "Infinity" by name, but not Rust's "inf".
pub fn parse_float_invariant(text: &str) -> Option<f32> {
    static NUMBER: LazyLock<Regex> =
        LazyLock::new(|| Regex::new(r"^[+-]?([0-9]+\.?[0-9]*|\.[0-9]+)([eE][+-]?[0-9]+)?$").expect("number pattern"));
    let t = text.trim_matches(|c: char| matches!(c, '\u{9}'..='\u{D}' | ' '));
    if NUMBER.is_match(t) {
        return t.parse::<f32>().ok();
    }
    match t.to_ascii_lowercase().as_str() {
        "nan" => Some(f32::NAN),
        "infinity" | "+infinity" | "\u{221E}" => Some(f32::INFINITY),
        "-infinity" | "-\u{221E}" => Some(f32::NEG_INFINITY),
        _ => None,
    }
}

/// A float in a custom format with a fixed number of decimals (`$"{value:0.0000}"`): .NET first takes the seven
/// digits a float is good for and rounds those, half up. 0.42345f is 0.42344999 underneath and still shows 0.4235.
/// A negative number that rounds to zero keeps its minus ("-0.0"), as measured on .NET 10 (`crate::dotnet`).
pub fn custom_fixed_f32(value: f32, decimals: usize) -> String {
    crate::dotnet::number::custom_f32(value, 1, decimals, decimals)
}
/// `Math.Round(value, 2)`: to the nearest hundredth, a half to the even one.
pub fn round2(value: f64) -> f64 {
    if value.abs() < 1e16 {
        (value * 100.0).round_ties_even() / 100.0
    } else {
        value
    }
}

/// The time now as `DateTime.UtcNow` goes into JSON: "2026-10-22T18:00:00.1234567Z".
pub fn utc_now_iso() -> String {
    let now = SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default();
    utc_iso(now.as_secs() as i64, now.subsec_nanos() / 100)
}

/// Seconds since 1970 (UTC) and the fraction in ticks of 100 ns, as .NET writes a UTC `DateTime` in JSON.
pub fn utc_iso(unix_seconds: i64, ticks: u32) -> String {
    let days = unix_seconds.div_euclid(86_400);
    let second_of_day = unix_seconds.rem_euclid(86_400);
    // Days since 1970-01-01 to a date of the Gregorian calendar
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = yoe + era * 400 + i64::from(month <= 2);
    let mut text = format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}",
        second_of_day / 3600,
        second_of_day % 3600 / 60,
        second_of_day % 60
    );
    if ticks > 0 {
        let fraction = format!("{ticks:07}");
        text.push('.');
        text.push_str(fraction.trim_end_matches('0'));
    }
    text.push('Z');
    text
}

/// A date and time as .NET writes one in JSON (ISO 8601: `2026-11-13`, `2026-11-13T18:17`, `2026-11-13T18:17:00.25Z`,
/// `2026-11-13T19:17:00+01:00`; up to sixteen digits of fraction) as seconds since 1970, UTC. A time without a zone
/// counts as UTC. `None` for anything else, and for a date that does not exist.
pub fn parse_utc_iso(text: &str) -> Option<f64> {
    let b = text.as_bytes();
    let digits = |from: usize, len: usize| -> Option<i64> {
        let part = b.get(from..from + len)?;
        part.iter().all(u8::is_ascii_digit).then(|| part.iter().fold(0i64, |n, d| n * 10 + i64::from(d - b'0')))
    };
    let sep = |at: usize, c: u8| (b.get(at) == Some(&c)).then_some(());
    let (year, month, day) = (digits(0, 4)?, digits(5, 2)?, digits(8, 2)?);
    sep(4, b'-')?;
    sep(7, b'-')?;
    let leap = year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
    let month_days = [31, if leap { 29 } else { 28 }, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
    if year < 1 || !(1..=12).contains(&month) || day < 1 || day > month_days[month as usize - 1] {
        return None;
    }
    // Days from 1970-01-01 to this date of the Gregorian calendar
    let y = if month <= 2 { year - 1 } else { year };
    let (era, yoe) = (y.div_euclid(400), y.rem_euclid(400));
    let doy = (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + day - 1;
    let days = era * 146_097 + yoe * 365 + yoe / 4 - yoe / 100 + doy - 719_468;
    if b.len() == 10 {
        return Some((days * 86_400) as f64);
    }

    sep(10, b'T')?;
    sep(13, b':')?;
    let (hour, minute) = (digits(11, 2)?, digits(14, 2)?);
    let (mut at, mut second, mut fraction) = (16, 0, 0.0);
    if b.get(at) == Some(&b':') {
        second = digits(17, 2)?;
        at = 19;
        if b.get(at) == Some(&b'.') {
            let len = b[at + 1..].iter().take_while(|c| c.is_ascii_digit()).count();
            if len == 0 || len > 16 {
                return None;
            }
            fraction = text[at..at + 1 + len].parse::<f64>().ok()?;
            at += 1 + len;
        }
    }
    if hour > 23 || minute > 59 || second > 59 {
        return None;
    }
    let offset = match b.get(at) {
        None => 0,
        Some(b'Z') if at + 1 == b.len() => 0,
        Some(sign @ (b'+' | b'-')) if at + 6 == b.len() => {
            sep(at + 3, b':')?;
            let (hours, minutes) = (digits(at + 1, 2)?, digits(at + 4, 2)?);
            if hours > 14 || minutes > 59 {
                return None;
            }
            (hours * 3600 + minutes * 60) * if *sign == b'+' { 1 } else { -1 }
        }
        _ => return None,
    };
    Some((days * 86_400 + hour * 3600 + minute * 60 + second - offset) as f64 + fraction)
}

#[cfg(test)]
mod tests {
    use super::*;

    // The expected numbers are .NET 10's, from `new Random(seed)` in a scratch program.
    #[test]
    fn seeded_random_gives_dotnets_numbers() {
        let mut r = DotNetRandom::new(1);
        assert_eq!([r.next(), r.next(), r.next()], [534011718, 237820880, 1002897798]);
        assert_eq!([r.next_max(10), r.next_max(10), r.next_max(1_000_000)], [7, 6, 432782]);
        assert_eq!([r.next_double(), r.next_double()], [0.3540837636003661, 0.9438622761256351]);
        assert_eq!([r.next_range(5, 15), r.next_range(-100, 100)], [6, 28]);
        assert_eq!([r.next_range(i32::MIN, i32::MAX), r.next_range(i32::MIN, i32::MAX)], [-61497089, -687431275]);

        let mut r = DotNetRandom::new(12345);
        assert_eq!([r.next(), r.next(), r.next()], [143337951, 150666398, 1663795458]);
        assert_eq!([r.next_max(10), r.next_max(10), r.next_max(1_000_000)], [5, 7, 827308]);
        assert_eq!([r.next_double(), r.next_double()], [0.16595879530811627, 0.7361306234896792]);
        assert_eq!([r.next_range(5, 15), r.next_range(-100, 100)], [7, 1]);
        assert_eq!([r.next_range(i32::MIN, i32::MAX), r.next_range(i32::MIN, i32::MAX)], [494509052, 463814838]);
    }

    #[test]
    fn seeds_fold_as_in_dotnet() {
        // A negative seed is its absolute value, the smallest int is the largest
        let first = |seed| {
            let mut r = DotNetRandom::new(seed);
            [r.next(), r.next(), r.next()]
        };
        assert_eq!(first(0), [1559595546, 1755192844, 1649316166]);
        assert_eq!(first(-1), first(1));
        assert_eq!(first(i32::MIN), [1559595546, 1755192844, 1649316172]);
        assert_eq!(first(i32::MAX), first(i32::MIN));

        let mut r = DotNetRandom::new(42);
        let sum: i64 = (0..1000).map(|_| r.next() as i64).sum();
        assert_eq!((sum, r.next()), (1059683069749, 2125081602));
    }

    #[test]
    fn dice_from_the_clock_stay_in_range() {
        let mut r = DotNetRandom::from_clock();
        for _ in 0..200 {
            let d = r.next_double();
            assert!((0.0..1.0).contains(&d));
            assert!((0..7).contains(&r.next_max(7)));
        }
    }

    #[test]
    fn letters_digits_and_case_follow_dotnet() {
        assert_eq!(letters_and_digits_lower("Ruben 's-Gravenmade"), "rubensgravenmade");
        assert_eq!(letters_and_digits_lower("José Ñandú² ½ ٣"), "joséñandú٣");
        assert_eq!(letters_and_digits_lower("İstanbul Ĳ"), "İstanbulĳ");
        assert_eq!(letters_and_digits_lower("straße ǅ"), "straßeǆ");
        assert_eq!(letters_and_digits_lower("a\u{301}b"), "ab");
        assert_eq!(letters_and_digits_lower("𝒜bc"), "bc");
        assert_eq!(to_upper_invariant("straße"), "STRAßE");
        assert!(eq_ignore_case("Barcelona", "BARCELONA") && eq_ignore_case("é", "É") && !eq_ignore_case("a", "ab"));
        assert!(starts_with_ignore_case("ORTONA1", "Ortona") && !starts_with_ignore_case("Or", "Ortona"));
        assert!(ends_with_ignore_case("Tykki_rx", "_RX") && contains_ignore_case("Ascurra_Dirt", "DIRT"));
        assert_eq!(cmp_ignore_case("a_red", "B_blue"), Ordering::Less);
        assert!(is_letter('é') && !is_letter('1') && !is_letter('²'));
    }

    #[test]
    fn four_decimals_as_dotnet_writes_them() {
        let cases: [(f32, &str); 12] = [
            (0.85, "0.8500"),
            (0.03125, "0.0312"),
            (0.09375, "0.0938"),
            (0.00005, "0.0000"),
            (0.99995, "0.9999"),
            (1.0, "1.0000"),
            (0.0, "0.0000"),
            (-0.00001, "-0.0000"),
            (0.12345, "0.1235"),
            (0.123449, "0.1234"),
            (1.5, "1.5000"),
            (123.45675, "123.4567"),
        ];
        for (value, text) in cases {
            assert_eq!(f4(value as f64), text, "{value}");
        }
        for (value, text) in [(0.00015, "0.0001"), (0.00025, "0.0003"), (0.03125, "0.0312"), (0.62345, "0.6234"), (0.5, "0.5000")] {
            assert_eq!(f4(value), text, "{value}");
        }
    }

    #[test]
    fn floats_parse_as_dotnet_reads_them() {
        assert_eq!(parse_float_invariant(" 1.5 "), Some(1.5));
        assert_eq!(parse_float_invariant("2e0"), Some(2.0));
        assert_eq!(parse_float_invariant(".5"), Some(0.5));
        assert_eq!(parse_float_invariant("-0.25"), Some(-0.25));
        assert_eq!(parse_float_invariant("Infinity"), Some(f32::INFINITY));
        assert!(parse_float_invariant("NaN").is_some_and(f32::is_nan));
        for bad in ["abc", "inf", "1,5", "", "1.5x", "0x10"] {
            assert_eq!(parse_float_invariant(bad), None, "{bad}");
        }
        assert!(clamp_f32(f32::NAN, 0.0, 1.0).is_nan());
    }

    #[test]
    fn custom_format_rounds_the_seven_digits_half_up() {
        assert_eq!(custom_fixed_f32(0.42345, 4), "0.4235");
        assert_eq!(custom_fixed_f32(0.0, 4), "0.0000");
        assert_eq!(custom_fixed_f32(0.99996, 4), "1.0000");
        assert_eq!(custom_fixed_f32(0.5, 4), "0.5000");
        assert_eq!(custom_fixed_f32(12.3456, 2), "12.35");
        assert_eq!(custom_fixed_f32(0.00004, 4), "0.0000");
        assert_eq!(custom_fixed_f32(0.00005, 4), "0.0001");
        // Measured on .NET 10 (dotnet/testdata/numbers.tsv): the minus stays when the digits round to zero
        assert_eq!(custom_fixed_f32(-0.04, 1), "-0.0");
        assert_eq!(custom_fixed_f32(-0.00004, 4), "-0.0000");
        assert_eq!(custom_fixed_f32(-0.0, 1), "-0.0");
        assert_eq!(custom_fixed_f32(-0.05, 1), "-0.1");
    }

    #[test]
    fn rounding_and_dates() {
        assert_eq!(round2(83.536685), 83.54);
        assert_eq!(round2(0.125), 0.12);
        assert_eq!(round2(0.375), 0.38);
        assert_eq!(utc_iso(1_792_692_000, 0), "2026-10-22T18:00:00Z");
        assert_eq!(utc_iso(1_792_692_000, 1_230_000), "2026-10-22T18:00:00.123Z");
        assert_eq!(utc_iso(951_782_400, 1), "2000-02-29T00:00:00.0000001Z");
        assert!(utc_now_iso().ends_with('Z'));
    }

    #[test]
    fn dates_read_back_as_dotnet_reads_them() {
        for (text, seconds) in [
            ("1970-01-01T00:00:00Z", Some(0.0)),
            ("1970-01-01T00:00:01.5Z", Some(1.5)),
            ("2026-10-22T18:00:00Z", Some(1_792_692_000.0)),
            ("2026-10-22T18:00:00", Some(1_792_692_000.0)),
            ("2026-10-22T18:00", Some(1_792_692_000.0)),
            ("2026-10-22", Some(1_792_627_200.0)),
            ("2023-11-14T22:13:20.2500000Z", Some(1_700_000_000.25)),
            ("2023-11-14T23:13:20+01:00", Some(1_700_000_000.0)),
            ("2023-11-14T17:13:20-05:00", Some(1_700_000_000.0)),
            ("2000-02-29T00:00:00.0000001Z", Some(951_782_400.000_000_1)),
            ("0001-01-01T00:00:00", Some(-62_135_596_800.0)),
            ("2023-02-29T00:00:00Z", None),
            ("2023-13-01", None),
            ("2023-11-14 22:13:20Z", None),
            ("2023-11-14T22:13:20.Z", None),
            ("2023-11-14T22:13:20Zx", None),
            ("2023-11-14T24:00:00Z", None),
            ("2023-11-14T22:13:20+0100", None),
            ("yesterday", None),
            ("", None),
        ] {
            assert_eq!(parse_utc_iso(text), seconds, "{text}");
        }
    }
}
