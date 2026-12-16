//! Port of `Coaching/SpeechTopics.cs`.

use std::collections::HashMap;

use super::text::is_letter_or_digit;

/// What has just been said, by which coach, so a second coach does not say it again: Max calls a rival into the pits,
/// and Fred's "pit stop for ..." and Carlo's "the car ahead has boxed" about the same car are dropped (and the other
/// way round: whoever says it first owns it). A topic is a short key ("pit-in:Bas Hendriks", "hazard:slow"); a whole
/// line is a topic too, so two coaches never say the very same words within [`Self::TEXT_SECONDS`].
///
/// A coach may repeat himself: his own cooldowns decide that. Pure, with a clock passed in (seconds).
#[derive(Debug, Clone, Default)]
pub struct SpeechTopics {
    /// By topic, whatever its capitals: when it was said, and by whom.
    said: HashMap<String, (f64, String)>,
}

impl SpeechTopics {
    /// A topic belongs to the coach who said it this long.
    pub const TOPIC_SECONDS: f64 = 60.0;
    pub const TEXT_SECONDS: f64 = 20.0;

    /// Something slow, stopped or crashed on the track ahead (Max's hazard calls and the slow-car flag).
    pub const HAZARD_AHEAD: &'static str = "hazard:ahead";
    /// A faster car coming up behind (Max's call and the blue flag).
    pub const FASTER_BEHIND: &'static str = "faster:behind";

    pub fn new() -> Self {
        Self::default()
    }

    pub fn reset(&mut self) {
        self.said.clear();
    }

    /// Someone else said this within the window ([`Self::TOPIC_SECONDS`] in the C# default).
    pub fn taken_by_other(&self, topic: &str, coach: &str, now: f64, window: f64) -> bool {
        self.said
            .get(&fold(topic))
            .is_some_and(|(at, by)| now - at < window && fold(by) != fold(coach))
    }

    /// The coach may say it (nobody else did within the window), and it is now his. False: drop the line.
    pub fn try_claim(&mut self, topic: &str, coach: &str, now: f64, window: f64) -> bool {
        if self.taken_by_other(topic, coach, now, window) {
            return false;
        }
        self.said.insert(fold(topic), (now, coach.to_string()));
        if self.said.len() > 200 {
            self.said.retain(|_, (at, _)| !(now - *at > Self::TOPIC_SECONDS * 2.0));
        }
        true
    }

    /// [`try_claim`](Self::try_claim) with the window of a topic.
    pub fn try_claim_topic(&mut self, topic: &str, coach: &str, now: f64) -> bool {
        self.try_claim(topic, coach, now, Self::TOPIC_SECONDS)
    }

    /// The same words from another coach within [`Self::TEXT_SECONDS`]: false.
    pub fn try_claim_text(&mut self, text: &str, coach: &str, now: f64) -> bool {
        text.trim().is_empty() || self.try_claim(&format!("text:{}", normalise(text)), coach, now, Self::TEXT_SECONDS)
    }

    /// The topic of a driver going into the pits.
    pub fn pit_in(driver: &str) -> String {
        format!("pit-in:{driver}")
    }

    /// ... and coming out.
    pub fn pit_out(driver: &str) -> String {
        format!("pit-out:{driver}")
    }

    /// Anyone, the same coach too, said this within the window: for one coach's two ways of saying the same thing
    /// (Max's "slow car ahead" and the slow-car flag).
    pub fn said_within(&self, topic: &str, now: f64, window: f64) -> bool {
        self.said.get(&fold(topic)).is_some_and(|(at, _)| now - at < window)
    }
}

/// `StringComparer.OrdinalIgnoreCase`: the same whatever the capitals.
fn fold(s: &str) -> String {
    s.to_uppercase()
}

fn normalise(text: &str) -> String {
    text.chars().filter(|&c| is_letter_or_digit(c) || c == ' ').collect::<String>().trim().to_lowercase()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn whoever_says_it_first_owns_the_topic_for_a_minute() {
        let mut topics = SpeechTopics::new();
        let pit = SpeechTopics::pit_in("Bas Hendriks");
        assert_eq!(pit, "pit-in:Bas Hendriks");
        assert_eq!(SpeechTopics::pit_out("Bas Hendriks"), "pit-out:Bas Hendriks");
        assert!(topics.try_claim_topic(&pit, "Jack", 100.0));
        assert!(!topics.try_claim_topic("PIT-IN:bas hendriks", "Fred", 130.0), "taken, whatever the capitals");
        assert!(topics.taken_by_other(&pit, "Carlo", 159.9, SpeechTopics::TOPIC_SECONDS));
        assert!(!topics.taken_by_other(&pit, "jack", 130.0, SpeechTopics::TOPIC_SECONDS), "a coach may repeat himself");
        assert!(topics.try_claim_topic(&pit, "Jack", 130.0), "and that renews his claim");
        assert!(!topics.try_claim_topic(&pit, "Fred", 189.0));
        assert!(topics.try_claim_topic(&pit, "Fred", 190.0), "after the window it is anyone's");
        assert!(!topics.try_claim_topic(&pit, "Jack", 200.0));
        assert!(topics.said_within(&pit, 200.0, 30.0) && !topics.said_within(&pit, 230.0, 30.0));
        assert!(!topics.said_within(SpeechTopics::HAZARD_AHEAD, 200.0, 30.0));
        topics.reset();
        assert!(topics.try_claim_topic(&pit, "Jack", 200.0));
    }

    #[test]
    fn two_coaches_never_say_the_same_words_within_twenty_seconds() {
        let mut topics = SpeechTopics::new();
        assert!(topics.try_claim_text("Yellow flag, sector two!", "Carlo", 10.0));
        assert!(!topics.try_claim_text("  yellow flag sector two ", "Fred", 25.0), "the same words, whatever the marks");
        assert!(topics.try_claim_text("Yellow flag, sector two!", "Fred", 30.0));
        assert!(topics.try_claim_text("", "Fred", 30.0) && topics.try_claim_text("   ", "Carlo", 30.0), "nothing is no claim");
    }

    #[test]
    fn old_topics_are_forgotten_once_there_are_many() {
        let mut topics = SpeechTopics::new();
        for i in 0..200 {
            assert!(topics.try_claim_topic(&format!("topic {i}"), "Jack", i as f64));
        }
        assert!(topics.said_within("topic 0", 1000.0, 5000.0));
        // The 201st at 300 s: everything older than two minutes goes
        assert!(topics.try_claim_topic("one more", "Jack", 300.0));
        assert!(!topics.said_within("topic 0", 300.0, 5000.0));
        assert!(!topics.said_within("topic 179", 300.0, 5000.0));
        assert!(topics.said_within("topic 180", 300.0, 5000.0));
    }
}
