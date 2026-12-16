//! What the commentary gets from .NET when it fills in a line: `string.Format`, `Regex.Replace(@"\s{2,}", " ")`,
//! `CornerCoachPhrases.CapitalizeSentences` and numbers written with "0" and "0.0".

use pitcrew_core::championship::dotnet::{char_to_upper_invariant, is_letter};

/// A value for a `{n}` in a line, as the C# hands it to `string.Format`: a text or a whole number.
#[derive(Debug, Clone, PartialEq)]
pub enum PhraseValue {
    Text(String),
    Int(i32),
}

impl PhraseValue {
    fn write(&self, out: &mut String) {
        match self {
            PhraseValue::Text(s) => out.push_str(s),
            PhraseValue::Int(n) => out.push_str(&n.to_string()),
        }
    }
}

/// `string.Format(template, values)`: `{0}`, `{1,8}` (padded), `{2:F1}` (a format does nothing to a text, and the
/// commentary never hands over a number with one: it is read and left), `{{` and `}}`. `None` where .NET throws a
/// `FormatException`: a `{n}` without a value, a brace that is not closed.
pub fn format(template: &str, values: &[PhraseValue]) -> Option<String> {
    let chars: Vec<char> = template.chars().collect();
    let mut out = String::with_capacity(template.len() + 16);
    let mut i = 0;
    while i < chars.len() {
        let c = chars[i];
        i += 1;
        if c == '}' {
            if chars.get(i) == Some(&'}') {
                out.push('}');
                i += 1;
                continue;
            }
            return None;
        }
        if c != '{' {
            out.push(c);
            continue;
        }
        if chars.get(i) == Some(&'{') {
            out.push('{');
            i += 1;
            continue;
        }
        // the index
        let mut index: usize = 0;
        let mut digits = 0;
        while let Some(d) = chars.get(i).and_then(|d| d.to_digit(10)) {
            index = index.checked_mul(10)?.checked_add(d as usize)?;
            if index >= 1_000_000 {
                return None;
            }
            digits += 1;
            i += 1;
        }
        if digits == 0 {
            return None;
        }
        while chars.get(i) == Some(&' ') {
            i += 1;
        }
        // the width
        let mut width: i64 = 0;
        if chars.get(i) == Some(&',') {
            i += 1;
            while chars.get(i) == Some(&' ') {
                i += 1;
            }
            let negative = chars.get(i) == Some(&'-');
            if negative {
                i += 1;
            }
            let mut digits = 0;
            while let Some(d) = chars.get(i).and_then(|d| d.to_digit(10)) {
                width = width * 10 + d as i64;
                if width >= 1_000_000 {
                    return None;
                }
                digits += 1;
                i += 1;
            }
            if digits == 0 {
                return None;
            }
            if negative {
                width = -width;
            }
            while chars.get(i) == Some(&' ') {
                i += 1;
            }
        }
        // the format
        if chars.get(i) == Some(&':') {
            i += 1;
            loop {
                match chars.get(i) {
                    Some('}') => break,
                    Some('{') | None => return None,
                    Some(_) => i += 1,
                }
            }
        }
        if chars.get(i) != Some(&'}') {
            return None;
        }
        i += 1;
        let value = values.get(index)?;
        let mut text = String::new();
        value.write(&mut text);
        let length = text.chars().count() as i64;
        let pad = (width.abs() - length).max(0) as usize;
        if width > 0 {
            out.extend(std::iter::repeat_n(' ', pad));
        }
        out.push_str(&text);
        if width < 0 {
            out.extend(std::iter::repeat_n(' ', pad));
        }
    }
    Some(out)
}

/// `Regex.Replace(text, @"\s{2,}", " ")`: a run of two or more white characters becomes one space.
pub(super) fn squeeze_white(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut run: Vec<char> = Vec::new();
    let flush = |run: &mut Vec<char>, out: &mut String| {
        match run.len() {
            0 => {}
            1 => out.push(run[0]),
            _ => out.push(' '),
        }
        run.clear();
    };
    for c in text.chars() {
        if c.is_whitespace() {
            run.push(c);
        } else {
            flush(&mut run, &mut out);
            out.push(c);
        }
    }
    flush(&mut run, &mut out);
    out
}

/// `CornerCoachPhrases.CapitalizeSentences`: a capital at the start of every sentence, also when a name starts it.
pub(super) fn capitalize_sentences(s: &str) -> String {
    let mut start = true;
    s.chars()
        .map(|c| {
            if start && is_letter(c) {
                start = false;
                char_to_upper_invariant(c)
            } else {
                if matches!(c, '.' | '!' | '?') {
                    start = true;
                } else if !c.is_whitespace() {
                    start = false;
                }
                c
            }
        })
        .collect()
}

/// A `double` as .NET writes it with "0", "0.0", ...: first the fifteen significant digits .NET takes of a `double`
/// for a custom format, then the decimals asked for, a five going up (`pitcrew_core::dotnet::number`, measured).
pub(super) fn fixed(x: f64, decimals: usize) -> String {
    pitcrew_core::dotnet::number::custom_f64(x, 1, decimals, decimals)
}

/// A `float` as .NET writes it with "0", "0.0", ... (and "00.0" with `min_whole` 2): first the seven significant
/// digits .NET takes of a `float` for a custom format, then the decimals asked for, a five going up. So 1.55f
/// (1.5499999523 exactly) is "1.6".
pub fn fixed_f32(x: f32, decimals: usize, min_whole: usize) -> String {
    pitcrew_core::dotnet::number::custom_f32(x, min_whole, decimals, decimals)
}
/// `MathF.Round(x)`: to the nearest whole number, a half to the even one.
pub(super) fn round_even(x: f32) -> f32 {
    x.round_ties_even()
}

/// `MathF.Round(x, digits)` as .NET does it for a float: scaled, rounded half to even, scaled back.
pub(super) fn round_digits(x: f32, digits: i32) -> f32 {
    let power = 10f32.powi(digits);
    (x * power).round_ties_even() / power
}

#[cfg(test)]
mod tests {
    use super::*;

    fn t(s: &str) -> PhraseValue {
        PhraseValue::Text(s.to_string())
    }

    #[test]
    fn format_fills_in_like_string_format() {
        assert_eq!(
            format(
                "{0} takes P{1} from {2}!",
                &[t("Bos"), PhraseValue::Int(3), t("Evers")]
            )
            .as_deref(),
            Some("Bos takes P3 from Evers!")
        );
        assert_eq!(
            format("{1} and {1}", &[t("a"), t("b")]).as_deref(),
            Some("b and b")
        );
        assert_eq!(
            format("{{0}} {0,3}|{0,-3}|{1:F1}", &[PhraseValue::Int(7), t("z")]).as_deref(),
            Some("{0}   7|7  |z")
        );
        assert_eq!(format("no value {2}", &[t("a")]), None);
        assert_eq!(format("open {0", &[t("a")]), None);
        assert_eq!(format("close } alone", &[]), None);
        assert_eq!(format("{}", &[t("a")]), None);
    }

    #[test]
    fn white_is_squeezed_and_sentences_start_with_a_capital() {
        assert_eq!(squeeze_white("a  b \t c d"), "a b c d");
        assert_eq!(
            capitalize_sentences("de Jong leads. van Dieren second! 3 laps. ok"),
            "De Jong leads. Van Dieren second! 3 laps. Ok"
        );
    }

    #[test]
    fn numbers_as_dotnet_writes_them() {
        assert_eq!(fixed(2.5, 0), "3");
        assert_eq!(fixed(27.6, 0), "28");
        assert_eq!(fixed(11.96, 1), "12.0");
        assert_eq!(fixed(0.25, 1), "0.3");
        assert_eq!(fixed(0.0, 1), "0.0");
        assert_eq!(fixed(0.04, 1), "0.0");
        assert_eq!(fixed_f32(1.55, 1, 1), "1.6");
        assert_eq!(fixed_f32(9.96, 1, 2), "10.0");
        assert_eq!(fixed_f32(7.25, 1, 2), "07.3");
        assert_eq!(fixed_f32(28.0, 0, 1), "28");
        assert_eq!(fixed_f32(0.5, 0, 1), "1");
        assert_eq!(round_even(2.5), 2.0);
        assert_eq!(round_digits(1.26, 1), 1.3);
    }
}
