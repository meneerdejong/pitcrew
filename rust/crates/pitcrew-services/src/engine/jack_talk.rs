//! Port of `CoachingEngine.JackTalk.cs`: the driver talks to Jack on the voice-note button. The corner coach does the
//! work (its talk part); a new corner is announced by the corner coach itself, the short answers come from here.

use pitcrew_core::coaching::{CoachMode, CornerAsk, CornerAskKind, CornerRequestResult, TalkBack, TalkBackAsk, TalkBackRequest};
use pitcrew_core::models::SessionState;

use crate::phrases::dotnet::FmtArg;
use crate::phrases::CornerCoachPhrases;

use super::core::safe_format;
use super::CoachingEngine;

impl CoachingEngine {
    /// A corner request or a traffic report. Returns what happened (for the note's log), or "" when Jack did not
    /// answer.
    pub fn tell_jack(&mut self, r: &TalkBackRequest) -> String {
        self.pump();
        if !self.jack_enabled() {
            return String::new();
        }
        self.sync();
        let said = match (r.ask, &r.corner) {
            (TalkBackAsk::Traffic, _) => self.jack_traffic(),
            (TalkBackAsk::NoTraffic, _) => self.jack_no_traffic(),
            (TalkBackAsk::Gear, _) => self.jack_gear(),
            (TalkBackAsk::Corner, Some(ask)) => self.jack_corner(ask),
            _ => String::new(),
        };
        self.after_corner_coach();
        said
    }

    pub(super) fn race_session_now(&self) -> bool {
        matches!(self.session_type, SessionState::Race | SessionState::FormationLap)
    }

    fn jack_traffic(&mut self) -> String {
        let (passes, focus) = self.corner_coach.as_mut().map_or((0, None), |c| c.note_traffic());
        self.sync_log(format!(
            "TalkBack: traffic, {passes} corner passes not counted{}",
            focus.as_ref().map(|f| format!(", focus T{} among them", f.label())).unwrap_or_default()
        ));
        if self.race_session_now() {
            self.jack_says("talk_traffic_race", &[])
        } else if let Some(focus) = focus {
            self.jack_says("talk_traffic_corner", &[CornerCoachPhrases::short_name(&focus).into()])
        } else {
            self.jack_says("talk_traffic", &[])
        }
    }

    /// "Traffic did not hinder me": the passes Jack threw away as traffic count; "" (a note) when there were none.
    fn jack_no_traffic(&mut self) -> String {
        let (passes, focus) = self.corner_coach.as_mut().map_or((0, None), |c| c.note_no_traffic());
        self.sync_log(format!(
            "TalkBack: no traffic, {passes} corner passes counted again{}",
            focus.as_ref().map(|f| format!(", focus T{} among them", f.label())).unwrap_or_default()
        ));
        if passes == 0 {
            return String::new();
        }
        match focus {
            Some(focus) => self.jack_says("talk_no_traffic_corner", &[CornerCoachPhrases::short_name(&focus).into()]),
            None => self.jack_says("talk_no_traffic", &[]),
        }
    }

    /// "What about the gear?": the gear of the best pass in the corner worked on (or the last one driven), and of the
    /// last pass when that was another. With two gears he says the speed through the middle is what counts.
    fn jack_gear(&mut self) -> String {
        let now = self.corner_coach.as_ref().and_then(|c| c.gear_now());
        self.sync_log(format!(
            "TalkBack: gear, {}",
            now.as_ref().map_or("no corner".to_string(), |(t, b, l)| format!("T{} best {b} last {l}", t.label()))
        ));
        let Some((turn, best, last)) = now.filter(|(_, best, _)| *best > 0) else {
            return self.jack_says("talk_gear_none", &[]);
        };
        let name = CornerCoachPhrases::short_name(&turn);
        if last > 0 && last != best {
            self.jack_says(
                "talk_gear_other",
                &[name.into(), CornerCoachPhrases::gear_word(best).into(), CornerCoachPhrases::gear_word(last).into()],
            )
        } else {
            self.jack_says("talk_gear", &[name.into(), CornerCoachPhrases::gear_word(best).into()])
        }
    }

    fn jack_corner(&mut self, ask: &CornerAsk) -> String {
        if self.race_session_now() {
            return self.jack_says("talk_corner_race", &[]);
        }
        let map = self
            .corner_coach
            .as_ref()
            .filter(|c| c.mode() == CoachMode::Technique)
            .and_then(|c| c.map())
            .filter(|m| !m.provisional)
            .cloned();
        let Some(map) = map else {
            return self.jack_says("talk_corner_no_map", &[]);
        };
        let mut wanted = None;
        if ask.kind != CornerAskKind::Another {
            wanted = TalkBack::turn_for(ask, &map).cloned();
            // A name no corner has is probably no corner at all ("let's work on my braking"): it stays a note
            if wanted.is_none() {
                return if ask.kind == CornerAskKind::Named { String::new() } else { self.jack_says("talk_corner_unknown", &[]) };
            }
        }
        let result = self.corner_coach.as_mut().map_or(CornerRequestResult::NoMap, |c| c.request_corner(wanted.as_ref()));
        self.sync_log(format!(
            "TalkBack: corner {}{} -> {result:?}",
            ask.kind.name(),
            wanted.as_ref().map(|w| format!(" T{}", w.label())).unwrap_or_default()
        ));
        match (result, &wanted) {
            (CornerRequestResult::Already, Some(wanted)) => {
                self.jack_says("talk_corner_already", &[CornerCoachPhrases::short_name(wanted).into()])
            }
            (CornerRequestResult::NotTeaching | CornerRequestResult::NoMap, _) => self.jack_says("talk_corner_no_map", &[]),
            (CornerRequestResult::Calm, _) => self.jack_says("talk_corner_calm", &[]),
            (CornerRequestResult::Late, _) => self.jack_says("talk_corner_late", &[]),
            // The corner coach says the rest in its own words, before the lines that wait
            _ => format!("Corner {result:?}"),
        }
    }

    /// A short answer of Jack's. Returns what he said, or "".
    fn jack_says(&mut self, trigger: &str, args: &[FmtArg]) -> String {
        let template = self.response("Jack", trigger);
        if template.is_empty() {
            return String::new();
        }
        let text = if args.is_empty() { template } else { safe_format(&template, args).unwrap_or_default() };
        if self.say_reply(&text, "Jack") {
            text
        } else {
            String::new()
        }
    }
}
