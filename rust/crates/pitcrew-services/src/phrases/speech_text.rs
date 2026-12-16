//! Port of `SpeechText.cs`: text as a voice should read it. Supertonic reads whole numbers well in every language,
//! but a decimal number in French, Spanish, Italian or Polish came out as anything ("4,5 litres": "4 suivent à 5"),
//! and "0,3s" as "0,3 is". Piper voices read with espeak-ng, which knows its numbers, and get the text as it is,
//! but for a lap time, a ratio and (in Dutch) the English racing words.
//!
//! The C# patterns look behind and ahead of a match, which the `regex` crate does not do: each pattern is a small
//! function here that matches at one place, and [`replace`] walks the text as `Regex.Replace` does.

use super::dotnet::{is_digit, is_lower, is_space, is_word};

/// The word between the whole and the decimals.
fn decimal_word(lang: &str) -> Option<&'static str> {
    Some(match lang.to_ascii_lowercase().as_str() {
        "en" => "point",
        "nl" => "komma",
        "de" => "Komma",
        "fr" => "virgule",
        "es" => "coma",
        "it" => "virgola",
        "pl" => "przecinek",
        "pt" => "vírgula",
        "ko" => "점",
        "sv" => "komma",
        "da" => "komma",
        "ru" => "запятая",
        "ja" => "点",
        _ => return None,
    })
}

/// Seconds after a number: (one, more). Polish and Russian have a third form, see [`seconds`].
fn second_words(lang: &str) -> Option<(&'static str, &'static str)> {
    Some(match lang.to_ascii_lowercase().as_str() {
        "en" => ("second", "seconds"),
        "nl" => ("seconde", "seconden"),
        "de" => ("Sekunde", "Sekunden"),
        "fr" => ("seconde", "secondes"),
        "es" => ("segundo", "segundos"),
        "it" => ("secondo", "secondi"),
        "pl" => ("sekunda", "sekundy"),
        "pt" => ("segundo", "segundos"),
        "ko" => ("초", "초"),
        "ru" => ("секунда", "секунды"),
        "ja" => ("秒", "秒"),
        _ => return None,
    })
}

fn minute_words(lang: &str) -> Option<(&'static str, &'static str)> {
    Some(match lang.to_ascii_lowercase().as_str() {
        "en" => ("minute", "minutes"),
        "nl" => ("minuut", "minuten"),
        "de" => ("Minute", "Minuten"),
        "fr" => ("minute", "minutes"),
        "es" => ("minuto", "minutos"),
        "it" => ("minuto", "minuti"),
        "pl" => ("minuta", "minuty"),
        "pt" => ("minuto", "minutos"),
        "ko" => ("분", "분"),
        "ru" => ("минута", "минуты"),
        "ja" => ("分", "分"),
        _ => return None,
    })
}

/// "2.88 to 1": the word for a ratio.
fn ratio_word(lang: &str) -> Option<&'static str> {
    Some(match lang.to_ascii_lowercase().as_str() {
        "en" => "to",
        "nl" => "op",
        "de" => "zu",
        "fr" => "pour",
        "es" => "a",
        "it" => "a",
        "pl" => "do",
        "pt" => "para",
        "ru" => "к",
        "ko" => "대",
        "ja" => "対",
        _ => return None,
    })
}

/// Languages that write a decimal point ("1.5"); the others write a comma ("1,5").
fn point_language(lang: &str) -> bool {
    matches!(lang.to_ascii_lowercase().as_str(), "en" | "ko" | "ja")
}

/// `Regex.Replace`: at every place, left to right, what `matcher` finds there (where the match ends and what comes
/// in its place); a match is not looked into again.
fn replace(chars: &[char], matcher: impl Fn(&[char], usize) -> Option<(usize, String)>) -> Vec<char> {
    let mut out = Vec::with_capacity(chars.len() + 8);
    let mut i = 0;
    while i < chars.len() {
        match matcher(chars, i) {
            Some((end, text)) if end > i => {
                out.extend(text.chars());
                i = end;
            }
            _ => {
                out.push(chars[i]);
                i += 1;
            }
        }
    }
    out
}

fn digits_from(chars: &[char], from: usize) -> usize {
    chars[from.min(chars.len())..].iter().take_while(|&&c| is_digit(c)).count()
}

fn at(chars: &[char], i: usize) -> Option<char> {
    chars.get(i).copied()
}

fn text(chars: &[char], from: usize, to: usize) -> String {
    chars[from..to].iter().collect()
}

fn before_is(chars: &[char], i: usize, class: impl Fn(char) -> bool) -> bool {
    i > 0 && class(chars[i - 1])
}

/// The groups of a lap time: minutes `a..b`, seconds `b+1..b+3`, decimals `b+4..end`.
struct LapTimeMatch {
    minutes_end: usize,
    end: usize,
}

/// `(?<![\d:])(\d{1,2}):(\d{2})[.,](\d{1,3})(?!\d)`, with only a comma when `comma_only`.
fn lap_time(chars: &[char], i: usize, comma_only: bool) -> Option<LapTimeMatch> {
    if before_is(chars, i, |c| is_digit(c) || c == ':') {
        return None;
    }
    let minutes = digits_from(chars, i);
    if !(1..=2).contains(&minutes) || at(chars, i + minutes) != Some(':') {
        return None;
    }
    let seconds_at = i + minutes + 1;
    if digits_from(chars, seconds_at) < 2 {
        return None;
    }
    let mark = at(chars, seconds_at + 2)?;
    if !(mark == ',' || (mark == '.' && !comma_only)) {
        return None;
    }
    let decimals = digits_from(chars, seconds_at + 3);
    if !(1..=3).contains(&decimals) {
        return None;
    }
    Some(LapTimeMatch { minutes_end: i + minutes, end: seconds_at + 3 + decimals })
}

/// `(?<![\d:.,])(\d{1,2}):(\d{2})(?![\d:.,])`: where the minutes end.
fn minutes_seconds(chars: &[char], i: usize) -> Option<usize> {
    if before_is(chars, i, |c| is_digit(c) || matches!(c, ':' | '.' | ',')) {
        return None;
    }
    let minutes = digits_from(chars, i);
    if !(1..=2).contains(&minutes) || at(chars, i + minutes) != Some(':') {
        return None;
    }
    let seconds_at = i + minutes + 1;
    if digits_from(chars, seconds_at) < 2 {
        return None;
    }
    if at(chars, seconds_at + 2).is_some_and(|c| is_digit(c) || matches!(c, ':' | '.' | ',')) {
        return None;
    }
    Some(i + minutes)
}

/// `(?<![\d.,])(\d+),(\d{1,2})(?![\d,])`: (where the whole ends, where the match ends).
fn comma_decimal(chars: &[char], i: usize) -> Option<(usize, usize)> {
    if before_is(chars, i, |c| is_digit(c) || matches!(c, '.' | ',')) {
        return None;
    }
    let whole = digits_from(chars, i);
    if whole == 0 || at(chars, i + whole) != Some(',') {
        return None;
    }
    let decimals = digits_from(chars, i + whole + 1);
    if !(1..=2).contains(&decimals) || at(chars, i + whole + 1 + decimals) == Some(',') {
        return None;
    }
    Some((i + whole, i + whole + 1 + decimals))
}

/// `(?<![\d.,])(\d+)[.,](\d{1,2})(?![\d])`: (where the whole ends, where the match ends).
fn decimal(chars: &[char], i: usize) -> Option<(usize, usize)> {
    if before_is(chars, i, |c| is_digit(c) || matches!(c, '.' | ',')) {
        return None;
    }
    let whole = digits_from(chars, i);
    if whole == 0 || !matches!(at(chars, i + whole), Some('.' | ',')) {
        return None;
    }
    let decimals = digits_from(chars, i + whole + 1);
    if !(1..=2).contains(&decimals) {
        return None;
    }
    Some((i + whole, i + whole + 1 + decimals))
}

/// `\d+(?:[.,]\d+)?` at `i`: where it ends.
fn number(chars: &[char], i: usize) -> Option<usize> {
    let whole = digits_from(chars, i);
    if whole == 0 {
        return None;
    }
    let mut end = i + whole;
    if matches!(at(chars, end), Some('.' | ',')) {
        let decimals = digits_from(chars, end + 1);
        if decimals > 0 {
            end += 1 + decimals;
        }
    }
    Some(end)
}

/// `(?<![\d.,])(\d+(?:[.,]\d+)?):1(?!\d)`: (where the number ends, where the match ends).
fn ratio(chars: &[char], i: usize) -> Option<(usize, usize)> {
    if before_is(chars, i, |c| is_digit(c) || matches!(c, '.' | ',')) {
        return None;
    }
    let end = number(chars, i)?;
    if at(chars, end) != Some(':') || at(chars, end + 1) != Some('1') || at(chars, end + 2).is_some_and(is_digit) {
        return None;
    }
    Some((end, end + 2))
}

/// `(\d+(?:[.,]\d+)?)\s?s\b`: (where the number ends, where the match ends).
fn number_seconds(chars: &[char], i: usize) -> Option<(usize, usize)> {
    let end = number(chars, i)?;
    let mut s = end;
    if at(chars, s).is_some_and(is_space) {
        s += 1;
    }
    if at(chars, s) != Some('s') || at(chars, s + 1).is_some_and(is_word) {
        return None;
    }
    Some((end, s + 1))
}

/// `int.Parse` of the digits a pattern found (`\d` also finds the digits of other scripts, which it does not read).
fn parse_int(chars: &[char], from: usize, to: usize) -> Option<i64> {
    let digits = text(chars, from, to);
    if digits.bytes().all(|b| b.is_ascii_digit()) {
        digits.parse().ok()
    } else {
        None
    }
}

/// Every line before a voice speaks it (Piper and Supertonic): in a language with a decimal point, a decimal comma
/// becomes a point. A number filled in with the PC's culture instead of the coach's ("3,5 metres" on a Dutch PC with
/// English coaches) was read by the English Piper voices as "thirty-five", or with a pause. The coach lines are
/// filled with the coach's language; this catches any that are not.
///
/// A lap time and a ratio are written out too: the Piper voices read "1:37.8" and "2.88:1" with the colon spoken.
pub fn for_speech(input: &str, language: &str) -> String {
    if input.is_empty() {
        return String::new();
    }
    let lang: String = language.chars().take(2).collect();
    let lang = lang.as_str();
    let point = point_language(lang);
    let mut chars: Vec<char> = input.chars().collect();
    if point {
        chars = replace(&chars, |c, i| {
            let m = lap_time(c, i, true)?;
            let seconds_end = m.minutes_end + 3;
            Some((m.end, format!("{}.{}", text(c, i, seconds_end), text(c, seconds_end + 1, m.end))))
        });
        chars = replace(&chars, |c, i| {
            let (whole, end) = comma_decimal(c, i)?;
            Some((end, format!("{}.{}", text(c, i, whole), text(c, whole + 1, end))))
        });
    }
    if lang == "ja" {
        // Japanese says a lap time with its counters and no spaces: "1:53.160" is "1分53秒16", "1:37" is "1分37秒"
        chars = replace(&chars, |c, i| {
            let m = lap_time(c, i, false)?;
            let minutes = parse_int(c, i, m.minutes_end)?;
            let seconds = parse_int(c, m.minutes_end + 1, m.minutes_end + 3)?;
            let decimals_at = m.minutes_end + 4;
            Some((m.end, format!("{minutes}分{seconds}秒{}", text(c, decimals_at, m.end.min(decimals_at + 2)))))
        });
        chars = replace(&chars, |c, i| {
            let minutes_end = minutes_seconds(c, i)?;
            let minutes = parse_int(c, i, minutes_end)?;
            let seconds = parse_int(c, minutes_end + 1, minutes_end + 3)?;
            Some((minutes_end + 3, format!("{minutes}分{seconds}秒")))
        });
    } else if minute_words(lang).is_some() {
        // "1:37.8": "1 minute 37.8"; "1:53.160": "1 minute 53.16", hundredths as a commentator says them; "1:37":
        // "1 minute 37"
        chars = replace(&chars, |c, i| {
            let m = lap_time(c, i, false)?;
            let said = minutes(parse_int(c, i, m.minutes_end)?, lang);
            let decimals_at = m.minutes_end + 4;
            Some((
                m.end,
                format!(
                    "{said} {}{}{}",
                    text(c, m.minutes_end + 1, m.minutes_end + 3),
                    if point { "." } else { "," },
                    text(c, decimals_at, m.end.min(decimals_at + 2))
                ),
            ))
        });
        chars = replace(&chars, |c, i| {
            let minutes_end = minutes_seconds(c, i)?;
            let said = minutes(parse_int(c, i, minutes_end)?, lang);
            Some((minutes_end + 3, format!("{said} {}", text(c, minutes_end + 1, minutes_end + 3))))
        });
    }
    if let Some(to) = ratio_word(lang) {
        chars = replace(&chars, |c, i| {
            let (number_end, end) = ratio(c, i)?;
            Some((end, format!("{} {to} 1", text(c, i, number_end))))
        });
    }
    if lang == "nl" {
        for word in DUTCH_LOANWORDS {
            chars = replace(&chars, |c, i| loanword(c, i, word));
        }
    }
    chars.into_iter().collect()
}

/// How a Dutch loanword pattern ends after its fixed letters.
#[derive(Clone, Copy)]
enum Tail {
    /// `\b`
    Boundary,
    /// `(s?)\b`: the s is kept.
    OptionalS,
    /// `(en|t)?\b`: the ending is kept.
    EnOrT,
    /// `(?=\p{Ll})`: a compound ("setupwerk").
    Compound,
    /// `(?!rs?\b|s\b)(?=\p{Ll})`: a compound of "race", but not "racer(s)" or "races".
    RaceCompound,
}

/// A word as it is written (after its first letter, which may be a capital) and as a Dutch voice should get it. In
/// `rest`, `[` opens a set of letters of which one is there ("[Rr]") and `?` after a set makes it optional.
struct Loanword {
    first: char,
    rest: &'static str,
    tail: Tail,
    said: &'static str,
}

/// English racing words in Dutch lines, spelled the way a Dutch voice says them right (28 October 2026, the owner:
/// "a word like race is used in Dutch but the voices don't know how to pronounce it"). The Dutch Piper voices read
/// them as Dutch: "race" came out as "rase", "racen" as "raken", "setup" as "C-tub". Words the voices already say
/// well stay as they are (racing, racer, races, limiter, track limits, slipstream). The text on screen keeps the
/// real spelling; only what is spoken changes. The first letter keeps its case.
const DUTCH_LOANWORDS: &[Loanword] = &[
    Loanword { first: 'r', rest: "ace[Rr]oom", tail: Tail::Boundary, said: "eejs Roem" },
    Loanword { first: 'r', rest: "acen", tail: Tail::Boundary, said: "eejsen" },
    Loanword { first: 'r', rest: "acet", tail: Tail::Boundary, said: "eejst" },
    Loanword { first: 'r', rest: "ace", tail: Tail::Boundary, said: "eejs" },
    // racedag, racebrandstof, racelijn: the English part on its own ("reejs-brandstof" is heard as "race brandstof")
    Loanword { first: 'r', rest: "ace", tail: Tail::RaceCompound, said: "eejs-" },
    Loanword { first: 's', rest: "etup", tail: Tail::OptionalS, said: "et-up" },
    Loanword { first: 's', rest: "etup", tail: Tail::Compound, said: "et-up-" },
    Loanword { first: 'd', rest: "rive-through", tail: Tail::Boundary, said: "raaif-troe" },
    Loanword { first: 's', rest: "top-and-go", tail: Tail::Boundary, said: "top-en-gouw" },
    Loanword { first: 'f', rest: "orce feedback", tail: Tail::Boundary, said: "ors fiedbek" },
    Loanword { first: 'f', rest: "eedback", tail: Tail::Boundary, said: "iedbek" },
    Loanword { first: 'p', rest: "ush", tail: Tail::EnOrT, said: "oesj" },
    Loanword { first: 'f', rest: "inish", tail: Tail::Boundary, said: "innisj" },
    Loanword { first: 'p', rest: "ole[ -]?position", tail: Tail::Boundary, said: "ool pozisjun" },
    Loanword { first: 'p', rest: "ole", tail: Tail::Boundary, said: "ool" },
    Loanword { first: 'k', rest: "erb", tail: Tail::OptionalS, said: "eurb" },
    Loanword { first: 'd', rest: "ownforce", tail: Tail::Boundary, said: "aun-fors" },
    Loanword { first: 'f', rest: "ull course yellow", tail: Tail::Boundary, said: "oel koors jello" },
];

/// A word boundary after a word character at `i - 1`: the text ends or no word character follows.
fn ends_word(chars: &[char], i: usize) -> bool {
    !at(chars, i).is_some_and(is_word)
}

fn loanword(chars: &[char], i: usize, word: &Loanword) -> Option<(usize, String)> {
    let first = chars[i];
    if first != word.first && first != word.first.to_ascii_uppercase() {
        return None;
    }
    if before_is(chars, i, is_word) {
        return None;
    }
    // The fixed letters, with their sets
    let mut p = i + 1;
    let pattern: Vec<char> = word.rest.chars().collect();
    let mut k = 0;
    while k < pattern.len() {
        if pattern[k] == '[' {
            let close = k + pattern[k..].iter().position(|&c| c == ']')?;
            let optional = pattern.get(close + 1) == Some(&'?');
            if at(chars, p).is_some_and(|c| pattern[k + 1..close].contains(&c)) {
                p += 1;
            } else if !optional {
                return None;
            }
            k = close + if optional { 2 } else { 1 };
        } else {
            if at(chars, p) != Some(pattern[k]) {
                return None;
            }
            p += 1;
            k += 1;
        }
    }
    let lit = |from: usize, letters: &str| letters.chars().enumerate().all(|(n, l)| at(chars, from + n) == Some(l));
    let (end, kept) = match word.tail {
        Tail::Boundary => {
            if !ends_word(chars, p) {
                return None;
            }
            (p, "")
        }
        Tail::OptionalS => {
            if lit(p, "s") && ends_word(chars, p + 1) {
                (p + 1, "s")
            } else if ends_word(chars, p) {
                (p, "")
            } else {
                return None;
            }
        }
        Tail::EnOrT => {
            if lit(p, "en") && ends_word(chars, p + 2) {
                (p + 2, "en")
            } else if lit(p, "t") && ends_word(chars, p + 1) {
                (p + 1, "t")
            } else if ends_word(chars, p) {
                (p, "")
            } else {
                return None;
            }
        }
        Tail::Compound => {
            if !at(chars, p).is_some_and(is_lower) {
                return None;
            }
            (p, "")
        }
        Tail::RaceCompound => {
            let racer = (lit(p, "rs") && ends_word(chars, p + 2)) || (lit(p, "r") && ends_word(chars, p + 1));
            let races = lit(p, "s") && ends_word(chars, p + 1);
            if racer || races || !at(chars, p).is_some_and(is_lower) {
                return None;
            }
            (p, "")
        }
    };
    Some((end, format!("{first}{}{kept}", word.said)))
}

/// "1 minute", "2 minutes"; Polish and Russian with their third form from five on.
fn minutes(n: i64, lang: &str) -> String {
    let (one, more) = minute_words(lang).unwrap_or(("", ""));
    let word = if n == 1 {
        one
    } else if n >= 5 && lang == "ru" {
        "минут"
    } else if n >= 5 && lang == "pl" {
        "minut"
    } else {
        more
    };
    format!("{n} {word}")
}

/// A line for Supertonic: "0,3s" becomes "0,3 seconden" and a decimal number its digits with the word between them
/// ("4 komma 5"). A lap time reaches this as "1 minute 53.160" ([`for_speech`], before this).
pub fn for_supertonic(input: &str, language: &str) -> String {
    if input.is_empty() {
        return String::new();
    }
    let lang: String = language.chars().take(2).collect();
    let lang = lang.as_str();
    let mut chars: Vec<char> = input.chars().collect();
    if second_words(lang).is_some() {
        chars = replace(&chars, |c, i| {
            let (number_end, end) = number_seconds(c, i)?;
            let number = text(c, i, number_end);
            Some((end, format!("{number} {}", seconds(&number, lang))))
        });
    }
    if let Some(point) = decimal_word(lang) {
        chars = replace(&chars, |c, i| {
            let (whole, end) = decimal(c, i)?;
            Some((end, format!("{} {point} {}", text(c, i, whole), text(c, whole + 1, end))))
        });
    }
    chars.into_iter().collect()
}

fn seconds(number: &str, lang: &str) -> &'static str {
    let (one, more) = second_words(lang).unwrap_or(("", ""));
    let whole = !number.contains('.') && !number.contains(',');
    if !whole {
        return if lang == "pl" { "sekundy" } else { more }; // Polish: a fraction takes "sekundy" (Russian: "секунды")
    }
    let Some(n) = number.bytes().all(|b| b.is_ascii_digit()).then(|| number.parse::<i64>().ok()).flatten() else {
        return more;
    };
    let (last, last_two) = (n % 10, n % 100);
    let few = (2..=4).contains(&last) && !(12..=14).contains(&last_two);
    if lang == "ru" {
        return if last == 1 && last_two != 11 {
            one
        } else if few {
            more
        } else {
            "секунд"
        };
    }
    if n == 1 {
        return one;
    }
    if lang == "pl" {
        return if few { "sekundy" } else { "sekund" };
    }
    more
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_lap_time_and_a_ratio_are_written_out() {
        assert_eq!(for_speech("A 1:53.160, then 1:37 and 1:37,8.", "en"), "A 1 minute 53.16, then 1 minute 37 and 1 minute 37.8.");
        // A time at the end of a sentence has the full stop behind it, which the pattern takes for a decimal mark
        assert_eq!(for_speech("Een 2:05.4 en 1:37 rond, of 1:37.", "nl"), "Een 2 minuten 05,4 en 1 minuut 37 rond, of 1:37.");
        assert_eq!(for_speech("5:07.25", "ru"), "5 минут 07,25");
        assert_eq!(for_speech("1:53.160と1:37", "ja"), "1分53秒16と1分37秒");
        assert_eq!(for_speech("Final drive 2.88:1, 3,5 metres, 1,000 km", "en-US"), "Final drive 2.88 to 1, 3.5 metres, 1,000 km");
        assert_eq!(for_speech("12:30:45 and 1:2", "en"), "12:30:45 and 1:2");
        assert_eq!(for_speech("1:37.8", "xx"), "1:37.8");
        assert_eq!(for_speech("", "en"), "");
    }

    #[test]
    fn dutch_gets_its_racing_words_as_a_dutch_voice_says_them() {
        assert_eq!(for_speech("Race! De racedag, de races, een racer, we racen.", "nl"), "Reejs! De reejs-dag, de races, een racer, we reejsen.");
        assert_eq!(for_speech("Setups en setupwerk in RaceRoom, pushen voor pole position.", "nl"), "Set-ups en set-up-werk in Reejs Roem, poesjen voor pool pozisjun.");
        assert_eq!(for_speech("Race", "en"), "Race");
    }

    #[test]
    fn supertonic_gets_seconds_and_decimals_in_words() {
        assert_eq!(for_supertonic("0,3s sneller, 12s, 4,5 liter", "nl"), "0 komma 3 seconden sneller, 12 seconden, 4 komma 5 liter");
        assert_eq!(for_supertonic("1 s, 2 s, 5s, 21s, 1.5s", "ru"), "1 секунда, 2 секунды, 5 секунд, 21 секунда, 1 запятая 5 секунды");
        assert_eq!(for_supertonic("1s 3s 5s 22s 0,5s", "pl"), "1 sekunda 3 sekundy 5 sekund 22 sekundy 0 przecinek 5 sekundy");
        assert_eq!(for_supertonic("1,234 and 12 seconds", "en"), "1,234 and 12 seconds");
        assert_eq!(for_supertonic("0.3s", "sv"), "0 komma 3s");
    }
}
