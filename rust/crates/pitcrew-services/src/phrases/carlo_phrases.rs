//! Port of `CarloPhrases.cs`: makes a sentence to speak of Carlo's messages (keys + values).
//!
//! The texts come from the [`ResponseManager`]; here the values become sayable: a stop becomes "62 litres of fuel
//! and a fresh pair of softs", a small amount "a splash of fuel", a setup change "soften the front anti-roll bar a
//! click, it is on P2 now".
//!
//! The C# takes a `CoachMessage` whose values are `object`s. In the Rust core Carlo's sentences are an
//! [`EngineerMessage`] (the race engineer) or a [`TalkMessage`] (his answers when the driver talks to him), each with
//! its own closed list of values: both are worded here, by the same rules.

use super::corner_coach_phrases::{custom_f32, percent_text, whole, CornerCoachPhrases};
use super::dotnet::{self, FmtArg};
use super::l::L;
use super::response_manager::ResponseManager;
use pitcrew_core::coaching::{DriverNames, TalkMessage, TalkPhrase, TalkValue};
use pitcrew_core::setup::{Adjust, Axle, CheckArea, SetupChange, SetupCheck};
use pitcrew_core::strategy::tyre_compounds::is_wet;
use pitcrew_core::strategy::{CompoundKind, EngineerMessage, EngineerPhrase, EngineerValue, StopWork};
use regex::Regex;
use std::sync::{Arc, LazyLock};

/// The name of the place at this distance from the line (metres), or `None`.
pub type PlaceName = Box<dyn Fn(f32) -> Option<String> + Send + Sync>;

pub struct CarloPhrases {
    responses: Arc<ResponseManager>,
    /// The app gives Jack's corners here, so Carlo uses the same numbers and names.
    pub place_name: Option<PlaceName>,
}

impl CarloPhrases {
    pub fn new(responses: Arc<ResponseManager>) -> Self {
        Self { responses, place_name: None }
    }

    /// The words of a message of the race engineer.
    pub fn text(&self, message: &EngineerMessage) -> String {
        let said: Vec<String> = message.phrases.iter().map(|p| self.format(p)).filter(|t| !t.is_empty()).collect();
        tidy(&said.join(" "))
    }

    /// The words of one of Carlo's answers.
    pub fn talk_text(&self, message: &TalkMessage) -> String {
        let said: Vec<String> = message.phrases.iter().map(|p| self.talk_format(p)).filter(|t| !t.is_empty()).collect();
        tidy(&said.join(" "))
    }

    pub fn format(&self, phrase: &EngineerPhrase) -> String {
        self.format_key(&phrase.key, || phrase.args.iter().map(|a| self.value(a)).collect())
    }

    pub fn talk_format(&self, phrase: &TalkPhrase) -> String {
        self.format_key(&phrase.key, || phrase.args.iter().map(|a| self.talk_value(a)).collect())
    }

    /// The template is picked first, then the values are worded (a setup change picks lines of its own).
    fn format_key(&self, key: &str, values: impl FnOnce() -> Vec<String>) -> String {
        let template = self.template(key);
        if template.is_empty() {
            return String::new();
        }
        let args: Vec<FmtArg> = values().into_iter().map(FmtArg::Str).collect();
        match dotnet::format(L::culture(), &template, &args) {
            Ok(text) => L::agree(&capitalize(&text)),
            Err(_) => String::new(),
        }
    }

    fn template(&self, key: &str) -> String {
        self.responses.get_random_response_or_english("Carlo", key)
    }

    /// A value as you say it.
    pub fn value(&self, value: &EngineerValue) -> String {
        match value {
            EngineerValue::Litres(l) => Self::litres_text(*l),
            EngineerValue::LitresPerLap(l) => Self::per_lap_text(*l),
            EngineerValue::LapNumber(n) => lap_number(*n),
            EngineerValue::LapCount(c) => Self::laps_text(*c),
            EngineerValue::StopWork(w) => Self::work_text(w),
            EngineerValue::TyreSet(k) => Self::tyre_text(*k),
            EngineerValue::DriverName(d) => d.clone(),
            EngineerValue::Minutes(m) => minutes(*m),
            EngineerValue::ChangeCount(c) => {
                if *c == 1 {
                    L::get("speech.change_one")
                } else {
                    L::count("speech.changes", f64::from(*c), &[Self::words(*c, Some("speech.changes")).into()])
                }
            }
            EngineerValue::StopCount(c) => stop_count(*c),
            EngineerValue::RacePosition(p) => format!("P{p}"),
            EngineerValue::ChangeRef(c) => self.change_text(c),
            EngineerValue::Traffic(t) => {
                if t.slower >= 2 {
                    L::count(
                        "speech.traffic_many",
                        f64::from(t.slower),
                        &[Self::words(t.slower, Some("speech.traffic_many")).into(), t.slower_class.as_str().into()],
                    )
                } else if t.slower == 1 {
                    L::get_args("speech.traffic_one", &[t.slower_class.as_str().into()])
                } else {
                    DriverNames::surname(t.rival.as_deref().unwrap_or(""))
                }
            }
            EngineerValue::SymptomRef(c) => self.symptom_text(c),
            EngineerValue::Percent(p) => percent_text(*p),
            EngineerValue::Int(i) => Self::words(*i, None),
        }
    }

    /// A value of one of Carlo's answers as you say it.
    pub fn talk_value(&self, value: &TalkValue) -> String {
        match value {
            TalkValue::Litres(l) => Self::litres_text(*l),
            TalkValue::LapCount(c) => Self::laps_text(*c),
            TalkValue::LapNumber(n) => lap_number(*n),
            TalkValue::Minutes(m) => minutes(*m),
            TalkValue::DriverName(d) => d.clone(),
            TalkValue::RacePosition(p) => format!("P{p}"),
            TalkValue::StopCount(c) => stop_count(*c),
            TalkValue::StopWork(w) => Self::work_text(&StopWork::new(w.fuel, w.tyres, w.compound, w.litres_per_lap)),
            TalkValue::Change(c) => self.change_text(c),
            TalkValue::Percent(p) => percent_text(*p),
            TalkValue::Seconds(s) => CornerCoachPhrases::seconds_text(*s),
            TalkValue::LapTimeValue(l) => CornerCoachPhrases::lap_time_text(*l),
            TalkValue::Int(i) => Self::words(*i, None),
            TalkValue::Float(f) => custom_f32(*f, "0.#"),
            TalkValue::Text(t) => t.clone(),
        }
    }

    pub fn litres_text(litres: f32) -> String {
        let litres = dotnet::maxf(0.0, litres);
        if litres < 1.0 {
            return litres_in(litres, "0.0");
        }
        if litres < 10.0 {
            let half = (litres * 2.0).round_ties_even() / 2.0;
            return if half == 1.0 { L::get("speech.litre_one") } else { litres_in(half, "0.#") };
        }
        litres_in(litres, "0")
    }

    /// Use per lap: one decimal, because that is what matters ("2.4 litres").
    pub fn per_lap_text(litres: f32) -> String {
        let litres = dotnet::maxf(0.0, litres);
        litres_in(litres, if litres < 1.0 { "0.0#" } else if litres < 10.0 { "0.0" } else { "0" })
    }

    pub fn laps_text(laps: f32) -> String {
        if laps < 0.9 {
            return L::get("speech.laps_less");
        }
        let n = laps.round_ties_even() as i32;
        if n == 1 {
            L::get("speech.lap_one")
        } else {
            L::count("speech.laps", f64::from(n), &[Self::words(n, Some("speech.laps")).into()])
        }
    }

    pub fn tyre_text(kind: CompoundKind) -> String {
        L::get(match kind {
            CompoundKind::Soft => "speech.tyre_soft",
            CompoundKind::Medium => "speech.tyre_medium",
            CompoundKind::Hard => "speech.tyre_hard",
            CompoundKind::Inter => "speech.tyre_inter",
            CompoundKind::Wet => "speech.tyre_wet",
            _ => "speech.tyre_fresh",
        })
    }

    /// What happens at the stop. Little fuel is called "a splash of fuel"; at a rain stop the tyres come first
    /// ("wets and a splash of fuel").
    pub fn work_text(w: &StopWork) -> String {
        let splash = w.fuel > 0.0 && w.fuel <= dotnet::maxf(6.0, 2.5 * w.litres_per_lap);
        let fuel = if w.fuel <= 0.0 {
            String::new()
        } else if splash {
            L::get("speech.fuel_splash")
        } else {
            L::get_args("speech.fuel_of", &[Self::litres_text(w.fuel).into()])
        };
        let tyres = if w.tyres { Self::tyre_text(w.compound) } else { String::new() };

        if !fuel.is_empty() && !tyres.is_empty() {
            return if is_wet(w.compound) || splash {
                L::get_args("speech.work_and", &[tyres.into(), fuel.into()])
            } else {
                L::get_args("speech.work_and", &[fuel.into(), tyres.into()])
            };
        }
        if !fuel.is_empty() {
            return L::get_args("speech.work_fuel_only", &[fuel.into()]);
        }
        if !tyres.is_empty() {
            return L::get_args("speech.work_tyres_only", &[tyres.into()]);
        }
        L::get("speech.work_mandatory")
    }

    pub fn change_text(&self, c: &SetupChange) -> String {
        let key = format!(
            "ce_do_{}_{}",
            dotnet::to_lower_invariant(c.param.name()),
            if c.direction == Adjust::Up { "up" } else { "down" }
        );
        let mut action = safe_format(&self.template(&key), &[axle_word(c.axle)]);
        if let Some(current) = c.current.as_deref().filter(|s| !s.is_empty()) {
            let now = safe_format(&self.template("ce_now_at"), &[current.to_owned()]);
            if !now.is_empty() {
                action.push_str(", ");
                action.push_str(&now);
            }
        }
        tidy(&action)
    }

    pub fn symptom_text(&self, c: &SetupChange) -> String {
        let key = format!("ce_why_{}", dotnet::to_lower_invariant(c.why.name()));
        let evidence = dotnet::f32_to_string(c.evidence.round_ties_even(), "0", dotnet::Culture::of("en")).unwrap_or_default();

        // Where it happens, with the corners as Jack names them: "the rear touches the ground at Turn 3 and Turn 16".
        if let Some(places) = self.places(&c.spots) {
            let at = self.template(&format!("{key}_at"));
            if !at.is_empty() {
                return tidy(&safe_format(&at, &[axle_word(c.axle), evidence, places]));
            }
        }
        tidy(&safe_format(&self.template(&key), &[axle_word(c.axle), evidence]))
    }

    fn places(&self, spots: &[f32]) -> Option<String> {
        let place_name = self.place_name.as_ref()?;
        if spots.is_empty() {
            return None;
        }
        // In the order of the lap, as the driver meets them.
        let mut ordered = spots.to_vec();
        ordered.sort_by(|a, b| a.partial_cmp(b).unwrap_or_else(|| b.is_nan().cmp(&a.is_nan())));
        let mut names: Vec<String> = Vec::new();
        for spot in ordered {
            if let Some(name) = place_name(spot).filter(|n| !n.is_empty()) {
                if !names.contains(&name) {
                    names.push(name);
                    if names.len() == 3 {
                        break;
                    }
                }
            }
        }
        let last = names.last()?.clone();
        if names.len() >= 2 {
            return Some(L::get_args("speech.work_and", &[names[..names.len() - 1].join(", ").into(), last.into()]));
        }
        Some(last)
    }

    /// For the screen: what Carlo looked at and found good.
    pub fn check_text(&self, c: &SetupCheck) -> String {
        let said = |v: f32| Self::words(v.round_ties_even() as i32, None);
        let tens = |v: f32| Self::words(((v / 10.0).round_ties_even() * 10.0) as i32, None);
        let text = match c.area {
            CheckArea::Tyres => safe_format(&self.template("ce_ok_tyres"), &[said(c.a), said(c.b), said(c.c)]),
            CheckArea::Brakes => safe_format(&self.template("ce_ok_brakes"), &[tens(c.a), tens(c.b)]),
            _ => self.template("ce_ok_balance"),
        };
        capitalize(&tidy(&text))
    }

    /// For the screen: the change as one line.
    pub fn describe(&self, c: &SetupChange) -> String {
        capitalize(&self.change_text(c))
    }

    /// For the screen: the reason as one line.
    pub fn reason(&self, c: &SetupChange) -> String {
        capitalize(&self.symptom_text(c))
    }

    /// A small number as a word. `for_key`: the counted text the word goes into, for a language whose number words
    /// follow the noun's gender.
    pub fn words(n: i32, for_key: Option<&str>) -> String {
        if (0..=10).contains(&n) {
            L::get(&L::number_key(n, for_key))
        } else {
            n.to_string()
        }
    }
}

fn lap_number(n: i32) -> String {
    L::get_args("speech.lap_n", &[n.into()])
}

fn minutes(m: f32) -> String {
    let rounded = m.round_ties_even();
    L::count("speech.minutes", f64::from(rounded), &[whole(rounded).into()])
}

fn stop_count(c: i32) -> String {
    if c == 1 {
        L::get("speech.stop_one")
    } else {
        L::count("speech.stops", f64::from(c), &[CarloPhrases::words(c, Some("speech.stops")).into()])
    }
}

/// "62 litres", in the form the number as it is said asks for (Polish: 2 litry, 5 litrów, 1,5 litra).
fn litres_in(litres: f32, format: &str) -> String {
    let culture = L::culture();
    let shown = dotnet::f32_to_string(litres, format, culture).unwrap_or_default();
    // double.Parse(shown, L.Culture)
    let n = shown.replace(culture.decimal, ".").parse::<f64>().unwrap_or(f64::NAN);
    L::count("speech.litres", n, &[shown.into()])
}

fn axle_word(a: Axle) -> String {
    match a {
        Axle::Front => L::get("speech.axle_front"),
        Axle::Rear => L::get("speech.axle_rear"),
        _ => String::new(),
    }
}

fn safe_format(template: &str, args: &[String]) -> String {
    if template.is_empty() {
        return String::new();
    }
    let args: Vec<FmtArg> = args.iter().map(FmtArg::from).collect();
    match dotnet::format(L::culture(), template, &args) {
        Ok(text) => L::agree(&text),
        Err(_) => String::new(),
    }
}

/// Take out double spaces (an empty axle) and a full stop after a full stop.
fn tidy(text: &str) -> String {
    static SPACES: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s{2,}").expect("spaces pattern"));
    static BEFORE_MARK: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\s+([.,:!?])").expect("mark pattern"));
    static DOUBLE_STOP: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"([.!?])\.").expect("stop pattern"));
    let text = SPACES.replace_all(text, " ");
    let text = BEFORE_MARK.replace_all(&text, "${1}");
    let text = DOUBLE_STOP.replace_all(&text, "${1}");
    text.trim_matches(dotnet::is_white_space).to_owned()
}

fn capitalize(text: &str) -> String {
    super::corner_coach_phrases::capitalize_sentences(text)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::phrases::localization_service::{test_guard, LocalizationService};
    use pitcrew_core::championship::DotNetRandom;
    use pitcrew_core::setup::{SetupParam, Symptom};

    fn carlo(lines: &str) -> CarloPhrases {
        let responses = Arc::new(ResponseManager::new(DotNetRandom::new(1)));
        responses.load_built_in(lines).unwrap();
        CarloPhrases::new(responses)
    }

    #[test]
    fn litres_laps_and_stops_are_said_as_carlo_says_them() {
        let _guard = test_guard();
        assert_eq!(CarloPhrases::litres_text(0.44), "0.4 litres");
        assert_eq!(CarloPhrases::litres_text(1.2), "one litre");
        assert_eq!(CarloPhrases::litres_text(4.7), "4.5 litres");
        assert_eq!(CarloPhrases::litres_text(62.4), "62 litres");
        assert_eq!(CarloPhrases::per_lap_text(0.456), "0.46 litres");
        assert_eq!(CarloPhrases::per_lap_text(2.44), "2.4 litres");
        assert_eq!(CarloPhrases::laps_text(0.5), "less than a lap");
        assert_eq!(CarloPhrases::laps_text(1.2), "one lap");
        assert_eq!(CarloPhrases::laps_text(3.4), "three laps");
        assert_eq!(CarloPhrases::laps_text(12.0), "12 laps");
        let work = |fuel, tyres, compound| CarloPhrases::work_text(&StopWork::new(fuel, tyres, compound, 2.5));
        assert_eq!(work(62.0, true, CompoundKind::Soft), "62 litres of fuel and a fresh pair of softs");
        assert_eq!(work(5.0, true, CompoundKind::Wet), "wets and a splash of fuel");
        assert_eq!(work(30.0, false, CompoundKind::Unknown), "30 litres of fuel, the tyres stay on");
        assert_eq!(work(0.0, true, CompoundKind::Unknown), "fresh tyres, no fuel needed");
        assert_eq!(work(0.0, false, CompoundKind::Unknown), "just the mandatory stop, no fuel and no tyres");
        LocalizationService::set_app_language("pl");
        assert_eq!(CarloPhrases::litres_text(2.0), L::get_args("speech.litres_few", &["2".into()]));
        assert_eq!(CarloPhrases::litres_text(2.5), L::get_args("speech.litres_frac", &["2,5".into()]));
        assert_eq!(CarloPhrases::litres_text(15.0), L::get_args("speech.litres", &["15".into()]));
    }

    #[test]
    fn a_message_becomes_a_tidy_sentence() {
        let _guard = test_guard();
        let mut c = carlo(
            r#"{"en": {"Carlo": {
                "ce_box": ["box on {0} for {1}."],
                "ce_change": ["{0}, so {1}."],
                "ce_do_antirollbar_down": ["soften the {0} anti-roll bar"],
                "ce_now_at": ["it is on {0} now"],
                "ce_why_exitoversteer": ["the {0} steps out {1} times"],
                "ce_why_exitoversteer_at": ["the {0} steps out at {2}"],
                "ce_ok_tyres": ["tyres fine: {0}, {1} and {2}"],
                "ce_ok_brakes": ["brakes fine: {0} and {1}."],
                "talk_fuel": ["{0} in the tank, {1}."]
            }}}"#,
        );
        let message = EngineerMessage::new(2, "stop", 25.0).add(
            "ce_box",
            vec![EngineerValue::LapNumber(12), StopWork::new(28.0, true, CompoundKind::Medium, 2.4).into()],
        );
        assert_eq!(c.text(&message), "Box on lap 12 for 28 litres of fuel and a fresh set of mediums.");
        let mut change = SetupChange {
            param: SetupParam::AntiRollBar,
            axle: Axle::Rear,
            direction: Adjust::Down,
            why: Symptom::ExitOversteer,
            evidence: 3.6,
            severity: 2,
            current: Some("P2".to_owned()),
            verified: true,
            spots: vec![2400.0, 300.0, 310.0, 5000.0],
        };
        let message = EngineerMessage::new(1, "setup", 30.0)
            .add("ce_change", vec![EngineerValue::SymptomRef(change.clone()), EngineerValue::ChangeRef(change.clone())])
            .add("missing", vec![]);
        assert_eq!(c.text(&message), "The rear steps out 4 times, so soften the rear anti-roll bar, it is on P2 now.");
        c.place_name = Some(Box::new(|d| match d as i32 {
            300 | 310 => Some("Turn 3".to_owned()),
            2400 => Some("Eau Rouge".to_owned()),
            _ => None,
        }));
        assert_eq!(c.reason(&change), "The rear steps out at Turn 3 and Eau Rouge");
        change.axle = Axle::Both;
        change.current = None;
        assert_eq!(c.describe(&change), "Soften the anti-roll bar");
        assert_eq!(c.check_text(&SetupCheck::new(CheckArea::Tyres, 86.4, 9.6, 104.0)), "Tyres fine: 86, ten and 104");
        assert_eq!(c.check_text(&SetupCheck::new(CheckArea::Brakes, 384.0, 296.0, 0.0)), "Brakes fine: 380 and 300.");
        assert_eq!(c.check_text(&SetupCheck::new(CheckArea::Balance, 0.0, 0.0, 0.0)), "");
        let answer = TalkMessage::talkback().add("talk_fuel", vec![TalkValue::Litres(41.3), TalkValue::LapCount(17.2)]);
        assert_eq!(c.talk_text(&answer), "41 litres in the tank, 17 laps.");
    }
}
