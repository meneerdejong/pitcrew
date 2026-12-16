//! Port of `CoachingEngine.Chat.cs`: talking with the coaches. Carlo's answers come from `TalkBack::carlo_answer` with
//! the facts of `talk_back_facts_now`; here are Jack's questions about the driving, Fred's look at the race, and what
//! any coach says back to thanks, a radio check, a feeling.

use pitcrew_core::coaching::{CoachArg, CoachMessage, TalkBack, TalkBackAsk, TalkBackRequest};
use pitcrew_core::models::TelemetryData;

use crate::phrases::CornerCoachPhrases;

use super::CoachingEngine;

/// "Stop telling me that" is about a line said this recently (seconds).
const MUTE_WINDOW_SECONDS: f64 = 30.0;

/// Calls that stay whatever the driver says: fuel and box calls that cannot wait, damage and punctures, flags,
/// rejoining traffic. (The spotter and the off-track safety calls cannot be muted at all: they do not go through
/// `speak`.)
const KEEP_TALKING_PARTS: [&str; 11] =
    ["critical", "box_now", "box_in", "fcy_box", "rain_box", "puncture", "damage", "flag", "fuel_low", "stay_out_impossible", "rejoin"];

fn keeps_talking(key: &str) -> bool {
    KEEP_TALKING_PARTS.iter().any(|part| key.contains(part))
}

fn is_persona(coach: &str) -> bool {
    matches!(coach, "Jack" | "Carlo" | "Fred")
}

impl CoachingEngine {
    pub(super) fn chat_lap_completed(&mut self, lap_time: f32, lap_number: i32, valid: bool) {
        if lap_time <= 0.0 || self.drift_mode {
            return;
        }
        self.chat_laps.push((lap_number, lap_time, valid));
        if self.chat_laps.len() > 100 {
            self.chat_laps.remove(0);
        }
    }

    pub(super) fn chat_tick(&mut self, t: &TelemetryData) {
        let now = self.wall_now();
        if self.chat_rain.back().is_none_or(|(at, _)| now - at >= 2.0) {
            self.chat_rain.push_back((now, t.rain_density));
        }
        while self.chat_rain.front().is_some_and(|(at, _)| now - at > 120.0) {
            self.chat_rain.pop_front();
        }
    }

    pub(super) fn reset_chat(&mut self) {
        self.chat_laps.clear();
        self.chat_rain.clear();
        let mut core = self.core();
        core.muted.clear();
        core.last_spoken.clear();
    }

    /// "Stop telling me that", "I know": the last line (of the coach named), said in the last 30 s, is not said again
    /// this session, and that coach says so. A call that keeps talking stays, and he says that too. Fred's commentary
    /// only when he is named: unnamed, the driver means a coach talking to him. Returns what was said, or "".
    pub fn mute_last(&mut self, named: &str) -> String {
        self.pump();
        let mut lines: Vec<(String, String, f64)> = self.core().last_spoken.clone();
        if let Some(voice) = self.corner_coach.as_ref().map(|c| c.output()) {
            if let Some(key) = voice.last_key() {
                lines.push(("Jack".to_string(), key.to_string(), voice.last_line()));
            }
        }
        let now = self.speech_now();
        let mut last: Option<&(String, String, f64)> = None;
        for line in lines
            .iter()
            .filter(|l| now - l.2 <= MUTE_WINDOW_SECONDS && if named.is_empty() { l.0 != "Fred" } else { l.0 == named })
        {
            if last.is_none_or(|best| line.2 > best.2) {
                last = Some(line);
            }
        }
        let coach = match last {
            Some(line) => line.0.clone(),
            None if !named.is_empty() => named.to_string(),
            None => self.answerer_for("", ""),
        };
        let answer = match last {
            None => "talk_mute_none",
            Some(line) if keeps_talking(&line.1) => "talk_mute_cant",
            Some(_) => "talk_mute_ok",
        };
        if let (Some(line), "talk_mute_ok") = (last, answer) {
            self.core().muted.insert(line.1.clone());
        }
        self.sync_log(format!("TalkBack: mute {} ({coach}) -> {answer}", last.map_or("nothing", |l| l.1.as_str())));
        if coach.is_empty() || !self.coach_on(&coach) {
            return String::new();
        }
        let text = self.response(&coach, answer);
        if !text.is_empty() && self.say_reply(&text, &coach) {
            text
        } else {
            String::new()
        }
    }

    /// A coach's talk-back line by its trigger ("talk_ai_wait"), said as an answer. Returns it, or "".
    pub fn say_talk_line(&mut self, coach: &str, trigger: &str) -> String {
        if !self.coach_on(coach) {
            return String::new();
        }
        let text = self.response(coach, trigger);
        if !text.is_empty() && self.say_reply(&text, coach) {
            text
        } else {
            String::new()
        }
    }

    /// Rain against a minute ago or more: +1 heavier, -1 easing, 0 the same (or not enough to tell).
    pub(super) fn rain_trend_now(&self, rain: f32) -> i32 {
        let now = self.wall_now();
        let Some((_, old)) = self.chat_rain.iter().find(|(at, _)| now - at >= 60.0) else {
            return 0;
        };
        let d = rain - old;
        if d >= 0.03 {
            1
        } else if d <= -0.03 {
            -1
        } else {
            0
        }
    }

    pub(super) fn chat_last_lap(&self) -> f32 {
        self.chat_laps.last().map_or(0.0, |l| l.1)
    }

    pub(super) fn chat_best_lap(&self) -> f32 {
        let valid: Vec<f32> = self.chat_laps.iter().filter(|l| l.2).map(|l| l.1).collect();
        if valid.is_empty() {
            0.0
        } else {
            valid.into_iter().fold(f32::MAX, f32::min)
        }
    }

    /// The average of the last three valid laps (fewer at the start).
    pub(super) fn chat_recent_average(&self) -> f32 {
        let valid: Vec<f32> = self.chat_laps.iter().filter(|l| l.2).map(|l| l.1).collect();
        let last = &valid[valid.len().saturating_sub(3)..];
        if last.is_empty() {
            0.0
        } else {
            (last.iter().map(|&v| f64::from(v)).sum::<f64>() / last.len() as f64) as f32
        }
    }

    /// Jack on the driving: how it goes, where the time is, where to brake, the last lap, what to work on. Returns
    /// what he said ("" when he did not answer: then it stays a note).
    pub fn ask_jack(&mut self, r: &TalkBackRequest) -> String {
        self.pump();
        if !self.jack_enabled() {
            return String::new();
        }
        // How it goes needs only the laps; the corner questions need the corner coach
        if self.corner_coach.is_none() && r.ask != TalkBackAsk::HowAmIDoing {
            return String::new();
        }
        let (last, best) = (self.chat_last_lap(), self.chat_best_lap());
        let m: Option<CoachMessage> = match r.ask {
            TalkBackAsk::HowAmIDoing => Some(self.how_am_i_doing()),
            ask => self.corner_coach.as_mut().and_then(|coach| match ask {
                TalkBackAsk::WhereLosing => Some(coach.where_losing()),
                TalkBackAsk::BrakePoint => {
                    let turn = match (&r.corner, coach.map()) {
                        (Some(ask), Some(map)) => TalkBack::turn_for(ask, map).cloned(),
                        _ => None,
                    };
                    Some(coach.brake_point_for(turn.as_ref()))
                }
                TalkBackAsk::HowWasLap => Some(coach.lap_review(last, best)),
                TalkBackAsk::WhatToWorkOn => coach.what_to_work_on(),
                TalkBackAsk::TrackLimits => Some(coach.where_laps_are_taken()),
                _ => None,
            }),
        };
        self.after_corner_coach();
        let keys = m.as_ref().map(|m| m.phrases.iter().map(|p| p.key.as_str()).collect::<Vec<_>>().join("+"));
        self.sync_log(format!("TalkBack: Jack {} -> {}", r.ask.name(), keys.as_deref().unwrap_or("corner work started")));
        // "What should I work on?" with no corner yet: Jack starts on one, and his intro is the answer
        let Some(m) = m else {
            return if r.ask == TalkBackAsk::WhatToWorkOn { "Corner started".to_string() } else { String::new() };
        };
        let text = match self.corner_coach.as_ref() {
            Some(coach) => coach.output().phrases().text(&m),
            None => CornerCoachPhrases::new(self.responses.clone()).text(&m),
        };
        if self.say_reply(&text, "Jack") {
            text
        } else {
            String::new()
        }
    }

    fn how_am_i_doing(&self) -> CoachMessage {
        let mut m = CoachMessage::with(3, "talkback");
        let (last, best) = (self.chat_last_lap(), self.chat_best_lap());
        if last <= 0.0 {
            m.push("talk_doing_early", vec![]);
            return m;
        }
        let race = self.race_session_now();
        let position = self.talk_back_tick.as_ref().map_or(0, |t| t.position);
        if race && position > 0 {
            // `new RacePosition(position)`, which Jack's phrases say as "P4"
            m.push("talk_doing_race", vec![CoachArg::Text(format!("P{position}")), CoachArg::LapTimeValue(last)]);
        } else if best <= 0.0 || last <= best + 0.005 {
            m.push("talk_doing_last_best", vec![CoachArg::LapTimeValue(last)]);
        } else {
            m.push("talk_doing_best", vec![CoachArg::LapTimeValue(best), CoachArg::Seconds(last - best)]);
        }
        if !race {
            if let Some(focus) = self.corner_coach.as_ref().and_then(|c| c.focus_line()) {
                m.phrases.extend(focus.phrases);
            }
        }
        m
    }

    /// What a coach says back to thanks, a radio check, a feeling or "my bad": the coach named, else the one who
    /// spoke last, else Jack. Returns what was said, or "".
    pub fn react(&mut self, r: &TalkBackRequest, last_coach: &str) -> String {
        self.pump();
        let key = match r.ask {
            TalkBackAsk::Thanks => "talk_thanks",
            TalkBackAsk::RadioCheck => "talk_radio_check",
            TalkBackAsk::Frustrated => "talk_frustrated",
            TalkBackAsk::Tired => {
                if self.race_session_now() {
                    "talk_tired_race"
                } else {
                    "talk_tired"
                }
            }
            TalkBackAsk::Happy => "talk_happy",
            TalkBackAsk::Sorry => "talk_sorry",
            _ => return String::new(),
        };
        let mut order: Vec<&str> = Vec::new();
        for coach in [r.coach.as_str(), last_coach, "Jack", "Carlo", "Fred"] {
            if is_persona(coach) && !order.contains(&coach) {
                order.push(coach);
            }
        }
        for coach in order {
            if !self.coach_on(coach) {
                continue;
            }
            let text = self.response(coach, key);
            if text.is_empty() {
                continue;
            }
            self.sync_log(format!("TalkBack: {} -> {coach} {key}", r.ask.name()));
            return if self.say_reply(&text, coach) { text } else { String::new() };
        }
        String::new()
    }

    /// An answer from elsewhere (the AI) in a coach's voice, when that coach is on. False when not said.
    pub fn say_answer(&mut self, text: &str, coach: &str) -> bool {
        self.coach_on(coach) && self.say_reply(text, coach)
    }

    /// Who answers a question the rules don't know: the coach named, else the one heard last, else Jack in practice
    /// and Carlo in a race; the first of them that is on.
    pub fn answerer_for(&self, named: &str, last_coach: &str) -> String {
        let usual = if self.race_session_now() { "Carlo" } else { "Jack" };
        for coach in [named, last_coach, usual, "Jack", "Carlo", "Fred"] {
            if is_persona(coach) && self.coach_on(coach) {
                return coach.to_string();
            }
        }
        String::new()
    }

    /// "Fred, how's the race?": the leader and the driver's place, in Fred's words (third person, as he commentates).
    /// Outside a race he says there is none; with Fred off, Carlo names the leader. Returns what was said, or "".
    pub fn ask_fred(&mut self, r: &TalkBackRequest) -> String {
        self.pump();
        if !self.fred_enabled() {
            return if matches!(r.ask, TalkBackAsk::Leader | TalkBackAsk::FastestLap) { self.answer_question(r.ask) } else { String::new() };
        }
        let text = if !self.race_session_now() {
            self.response("Fred", "talk_fred_no_race")
        } else {
            let f = self.talk_back_facts_now();
            let mut commentary = self.commentary.borrow_mut();
            if r.ask == TalkBackAsk::FastestLap {
                commentary.fastest_line(&f.fastest_full_name, f.fastest_time, f.fastest_is_you)
            } else {
                commentary.status_line(&f.leader, f.position)
            }
        };
        self.sync_log(format!("TalkBack: Fred {} -> {}", r.ask.name(), if text.is_empty() { "nothing" } else { "answered" }));
        if self.say_reply(&text, "Fred") {
            text
        } else {
            String::new()
        }
    }
}
