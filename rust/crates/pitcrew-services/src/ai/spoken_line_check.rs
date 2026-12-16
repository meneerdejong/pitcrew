//! Port of `Ai/SpokenLineCheck.cs`.
//!
//! The corner pattern looks behind and ahead, which the `regex` crate does not do: it is written out as a matcher
//! that tries what the C# expression tries, in the same order. As in the number guard only 0-9 are digits here.

use std::sync::OnceLock;

use regex::Regex;

use super::calm_moments::LapFacts;
use super::text::is_letter;

/// The last check on an AI line before a coach says it on track (Docs/PLAN-AI-COACHING.md: "in the app's language").
/// The owner after LMU Monza, 6 November 2026, with Dutch set: Jack answered in English. The question is in English
/// like PitCrew's other rules and a small local model follows the question, not the system prompt. It also said
/// "Corner 1" on a lap that lost its time in corners 5 and 2: the number guard takes any number PitCrew gave, also
/// the wrong one for a corner. A line that fails is not said: the coach's rules still speak, so silence costs nothing
/// and a wrong line does.
pub struct SpokenLineCheck;

/// English words that no other language of the app uses as an everyday word. "Focus", "is", "in" and the like are
/// left out: they are Dutch and German too, and so is "car" ("because" in French).
const ENGLISH_WORDS: [&str; 58] = [
    "the", "and", "your", "you", "into", "with", "too", "use", "needs", "should", "earlier", "later", "smoother", "corner", "corners",
    "entry", "exit", "throttle", "braking", "brake", "higher", "faster", "slower", "improve", "tighten", "aim", "try", "from", "this",
    "that", "next", "lap", "time", "keep", "more", "less", "turn", "turns", "speed", "left", "right", "understeer", "oversteer",
    "coasting", "early", "slow", "gear", "straight", "track", "behind", "ahead", "seconds", "tenths", "losing", "gaining", "wheel",
    "tires", "tyres",
];

/// At least this many English words, and this share of the line, is an English line.
const ENGLISH_WORDS_NEEDED: usize = 2;
const ENGLISH_SHARE: f64 = 0.15;

fn words() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\p{L}+").expect("a fixed pattern"))
}

/// One of the labels of the facts ("brake_early"): nobody says that on the radio.
fn fact_label() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\p{L}_\p{L}").expect("a fixed pattern"))
}

/// `StringComparer.OrdinalIgnoreCase` against a lower-case ASCII word.
fn is_english(word: &str) -> bool {
    let lower: String = word.chars().map(|c| if c.is_ascii() { c.to_ascii_lowercase() } else { c }).collect();
    ENGLISH_WORDS.contains(&lower.as_str())
}

/// The same character, the case aside (the C#'s `RegexOptions.IgnoreCase`).
fn same_letter(a: char, b: char) -> bool {
    a == b || a.to_lowercase().eq(b.to_lowercase())
}

impl SpokenLineCheck {
    /// Whether the line is in `language` as far as can be told. English lines always pass: what is not English can
    /// only be told apart for the languages of the app, and an English driver loses nothing.
    pub fn in_language(text: &str, language: Option<&str>) -> bool {
        let lang = language.unwrap_or("en").split('-').next().unwrap_or("").to_lowercase();
        if lang == "en" {
            return true;
        }
        let found: Vec<&str> = words().find_iter(text).map(|m| m.as_str()).collect();
        if found.is_empty() {
            return false;
        }
        // Another alphabet: most letters must be of it (a car or driver's name in Latin letters is fine)
        if matches!(lang.as_str(), "ko" | "ru" | "ja") {
            let (mut own, mut latin) = (0, 0);
            for c in text.chars().filter(|c| is_letter(*c)) {
                if (c as u32) < 0x250 {
                    latin += 1;
                } else {
                    own += 1;
                }
            }
            return own > latin;
        }
        let english = found.iter().filter(|w| is_english(w)).count();
        english < ENGLISH_WORDS_NEEDED || (english as f64) < found.len() as f64 * ENGLISH_SHARE
    }

    /// The corner numbers the line names that are not among `known`: "corner 1", "T1", and the word of the driver's
    /// language (`corner_format`, "Bocht {0}" or "{0}번 코너").
    pub fn wrong_corners(text: &str, known: &[i32], corner_format: &str) -> Vec<i32> {
        // The format as the pattern has it: what stands before the number and what after it. Without "{0}" the whole
        // format is words with no number (the C# then throws when the line holds those words).
        let (before, after): (Vec<char>, Option<Vec<char>>) = match corner_format.split_once("{0}") {
            Some((before, after)) => (before.chars().collect(), Some(after.chars().collect())),
            None => (corner_format.chars().collect(), None),
        };
        // Japanese does not put spaces between words: 第5コーナー must be checked too.
        let no_spaces = corner_format.chars().any(|c| matches!(c as u32, 0x3040..=0x30ff | 0x3400..=0x9fff));
        let chars: Vec<char> = text.chars().collect();
        let digit = |i: usize| chars.get(i).is_some_and(char::is_ascii_digit);
        let literal = |at: usize, word: &[char]| word.iter().enumerate().all(|(k, w)| chars.get(at + k).is_some_and(|c| same_letter(*c, *w)));
        // `(?![\d.,]*\d)`: no further digits of the same number behind it ("corner 1.5", "T12,5")
        let ends = |mut at: usize| {
            while let Some(c) = chars.get(at) {
                if c.is_ascii_digit() {
                    return false;
                }
                if !matches!(c, '.' | ',') {
                    break;
                }
                at += 1;
            }
            true
        };
        // A number of two digits, then of one: its value and where the match would end
        let number = |at: usize, tail: &[char]| -> Option<(i32, usize)> {
            [2usize, 1].into_iter().find_map(|digits| {
                let end = at + digits;
                ((0..digits).all(|k| digit(at + k)) && literal(end, tail) && ends(end + tail.len()))
                    .then(|| (chars[at..end].iter().fold(0, |n, c| n * 10 + (*c as i32 - '0' as i32)), end + tail.len()))
            })
        };
        let corner_word: Vec<char> = "corner".chars().collect();

        let mut wrong = Vec::new();
        let mut i = 0;
        while i < chars.len() {
            let bounded = i == 0 || !(chars[i - 1].is_ascii_digit() || (!no_spaces && is_letter(chars[i - 1])));
            let mut found: Option<(i32, usize)> = None;
            if bounded {
                // corner\s+(\d{1,2})
                if literal(i, &corner_word) {
                    let mut at = i + corner_word.len();
                    let spaces_from = at;
                    while chars.get(at).is_some_and(|c| c.is_whitespace()) {
                        at += 1;
                    }
                    if at > spaces_from {
                        found = number(at, &[]);
                    }
                }
                // T(\d{1,2})
                if found.is_none() && literal(i, &['t']) {
                    found = number(i + 1, &[]);
                }
                // The driver's own word
                if found.is_none() && literal(i, &before) {
                    if let Some(after) = &after {
                        found = number(i + before.len(), after);
                    }
                }
            }
            match found {
                Some((corner, end)) => {
                    if !known.contains(&corner) && !wrong.contains(&corner) {
                        wrong.push(corner);
                    }
                    i = end.max(i + 1);
                }
                None => i += 1,
            }
        }
        wrong
    }

    /// Why the line may not be said, or `None` when it may. `lap`: the facts of Jack's question; `None` for the
    /// others, who name no corners from a lap.
    pub fn refuse(text: &str, language: &str, corner_format: &str, lap: Option<&LapFacts>) -> Option<String> {
        if fact_label().is_match(text) {
            return Some("a label of the facts".to_string());
        }
        if !Self::in_language(text, Some(language)) {
            return Some(format!("not in {language}"));
        }
        let lap = lap?;
        let mut known: Vec<i32> = lap.corners.iter().map(|c| c.corner).collect();
        known.extend(lap.focus_corner);
        let wrong = Self::wrong_corners(text, &known, corner_format);
        if wrong.is_empty() {
            None
        } else {
            Some(format!("corner {} is not in the facts", wrong.iter().map(i32::to_string).collect::<Vec<_>>().join(", ")))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_line_in_the_wrong_language_is_told_apart() {
        assert!(SpokenLineCheck::in_language("Brake earlier into corner five and keep the speed up.", Some("en")));
        assert!(!SpokenLineCheck::in_language("Brake earlier into corner five and keep the speed up.", Some("nl")));
        assert!(SpokenLineCheck::in_language("Rem iets eerder voor bocht vijf en houd je snelheid vast.", Some("nl")));
        assert!(SpokenLineCheck::in_language("Rem eerder, focus op de exit van bocht vijf en de apex.", Some("nl-BE")));
        assert!(!SpokenLineCheck::in_language("Brake earlier.", Some("ko")));
        assert!(SpokenLineCheck::in_language("5번 코너에서 더 일찍 브레이크를 밟으세요, Porsche.", Some("ko")));
        assert!(SpokenLineCheck::in_language("Тормози раньше в пятом повороте.", Some("ru")));
        assert!(!SpokenLineCheck::in_language("12 34", Some("de")));
        assert!(SpokenLineCheck::in_language("anything", None));
    }

    #[test]
    fn a_corner_that_is_not_in_the_facts_is_found() {
        let wrong = |text: &str, format: &str| SpokenLineCheck::wrong_corners(text, &[5, 2], format);
        assert_eq!(wrong("Corner 1 and corner  5, then T3 and t2.", "Corner {0}"), [1, 3]);
        assert_eq!(wrong("Bocht 7, bocht 5 en Bocht 12.", "Bocht {0}"), [7, 12]);
        assert_eq!(wrong("5번 코너와 9번 코너", "{0}번 코너"), [9]);
        assert_eq!(wrong("第5コーナーと第8コーナー", "第{0}コーナー"), [8]);
        // Not a corner: part of a word, a time, a longer number
        assert_eq!(wrong("GT3 at 1.5 s, corner 1.5, T123, AT4, corner 1,2", "Corner {0}"), Vec::<i32>::new());
        assert_eq!(wrong("corner 14.", "Corner {0}"), [14]);
    }

    #[test]
    fn why_a_line_is_not_said() {
        let lap = LapFacts { lap: 4, lap_time: 90.0, valid: true, best_lap: 89.0, previous_lap: 0.0, offs: false, corners: Vec::new(), focus_corner: Some(5) };
        assert_eq!(SpokenLineCheck::refuse("Rem later, brake_early in bocht 5.", "nl", "Bocht {0}", Some(&lap)).as_deref(), Some("a label of the facts"));
        assert_eq!(SpokenLineCheck::refuse("Brake later into the corner.", "nl", "Bocht {0}", Some(&lap)).as_deref(), Some("not in nl"));
        assert_eq!(SpokenLineCheck::refuse("Rem later voor bocht 1 en bocht 3.", "nl", "Bocht {0}", Some(&lap)).as_deref(), Some("corner 1, 3 is not in the facts"));
        assert_eq!(SpokenLineCheck::refuse("Rem later voor bocht 5.", "nl", "Bocht {0}", Some(&lap)), None);
        assert_eq!(SpokenLineCheck::refuse("Rem later voor bocht 1.", "nl", "Bocht {0}", None), None);
    }
}
