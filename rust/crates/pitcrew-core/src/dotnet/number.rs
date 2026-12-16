//! Floats as .NET prints them. See the table in [`super`]; `testdata/numbers.tsv` is the measurement.

/// A `float` is written in full up to this many digits before the decimal point, in scientific notation beyond.
pub const F32_PLAIN_DIGITS: i32 = 9;
/// The same for a `double`.
pub const F64_PLAIN_DIGITS: i32 = 17;

/// The shortest digits that read back as the same number, laid out as .NET lays out a number without a format (and
/// with "R" and "G", and in JSON): plain digits, `1E-05` below 0.0001, and `1E+09` once there are more digits before
/// the point than `plain_digits` ([`F32_PLAIN_DIGITS`], [`F64_PLAIN_DIGITS`]). A whole number has no decimals and
/// minus zero is "-0".
///
/// `scientific` is Rust's `{:e}` of the number ("-1.2345679e8"). `None` when that is no number (NaN, infinity).
pub fn layout_shortest(scientific: &str, plain_digits: i32) -> Option<String> {
    let (mantissa, exponent) = scientific.split_once('e')?;
    let exponent: i32 = exponent.parse().ok()?;
    let negative = mantissa.starts_with('-');
    let digits: String = mantissa.chars().filter(char::is_ascii_digit).collect();
    let sign = if negative { "-" } else { "" };
    if digits.bytes().all(|b| b == b'0') {
        return Some(format!("{sign}0"));
    }
    if exponent <= -5 || exponent >= plain_digits {
        let (first, rest) = digits.split_at(1);
        let point = if rest.is_empty() { String::new() } else { format!(".{rest}") };
        let exponent_sign = if exponent < 0 { '-' } else { '+' };
        return Some(format!("{sign}{first}{point}E{exponent_sign}{:02}", exponent.abs()));
    }
    if exponent < 0 {
        return Some(format!("{sign}0.{}{digits}", "0".repeat((-exponent - 1) as usize)));
    }
    let whole = exponent as usize + 1;
    Some(if digits.len() <= whole {
        format!("{sign}{digits}{}", "0".repeat(whole - digits.len()))
    } else {
        format!("{sign}{}.{}", &digits[..whole], &digits[whole..])
    })
}

fn not_a_number(nan: bool, positive: bool) -> String {
    let text = if nan {
        "NaN"
    } else if positive {
        "Infinity"
    } else {
        "-Infinity"
    };
    text.to_owned()
}

/// `value.ToString(CultureInfo.InvariantCulture)` of a `float`; also "R", "G" and what `System.Text.Json` writes.
pub fn f32_to_string(value: f32) -> String {
    layout_shortest(&format!("{value:e}"), F32_PLAIN_DIGITS).unwrap_or_else(|| not_a_number(value.is_nan(), value > 0.0))
}

/// `value.ToString(CultureInfo.InvariantCulture)` of a `double`; also "R", "G" and what `System.Text.Json` writes.
pub fn f64_to_string(value: f64) -> String {
    layout_shortest(&format!("{value:e}"), F64_PLAIN_DIGITS).unwrap_or_else(|| not_a_number(value.is_nan(), value > 0.0))
}

/// `value.ToString("F<decimals>", CultureInfo.InvariantCulture)`: the exact value of the number rounded at that
/// decimal, an exact half to the even digit (0.25 is "0.2", 2.5 is "2"), which is what Rust's own formatting does. A
/// negative number that rounds to zero keeps its minus ("-0.0"). A `float` goes in as `f64::from(value)`.
pub fn fixed(value: f64, decimals: usize) -> String {
    if !value.is_finite() {
        return not_a_number(value.is_nan(), value > 0.0);
    }
    format!("{value:.decimals$}")
}

/// A number written with a custom format of zeros and hashes ("0.000", "00.000", "0.#"): at least `min_whole` digits
/// before the point, between `min_decimals` and `max_decimals` after it. .NET first takes the digits the type is good
/// for and rounds those, a five going up.
///
/// `scientific` holds those digits of the absolute value as Rust's `{:.6e}` (a `float`) or `{:.14e}` (a `double`)
/// writes them. `negative` puts a minus in front, also when everything behind it is zero: .NET writes -0.04 with
/// "0.0" as "-0.0".
pub fn custom_digits(negative: bool, scientific: &str, min_whole: usize, min_decimals: usize, max_decimals: usize) -> String {
    let (mantissa, exponent) = scientific.split_once('e').unwrap_or((scientific, "0"));
    let digits: Vec<u8> = mantissa.bytes().filter(u8::is_ascii_digit).map(|b| b - b'0').collect();
    let point = exponent.parse::<i32>().unwrap_or(0) + 1;
    // The digits before the decimal point, and those after it
    let (mut whole, fraction): (Vec<u8>, Vec<u8>) = if point > 0 {
        let point = point as usize;
        let mut whole: Vec<u8> = digits.iter().copied().take(point).collect();
        whole.resize(point, 0);
        (whole, digits.iter().copied().skip(point).collect())
    } else {
        let mut fraction = vec![0u8; (-point) as usize];
        fraction.extend(&digits);
        (vec![0], fraction)
    };
    let up = fraction.get(max_decimals).is_some_and(|d| *d >= 5);
    let mut kept: Vec<u8> = fraction.into_iter().take(max_decimals).collect();
    kept.resize(max_decimals, 0);
    whole.extend(kept);
    if up {
        let mut i = whole.len();
        loop {
            if i == 0 {
                whole.insert(0, 1);
                break;
            }
            i -= 1;
            if whole[i] == 9 {
                whole[i] = 0;
            } else {
                whole[i] += 1;
                break;
            }
        }
    }
    let split = whole.len() - max_decimals;
    let mut decimals: Vec<u8> = whole[split..].to_vec();
    while decimals.len() > min_decimals && decimals.last() == Some(&0) {
        decimals.pop();
    }
    // (A leading zero of the number itself is one of the `min_whole` zeros.)
    let mut before: Vec<u8> = whole[..split].iter().copied().skip_while(|d| *d == 0).collect();
    while before.len() < min_whole {
        before.insert(0, 0);
    }
    let mut out = String::new();
    if negative {
        out.push('-');
    }
    out.extend(before.iter().map(|d| (b'0' + d) as char));
    if !decimals.is_empty() {
        out.push('.');
        out.extend(decimals.iter().map(|d| (b'0' + d) as char));
    }
    out
}

/// A `float` in a custom format: `custom_f32(x, 2, 3, 3)` is `x.ToString("00.000", CultureInfo.InvariantCulture)`,
/// `custom_f32(x, 1, 0, 1)` is "0.#".
pub fn custom_f32(value: f32, min_whole: usize, min_decimals: usize, max_decimals: usize) -> String {
    if !value.is_finite() {
        return not_a_number(value.is_nan(), value > 0.0);
    }
    custom_digits(value.is_sign_negative(), &format!("{:.6e}", value.abs()), min_whole, min_decimals, max_decimals)
}

/// A `double` in a custom format: `custom_f64(x, 1, 0, 2)` is `x.ToString("0.##", CultureInfo.InvariantCulture)`.
pub fn custom_f64(value: f64, min_whole: usize, min_decimals: usize, max_decimals: usize) -> String {
    if !value.is_finite() {
        return not_a_number(value.is_nan(), value > 0.0);
    }
    custom_digits(value.is_sign_negative(), &format!("{:.14e}", value.abs()), min_whole, min_decimals, max_decimals)
}

/// A `float` in the two-section format `+0.0;-0.0` (`decimals` zeros behind the point): a plus for zero and up, a
/// minus below. A negative number that rounds to zero is written by the first section with its minus in front
/// ("-+0.0"), and so is minus zero: what .NET does.
pub fn signed_f32(value: f32, decimals: usize) -> String {
    if !value.is_finite() {
        return not_a_number(value.is_nan(), value > 0.0);
    }
    let digits = custom_f32(value.abs(), 1, decimals, decimals);
    if !value.is_sign_negative() {
        format!("+{digits}")
    } else if digits.bytes().all(|b| b == b'0' || b == b'.') {
        format!("-+{digits}")
    } else {
        format!("-{digits}")
    }
}

/// The lines of `testdata/numbers.tsv`: what .NET 10 printed. (kind, type, bits, format, text) per line.
#[cfg(test)]
pub(crate) fn measured() -> Vec<[&'static str; 5]> {
    include_str!("testdata/numbers.tsv")
        .lines()
        .filter(|line| !line.starts_with('#') && !line.is_empty())
        .map(|line| {
            let mut parts = line.split('\t');
            let mut next = || parts.next().unwrap_or_else(|| panic!("five fields in '{line}'"));
            [next(), next(), next(), next(), next()]
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn f32_of(bits: &str) -> f32 {
        f32::from_bits(u32::from_str_radix(bits, 16).expect("bits"))
    }

    fn f64_of(bits: &str) -> f64 {
        f64::from_bits(u64::from_str_radix(bits, 16).expect("bits"))
    }

    /// A custom format of the measurement as (min_whole, min_decimals, max_decimals).
    fn custom_shape(format: &str) -> Option<(usize, usize, usize)> {
        Some(match format {
            "0" => (1, 0, 0),
            "0.0" => (1, 1, 1),
            "0.00" => (1, 2, 2),
            "0.000" => (1, 3, 3),
            "0.0000" => (1, 4, 4),
            "00.0" => (2, 1, 1),
            "00.000" => (2, 3, 3),
            "0.#" => (1, 0, 1),
            "0.##" => (1, 0, 2),
            _ => return None,
        })
    }

    #[test]
    fn no_format_is_what_dotnet_prints() {
        let mut checked = 0;
        for [kind, ty, bits, format, text] in measured() {
            // "interpolated" is $"{value}": the same text as ToString(), "R" and "G", line for line in the file
            if kind != "string" {
                continue;
            }
            let ours = if ty == "f32" { f32_to_string(f32_of(bits)) } else { f64_to_string(f64_of(bits)) };
            assert_eq!(ours, text, "{ty} {bits} '{format}'");
            checked += 1;
        }
        assert!(checked > 300, "{checked}");
        assert_eq!(f32_to_string(1e9), "1E+09");
        assert_eq!(f32_to_string(1e8), "100000000");
        assert_eq!(f64_to_string(1e16), "10000000000000000");
        assert_eq!(f64_to_string(1e17), "1E+17");
        assert_eq!(f32_to_string(200.0), "200");
        assert_eq!(f32_to_string(-0.0), "-0");
        assert_eq!(f32_to_string(f32::NAN), "NaN");
        assert_eq!(f64_to_string(f64::NEG_INFINITY), "-Infinity");
    }

    #[test]
    fn custom_formats_are_what_dotnet_prints() {
        let mut checked = 0;
        for [kind, ty, bits, format, text] in measured() {
            let Some((whole, min, max)) = custom_shape(format).filter(|_| kind == "format") else {
                continue;
            };
            let ours = if ty == "f32" { custom_f32(f32_of(bits), whole, min, max) } else { custom_f64(f64_of(bits), whole, min, max) };
            assert_eq!(ours, text, "{ty} {bits} '{format}'");
            checked += 1;
        }
        assert!(checked > 900, "{checked}");
        // The defect this file was measured for: the minus stays when the digits round to zero
        assert_eq!(custom_f32(-0.04, 1, 1, 1), "-0.0");
        assert_eq!(custom_f32(-0.0, 1, 1, 1), "-0.0");
        assert_eq!(custom_f32(-0.05, 1, 1, 1), "-0.1");
        assert_eq!(custom_f32(1.55, 1, 1, 1), "1.6");
        assert_eq!(custom_f64(2.5, 1, 0, 0), "3");
    }

    #[test]
    fn signed_formats_are_what_dotnet_prints() {
        let mut checked = 0;
        for [kind, ty, bits, format, text] in measured() {
            let decimals = match format {
                "+0.0;-0.0" => 1,
                "+0.00;-0.00" => 2,
                _ => continue,
            };
            if kind != "format" || ty != "f32" {
                continue;
            }
            assert_eq!(signed_f32(f32_of(bits), decimals), text, "{bits} '{format}'");
            checked += 1;
        }
        assert!(checked > 90, "{checked}");
        assert_eq!(signed_f32(-0.04, 1), "-+0.0");
        assert_eq!(signed_f32(0.04, 1), "+0.0");
        assert_eq!(signed_f32(-0.05, 1), "-0.1");
    }

    #[test]
    fn fixed_formats_are_what_dotnet_prints() {
        let mut checked = 0;
        for [kind, ty, bits, format, text] in measured() {
            let Some(decimals) = format.strip_prefix('F').filter(|_| kind == "format").and_then(|d| d.parse::<usize>().ok()) else {
                continue;
            };
            let value = if ty == "f32" { f64::from(f32_of(bits)) } else { f64_of(bits) };
            assert_eq!(fixed(value, decimals), text, "{ty} {bits} '{format}'");
            checked += 1;
        }
        assert!(checked > 500, "{checked}");
        assert_eq!(fixed(2.5, 0), "2");
        assert_eq!(fixed(0.125, 2), "0.12");
        assert_eq!(fixed(-0.04, 1), "-0.0");
        assert_eq!(fixed(f64::from(1.55f32), 1), "1.5");
    }
}
