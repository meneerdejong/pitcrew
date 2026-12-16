//! Port of `CornerCoachPhrases.cs`: makes a sentence to speak of a coach message (keys + values).
//!
//! The texts come from the [`ResponseManager`] (and with it from the translations); here the values become sayable:
//! 0.3 s becomes "three tenths", a corner becomes "turn 5, the slow right-hander after the long straight".
//!
//! A message gets its text once: the variant is remembered, so the instruction spoken ahead of time is the same as
//! the one on screen.

use super::dotnet::{self, FmtArg};
use super::l::L;
use super::response_manager::ResponseManager;
use pitcrew_core::coaching::{CoachArg, CoachMessage, CoachPhrase, CueWord, TrackCornerMap, TrackGuides, TrackTurn, TurnKind};
use std::collections::{HashMap, VecDeque};
use std::sync::{Arc, Mutex, PoisonError};

#[derive(Default)]
struct Texts {
    /// Per message the text of each phrase, made once: the variant picked when the message was queued (to know how
    /// long it takes) is the one said, also when CornerCoachVoice takes a phrase out before saying it.
    by_message: HashMap<i32, Vec<(CoachPhrase, String)>>,
    order: VecDeque<i32>,
    cached_lang: String,
}

pub struct CornerCoachPhrases {
    responses: Arc<ResponseManager>,
    texts: Mutex<Texts>,
}

impl CornerCoachPhrases {
    pub fn new(responses: Arc<ResponseManager>) -> Self {
        Self { responses, texts: Mutex::new(Texts::default()) }
    }

    /// The words of a message: the phrases it has now, each in the words it got the first time.
    ///
    /// The C# knows a phrase it has worded before by the object it is; here a message's phrases are values, so a
    /// phrase is known by its key and values (two equal phrases in one message each keep their own wording, in
    /// order).
    pub fn text(&self, message: &CoachMessage) -> String {
        let mut texts = self.texts.lock().unwrap_or_else(PoisonError::into_inner);
        let lang = self.responses.current_language();
        if texts.cached_lang != lang {
            texts.by_message.clear();
            texts.order.clear();
            texts.cached_lang = lang;
        }
        if !texts.by_message.contains_key(&message.id()) {
            texts.by_message.insert(message.id(), Vec::new());
            texts.order.push_back(message.id());
            while texts.order.len() > 200 {
                if let Some(old) = texts.order.pop_front() {
                    texts.by_message.remove(&old);
                }
            }
        }
        // Rendering the whole message again after a phrase was taken out picked every variant anew, and the one said
        // was always the other one: "Too much throttle too early on the exit" each time (Donington race replay, 21
        // October).
        let mut parts = texts.by_message.remove(&message.id()).unwrap_or_default();
        let mut used = vec![false; parts.len()];
        let mut said: Vec<String> = Vec::new();
        for phrase in &message.phrases {
            let found = (0..parts.len()).find(|&i| !used[i] && parts[i].0 == *phrase);
            let i = match found {
                Some(i) => i,
                None => {
                    parts.push((phrase.clone(), self.format(phrase)));
                    used.push(false);
                    parts.len() - 1
                }
            };
            used[i] = true;
            if !parts[i].1.is_empty() {
                said.push(parts[i].1.clone());
            }
        }
        texts.by_message.insert(message.id(), parts);
        said.join(" ")
    }

    pub fn cue_text(&self, word: CueWord) -> String {
        self.template(&format!(
            "cc_cue_{}",
            match word {
                CueWord::Three => "three",
                CueWord::Two => "two",
                CueWord::One => "one",
                CueWord::Brake => "brake",
                CueWord::TurnIn => "turnin",
                CueWord::Power => "power",
                CueWord::Flat => "flat",
                CueWord::Lift => "lift",
            }
        ))
    }

    pub fn format(&self, phrase: &CoachPhrase) -> String {
        let template = self.template(&phrase.key);
        if template.is_empty() {
            return String::new();
        }
        let values: Vec<String> = phrase.args.iter().map(Self::value).collect();
        // A track guide note that has no text in this language: the phrase is left out, not said half
        if phrase.args.iter().any(|a| matches!(a, CoachArg::GuideNote(_))) && values.iter().any(String::is_empty) {
            return String::new();
        }
        let args: Vec<FmtArg> = values.into_iter().map(FmtArg::Str).collect();
        match dotnet::format(L::culture(), &template, &args) {
            Ok(text) => L::agree(&capitalize_sentences(&text)),
            Err(_) => String::new(),
        }
    }

    fn template(&self, key: &str) -> String {
        self.responses.get_random_response_or_english("Jack", key)
    }

    /// A value as you say it.
    pub fn value(value: &CoachArg) -> String {
        match value {
            CoachArg::Turn(t) => {
                if t.short {
                    Self::short_name(&t.turn)
                } else {
                    Self::describe(&t.turn, &t.map)
                }
            }
            CoachArg::Meters(m) => Self::meters_text(*m),
            CoachArg::Percent(p) => percent_text(*p),
            CoachArg::Kph(k) => {
                let said = dotnet::maxf(1.0, k.round_ties_even());
                L::count("speech.kph", f64::from(said), &[whole(said).into()])
            }
            CoachArg::Seconds(s) => Self::seconds_text(*s),
            CoachArg::GearNo(g) => ordinal(*g),
            CoachArg::LapTimeValue(l) => Self::lap_time_text(*l),
            CoachArg::GuideNote(g) => TrackGuides::note(&g.track, &g.variation, g.corner, g.field, &L::lang()).unwrap_or_default(),
            CoachArg::Times(n) => match n {
                1 => L::get("speech.once"),
                2 => L::get("speech.twice"),
                n => L::count("speech.times", f64::from(*n), &[words(*n, Some("speech.times")).into()]),
            },
            // The C# `float f => f.ToString("0.#", L.Culture)`: the coaches pass floats
            CoachArg::Float(f) => custom_f32(*f as f32, "0.#"),
            // What the C# falls through to: the value's own ToString()
            other => other.to_string(),
        }
    }

    pub fn short_name(turn: &TrackTurn) -> String {
        match turn.name.as_deref() {
            Some(name) if !name.is_empty() => name.to_owned(),
            _ => L::get_args("speech.turn_short", &[turn.label().into()]),
        }
    }

    /// A corner described so that you find it without counting: its name when it has one, else the number with what
    /// kind of corner it is and where it lies.
    pub fn describe(turn: &TrackTurn, map: &TrackCornerMap) -> String {
        let what = if turn.group_size >= 2 {
            if turn.group_part == 1 {
                L::get("speech.chicane_first")
            } else if turn.group_size == 2 {
                L::get("speech.chicane_second")
            } else if turn.group_part == turn.group_size {
                L::get("speech.chicane_exit")
            } else {
                L::get("speech.chicane_middle")
            }
        } else {
            let side = if turn.left { "left" } else { "right" };
            match turn.kind {
                TurnKind::Hairpin => L::get(&format!("speech.hairpin_{side}")),
                TurnKind::Slow => L::get(&format!("speech.slow_{side}")),
                TurnKind::Medium => L::get(&format!("speech.medium_{side}")),
                _ if turn.flat() && turn.angle_deg < 45.0 => L::get(&format!("speech.kink_{side}")),
                _ => L::get(&format!("speech.fast_{side}")),
            }
        };
        let second_of_pair = turn.group_part > 1;

        // Where it lies: after a long straight, or as the first after the line.
        let mut place = String::new();
        let straight = previous(map, turn).map_or(0.0, |before| map.forward(before.end, turn.start));
        if turn.label() == 1 {
            place = format!(" {}", L::get("speech.after_line"));
        } else if straight >= 600.0 && !second_of_pair {
            place = format!(" {}", L::get("speech.after_straight"));
        }

        let number = L::get_args("speech.turn_lower", &[turn.label().into()]);
        match turn.name.as_deref() {
            Some(name) if !name.is_empty() => format!("{name}, {number}"),
            _ => format!("{number}, {what}{place}"),
        }
    }

    pub fn meters_text(m: f32) -> String {
        let m = m.abs();
        let said = if m < 5.0 {
            (m * 2.0).round_ties_even() / 2.0
        } else if m < 20.0 {
            m.round_ties_even()
        } else {
            (m / 5.0).round_ties_even() * 5.0
        };
        L::count("speech.meters", f64::from(said), &[custom_f32(said, "0.#").into()])
    }

    pub fn seconds_text(s: f32) -> String {
        let s = s.abs();
        if s < 0.075 {
            return L::get("speech.half_tenth");
        }
        if s < 0.95 {
            let tenths = (s * 10.0).round_ties_even() as i32;
            return if tenths <= 1 {
                L::get("speech.one_tenth")
            } else {
                L::count("speech.tenths", f64::from(tenths), &[words(tenths, Some("speech.tenths")).into()])
            };
        }
        // Said with a decimal ("1.0 seconds"): in Polish a number with a decimal takes the fraction form
        L::count("speech.seconds", f64::from(s) + 0.01, &[custom_f32(s, "0.0").into()])
    }

    pub fn lap_time_text(s: f32) -> String {
        if s <= 0.0 {
            return String::new();
        }
        let min = (s / 60.0) as i32;
        let sec = s - (min * 60) as f32;
        if min > 0 {
            format!("{min}:{}", custom_f32(sec, "00.0"))
        } else {
            custom_f32(sec, "0.0")
        }
    }

    /// A gear as spoken in the coach's language ("third").
    pub fn gear_word(gear: i32) -> String {
        ordinal(gear)
    }

    /// How long saying it takes roughly, for when there is no sound yet.
    pub fn estimate_seconds(text: &str) -> f32 {
        if dotnet::is_blank(text) {
            return 0.0;
        }
        let words = text.split(' ').filter(|w| !w.is_empty()).count();
        let pauses = text.chars().filter(|c| matches!(c, '.' | '!' | '?' | ',')).count();
        words as f32 * 0.34 + pauses as f32 * 0.18 + 0.2
    }
}

/// `map.Previous(turn)`: the turn before this one, round the lap. The turn is found by its number (the C# by the
/// object, and a turn that is not on the map counts as "before the first" there too).
fn previous<'a>(map: &'a TrackCornerMap, turn: &TrackTurn) -> Option<&'a TrackTurn> {
    let count = map.turns.len() as i64;
    if count == 0 {
        return None;
    }
    let index = map.index_of_number(turn.number).map_or(-1, |i| i as i64);
    let before = (index - 1 + count) % count;
    map.turns.get(usize::try_from(before).ok()?)
}

/// `value.ToString(format, L.Culture)` of a float with a custom format.
pub(crate) fn custom_f32(value: f32, format: &str) -> String {
    dotnet::f32_to_string(value, format, L::culture()).unwrap_or_default()
}

/// `value.ToString("0", L.Culture)`.
pub(crate) fn whole(value: f32) -> String {
    custom_f32(value, "0")
}

/// "{0} percent" of a rounded number, in the form the number asks for.
pub(crate) fn percent_text(value: f32) -> String {
    let rounded = value.round_ties_even();
    L::count("speech.percent", f64::from(rounded), &[whole(rounded).into()])
}

fn words(n: i32, for_key: Option<&str>) -> String {
    if (2..=9).contains(&n) {
        L::get(&L::number_key(n, for_key))
    } else {
        n.to_string()
    }
}

fn ordinal(n: i32) -> String {
    if (1..=8).contains(&n) {
        L::get(&format!("speech.ord.{n}"))
    } else {
        L::get_args("speech.ord.n", &[n.into()])
    }
}

/// A capital at the start of every sentence, also when a corner's name starts the sentence.
pub fn capitalize_sentences(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut start = true;
    for c in s.chars() {
        if start && dotnet::is_letter(c) {
            out.push(dotnet::to_upper_invariant(c));
            start = false;
            continue;
        }
        if matches!(c, '.' | '!' | '?') {
            start = true;
        } else if !dotnet::is_white_space(c) {
            start = false;
        }
        out.push(c);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::phrases::localization_service::{test_guard, LocalizationService};
    use pitcrew_core::championship::DotNetRandom;

    #[test]
    fn values_are_said_as_a_coach_says_them() {
        let _guard = test_guard();
        assert_eq!(CornerCoachPhrases::seconds_text(0.05), "half a tenth");
        assert_eq!(CornerCoachPhrases::seconds_text(0.1), "a tenth");
        assert_eq!(CornerCoachPhrases::seconds_text(-0.3), "three tenths");
        assert_eq!(CornerCoachPhrases::seconds_text(1.25), "1.3 seconds");
        assert_eq!(CornerCoachPhrases::meters_text(3.3), "3.5 metres");
        assert_eq!(CornerCoachPhrases::meters_text(12.4), "12 metres");
        assert_eq!(CornerCoachPhrases::meters_text(43.0), "45 metres");
        assert_eq!(CornerCoachPhrases::lap_time_text(97.84), "1:37.8");
        assert_eq!(CornerCoachPhrases::lap_time_text(59.96), "60.0");
        assert_eq!(CornerCoachPhrases::lap_time_text(0.0), "");
        assert_eq!(CornerCoachPhrases::gear_word(3), "third");
        assert_eq!(CornerCoachPhrases::gear_word(9), "9th");
        assert_eq!(CornerCoachPhrases::value(&CoachArg::Times(2)), "twice");
        assert_eq!(CornerCoachPhrases::value(&CoachArg::Times(4)), "four times");
        assert_eq!(CornerCoachPhrases::value(&CoachArg::Kph(0.2)), "1 kilometres an hour");
        assert_eq!(CornerCoachPhrases::value(&CoachArg::Text("Eau Rouge".into())), "Eau Rouge");
        LocalizationService::set_app_language("nl");
        assert_eq!(CornerCoachPhrases::lap_time_text(97.84), "1:37,8");
        assert_eq!(capitalize_sentences("eau rouge is flat. écoute! «ok»"), "Eau rouge is flat. Écoute! «ok»");
        let estimate = CornerCoachPhrases::estimate_seconds("Brake later, into turn five.");
        assert!((estimate - (5.0 * 0.34 + 2.0 * 0.18 + 0.2)).abs() < 1e-5);
        assert_eq!(CornerCoachPhrases::estimate_seconds("  "), 0.0);
    }

    #[test]
    fn a_message_keeps_the_words_it_got_the_first_time() {
        let _guard = test_guard();
        let responses = Arc::new(ResponseManager::new(DotNetRandom::new(3)));
        responses
            .load_built_in(r#"{"en": {"Jack": {"a": ["one {0}.", "two {0}.", "three {0}.", "four {0}."], "b": ["and b."], "bad": ["{1}"]}}}"#)
            .unwrap();
        let phrases = CornerCoachPhrases::new(Arc::clone(&responses));
        let mut message = CoachMessage::with(1, "t")
            .add("a", vec![CoachArg::Seconds(0.3)])
            .add("bad", vec![CoachArg::Seconds(0.3)])
            .add("b", vec![]);
        let first = phrases.text(&message);
        assert!(first.ends_with("three tenths. And b."), "{first}");
        for _ in 0..5 {
            assert_eq!(phrases.text(&message), first);
        }
        message.phrases.remove(0);
        assert_eq!(phrases.text(&message), "And b.");
        // Another language: made anew
        responses.set_language("nl");
        assert_eq!(phrases.text(&message), "And b.");
        assert_eq!(phrases.cue_text(CueWord::Brake), "");
    }
}
