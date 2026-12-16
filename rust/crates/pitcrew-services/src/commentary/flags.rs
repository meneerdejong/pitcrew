//! Port of `RaceCommentary.cs`, "Vlaggen": yellow, double yellow, red, blue and the green after a caution.

use pitcrew_core::models::{FlagColour, TelemetryData};

use super::clock::{self, Ticks};
use super::race_commentary::{Deliver, Late, RaceCommentary};
use super::speaking::Arg;

impl RaceCommentary {
    pub(super) fn watch_flags(&mut self, t: &TelemetryData, now: Ticks) {
        let flag = t.highest_flag;
        if flag == self.last_flag {
            return;
        }
        if clock::seconds(now - self.last_flag_said) < 30.0 {
            return;
        }
        let previous = self.last_flag;
        self.last_flag = flag;

        match flag {
            FlagColour::Yellow | FlagColour::DoubleYellow => {
                let double = flag == FlagColour::DoubleYellow;
                let trigger = if double {
                    "flag_double_yellow"
                } else {
                    "flag_yellow"
                };
                self.last_flag_said = now;
                // A short wait: the flag often comes before the tracker sees the incident. With a name in it the
                // flag covers the incident itself too.
                self.add(
                    "flag",
                    if double { 7 } else { 6 },
                    false,
                    8.0,
                    Deliver::FlagYellow {
                        trigger: trigger.to_string(),
                        double,
                    },
                    2.5,
                    None,
                );
            }
            FlagColour::Red => {
                self.last_flag_said = now;
                self.add("flag", 9, false, 15.0, Deliver::FlagRed, 0.0, None);
            }
            // In a race only: in practice and qualifying it is a faster car on a lap, not "the leaders coming
            // through to lap them". Jack says the flag to the driver either way.
            FlagColour::Blue
                if self.is_race()
                    && !(self.replay_viewing && t.viewing_other_car)
                    && self.cooldown("flag_blue", 180.0) =>
            {
                self.last_flag_said = now;
                self.add(
                    "flag",
                    2,
                    true,
                    8.0,
                    Deliver::plain("flag_blue", vec![Late::Me], None),
                    0.0,
                    None,
                );
            }
            // Green only when Fred named the yellow (or red) flag too: otherwise "racing again" comes from nowhere.
            FlagColour::Green
                if matches!(
                    previous,
                    FlagColour::Yellow | FlagColour::DoubleYellow | FlagColour::Red
                ) && self.caution_said =>
            {
                self.last_flag_said = now;
                self.caution_said = false;
                self.add(
                    "flag",
                    3,
                    false,
                    8.0,
                    Deliver::plain("flag_green", vec![], None),
                    0.0,
                    None,
                );
            }
            _ => {}
        }
    }

    pub(super) fn say_flag_yellow(&mut self, trigger: &str, double: bool) -> bool {
        let now = self.now();
        let recent = self
            .last_incident
            .clone()
            .filter(|(_, _, at)| clock::seconds(now - *at) < 15.0);
        // The yellow for the player's own spin or off: Fred has just called that (or the flag line now says it
        // instead)
        if let Some((name, _, _)) = &recent {
            if *name == self.player && !self.player.is_empty() {
                let before = self.moments.len();
                self.moments.retain(|m| m.key != "player-off");
                if self.moments.len() == before {
                    return false;
                }
            }
        }
        let text = match &recent {
            Some((name, position, _)) => self.line(
                &format!("{trigger}_named"),
                &[Arg::Who(name.clone()), Arg::Int(*position)],
            ),
            None => self.line(trigger, &[]),
        };
        let ed = self.ed(
            if double { 0.6 } else { 0.4 },
            &format!("{trigger}_ed"),
            vec![],
        );
        if !self.fred(trigger, text, ed) {
            return false;
        }
        if let Some((name, _, _)) = recent {
            let key = format!("incident:{name}");
            self.moments.retain(|m| m.key != key);
        }
        self.caution_said = true;
        true
    }
}
