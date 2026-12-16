//! Port of `CoachingEngine.Awareness.cs`: `RaceAwareness` in the app. The flags from the spotter, race control,
//! warnings and penalties from Carlo, the player's offs and spins from Jack, said at once (`speak_urgent`: before the
//! commentary, cutting it short) instead of waiting their turn in the priority chain of `analyze_telemetry` with its
//! 12 seconds between lines. The player's offs and spins also go to Fred, who calls them like any other driver's.

use pitcrew_core::coaching::{AwarenessCall, CoachArg};
use pitcrew_core::models::{SessionState, TelemetryData};

use crate::phrases::dotnet::FmtArg;
use crate::phrases::{CornerCoachPhrases, L};

use super::core::safe_format;
use super::corner_coach::corner_name_in;
use super::CoachingEngine;

const AWARENESS_SAME_WORDS_SECONDS: f64 = 300.0;

/// A value of a call as `string.Format` gets it in the C# (plain numbers and texts; a wheel by its name).
pub(super) fn fmt_arg(arg: &CoachArg) -> FmtArg {
    match arg {
        CoachArg::Text(s) => s.as_str().into(),
        CoachArg::Int(v) => (*v).into(),
        // the C# values are floats
        CoachArg::Float(v) => (*v as f32).into(),
        CoachArg::Wheel(w) => L::get(w.key()).into(),
        other => CornerCoachPhrases::value(other).into(),
    }
}

impl CoachingEngine {
    pub(super) fn update_awareness(&mut self, t: &TelemetryData) {
        // on a stage gravel is the road and there are no flags
        if self.rally_mode {
            return;
        }
        let now = self.coach_now();
        let race = t.session_state == SessionState::Race;
        self.awareness.drift_car = self.drift_mode;
        let map = self.settled_map();
        let calls = self.awareness.update(t, now, &|d| corner_name_in(map.as_ref(), d), race);
        for call in calls {
            if call.coach == "Fred" {
                // The player's own off or spin, for the commentary: by name, like anyone's
                if self.fred_enabled() && self.commentary.borrow_mut().player_incident(call.trigger, t.lap_distance) {
                    self.awareness_log(format!("Fred player {}: {}", call.trigger, call.why));
                }
                continue;
            }
            self.say_awareness(&call);
        }
    }

    fn say_awareness(&mut self, call: &AwarenessCall) {
        let mut trigger = call.trigger.to_string();
        let mut text: Option<String> = None;
        if let Some(corner) = &call.corner {
            let at = self.response(call.coach, &format!("{trigger}_at"));
            if !at.is_empty() {
                trigger.push_str("_at");
                text = safe_format(&at, &[corner.as_str().into()]);
            }
        }
        let mut text = match text {
            Some(text) => Some(text),
            None => Some(self.response(call.coach, &trigger)),
        };
        if let (Some(corner), Some(line)) = (&call.corner, &text) {
            if line.contains("{0}") {
                text = safe_format(line, &[corner.as_str().into()]);
            } else if let Some(args) = call.args.as_ref().filter(|a| !a.is_empty() && !line.is_empty()) {
                text = safe_format(line, &args.iter().map(fmt_arg).collect::<Vec<_>>());
            }
        } else if let (Some(args), Some(line)) = (call.args.as_ref().filter(|a| !a.is_empty()), &text) {
            if !line.is_empty() {
                text = safe_format(line, &args.iter().map(fmt_arg).collect::<Vec<_>>());
            }
        }
        let text = text.unwrap_or_default();
        if text.is_empty() || text.contains('{') {
            self.awareness_log(format!("{} {}: no line ({})", call.coach, trigger, call.why));
            return;
        }
        let text = self.fresh_awareness_text(call.coach, &trigger, text, call.corner.as_deref());

        let spoken = self.core().speak_awareness(&text, call.coach, &trigger, call.urgent);
        let speech_now = self.speech_now();
        if spoken {
            match self.awareness_texts.iter_mut().find(|(said, _)| *said == text) {
                Some(entry) => entry.1 = speech_now,
                None => self.awareness_texts.push((text.clone(), speech_now)),
            }
        }
        self.awareness_log(format!(
            "{} {}{}{}: {}",
            call.coach,
            trigger,
            if call.urgent { " (urgent)" } else { "" },
            if spoken { "" } else { " not spoken" },
            call.why
        ));

        // Jack has named the off or spin: his general "shake it off" for the same moment would only repeat it vaguely
        if spoken && call.coach == "Jack" {
            if let Some(coach) = self.corner_coach.as_mut() {
                let voice = coach.output_mut();
                voice.quiet_mistakes_until = speech_now + 30.0;
                if trigger.starts_with("aw_off_repeat") {
                    voice.quiet_repeat_until = speech_now + 60.0;
                    voice.quiet_repeat_corner = None;
                }
                // Any off or spin named at a corner: the corner coach's "Turn 8 has caught you out twice now" about
                // the same corner comes down to its cause
                else if call.corner.is_some() && (trigger.starts_with("aw_off") || trigger.starts_with("aw_spin")) {
                    voice.quiet_repeat_until = speech_now + 30.0;
                    voice.quiet_repeat_corner = call.corner.clone();
                }
            }
        }
    }

    /// The same call about the same corner within minutes, in the same words, sounds like a recording. Then another
    /// of its variants that was not said lately.
    fn fresh_awareness_text(&mut self, coach: &str, trigger: &str, text: String, corner: Option<&str>) -> String {
        let now = self.speech_now();
        self.awareness_texts.retain(|(_, at)| !(now - at > AWARENESS_SAME_WORDS_SECONDS));
        if !self.awareness_texts.iter().any(|(said, _)| *said == text) {
            return text;
        }
        let others: Vec<String> = self
            .responses
            .get_all_responses(coach, trigger)
            .into_iter()
            .filter_map(|v| match corner {
                Some(corner) if v.contains("{0}") => safe_format(&v, &[corner.into()]),
                _ => Some(v),
            })
            .filter(|v| !v.is_empty() && !v.contains('{') && !self.awareness_texts.iter().any(|(said, _)| said == v))
            .collect();
        if others.is_empty() {
            text
        } else {
            let pick = (self.shared_random)(others.len() as i32) as usize;
            others[pick].clone()
        }
    }
}
