//! The pieces of .NET the coach texts lean on, kept the same so a line reads the same in both apps: `string.Format`
//! with a culture, how numbers print (`F1`, `N0`, `0.#`, no format), and the character classes of `char` and `Regex`.
//!
//! Numbers follow .NET 10: a standard format (`F1`, `N0`) rounds the exact value of the number, a half to the even
//! digit; a custom format (`0.0`, `0.#`) first takes 15 significant digits of a `double` (7 of a `float`) and then
//! rounds those digits, a half upwards. So `0.25.ToString("F1")` is "0.2" and `0.25.ToString("0.0")` is "0.3".

use regex::Regex;
use std::sync::LazyLock;

/// What of a `CultureInfo` the texts use: how a number is written in the language.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Culture {
    /// The language the culture was made for ("nl").
    pub name: &'static str,
    pub decimal: &'static str,
    pub group: &'static str,
}

impl Culture {
    /// `CultureInfo.GetCultureInfo(lang)` for the app's eleven languages (the data .NET takes from ICU). A regional
    /// name ("es-ar") gets its base language's numbers; a language the app does not have gets English numbers.
    pub fn of(lang: &str) -> Culture {
        let lower = lang.to_ascii_lowercase();
        let base = lower.split('-').next().unwrap_or("");
        let (name, decimal, group) = match base {
            "nl" => ("nl", ",", "."),
            "de" => ("de", ",", "."),
            "fr" => ("fr", ",", "\u{202F}"),
            "es" => ("es", ",", "."),
            "it" => ("it", ",", "."),
            "pl" => ("pl", ",", "\u{A0}"),
            "ko" => ("ko", ".", ","),
            "ru" => ("ru", ",", "\u{A0}"),
            "pt" => ("pt", ",", "."),
            "ja" => ("ja", ".", ","),
            _ => ("en", ".", ","),
        };
        Culture { name, decimal, group }
    }
}

/// One value handed to [`format`] (`string.Format` takes `object`s; these are the kinds the texts get).
#[derive(Debug, Clone, PartialEq)]
pub enum FmtArg {
    Str(String),
    Int(i64),
    F32(f32),
    F64(f64),
    /// `null`: nothing is written for it.
    Null,
}

impl From<&str> for FmtArg {
    fn from(v: &str) -> Self {
        FmtArg::Str(v.to_owned())
    }
}
impl From<String> for FmtArg {
    fn from(v: String) -> Self {
        FmtArg::Str(v)
    }
}
impl From<&String> for FmtArg {
    fn from(v: &String) -> Self {
        FmtArg::Str(v.clone())
    }
}
impl From<i32> for FmtArg {
    fn from(v: i32) -> Self {
        FmtArg::Int(i64::from(v))
    }
}
impl From<i64> for FmtArg {
    fn from(v: i64) -> Self {
        FmtArg::Int(v)
    }
}
impl From<usize> for FmtArg {
    fn from(v: usize) -> Self {
        FmtArg::Int(v as i64)
    }
}
impl From<f32> for FmtArg {
    fn from(v: f32) -> Self {
        FmtArg::F32(v)
    }
}
impl From<f64> for FmtArg {
    fn from(v: f64) -> Self {
        FmtArg::F64(v)
    }
}

/// The `FormatException` of `string.Format` and `ToString(format)`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct FormatError;

/// `string.Format(culture, template, args)`: `{0}`, `{1,8}`, `{2:F1}`, with `{{` and `}}` for the braces themselves.
pub fn format(culture: Culture, template: &str, args: &[FmtArg]) -> Result<String, FormatError> {
    let chars: Vec<char> = template.chars().collect();
    let mut out = String::with_capacity(template.len() + 16);
    let mut i = 0;
    while i < chars.len() {
        let c = chars[i];
        i += 1;
        if c == '}' {
            if i < chars.len() && chars[i] == '}' {
                i += 1;
                out.push('}');
                continue;
            }
            return Err(FormatError);
        }
        if c != '{' {
            out.push(c);
            continue;
        }
        if i < chars.len() && chars[i] == '{' {
            i += 1;
            out.push('{');
            continue;
        }
        // The index
        if i >= chars.len() || !chars[i].is_ascii_digit() {
            return Err(FormatError);
        }
        let mut index: usize = 0;
        while i < chars.len() && chars[i].is_ascii_digit() {
            index = index * 10 + (chars[i] as usize - '0' as usize);
            if index >= 1_000_000 {
                return Err(FormatError);
            }
            i += 1;
        }
        while i < chars.len() && chars[i] == ' ' {
            i += 1;
        }
        // The width
        let mut width: usize = 0;
        let mut left = false;
        if i < chars.len() && chars[i] == ',' {
            i += 1;
            while i < chars.len() && chars[i] == ' ' {
                i += 1;
            }
            if i < chars.len() && chars[i] == '-' {
                left = true;
                i += 1;
            }
            if i >= chars.len() || !chars[i].is_ascii_digit() {
                return Err(FormatError);
            }
            while i < chars.len() && chars[i].is_ascii_digit() {
                width = width * 10 + (chars[i] as usize - '0' as usize);
                if width >= 1_000_000 {
                    return Err(FormatError);
                }
                i += 1;
            }
            while i < chars.len() && chars[i] == ' ' {
                i += 1;
            }
        }
        // The format
        let mut spec = String::new();
        if i < chars.len() && chars[i] == ':' {
            i += 1;
            loop {
                if i >= chars.len() {
                    return Err(FormatError);
                }
                let f = chars[i];
                if f == '}' {
                    break;
                }
                if f == '{' {
                    return Err(FormatError);
                }
                spec.push(f);
                i += 1;
            }
        }
        if i >= chars.len() || chars[i] != '}' {
            return Err(FormatError);
        }
        i += 1;
        if index >= args.len() {
            return Err(FormatError);
        }
        let text = arg_text(culture, &args[index], &spec)?;
        let length = text.encode_utf16().count();
        if !left && width > length {
            out.extend(std::iter::repeat_n(' ', width - length));
        }
        out.push_str(&text);
        if left && width > length {
            out.extend(std::iter::repeat_n(' ', width - length));
        }
    }
    Ok(out)
}

fn arg_text(culture: Culture, arg: &FmtArg, spec: &str) -> Result<String, FormatError> {
    match arg {
        FmtArg::Str(s) => Ok(s.clone()),
        FmtArg::Null => Ok(String::new()),
        FmtArg::Int(v) => int_to_string(*v, spec, culture),
        FmtArg::F32(v) => f32_to_string(*v, spec, culture),
        FmtArg::F64(v) => f64_to_string(*v, spec, culture),
    }
}

/// `value.ToString(format, culture)` of an `int` or a `long`.
pub fn int_to_string(value: i64, spec: &str, culture: Culture) -> Result<String, FormatError> {
    if spec.is_empty() {
        return Ok(value.to_string());
    }
    let digits = Digits::of_int(value);
    match standard(spec) {
        Some(('G' | 'R', None)) => Ok(value.to_string()),
        Some(('D', precision)) => {
            let text = value.unsigned_abs().to_string();
            let wanted = precision.unwrap_or(0);
            let zeros = "0".repeat(wanted.saturating_sub(text.len()));
            Ok(format!("{}{zeros}{text}", if value < 0 { "-" } else { "" }))
        }
        Some(('F', precision)) => {
            let decimals = precision.unwrap_or(2);
            Ok(fixed_text(value < 0, &value.unsigned_abs().to_string(), &"0".repeat(decimals), false, culture))
        }
        Some(('N', precision)) => {
            let decimals = precision.unwrap_or(2);
            Ok(fixed_text(value < 0, &value.unsigned_abs().to_string(), &"0".repeat(decimals), true, culture))
        }
        Some(_) => Err(FormatError),
        None => Ok(custom(digits, false, spec, culture)),
    }
}

/// `value.ToString(format, culture)` of a `double`.
pub fn f64_to_string(value: f64, spec: &str, culture: Culture) -> Result<String, FormatError> {
    float_to_string(value, spec, culture, |v| format!("{v:e}"), |v, d| format!("{v:.d$}"), |v| format!("{v:.14e}"), 17)
}

/// `value.ToString(format, culture)` of a `float`.
pub fn f32_to_string(value: f32, spec: &str, culture: Culture) -> Result<String, FormatError> {
    float_to_string(value, spec, culture, |v| format!("{v:e}"), |v, d| format!("{v:.d$}"), |v| format!("{v:.6e}"), 9)
}

trait Float: Copy {
    fn nan(self) -> bool;
    fn infinite(self) -> bool;
    fn negative(self) -> bool;
    /// The exact decimal value (a float has at most 1074 decimals).
    fn exact(self) -> String;
}
impl Float for f64 {
    fn nan(self) -> bool {
        self.is_nan()
    }
    fn infinite(self) -> bool {
        self.is_infinite()
    }
    fn negative(self) -> bool {
        self.is_sign_negative()
    }
    fn exact(self) -> String {
        format!("{self:.1100}")
    }
}
impl Float for f32 {
    fn nan(self) -> bool {
        self.is_nan()
    }
    fn infinite(self) -> bool {
        self.is_infinite()
    }
    fn negative(self) -> bool {
        self.is_sign_negative()
    }
    fn exact(self) -> String {
        format!("{self:.160}")
    }
}

fn float_to_string<T: Float>(
    value: T,
    spec: &str,
    culture: Culture,
    shortest_e: impl Fn(T) -> String,
    fixed: impl Fn(T, usize) -> String,
    custom_e: impl Fn(T) -> String,
    plain_digits: i32,
) -> Result<String, FormatError> {
    let kind = if spec.is_empty() { Some(('G', None)) } else { standard(spec) };
    if let Some((letter, _)) = kind {
        if !matches!(letter, 'G' | 'R' | 'F' | 'N') {
            return Err(FormatError);
        }
    }
    if value.nan() {
        // The NaN symbol of the culture: only Russian has a word of its own
        return Ok(if culture.name == "ru" { "не\u{A0}число" } else { "NaN" }.to_owned());
    }
    if value.infinite() {
        return Ok(if value.negative() { "-\u{221E}" } else { "\u{221E}" }.to_owned());
    }
    match kind {
        Some(('F', precision)) | Some(('N', precision)) => {
            let text = fixed(value, precision.unwrap_or(2));
            let (negative, text) = match text.strip_prefix('-') {
                Some(rest) => (true, rest),
                None => (false, text.as_str()),
            };
            let (whole, fraction) = text.split_once('.').unwrap_or((text, ""));
            Ok(fixed_text(negative, whole, fraction, matches!(kind, Some(('N', _))), culture))
        }
        Some(_) => {
            let text = round_trip(value, &shortest(&shortest_e(value), plain_digits));
            Ok(text.replace('.', culture.decimal))
        }
        None => Ok(custom(Digits::of_scientific(&custom_e(value)), true, spec, culture)),
    }
}

/// A standard format ("F1", "N", "d3"): its letter in upper case and its precision. `None`: a custom format.
fn standard(spec: &str) -> Option<(char, Option<usize>)> {
    let mut chars = spec.chars();
    let letter = chars.next()?;
    if !letter.is_ascii_alphabetic() {
        return None;
    }
    let rest = chars.as_str();
    if rest.is_empty() {
        return Some((letter.to_ascii_uppercase(), None));
    }
    if rest.len() > 9 || !rest.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    Some((letter.to_ascii_uppercase(), rest.parse().ok()))
}

/// Whole digits and decimals as "F" and "N" write them.
fn fixed_text(negative: bool, whole: &str, fraction: &str, grouped: bool, culture: Culture) -> String {
    let mut out = String::new();
    if negative {
        out.push('-');
    }
    if grouped {
        let n = whole.len();
        for (i, c) in whole.chars().enumerate() {
            if i > 0 && (n - i) % 3 == 0 {
                out.push_str(culture.group);
            }
            out.push(c);
        }
    } else {
        out.push_str(whole);
    }
    if !fraction.is_empty() {
        out.push_str(culture.decimal);
        out.push_str(fraction);
    }
    out
}

/// The shortest digits that read back as the same number, laid out as .NET lays out a number without a format
/// (`pitcrew_core::dotnet::number`, the one copy of the rule): plain digits, `1E-05` below 0.0001, and `1E+17` once
/// there are more digits before the point than `plain_digits` (17 for a double, 9 for a float).
fn shortest(scientific: &str, plain_digits: i32) -> String {
    pitcrew_core::dotnet::number::layout_shortest(scientific, plain_digits).unwrap_or_else(|| scientific.to_owned())
}
/// A number that lies exactly halfway between two shortest forms goes to the even last digit in .NET, where Rust's
/// own digits go up.
fn round_trip<T: Float>(value: T, text: &str) -> String {
    if text.contains('E') || !text.contains('.') {
        return text.to_owned();
    }
    let last = text.as_bytes()[text.len() - 1];
    if !last.is_ascii_digit() || last == b'0' || (last - b'0') % 2 == 0 {
        return text.to_owned();
    }
    let exact = value.exact();
    let exact = exact.trim_end_matches('0');
    let lower = format!("{}{}", &text[..text.len() - 1], (last - 1) as char);
    if exact.len() == lower.len() + 1 && exact.starts_with(&lower) && exact.ends_with('5') {
        lower
    } else {
        text.to_owned()
    }
}

/// .NET's number buffer: the value is 0.d1d2d3... x 10^scale. No digits: zero.
#[derive(Debug, Clone)]
struct Digits {
    negative: bool,
    digits: Vec<u8>,
    scale: i32,
}

impl Digits {
    fn of_int(value: i64) -> Digits {
        if value == 0 {
            return Digits { negative: false, digits: Vec::new(), scale: 0 };
        }
        let text = value.unsigned_abs().to_string();
        let scale = text.len() as i32;
        let mut digits: Vec<u8> = text.bytes().map(|b| b - b'0').collect();
        while digits.last() == Some(&0) {
            digits.pop();
        }
        Digits { negative: value < 0, digits, scale }
    }

    /// From Rust's "-1.2345e-3".
    fn of_scientific(text: &str) -> Digits {
        let (mantissa, exponent) = text.split_once('e').unwrap_or((text, "0"));
        let negative = mantissa.starts_with('-');
        let mut digits: Vec<u8> = mantissa.bytes().filter(u8::is_ascii_digit).map(|b| b - b'0').collect();
        while digits.last() == Some(&0) {
            digits.pop();
        }
        if digits.is_empty() {
            return Digits { negative, digits, scale: 0 };
        }
        Digits { negative, digits, scale: exponent.parse::<i32>().unwrap_or(0) + 1 }
    }

    /// `Number.RoundNumber` for a custom format: keep `pos` digits, a next digit of five or more rounds up.
    fn round(&mut self, pos: i32, floating: bool) {
        let mut i: usize = 0;
        while (i as i32) < pos && i < self.digits.len() {
            i += 1;
        }
        if i as i32 == pos && i < self.digits.len() && self.digits[i] >= 5 {
            while i > 0 && self.digits[i - 1] == 9 {
                i -= 1;
            }
            if i > 0 {
                self.digits[i - 1] += 1;
            } else {
                self.scale += 1;
                if self.digits.is_empty() {
                    self.digits.push(1);
                } else {
                    self.digits[0] = 1;
                }
                i = 1;
            }
        } else {
            while i > 0 && self.digits[i - 1] == 0 {
                i -= 1;
            }
        }
        if i == 0 {
            if !floating {
                self.negative = false;
            }
            self.scale = 0;
        }
        self.digits.truncate(i);
    }
}

/// `Number.FindSection`: where the section for positive (0), negative (1) or zero (2) starts in a custom format.
fn find_section(format: &[char], mut section: i32) -> usize {
    if section == 0 {
        return 0;
    }
    let mut src = 0;
    loop {
        if src >= format.len() {
            return 0;
        }
        let ch = format[src];
        src += 1;
        match ch {
            '\'' | '"' => {
                while src < format.len() {
                    let c = format[src];
                    src += 1;
                    if c == ch {
                        break;
                    }
                }
            }
            '\\' => {
                if src < format.len() {
                    src += 1;
                }
            }
            ';' => {
                section -= 1;
                if section != 0 {
                    continue;
                }
                if src < format.len() && format[src] != ';' {
                    return src;
                }
                return 0;
            }
            _ => {}
        }
    }
}

/// `Number.NumberToStringFormat`: a custom format ("0.0", "0.#", "#,0", "00.0") over the digits of a number. Not
/// taken over: the exponent ("0.0E+0"), which is written as the letters it is made of.
fn custom(mut number: Digits, floating: bool, spec: &str, culture: Culture) -> String {
    let format: Vec<char> = spec.chars().collect();
    let mut section = find_section(&format, if number.digits.is_empty() { 2 } else if number.negative { 1 } else { 0 });
    let (mut digit_count, mut decimal_pos, mut first_digit, mut last_digit, mut thousand_seps);
    loop {
        digit_count = 0i32;
        decimal_pos = -1i32;
        first_digit = i32::MAX;
        last_digit = 0i32;
        let mut thousand_pos = -1i32;
        let mut thousand_count = 0i32;
        thousand_seps = false;
        let mut scale_adjust = 0i32;
        let mut src = section;
        while src < format.len() && format[src] != ';' {
            let ch = format[src];
            src += 1;
            match ch {
                '#' => digit_count += 1,
                '0' => {
                    if first_digit == i32::MAX {
                        first_digit = digit_count;
                    }
                    digit_count += 1;
                    last_digit = digit_count;
                }
                '.' => {
                    if decimal_pos < 0 {
                        decimal_pos = digit_count;
                    }
                }
                ',' => {
                    if digit_count > 0 && decimal_pos < 0 {
                        if thousand_pos >= 0 {
                            if thousand_pos == digit_count {
                                thousand_count += 1;
                                continue;
                            }
                            thousand_seps = true;
                        }
                        thousand_pos = digit_count;
                        thousand_count = 1;
                    }
                }
                '%' => scale_adjust += 2,
                '\u{2030}' => scale_adjust += 3,
                '\'' | '"' => {
                    while src < format.len() {
                        let c = format[src];
                        src += 1;
                        if c == ch {
                            break;
                        }
                    }
                }
                '\\' => {
                    if src < format.len() {
                        src += 1;
                    }
                }
                _ => {}
            }
        }
        if decimal_pos < 0 {
            decimal_pos = digit_count;
        }
        if thousand_pos >= 0 {
            if thousand_pos == decimal_pos {
                scale_adjust -= thousand_count * 3;
            } else {
                thousand_seps = true;
            }
        }
        if !number.digits.is_empty() {
            number.scale += scale_adjust;
            let pos = number.scale + digit_count - decimal_pos;
            number.round(pos, floating);
            if number.digits.is_empty() {
                let zero = find_section(&format, 2);
                if zero != section {
                    section = zero;
                    continue;
                }
            }
        } else {
            if !floating {
                number.negative = false;
            }
            number.scale = 0;
        }
        break;
    }

    let first_digit = if first_digit < decimal_pos { decimal_pos - first_digit } else { 0 };
    let last_digit = if last_digit > decimal_pos { decimal_pos - last_digit } else { 0 };
    let mut dig_pos = number.scale.max(decimal_pos);
    let mut adjust = number.scale - decimal_pos;

    let mut separators: Vec<i32> = Vec::new();
    if thousand_seps {
        let group_size = 3;
        let mut total = group_size;
        let num_digits = dig_pos + adjust.min(0);
        let num_total = first_digit.max(num_digits);
        while num_total > total && separators.len() < 512 {
            separators.push(total);
            total += group_size;
        }
    }

    let mut out = String::new();
    let mut cur = 0usize;
    let mut decimal_written = false;
    let sign_first = number.negative && section == 0 && number.scale != 0;
    let mut src = section;
    let digit = |out: &mut String, dig_pos: i32, c: char, separators: &mut Vec<i32>| {
        out.push(c);
        if thousand_seps && dig_pos > 1 && separators.last().is_some_and(|last| dig_pos == last + 1) {
            out.push_str(culture.group);
            separators.pop();
        }
    };
    while src < format.len() && format[src] != ';' {
        let ch = format[src];
        src += 1;
        if adjust > 0 && matches!(ch, '#' | '0' | '.') {
            while adjust > 0 {
                let c = if cur < number.digits.len() {
                    cur += 1;
                    (b'0' + number.digits[cur - 1]) as char
                } else {
                    '0'
                };
                digit(&mut out, dig_pos, c, &mut separators);
                dig_pos -= 1;
                adjust -= 1;
            }
        }
        match ch {
            '#' | '0' => {
                let c = if adjust < 0 {
                    adjust += 1;
                    if dig_pos <= first_digit {
                        Some('0')
                    } else {
                        None
                    }
                } else if cur < number.digits.len() {
                    cur += 1;
                    Some((b'0' + number.digits[cur - 1]) as char)
                } else if dig_pos > last_digit {
                    Some('0')
                } else {
                    None
                };
                if let Some(c) = c {
                    digit(&mut out, dig_pos, c, &mut separators);
                }
                dig_pos -= 1;
            }
            '.' => {
                if dig_pos != 0 || decimal_written {
                    continue;
                }
                if last_digit < 0 || (decimal_pos < digit_count && cur < number.digits.len()) {
                    out.push_str(culture.decimal);
                    decimal_written = true;
                }
            }
            '\u{2030}' => out.push('\u{2030}'),
            '%' => out.push('%'),
            ',' => {}
            '\'' | '"' => {
                while src < format.len() && format[src] != ch {
                    out.push(format[src]);
                    src += 1;
                }
                if src < format.len() {
                    src += 1;
                }
            }
            '\\' => {
                if src < format.len() {
                    out.push(format[src]);
                    src += 1;
                }
            }
            other => out.push(other),
        }
    }
    if sign_first || (number.negative && section == 0 && number.scale == 0 && !out.is_empty()) {
        out.insert(0, '-');
    }
    out
}

/// `double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, ...)`: white space around it, a sign,
/// digits with a decimal point, an exponent; "NaN" and "Infinity" by name.
pub fn parse_double(text: &str) -> Option<f64> {
    let t = text.trim_matches(|c: char| matches!(c, '\u{9}'..='\u{D}' | ' '));
    if is_plain_number(t.as_bytes()) {
        return t.parse::<f64>().ok();
    }
    match t.to_ascii_lowercase().as_str() {
        "nan" => Some(f64::NAN),
        "infinity" | "+infinity" | "\u{221E}" => Some(f64::INFINITY),
        "-infinity" | "-\u{221E}" => Some(f64::NEG_INFINITY),
        _ => None,
    }
}

/// `[-+]?(digits[.digits] | .digits)([eE][-+]?digits)?`, the whole text.
fn is_plain_number(t: &[u8]) -> bool {
    let mut i = 0;
    if i < t.len() && (t[i] == b'-' || t[i] == b'+') {
        i += 1;
    }
    let whole = t[i..].iter().take_while(|b| b.is_ascii_digit()).count();
    i += whole;
    let mut fraction = 0;
    if i < t.len() && t[i] == b'.' {
        fraction = t[i + 1..].iter().take_while(|b| b.is_ascii_digit()).count();
        i += 1 + fraction;
    }
    if whole == 0 && fraction == 0 {
        return false;
    }
    if i < t.len() && (t[i] == b'e' || t[i] == b'E') {
        i += 1;
        if i < t.len() && (t[i] == b'-' || t[i] == b'+') {
            i += 1;
        }
        let exponent = t[i..].iter().take_while(|b| b.is_ascii_digit()).count();
        if exponent == 0 {
            return false;
        }
        i += exponent;
    }
    i == t.len()
}

// ── characters ──

fn class_match(regex: &Regex, c: char) -> bool {
    // .NET looks at one UTF-16 unit at a time: half of a pair is never in a class
    if c as u32 > 0xFFFF {
        return false;
    }
    let mut buffer = [0u8; 4];
    regex.is_match(c.encode_utf8(&mut buffer))
}

/// `char.IsLetter`, and `\p{L}` in a pattern.
pub fn is_letter(c: char) -> bool {
    static LETTER: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\p{L}$").expect("letter class"));
    if c.is_ascii() {
        return c.is_ascii_alphabetic();
    }
    class_match(&LETTER, c)
}

/// `char.IsUpper`.
pub fn is_upper(c: char) -> bool {
    static UPPER: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\p{Lu}$").expect("upper class"));
    if c.is_ascii() {
        return c.is_ascii_uppercase();
    }
    class_match(&UPPER, c)
}

/// `\p{Ll}` in a pattern.
pub fn is_lower(c: char) -> bool {
    static LOWER: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\p{Ll}$").expect("lower class"));
    if c.is_ascii() {
        return c.is_ascii_lowercase();
    }
    class_match(&LOWER, c)
}

/// `\d` in a pattern, and `char.IsDigit`: the decimal digits of any script.
pub fn is_digit(c: char) -> bool {
    static DIGIT: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\p{Nd}$").expect("digit class"));
    if c.is_ascii() {
        return c.is_ascii_digit();
    }
    class_match(&DIGIT, c)
}

/// `\w` as `\b` sees it in a .NET pattern: letters, marks, digits, connectors and the two joiners.
pub fn is_word(c: char) -> bool {
    static WORD: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^[\p{L}\p{Mn}\p{Nd}\p{Pc}]$").expect("word class"));
    if c.is_ascii() {
        return c.is_ascii_alphanumeric() || c == '_';
    }
    matches!(c, '\u{200C}' | '\u{200D}') || class_match(&WORD, c)
}

/// `\s` in a pattern.
pub fn is_space(c: char) -> bool {
    c.is_whitespace()
}

/// `char.IsWhiteSpace`.
pub fn is_white_space(c: char) -> bool {
    c.is_whitespace() || matches!(c, '\u{1C}'..='\u{1F}')
}

/// `string.IsNullOrWhiteSpace`.
pub fn is_blank(text: &str) -> bool {
    text.chars().all(is_white_space)
}

/// `char.ToUpperInvariant`: one character becomes one character (a "ß" stays as it is).
pub fn to_upper_invariant(c: char) -> char {
    if c as u32 > 0xFFFF {
        return c;
    }
    let mut upper = c.to_uppercase();
    match (upper.next(), upper.next()) {
        (Some(u), None) if u as u32 <= 0xFFFF => u,
        _ => c,
    }
}

/// `string.ToLowerInvariant`: character by character.
pub fn to_lower_invariant(text: &str) -> String {
    text.chars()
        .map(|c| {
            if c as u32 > 0xFFFF {
                return c;
            }
            let mut lower = c.to_lowercase();
            match (lower.next(), lower.next()) {
                (Some(l), None) => l,
                _ => c,
            }
        })
        .collect()
}

/// The length of a `string`: UTF-16 units.
pub fn utf16_len(text: &str) -> usize {
    text.encode_utf16().count()
}

/// `Environment.NewLine`.
#[cfg(windows)]
pub const NEW_LINE: &str = "\r\n";
#[cfg(not(windows))]
pub const NEW_LINE: &str = "\n";

/// `MathF.Max`: a NaN on either side gives NaN.
pub fn maxf(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else if a > b {
        a
    } else {
        b
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn en() -> Culture {
        Culture::of("en")
    }

    #[test]
    fn a_template_is_filled_as_string_format_does() {
        let args = [FmtArg::from("Spa"), FmtArg::from(7), FmtArg::from(2.5f64)];
        assert_eq!(format(en(), "{0}: lap {1}, {2:F1} s", &args).unwrap(), "Spa: lap 7, 2.5 s");
        assert_eq!(format(Culture::of("nl"), "{2:0.00} {{x}}", &args).unwrap(), "2,50 {x}");
        assert_eq!(format(en(), "[{1,4}] [{1,-4}]", &args).unwrap(), "[   7] [7   ]");
        assert!(format(en(), "{3}", &args).is_err());
        assert!(format(en(), "{0", &args).is_err());
        assert!(format(en(), "a } b", &args).is_err());
        assert!(format(en(), "{x}", &args).is_err());
        assert_eq!(format(en(), "{0:F1}", &[FmtArg::Null]).unwrap(), "");
    }

    #[test]
    fn a_standard_format_rounds_the_exact_value_and_a_custom_one_its_digits() {
        assert_eq!(f64_to_string(0.25, "F1", en()).unwrap(), "0.2");
        assert_eq!(f64_to_string(0.25, "0.0", en()).unwrap(), "0.3");
        assert_eq!(f32_to_string(0.35, "0.#", en()).unwrap(), "0.4");
        assert_eq!(f32_to_string(2.0, "0.#", en()).unwrap(), "2");
        assert_eq!(f32_to_string(7.5, "00.0", en()).unwrap(), "07.5");
        assert_eq!(f64_to_string(1234567.891, "N0", Culture::of("de")).unwrap(), "1.234.568");
        assert_eq!(f64_to_string(1234.5, "#,0.0", en()).unwrap(), "1,234.5");
        assert_eq!(f64_to_string(0.1 + 0.2, "", Culture::of("nl")).unwrap(), "0,30000000000000004");
        assert_eq!(f32_to_string(1.0e-5, "", en()).unwrap(), "1E-05");
        assert_eq!(int_to_string(42, "000", en()).unwrap(), "042");
        assert_eq!(int_to_string(-42, "D4", en()).unwrap(), "-0042");
        assert!(f64_to_string(1.0, "D2", en()).is_err());
    }

    /// The whole measurement of the core crate (`pitcrew-core/src/dotnet/testdata/numbers.tsv`, printed by .NET 10)
    /// through this module's port of .NET's number formatting: every value with no format, "R", "G", the custom
    /// formats and "F"/"N".
    #[test]
    fn every_measured_number_prints_as_dotnet_printed_it() {
        let measured = include_str!("../../../pitcrew-core/src/dotnet/testdata/numbers.tsv");
        let mut checked = 0;
        for line in measured.lines().filter(|l| !l.starts_with('#') && !l.is_empty()) {
            let parts: Vec<&str> = line.split('\t').collect();
            let (kind, ty, bits, spec, text) = (parts[0], parts[1], parts[2], parts[3], parts[4]);
            if kind == "json" {
                continue;
            }
            let spec = if spec == "interpolated" { "" } else { spec };
            let ours = if ty == "f32" {
                f32_to_string(f32::from_bits(u32::from_str_radix(bits, 16).unwrap()), spec, en())
            } else {
                f64_to_string(f64::from_bits(u64::from_str_radix(bits, 16).unwrap()), spec, en())
            };
            assert_eq!(ours.as_deref(), Ok(text), "{ty} {bits} '{spec}'");
            checked += 1;
        }
        assert!(checked > 2400, "{checked}");
    }

    #[test]
    fn characters_are_classed_as_dotnet_classes_them() {
        assert!(is_letter('é') && is_letter('к') && is_letter('周') && !is_letter('1'));
        assert!(is_word('_') && is_word('7') && !is_word('-'));
        assert_eq!(to_upper_invariant('ß'), 'ß');
        assert_eq!(to_upper_invariant('ж'), 'Ж');
        assert_eq!(to_lower_invariant("ОКРУГ Łódź"), "округ łódź");
        assert_eq!(parse_double(" 1.5 "), Some(1.5));
        assert_eq!(parse_double("1,5"), None);
    }
}
