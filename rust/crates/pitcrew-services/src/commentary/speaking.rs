//! Port of `RaceCommentary.cs`, "Spreken": how a line is picked, filled in and said, and how names, places, gaps
//! and the track are worded.

use std::collections::VecDeque;

use pitcrew_core::championship::dotnet::{eq_ignore_case, is_white, starts_with_ignore_case};
use pitcrew_core::coaching::driver_names::DriverNames;
use pitcrew_core::coaching::spoken_names::SpokenNames;
use pitcrew_core::models::TelemetryData;

use super::clock;
use super::race_commentary::RaceCommentary;
use super::stand_ins::PhraseValue;
use super::text;

/// After this long without a mention the full name again (seconds).
const FULL_NAME_AGAIN: f64 = 240.0;

/// A value handed to a line. The C# passes `object`s: a `Who`, a `Pos`, a `Seconds`, a `LapTimeValue`, a whole
/// number or a text.
#[derive(Debug, Clone, PartialEq)]
pub(super) enum Arg {
    /// A driver: becomes his name when said (the surname, the player in full the first time).
    Who(String),
    /// A place. In a multiclass race the place in the class, with the class ("P4 in GT4"); otherwise the number.
    Pos(i32, String),
    /// A gap or a difference in seconds.
    Secs(f32),
    /// A lap time.
    Lap(f32),
    Int(i32),
    Text(String),
}

/// Fred's second sentence, the analysis after the moment (Ed's answer until 23 October 2026, hence the name).
#[derive(Debug, Clone, PartialEq)]
pub(super) struct EdReply {
    pub(super) trigger: String,
    pub(super) args: Vec<Arg>,
}

impl RaceCommentary {
    pub(super) fn ed(&mut self, chance: f64, trigger: &str, args: Vec<Arg>) -> Option<EdReply> {
        if self.random.next_double() < chance {
            Some(EdReply {
                trigger: trigger.to_string(),
                args,
            })
        } else {
            None
        }
    }

    /// Fred says it, with the analysis after it when there is one (`reply`, what Ed answered): in one utterance, so
    /// nobody talks in between and no gap is waited for.
    pub(super) fn fred(&mut self, trigger: &str, text: String, reply: Option<EdReply>) -> bool {
        if is_white(&text) {
            return false;
        }
        let mut text = text;
        if let Some(reply) = reply {
            let more = self.line(&reply.trigger, &reply.args);
            if !more.is_empty() {
                text = format!("{} {}", text.trim_end(), more);
            }
        }
        if !self.air.say(&text, "Fred", trigger) {
            return false;
        }

        self.remember(&text);
        let now = self.now();
        self.last_fred = now;
        self.said_at.insert(trigger.to_string(), now);
        true
    }

    /// Is it long enough ago that Fred said this?
    pub(super) fn cooldown(&self, trigger: &str, seconds: f64) -> bool {
        match self.said_at.get(trigger) {
            Some(at) => clock::seconds(self.now() - *at) >= seconds,
            None => true,
        }
    }

    fn remember(&mut self, text: &str) {
        self.recent_lines.push_back(text.to_string());
        while self.recent_lines.len() > 12 {
            self.recent_lines.pop_front();
        }
    }

    /// A text for this event, filled in. Not the same variant as the times before.
    pub(super) fn line(&mut self, trigger: &str, args: &[Arg]) -> String {
        const PERSONA: &str = "Fred";
        let values: Vec<PhraseValue> = args.iter().map(|a| self.resolve(a)).collect();
        let key = format!("{PERSONA}:{trigger}");
        let recent: VecDeque<String> = self.recent_templates.get(&key).cloned().unwrap_or_default();

        let mut text = String::new();
        let mut chosen = String::new();
        for attempt in 0..6 {
            let template = self.lines.random_response(PERSONA, trigger);
            if template.is_empty() {
                // the C# made the (empty) list of recent variants before it asked
                self.recent_templates.entry(key).or_default();
                return String::new();
            }
            text = self.fill(&template, &values);
            // A variant written for a car without a name ("A spin for the car in P{1}!") is not for a driver whose
            // name is known.
            let nameless = attempt < 5
                && matches!(args.first(), Some(Arg::Who(name)) if !name.is_empty())
                && !template.contains("{0}");
            let fresh = !recent.contains(&template) && !self.recent_lines.contains(&text);
            chosen = template;
            if nameless {
                continue;
            }
            if text.is_empty() || fresh {
                break;
            }
        }
        let recent = self.recent_templates.entry(key).or_default();
        recent.push_back(chosen);
        while recent.len() > 2 {
            recent.pop_front();
        }
        text
    }

    fn resolve(&mut self, value: &Arg) -> PhraseValue {
        match value {
            Arg::Who(name) => PhraseValue::Text(self.name(name)),
            Arg::Pos(value, class) if !class.is_empty() => PhraseValue::Text(self.lines.text(
                "speech.class_pos",
                &[PhraseValue::Int(*value), PhraseValue::Text(class.clone())],
            )),
            Arg::Pos(value, _) => PhraseValue::Int(*value),
            Arg::Secs(s) if *s >= 0.95 && *s < 1.05 => {
                PhraseValue::Text(self.lines.text("speech.a_second", &[]))
            }
            Arg::Secs(s) => PhraseValue::Text(self.lines.seconds_text(*s)),
            Arg::Lap(s) => PhraseValue::Text(self.lines.lap_time_text(*s)),
            Arg::Int(n) => PhraseValue::Int(*n),
            Arg::Text(s) => PhraseValue::Text(s.clone()),
        }
    }

    /// `Fill`: the template with its values, white squeezed, sentences capitalised, counted nouns agreed; "" when
    /// the template asks for a value that is not there.
    fn fill(&self, template: &str, values: &[PhraseValue]) -> String {
        match text::format(template, values) {
            Some(filled) => {
                let squeezed = text::squeeze_white(&filled);
                self.lines
                    .agree(&text::capitalize_sentences(squeezed.trim()))
            }
            None => String::new(),
        }
    }

    /// Two texts after each other. Then it is no single recorded sentence any more: the recording (when there is
    /// one) does not fit.
    pub(super) fn join(&mut self, parts: &[String]) -> String {
        let list: Vec<&str> = parts
            .iter()
            .filter(|p| !is_white(p))
            .map(String::as_str)
            .collect();
        if list.len() > 1 {
            self.lines.forget_last_choice();
        }
        list.join(" ")
    }

    pub(super) fn me(&self) -> Arg {
        Arg::Who(self.player.clone())
    }

    /// "Fred, how's the race?" (talk-back): the leader and the driver's place, in Fred's words; "" without a place.
    pub fn status_line(&mut self, leader: &str, position: i32) -> String {
        if position == 1 {
            return self.line("talk_race_status_lead", &[self.me()]);
        }
        if position <= 0 {
            return String::new();
        }
        // The leader not in the game's list (it may hold fewer cars than the race): the driver's place alone
        if leader.is_empty() {
            return self.line(
                "talk_race_status_place",
                &[self.me(), Arg::Text(format!("P{position}"))],
            );
        }
        self.line(
            "talk_race_status",
            &[
                Arg::Who(leader.to_string()),
                self.me(),
                Arg::Text(format!("P{position}")),
            ],
        )
    }

    /// "Fred, who has the fastest lap?" (talk-back): the driver and the time, the player in the third person.
    pub fn fastest_line(&mut self, full_name: &str, time: f32, player: bool) -> String {
        if time <= 0.0 {
            return self.line("talk_fastest_lap_none", &[]);
        }
        let who = if player {
            self.me()
        } else {
            Arg::Who(full_name.to_string())
        };
        self.line("talk_fastest_lap", &[who, Arg::Lap(time)])
    }

    /// A stored car (a record) as it is said: the display name when it is the car on track.
    pub(super) fn spoken_car(&self, car: &str) -> String {
        if eq_ignore_case(car, &self.car) {
            self.car_spoken.clone()
        } else {
            SpokenNames::car(car, "")
        }
    }

    /// A name as a commentator says it: other drivers by the surname, the player in full the first time - unless
    /// two drivers share the surname.
    fn name(&mut self, full: &str) -> String {
        if is_white(full) {
            return if !self.car.is_empty() {
                self.lines.text(
                    "speech.the_car_named",
                    &[PhraseValue::Text(self.car_spoken.clone())],
                )
            } else {
                self.lines.text("speech.the_car", &[])
            };
        }
        let full = full.trim();
        // A name the player chose for himself that is not his own name (a nickname) is said as he chose it. His own
        // name is said like any driver's: in full the first time, by the surname after.
        let chosen = self.player_spoken_name.trim();
        if !self.player.is_empty()
            && eq_ignore_case(full, self.player.trim())
            && !chosen.is_empty()
            && !eq_ignore_case(chosen, full)
        {
            return chosen.to_string();
        }
        let now = self.now();
        let known = self
            .mentioned
            .get(full)
            .is_some_and(|at| clock::seconds(now - *at) < FULL_NAME_AGAIN);
        self.mentioned.insert(full.to_string(), now);
        if !known && full == self.player {
            return full.to_string();
        }

        let surname = Self::surname(full);
        let clash = self
            .field()
            .iter()
            .any(|d| d.name.trim() != full && Self::surname(&d.name) == surname);
        if clash {
            full.to_string()
        } else {
            surname
        }
    }

    /// "André de Jong" becomes "de Jong", "Max Verstappen" becomes "Verstappen".
    pub fn surname(full: &str) -> String {
        DriverNames::surname(full)
    }

    /// "... at Turn 5!" when the corner is known, in the first sentence: that says what happened.
    pub(super) fn at_corner(&self, text: String, lap_distance: f32) -> String {
        let corner = self
            .corner_name
            .as_ref()
            .map(|f| f(lap_distance))
            .unwrap_or_default();
        if corner.is_empty() || text.is_empty() {
            return text;
        }
        let at = format!(
            " {}",
            self.lines
                .text("speech.at_corner", &[PhraseValue::Text(corner)])
        );
        match text.find(['!', '.', '?']) {
            Some(end) => format!("{}{}{}", &text[..end], at, &text[end..]),
            None => text + &at,
        }
    }

    /// The track's name to say. AMS2 sometimes gives internal names ("ImolaAMS2", "Imola_GP_2018"); the translated
    /// name is better then. The full name and the short one.
    pub(super) fn track_label(&self, t: &TelemetryData) -> (String, String) {
        let track = clean(if !is_white(&t.translated_track_name) {
            &t.translated_track_name
        } else {
            &t.track_name
        });
        let mut layout = clean(if !is_white(&t.translated_track_variation) {
            &t.translated_track_variation
        } else {
            &t.track_variation
        });
        if track.is_empty() {
            let circuit = self.lines.text("speech.the_circuit", &[]);
            return (circuit, self.lines.text("speech.the_circuit", &[]));
        }
        if starts_with_ignore_case(&layout, &track) {
            let cut: usize = layout
                .chars()
                .take(track.chars().count())
                .map(char::len_utf8)
                .sum();
            layout = layout[cut..].trim().to_string();
        }
        if layout.is_empty() {
            (track.clone(), track)
        } else {
            let full = self.lines.text(
                "speech.track_layout",
                &[PhraseValue::Text(track.clone()), PhraseValue::Text(layout)],
            );
            (full, track)
        }
    }
}

/// `Clean`: underscores to spaces, a trailing "AMS2" off, white squeezed.
fn clean(s: &str) -> String {
    if is_white(s) {
        return String::new();
    }
    let mut s = s.replace('_', " ");
    // Regex.Replace(s, @"\s*AMS2\s*$", "", IgnoreCase)
    let end = s.trim_end();
    let chars: Vec<char> = end.chars().collect();
    if chars.len() >= 4 {
        let tail: String = chars[chars.len() - 4..].iter().collect();
        if tail.eq_ignore_ascii_case("ams2") {
            let head: String = chars[..chars.len() - 4].iter().collect();
            s = head.trim_end().to_string();
        }
    }
    text::squeeze_white(&s).trim().to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_track_name_is_cleaned_for_saying() {
        assert_eq!(clean("Imola_GP_2018"), "Imola GP 2018");
        assert_eq!(clean("ImolaAMS2"), "Imola");
        assert_eq!(clean("Spa  Francorchamps ams2  "), "Spa Francorchamps");
        assert_eq!(clean("   "), "");
    }
}
