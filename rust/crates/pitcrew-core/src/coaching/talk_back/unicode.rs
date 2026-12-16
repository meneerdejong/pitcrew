//! What `TalkBack.Normalize` gets from .NET: `ToLowerInvariant`, `Normalize(NormalizationForm.FormD)` and `FormC`,
//! `CharUnicodeInfo.GetUnicodeCategory` and `char.IsLetterOrDigit`.
//!
//! The tables in `unicode_tables.rs` were read out of .NET 10 itself (testdata/TalkBackGoldenGenerator.cs,
//! `--tables`), so a word comes out of [`normalize`](super::TalkBack::normalize) here as it does there, in every
//! script. The golden file checks every code point (the sections "normalize blocks").

use super::unicode_tables::{COMPOSE, DECOMPOSE, LETTER_OR_DIGIT, LOWER, NONSPACING_MARK, ORDER};

fn in_ranges(ranges: &[(u32, u32)], c: char) -> bool {
    let u = c as u32;
    ranges.binary_search_by(|&(from, to)| if u < from { std::cmp::Ordering::Greater } else if u > to { std::cmp::Ordering::Less } else { std::cmp::Ordering::Equal }).is_ok()
}

/// `char.ToLowerInvariant` (one character becomes one character). The C# sees a character above U+FFFF as two halves;
/// the lower case of those is never a letter of the first 65,536, so they are left as they are.
pub(super) fn to_lower_invariant(c: char) -> char {
    if c.is_ascii() {
        return c.to_ascii_lowercase();
    }
    let u = c as u32;
    match LOWER.binary_search_by_key(&u, |&(from, _)| from) {
        Ok(i) => char::from_u32(LOWER[i].1).unwrap_or(c),
        Err(_) => c,
    }
}

/// `CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark`, for one UTF-16 unit: a character above
/// U+FFFF is two surrogates there, never a mark.
pub(super) fn is_nonspacing_mark(c: char) -> bool {
    (c as u32) <= 0xFFFF && in_ranges(NONSPACING_MARK, c)
}

/// `char.IsLetterOrDigit(c)` for one UTF-16 unit (a character above U+FFFF is two surrogates there: neither).
pub(super) fn is_letter_or_digit(c: char) -> bool {
    if c.is_ascii() {
        return c.is_ascii_alphanumeric();
    }
    (c as u32) <= 0xFFFF && in_ranges(LETTER_OR_DIGIT, c)
}

/// Where a combining mark stands among the marks on one letter (the order of the canonical combining classes); 0 for
/// a character that starts a new group.
fn order(c: char) -> u8 {
    let u = c as u32;
    match ORDER.binary_search_by(|&(from, to, _)| if u < from { std::cmp::Ordering::Greater } else if u > to { std::cmp::Ordering::Less } else { std::cmp::Ordering::Equal }) {
        Ok(i) => ORDER[i].2,
        Err(_) => 0,
    }
}

const S_BASE: u32 = 0xAC00;
const L_BASE: u32 = 0x1100;
const V_BASE: u32 = 0x1161;
const T_BASE: u32 = 0x11A7;
const L_COUNT: u32 = 19;
const V_COUNT: u32 = 21;
const T_COUNT: u32 = 28;
const N_COUNT: u32 = V_COUNT * T_COUNT;
const S_COUNT: u32 = L_COUNT * N_COUNT;

/// `text.Normalize(NormalizationForm.FormD)`: every character in its parts (Korean syllables in their letters), the
/// marks on a letter in their canonical order.
pub(super) fn nfd(text: &str) -> Vec<char> {
    let mut out: Vec<char> = Vec::with_capacity(text.len());
    for c in text.chars() {
        let u = c as u32;
        if u < 0xC0 {
            out.push(c);
        } else if (S_BASE..S_BASE + S_COUNT).contains(&u) {
            let s = u - S_BASE;
            out.push(char::from_u32(L_BASE + s / N_COUNT).unwrap_or(c));
            out.push(char::from_u32(V_BASE + (s % N_COUNT) / T_COUNT).unwrap_or(c));
            if s % T_COUNT != 0 {
                out.push(char::from_u32(T_BASE + s % T_COUNT).unwrap_or(c));
            }
        } else if let Ok(i) = DECOMPOSE.binary_search_by_key(&u, |&(from, _)| from) {
            out.extend(DECOMPOSE[i].1.iter().filter_map(|&p| char::from_u32(p)));
        } else {
            out.push(c);
        }
    }
    // The marks of one letter in their order; marks of the same class keep the order they were written in
    let mut i = 0;
    while i < out.len() {
        if order(out[i]) == 0 {
            i += 1;
            continue;
        }
        let mut j = i;
        while j < out.len() && order(out[j]) != 0 {
            j += 1;
        }
        out[i..j].sort_by_key(|&c| order(c));
        i = j;
    }
    out
}

fn compose(a: char, b: char) -> Option<char> {
    let (a, b) = (a as u32, b as u32);
    // Korean: a leading consonant and a vowel, then that syllable and a trailing consonant
    if (L_BASE..L_BASE + L_COUNT).contains(&a) && (V_BASE..V_BASE + V_COUNT).contains(&b) {
        return char::from_u32(S_BASE + ((a - L_BASE) * V_COUNT + (b - V_BASE)) * T_COUNT);
    }
    if (S_BASE..S_BASE + S_COUNT).contains(&a) && (a - S_BASE) % T_COUNT == 0 && (T_BASE + 1..T_BASE + T_COUNT).contains(&b) {
        return char::from_u32(a + (b - T_BASE));
    }
    match COMPOSE.binary_search_by_key(&(a, b), |&(first, second, _)| (first, second)) {
        Ok(i) => char::from_u32(COMPOSE[i].2),
        Err(_) => None,
    }
}

/// `text.Normalize(NormalizationForm.FormC)` of text that is already in form D: a letter and its marks become one
/// character again where Unicode has one.
pub(super) fn nfc(decomposed: &[char]) -> String {
    let mut out: Vec<char> = Vec::with_capacity(decomposed.len());
    let mut starter: Option<usize> = None;
    // The class of the last character kept after the starter; 256 while there is no starter to join
    let mut last: i32 = 256;
    for &c in decomposed {
        let class = order(c) as i32;
        if let Some(at) = starter {
            if last < class || last == 0 {
                if let Some(joined) = compose(out[at], c) {
                    out[at] = joined;
                    continue;
                }
            }
        }
        if class == 0 {
            starter = Some(out.len());
        }
        last = class;
        out.push(c);
    }
    out.into_iter().collect()
}
