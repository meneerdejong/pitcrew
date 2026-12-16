//! Port of `Ai/NumberGuard.cs`.
//!
//! The C# reads the text with four regular expressions that look behind and ahead; the `regex` crate does neither,
//! so they are written out here as small matchers that try what those expressions try, in the same order.
//!
//! One difference: .NET's `\d` is every Unicode digit, and a number written in other digits than 0-9 (Arabic-Indic,
//! Bengali) makes the C# throw a FormatException out of `int.Parse`. Here only 0-9 are digits: such a number is not
//! read at all.

use super::text::is_letter;

/// The number guard (Docs/PLAN-AI-COACHING.md, part 2): numbers come from PitCrew, never from the model. Every number
/// in an AI coach's answer must be one PitCrew gave it in that conversation (a tool result, the question with its
/// data), as it was given or rounded the way people round: "1:29.6" or "1:29" for 89.558 s, "0.3 s" for 0.304, "about
/// 130 km/h" for 128. A number that isn't is unbacked: made up, worked out by the model, or a "typical" value from
/// its own training.
///
/// It reads the digits of all ten languages' answers: decimal comma or point, thousands separators, lap times
/// (m:ss.fff), numbers inside words (P3, T5, GT3). It does not see numbers written as words ("three tenths"), nor a
/// backed number put on the wrong thing (one corner's time said of another). It is a net for invented numbers, not a
/// proof that an answer is right.
pub struct NumberGuard {
    known: Vec<f64>,
}

/// One way to read a number: its value and the step it was given to (0.1 for "1.3", 10 for "130").
#[derive(Debug, Clone, Copy, PartialEq)]
struct Reading {
    value: f64,
    step: f64,
    may_be_cut_short: bool,
}

/// A number as written, with its readings: "3,985" is 3.985 in Dutch and 3985 in English, and every reading counts.
#[derive(Debug, Clone, PartialEq)]
struct Number {
    text: String,
    readings: Vec<Reading>,
}

impl NumberGuard {
    /// `sources`: everything PitCrew gave the model: the tool results (JSON) and the question (with the data it
    /// carries, in the app's language).
    pub fn new<S: AsRef<str>>(sources: impl IntoIterator<Item = S>) -> Self {
        let mut known = Vec::new();
        for source in sources {
            for number in numbers(source.as_ref()) {
                known.extend(number.readings.iter().map(|r| r.value));
            }
        }
        NumberGuard { known }
    }

    /// The numbers in `text` that PitCrew didn't give, as written, each once.
    pub fn unbacked(&self, text: &str) -> Vec<String> {
        let mut found: Vec<String> = Vec::new();
        for number in numbers(&without_list_markers(text)) {
            if !number.readings.iter().any(|r| self.known.iter().any(|k| backs(*k, r))) && !found.contains(&number.text) {
                found.push(number.text);
            }
        }
        found
    }

    /// The text without the sentences that hold an unbacked number; empty when none is left. Line breaks (lists)
    /// stay.
    pub fn keep_backed(&self, text: &str) -> String {
        let mut lines: Vec<String> = Vec::new();
        for line in text.replace("\r\n", "\n").split('\n') {
            let kept: Vec<String> = sentences(line).into_iter().filter(|s| self.unbacked(s).is_empty()).collect();
            let joined = kept.join(" ");
            let joined = joined.trim();
            // A list marker or a heading word alone is not worth keeping
            if !joined.is_empty() && joined.chars().any(is_letter) {
                lines.push(joined.to_string());
            }
        }
        lines.join("\n").trim().to_string()
    }
}

// ── Reading numbers ─────────────────────────────────────────────────────────────────────────

fn digit(c: Option<&char>) -> bool {
    c.is_some_and(char::is_ascii_digit)
}

/// `Regex.Split(line)` with `(?<=[.!?…。！？])\s+`: a sentence ends at one of those marks followed by white space;
/// "1.3" stays whole.
fn sentences(line: &str) -> Vec<String> {
    let chars: Vec<char> = line.chars().collect();
    let mut parts = Vec::new();
    let mut current = String::new();
    let mut i = 0;
    while i < chars.len() {
        if chars[i].is_whitespace() && i > 0 && matches!(chars[i - 1], '.' | '!' | '?' | '…' | '。' | '！' | '？') {
            while i < chars.len() && chars[i].is_whitespace() {
                i += 1;
            }
            parts.push(std::mem::take(&mut current));
        } else {
            current.push(chars[i]);
            i += 1;
        }
    }
    parts.push(current);
    parts
}

/// `(?<![\d:])(\d{1,2}):([0-5]\d)(?:[.,](\d{1,3}))?(?![\d:])` at `at`: m:ss with an optional fraction (1:29.558,
/// 1:29,6, 1:29). The end of the match, the minutes, the seconds and the fraction's digits.
fn lap_time_at(chars: &[char], at: usize) -> Option<(usize, i32, i32, String)> {
    if at > 0 && (chars[at - 1].is_ascii_digit() || chars[at - 1] == ':') {
        return None;
    }
    let ends = |i: usize| !matches!(chars.get(i), Some(c) if c.is_ascii_digit() || *c == ':');
    let value = |from: usize, to: usize| chars[from..to].iter().fold(0i32, |n, c| n * 10 + (*c as i32 - '0' as i32));
    // Two digits of minutes first, then one
    for minute_digits in [2usize, 1] {
        if !(0..minute_digits).all(|k| digit(chars.get(at + k))) {
            continue;
        }
        let colon = at + minute_digits;
        if chars.get(colon) != Some(&':') || !matches!(chars.get(colon + 1), Some('0'..='5')) || !digit(chars.get(colon + 2)) {
            continue;
        }
        let after_seconds = colon + 3;
        let (minutes, seconds) = (value(at, colon), value(colon + 1, after_seconds));
        if matches!(chars.get(after_seconds), Some('.' | ',')) {
            // The longest fraction first
            for fraction_digits in [3usize, 2, 1] {
                let end = after_seconds + 1 + fraction_digits;
                if (0..fraction_digits).all(|k| digit(chars.get(after_seconds + 1 + k))) && ends(end) {
                    return Some((end, minutes, seconds, chars[after_seconds + 1..end].iter().collect()));
                }
            }
        }
        if ends(after_seconds) {
            return Some((after_seconds, minutes, seconds, String::new()));
        }
    }
    None
}

/// `^(\s*)\d{1,2}[.)](?=\s)` on every line, replaced by its white space: "1. " / "2) " at the start of a line is a
/// numbered list, not a number.
fn without_list_markers(text: &str) -> String {
    let chars: Vec<char> = text.chars().collect();
    let mut out = String::with_capacity(text.len());
    let mut i = 0;
    while i < chars.len() {
        if i == 0 || chars[i - 1] == '\n' {
            let mut j = i;
            while j < chars.len() && chars[j].is_whitespace() {
                j += 1;
            }
            let marker_end = [2usize, 1].into_iter().find_map(|digits| {
                let end = j + digits;
                ((0..digits).all(|k| digit(chars.get(j + k)))
                    && matches!(chars.get(end), Some('.' | ')'))
                    && chars.get(end + 1).is_some_and(|c| c.is_whitespace()))
                .then_some(end + 1)
            });
            if let Some(end) = marker_end {
                out.extend(&chars[i..j]);
                i = end;
                continue;
            }
        }
        out.push(chars[i]);
        i += 1;
    }
    out
}

fn numbers(text: &str) -> Vec<Number> {
    let mut found = Vec::new();
    // Lap times first, then blanked out so their pieces aren't read again as numbers
    let mut rest: Vec<char> = text.chars().collect();
    let chars = rest.clone();
    let mut i = 0;
    while i < chars.len() {
        if let Some((end, minutes, seconds, fraction)) = lap_time_at(&chars, i) {
            let part = if fraction.is_empty() { 0.0 } else { format!("0.{fraction}").parse::<f64>().unwrap_or(0.0) };
            let value = f64::from(minutes * 60 + seconds) + part;
            found.push(Number {
                text: chars[i..end].iter().collect(),
                readings: vec![Reading { value, step: 10f64.powi(-(fraction.len() as i32)), may_be_cut_short: true }],
            });
            for c in &mut rest[i..end] {
                *c = ' ';
            }
            i = end;
        } else {
            i += 1;
        }
    }
    // `(?<![\d])\d+(?:[.,]\d+)*`: digits with . or , between groups: 89.558, 2,31, 1.234,5, 3985
    let mut i = 0;
    while i < rest.len() {
        if !rest[i].is_ascii_digit() || (i > 0 && rest[i - 1].is_ascii_digit()) {
            i += 1;
            continue;
        }
        let mut end = i;
        while digit(rest.get(end)) {
            end += 1;
        }
        while matches!(rest.get(end), Some('.' | ',')) && digit(rest.get(end + 1)) {
            end += 1;
            while digit(rest.get(end)) {
                end += 1;
            }
        }
        let token: String = rest[i..end].iter().collect();
        let read = readings(&token);
        if read.is_empty() {
            // Not one number ("05.10.2026", a German date): each group on its own
            for group in token.split(['.', ',']) {
                found.push(Number { text: group.to_string(), readings: vec![whole(group)] });
            }
        } else {
            found.push(Number { text: token, readings: read });
        }
        i = end;
    }
    found
}

fn readings(token: &str) -> Vec<Reading> {
    let chars: Vec<char> = token.chars().collect();
    let separators: Vec<(char, usize)> = chars.iter().enumerate().filter(|(_, c)| matches!(c, '.' | ',')).map(|(i, c)| (*c, i)).collect();
    let Some(&(last_char, last_index)) = separators.last() else {
        return vec![whole(token)];
    };
    let mut found = Vec::new();
    let after_last: String = chars[last_index + 1..].iter().collect();
    let same_char_everywhere = separators.iter().all(|s| s.0 == last_char);

    // The last separator as the decimal one, every earlier one as a thousands separator ("1.234,5", "1,234.5", "2,31")
    if separators.len() == 1 || !same_char_everywhere {
        let whole_part: String = chars[..last_index].iter().filter(|c| c.is_ascii_digit()).collect();
        found.push(Reading {
            value: format!("{whole_part}.{after_last}").parse::<f64>().unwrap_or(0.0),
            step: 10f64.powi(-(after_last.len() as i32)),
            may_be_cut_short: true,
        });
    }
    // Every separator as a thousands separator ("3,985" in English, "1.234.567"): only when the groups are of three
    let groups_of_three = separators
        .iter()
        .enumerate()
        .all(|(n, s)| separators.get(n + 1).map_or(chars.len(), |next| next.1) - s.1 - 1 == 3);
    if groups_of_three {
        found.push(whole(&chars.iter().filter(|c| c.is_ascii_digit()).collect::<String>()));
    }
    found
}

/// A whole number; one ending in a zero may be a rounding to tens ("about 130").
fn whole(digits: &str) -> Reading {
    let value = digits.parse::<f64>().unwrap_or(0.0);
    let step = if value >= 10.0 && digits.ends_with('0') { 10.0 } else { 1.0 };
    Reading { value, step, may_be_cut_short: false }
}

/// Whether the known value backs the reading: the same number rounded to the step it was given to, or (for a decimal
/// or a lap time) cut short ("1:29" for 1:29.558). Signs don't count: "0.3 slower" for -0.3.
fn backs(known: f64, reading: &Reading) -> bool {
    let (k, a) = (known.abs(), reading.value.abs());
    const EPSILON: f64 = 1e-9;
    if (k - a).abs() <= reading.step / 2.0 + EPSILON {
        return true;
    }
    reading.may_be_cut_short && k >= a - EPSILON && k - a < reading.step - EPSILON
}

#[cfg(test)]
mod tests {
    use super::*;

    fn guard() -> NumberGuard {
        NumberGuard::new([
            r#"{"best_lap":"1:29.558","best_lap_s":89.558,"delta_s":-0.304,"min_speed_kmh":128,"laps":12,"length_m":3985}"#,
            "What about lap 7?",
        ])
    }

    #[test]
    fn numbers_as_given_or_rounded_are_backed() {
        let g = guard();
        for text in [
            "Your best was 1:29.558.", "A 1:29.6 on lap 7.", "About 1:29 then.", "You lost 0.3 s, or 0,30.", "Roughly 130 km/h at the apex.",
            "89.6 seconds over 12 laps.", "The track is 3,985 m, or 3.985 km long.", "P7 after 12 laps.", "1. Brake later.\n2) Turn in.",
        ] {
            assert_eq!(g.unbacked(text), Vec::<String>::new(), "{text}");
        }
    }

    #[test]
    fn numbers_from_nowhere_are_not() {
        let g = guard();
        assert_eq!(g.unbacked("Aim for 1.23 bar and 1:28.9, at 140 km/h in T5."), ["1:28.9", "1.23", "140", "5"]);
        // "10" may be a rounding to tens of the 7 or the 12 PitCrew gave
        assert_eq!(g.unbacked("On 05.10.2026 you did 13 laps, 13 again."), ["05", "2026", "13"]);
        assert_eq!(g.unbacked("1:31 flat, or 1:30."), ["1:31"]);
        assert_eq!(g.unbacked("12:345 and 1:29.5589"), ["345", "5589"]);
        assert_eq!(g.unbacked("1.234,5 or 1,234.5"), ["1.234,5", "1,234.5"]);
        // A list marker needs white space behind it; "3." at the end of the text is a number
        assert_eq!(g.unbacked("Point\n 3."), ["3"]);
    }

    #[test]
    fn the_sentences_with_unbacked_numbers_are_left_out() {
        let g = guard();
        assert_eq!(g.keep_backed("Your best was 1:29.558. Aim for 1.23 bar! Lap 7 was fine."), "Your best was 1:29.558. Lap 7 was fine.");
        // As the C#: a line is split after "2." too, and that piece alone is no list marker but an unbacked 2
        assert_eq!(g.keep_backed("1. Brake 50 m later.\r\n2. Keep 128 km/h.\n3. 99"), "Keep 128 km/h.");
        assert_eq!(g.keep_backed("Go for 99 laps."), "");
        assert_eq!(sentences("A. B!  C? D… E"), ["A.", "B!", "C?", "D…", "E"]);
        assert_eq!(sentences("End. "), ["End.", ""]);
    }

    #[test]
    fn readings_of_a_token() {
        let values = |t: &str| readings(t).iter().map(|r| (r.value, r.step)).collect::<Vec<_>>();
        assert_eq!(values("3985"), [(3985.0, 1.0)]);
        assert_eq!(values("130"), [(130.0, 10.0)]);
        assert_eq!(values("3,985"), [(3.985, 0.001), (3985.0, 1.0)]);
        assert_eq!(values("1.234.567"), [(1234567.0, 1.0)]);
        assert_eq!(values("1.234,5"), [(1234.5, 0.1)]);
        assert_eq!(values("05.10.2026"), []);
        assert_eq!(values("2,31"), [(2.31, 0.01)]);
    }
}
