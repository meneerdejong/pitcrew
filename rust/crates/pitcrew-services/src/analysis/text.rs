//! What the analysis gets from .NET, written out so the numbers and texts come out the same: `string.Format`, numbers
//! as `F1`, `0.000` and without a format, LINQ's `Average` and `Sum` over floats, `MathF.Round`, `Math.Max`,
//! `List<T>.Sort` and `StringBuilder.AppendLine`.

use std::cmp::Ordering;

/// `Environment.NewLine`, what `StringBuilder.AppendLine` ends a line with: the reports of the C# app have `\r\n` on
/// Windows and `\n` on Linux, and so do these.
pub const NEW_LINE: &str = if cfg!(windows) { "\r\n" } else { "\n" };

/// A `StringBuilder` for the reports: `AppendLine` with the platform's line end.
#[derive(Debug, Default)]
pub(crate) struct Lines(String);

impl Lines {
    pub fn new() -> Self {
        Lines(String::new())
    }

    /// `AppendLine(text)`.
    pub fn line(&mut self, text: impl AsRef<str>) {
        self.0.push_str(text.as_ref());
        self.0.push_str(NEW_LINE);
    }

    /// `AppendLine()`.
    pub fn blank(&mut self) {
        self.0.push_str(NEW_LINE);
    }

    pub fn into_string(self) -> String {
        self.0
    }
}

// ── string.Format ───────────────────────────────────────────────────────────

/// A value for a `{n}` of a text, as the C# hands it to `string.Format`: a text (a number already written out) or a
/// whole number.
#[derive(Debug, Clone, PartialEq)]
pub enum TextArg {
    Text(String),
    Int(i64),
}

impl From<&str> for TextArg {
    fn from(text: &str) -> Self {
        TextArg::Text(text.to_string())
    }
}
impl From<String> for TextArg {
    fn from(text: String) -> Self {
        TextArg::Text(text)
    }
}
impl From<&String> for TextArg {
    fn from(text: &String) -> Self {
        TextArg::Text(text.clone())
    }
}
impl From<i32> for TextArg {
    fn from(n: i32) -> Self {
        TextArg::Int(i64::from(n))
    }
}
impl From<usize> for TextArg {
    fn from(n: usize) -> Self {
        TextArg::Int(n as i64)
    }
}

/// The arguments of one text: `args!["Spa", 3, fixed(1.5, 1)]`.
macro_rules! args {
    ($($value:expr),* $(,)?) => {
        &[$($crate::analysis::text::TextArg::from($value)),*]
    };
}
pub(crate) use args;

/// `string.Format(template, args)`: `{0}`, `{1,8}` (padded), `{2:F1}` (a format does nothing to a text or a whole
/// number without one, and the analysis hands over nothing else), `{{` and `}}`. `None` where .NET throws a
/// `FormatException`: a `{n}` without a value, a brace that is not closed.
pub fn string_format(template: &str, values: &[TextArg]) -> Option<String> {
    let chars: Vec<char> = template.chars().collect();
    let mut out = String::with_capacity(template.len() + 16);
    let mut i = 0;
    let skip_spaces = |i: &mut usize| {
        while chars.get(*i) == Some(&' ') {
            *i += 1;
        }
    };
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
        let mut index: usize = 0;
        let mut digits = 0;
        while let Some(d) = chars.get(i).and_then(|d| d.to_digit(10)) {
            index = index * 10 + d as usize;
            if index >= 1_000_000 {
                return None;
            }
            digits += 1;
            i += 1;
        }
        if digits == 0 {
            return None;
        }
        skip_spaces(&mut i);
        let mut width: i64 = 0;
        if chars.get(i) == Some(&',') {
            i += 1;
            skip_spaces(&mut i);
            let negative = chars.get(i) == Some(&'-');
            if negative {
                i += 1;
            }
            let mut digits = 0;
            while let Some(d) = chars.get(i).and_then(|d| d.to_digit(10)) {
                width = width * 10 + i64::from(d);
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
            skip_spaces(&mut i);
        }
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
        let text = match values.get(index)? {
            TextArg::Text(s) => s.clone(),
            TextArg::Int(n) => n.to_string(),
        };
        let pad = (width.abs() - text.chars().count() as i64).max(0) as usize;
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

// ── Numbers as text ─────────────────────────────────────────────────────────

// One implementation for both crates, measured on .NET 10: `pitcrew_core::dotnet::number`.
use pitcrew_core::dotnet::number;

/// `$"{value:F<decimals>}"` of a `float`: the exact value of the number rounded at that decimal (an exact half to the
/// even digit), which is what Rust writes too. A value that rounds to zero keeps its minus ("-0.0"), as in .NET.
pub fn fixed(value: f32, decimals: usize) -> String {
    number::fixed(f64::from(value), decimals)
}

/// A `float` in a custom format: `custom_f32(x, 2, 3, 3)` is `$"{x:00.000}"`. .NET first takes the seven digits a
/// float is good for and rounds those, a five going up. A negative value keeps its minus when it rounds to zero
/// ("-0"), and so does a negative zero.
pub use pitcrew_core::dotnet::number::custom_f32;

/// A `double` in a custom format: `custom_f64(x, 1, 0, 2)` is `$"{x:0.##}"` (fifteen digits first).
pub use pitcrew_core::dotnet::number::custom_f64;

/// `$"{value:+0.0;-0.0}"`: a plus for zero and up, a minus below. A negative value that rounds to zero is written
/// by the first half with its minus in front ("-+0.0"): what .NET does.
pub fn signed_one_decimal(value: f32) -> String {
    number::signed_f32(value, 1)
}

/// `$"{value}"` of a `float` (and how `System.Text.Json` writes one): "12", "12.5", "1E-05".
pub fn float_text(value: f32) -> String {
    number::f32_to_string(value)
}
// ── LINQ and Math over floats ───────────────────────────────────────────────

/// `Enumerable.Average` over floats: summed as doubles in order, divided, and brought back to a float. `None` for
/// an empty sequence (the C# throws).
pub(crate) fn average(values: impl IntoIterator<Item = f32>) -> Option<f32> {
    let (mut sum, mut count) = (0f64, 0u64);
    for v in values {
        sum += f64::from(v);
        count += 1;
    }
    (count > 0).then(|| (sum / count as f64) as f32)
}

/// `Enumerable.Sum` over floats: summed as doubles in order and brought back to a float.
pub(crate) fn sum(values: impl IntoIterator<Item = f32>) -> f32 {
    values.into_iter().fold(0f64, |sum, v| sum + f64::from(v)) as f32
}

/// `MathF.Round(x, digits)`: scaled, rounded with a half to the even neighbour, scaled back.
pub(crate) fn round_digits(x: f32, digits: i32) -> f32 {
    if x.abs() < 1e8 {
        let power = 10f32.powi(digits);
        (x * power).round_ties_even() / power
    } else {
        x
    }
}

/// `Math.Max(a, b)` and `MathF.Max`: a NaN wins.
pub(crate) fn max(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else if a > b {
        a
    } else {
        b
    }
}

/// `Math.Min(a, b)` and `MathF.Min`: a NaN wins.
pub(crate) fn min(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else if a < b {
        a
    } else {
        b
    }
}

/// `float.CompareTo`, the order `OrderBy` and `List.Sort` put floats in: a NaN before every number.
pub(crate) fn compare(a: f32, b: f32) -> Ordering {
    a.partial_cmp(&b).unwrap_or_else(|| match (a.is_nan(), b.is_nan()) {
        (true, true) => Ordering::Equal,
        (true, false) => Ordering::Less,
        _ => Ordering::Greater,
    })
}

/// `OrderBy(key).First()` / `FirstOrDefault()`: the first of the items with the smallest key.
pub(crate) fn first_by<T>(items: impl IntoIterator<Item = T>, key: impl Fn(&T) -> f32) -> Option<T> {
    let mut best: Option<(T, f32)> = None;
    for item in items {
        let k = key(&item);
        if best.as_ref().is_none_or(|(_, b)| compare(k, *b) == Ordering::Less) {
            best = Some((item, k));
        }
    }
    best.map(|(item, _)| item)
}

// ── List<T>.Sort(comparison) ────────────────────────────────────────────────

/// `List<T>.Sort(Comparison<T>)`: .NET's introspective sort, which does not keep equal items in their order. Three
/// items are swapped pairwise, up to sixteen go through an insertion sort, more through quicksort with the median of
/// three (and a heapsort when that goes too deep). The same moves here, so equal items end where the C# puts them.
pub(crate) fn dotnet_sort<T: Clone>(keys: &mut [T], compare: &impl Fn(&T, &T) -> Ordering) {
    if keys.len() > 1 {
        let depth = 2 * (usize::BITS - 1 - keys.len().leading_zeros()) as usize + 2;
        intro_sort(keys, depth, compare);
    }
}

fn swap_if_greater<T>(keys: &mut [T], compare: &impl Fn(&T, &T) -> Ordering, i: usize, j: usize) {
    if compare(&keys[i], &keys[j]) == Ordering::Greater {
        keys.swap(i, j);
    }
}

fn intro_sort<T: Clone>(keys: &mut [T], mut depth: usize, compare: &impl Fn(&T, &T) -> Ordering) {
    let mut size = keys.len();
    while size > 1 {
        if size <= 16 {
            match size {
                2 => swap_if_greater(keys, compare, 0, 1),
                3 => {
                    swap_if_greater(keys, compare, 0, 1);
                    swap_if_greater(keys, compare, 0, 2);
                    swap_if_greater(keys, compare, 1, 2);
                }
                _ => insertion_sort(&mut keys[..size], compare),
            }
            return;
        }
        if depth == 0 {
            heap_sort(&mut keys[..size], compare);
            return;
        }
        depth -= 1;
        let p = pick_pivot_and_partition(&mut keys[..size], compare);
        intro_sort(&mut keys[p + 1..size], depth, compare);
        size = p;
    }
}

fn pick_pivot_and_partition<T: Clone>(keys: &mut [T], compare: &impl Fn(&T, &T) -> Ordering) -> usize {
    let hi = keys.len() - 1;
    let middle = hi >> 1;
    swap_if_greater(keys, compare, 0, middle);
    swap_if_greater(keys, compare, 0, hi);
    swap_if_greater(keys, compare, middle, hi);
    let pivot = keys[middle].clone();
    keys.swap(middle, hi - 1);
    let (mut left, mut right) = (0usize, hi - 1);
    while left < right {
        loop {
            left += 1;
            if compare(&keys[left], &pivot) != Ordering::Less {
                break;
            }
        }
        loop {
            right -= 1;
            if compare(&pivot, &keys[right]) != Ordering::Less {
                break;
            }
        }
        if left >= right {
            break;
        }
        keys.swap(left, right);
    }
    if left != hi - 1 {
        keys.swap(left, hi - 1);
    }
    left
}

fn insertion_sort<T: Clone>(keys: &mut [T], compare: &impl Fn(&T, &T) -> Ordering) {
    for i in 0..keys.len() - 1 {
        let t = keys[i + 1].clone();
        let mut j = i as isize;
        while j >= 0 && compare(&t, &keys[j as usize]) == Ordering::Less {
            keys[j as usize + 1] = keys[j as usize].clone();
            j -= 1;
        }
        keys[(j + 1) as usize] = t;
    }
}

fn heap_sort<T: Clone>(keys: &mut [T], compare: &impl Fn(&T, &T) -> Ordering) {
    let n = keys.len();
    for i in (1..=n >> 1).rev() {
        down_heap(keys, i, n, compare);
    }
    for i in (2..=n).rev() {
        keys.swap(0, i - 1);
        down_heap(keys, 1, i - 1, compare);
    }
}

fn down_heap<T: Clone>(keys: &mut [T], mut i: usize, n: usize, compare: &impl Fn(&T, &T) -> Ordering) {
    let d = keys[i - 1].clone();
    while i <= n >> 1 {
        let mut child = 2 * i;
        if child < n && compare(&keys[child - 1], &keys[child]) == Ordering::Less {
            child += 1;
        }
        if compare(&d, &keys[child - 1]) != Ordering::Less {
            break;
        }
        keys[i - 1] = keys[child - 1].clone();
        i = child;
    }
    keys[i - 1] = d;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn string_format_fills_in_like_dotnet() {
        assert_eq!(string_format("{0}: {1} ({0})", args!["a", 3]).as_deref(), Some("a: 3 (a)"));
        assert_eq!(string_format("{{0}} {0,3}|{0,-3}|{1:F1}", args![7, "z"]).as_deref(), Some("{0}   7|7  |z"));
        assert_eq!(string_format("no value {2}", args!["a"]), None);
        assert_eq!(string_format("open {0", args!["a"]), None);
        assert_eq!(string_format("close } alone", args![]), None);
    }

    #[test]
    fn numbers_as_dotnet_writes_them() {
        assert_eq!(fixed(1.25, 1), "1.2");
        assert_eq!(fixed(2.5, 0), "2");
        assert_eq!(fixed(-0.04, 1), "-0.0");
        assert_eq!(fixed(f32::NAN, 1), "NaN");
        assert_eq!(custom_f32(35.1235, 2, 3, 3), "35.124");
        assert_eq!(custom_f32(5.0, 2, 3, 3), "05.000");
        assert_eq!(custom_f32(0.5, 1, 3, 3), "0.500");
        assert_eq!(custom_f32(59.9996, 2, 3, 3), "60.000");
        assert_eq!(custom_f64(12.0, 1, 0, 2), "12");
        assert_eq!(custom_f64(12.345, 1, 0, 2), "12.35");
        assert_eq!(custom_f64(0.5, 1, 0, 0), "1");
        assert_eq!(custom_f64(-0.001, 1, 0, 2), "-0");
        assert_eq!(custom_f64(-1.5, 1, 0, 1), "-1.5");
        assert_eq!(custom_f64(1234.5, 1, 0, 0), "1235");
        assert_eq!(signed_one_decimal(3.25), "+3.3");
        assert_eq!(signed_one_decimal(-4.0), "-4.0");
        assert_eq!(float_text(12.0), "12");
        assert_eq!(float_text(12.5), "12.5");
        assert_eq!(float_text(0.00001), "1E-05");
    }

    #[test]
    fn floats_are_summed_as_doubles() {
        assert_eq!(average([1.0f32, 2.0, 4.0]), Some((7.0f64 / 3.0) as f32));
        assert_eq!(average(std::iter::empty()), None);
        assert_eq!(round_digits(2.345, 2), 2.34);
        assert_eq!(round_digits(0.125, 2), 0.12);
        assert!(max(1.0, f32::NAN).is_nan());
        assert_eq!(compare(f32::NAN, 1.0), Ordering::Less);
        assert_eq!(first_by([(1, 2.0f32), (2, 1.0), (3, 1.0)], |x| x.1).map(|x| x.0), Some(2));
    }

    #[test]
    fn list_sort_moves_equal_items_as_dotnet_does() {
        // Three items: the pairwise swaps put the second of two equal ones first
        let mut three = vec![(1, 'a'), (1, 'b'), (0, 'c')];
        dotnet_sort(&mut three, &|a, b| a.0.cmp(&b.0));
        assert_eq!(three, [(0, 'c'), (1, 'b'), (1, 'a')]);
        // Up to sixteen: an insertion sort, which keeps the order of equal items
        let mut few: Vec<(i32, usize)> = [2, 1, 2, 0, 1, 2, 0].iter().copied().zip(0..).collect();
        dotnet_sort(&mut few, &|a, b| a.0.cmp(&b.0));
        assert_eq!(few, [(0, 3), (0, 6), (1, 1), (1, 4), (2, 0), (2, 2), (2, 5)]);
        // More: sorted, whatever the order of the equal ones
        let mut many: Vec<(i32, usize)> = (0..40).map(|i| ((i * 7) % 5, i as usize)).collect();
        dotnet_sort(&mut many, &|a, b| a.0.cmp(&b.0));
        assert!(many.windows(2).all(|w| w[0].0 <= w[1].0));
    }
}
