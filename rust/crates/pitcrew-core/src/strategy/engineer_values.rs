//! Port of `Strategy/EngineerValues.cs`: the values in Carlo's sentences, where he talks to, what he knew before the
//! session and the state of the strategy for the screen.
//!
//! The text ("62 litres", "lap 12", "a fresh set of softs") is made of them by the caller (the C# `CarloPhrases`), so
//! the core stays apart from language.
//!
//! The C# hands its sentences to `IEngineerOutput.Say` as a `CoachMessage` whose phrases carry these values as
//! `object`s. The Rust `coaching::CoachArg` is a closed list without Carlo's kinds, so Carlo's sentences are an
//! [`EngineerMessage`] here: the same priority, topic, longest wait and phrases, with [`EngineerValue`]s as the
//! values.

use std::fmt;

use super::race_plan::RacePlan;
use super::strategy_calculator::StrategyResult;
use super::tyre_compounds::CompoundKind;
use crate::setup::setup_model::{SetupAdvice, SetupChange};
use crate::setup::text::round_trip_f32;

/// `value.ToString("R", CultureInfo.InvariantCulture)` of a `float`: the shortest digits that read back as the same
/// number. `setup::text::round_trip_f32` with one case more: a number that lies exactly halfway between two such
/// shortest forms goes to the even last digit in .NET (0.00244140625 is "0.0024414062"), where Rust's own digits go
/// up ("0.0024414063").
pub(crate) fn round_trip(value: f32) -> String {
    let text = round_trip_f32(value);
    if !value.is_finite() || text.contains('E') || !text.contains('.') {
        return text;
    }
    let last = text.as_bytes()[text.len() - 1];
    if !last.is_ascii_digit() || last == b'0' || (last - b'0') % 2 == 0 {
        return text;
    }
    // The exact decimal value of the float (a float has at most 149 decimals).
    let exact = format!("{value:.150}");
    let exact = exact.trim_end_matches('0');
    let lower = format!("{}{}", &text[..text.len() - 1], (last - 1) as char);
    if exact.len() == lower.len() + 1 && exact.starts_with(&lower) && exact.ends_with('5') {
        lower
    } else {
        text
    }
}

/// What happens at a stop: fuel and/or tyres.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct StopWork {
    pub fuel: f32,
    pub tyres: bool,
    pub compound: CompoundKind,
    pub litres_per_lap: f32,
}

impl StopWork {
    pub fn new(fuel: f32, tyres: bool, compound: CompoundKind, litres_per_lap: f32) -> Self {
        Self { fuel, tyres, compound, litres_per_lap }
    }
}

/// Traffic where you come out of the pits: slower-class cars just ahead ("two GT4 cars"), or a rival of your own
/// class (by name) when there are none.
#[derive(Debug, Clone, PartialEq)]
pub struct TrafficRef {
    pub slower: i32,
    pub slower_class: String,
    pub rival: Option<String>,
}

/// One value of a phrase of Carlo's: the record structs of `EngineerValues.cs`, `Coaching.Percent`, and the plain
/// whole numbers he passes for the temperatures he checked.
#[derive(Debug, Clone, PartialEq)]
pub enum EngineerValue {
    Litres(f32),
    LitresPerLap(f32),
    /// A lap by its number: "lap 12".
    LapNumber(i32),
    /// A number of laps: "three laps".
    LapCount(f32),
    StopWork(StopWork),
    TyreSet(CompoundKind),
    DriverName(String),
    Minutes(f32),
    /// The number of setup changes: "one change", "three changes".
    ChangeCount(i32),
    /// The number of stops: "two stops".
    StopCount(i32),
    /// A place in the result: "P7".
    RacePosition(i32),
    Traffic(TrafficRef),
    /// A setup change, as a sentence: "soften the front anti-roll bar" (the C# `ChangeRef`).
    ChangeRef(SetupChange),
    /// The reason for a setup change, as a sentence: "the fronts lock under braking" (the C# `SymptomRef`).
    SymptomRef(SetupChange),
    /// `Coaching.Percent`.
    Percent(f32),
    Int(i32),
}

impl From<StopWork> for EngineerValue {
    fn from(v: StopWork) -> Self {
        EngineerValue::StopWork(v)
    }
}
impl From<TrafficRef> for EngineerValue {
    fn from(v: TrafficRef) -> Self {
        EngineerValue::Traffic(v)
    }
}
impl From<i32> for EngineerValue {
    fn from(v: i32) -> Self {
        EngineerValue::Int(v)
    }
}

/// Short and complete, for the logs and the tests (not how the C# records print themselves): numbers as .NET's "R".
impl fmt::Display for EngineerValue {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let r = round_trip;
        match self {
            EngineerValue::Litres(v) => write!(f, "Litres({})", r(*v)),
            EngineerValue::LitresPerLap(v) => write!(f, "LitresPerLap({})", r(*v)),
            EngineerValue::LapNumber(v) => write!(f, "LapNumber({v})"),
            EngineerValue::LapCount(v) => write!(f, "LapCount({})", r(*v)),
            EngineerValue::StopWork(w) => write!(
                f,
                "StopWork({}, {}, {}, {})",
                r(w.fuel),
                w.tyres,
                w.compound,
                r(w.litres_per_lap)
            ),
            EngineerValue::TyreSet(k) => write!(f, "TyreSet({k})"),
            EngineerValue::DriverName(n) => write!(f, "DriverName({n})"),
            EngineerValue::Minutes(v) => write!(f, "Minutes({})", r(*v)),
            EngineerValue::ChangeCount(v) => write!(f, "ChangeCount({v})"),
            EngineerValue::StopCount(v) => write!(f, "StopCount({v})"),
            EngineerValue::RacePosition(v) => write!(f, "RacePosition({v})"),
            EngineerValue::Traffic(t) => {
                write!(f, "TrafficRef({}, {}, {})", t.slower, t.slower_class, t.rival.as_deref().unwrap_or("-"))
            }
            EngineerValue::ChangeRef(c) => write!(f, "ChangeRef({} {} {})", c.param, c.axle, c.direction),
            EngineerValue::SymptomRef(c) => write!(f, "SymptomRef({} {} {} {})", c.why, c.param, c.axle, c.direction),
            EngineerValue::Percent(v) => write!(f, "Percent({})", r(*v)),
            EngineerValue::Int(v) => write!(f, "{v}"),
        }
    }
}

/// A sentence of Carlo's as a key plus values, still without text.
#[derive(Debug, Clone, PartialEq)]
pub struct EngineerPhrase {
    pub key: String,
    pub args: Vec<EngineerValue>,
}

/// What Carlo says: the C# `CoachMessage` as he fills it (priority, topic, how long it may wait, the phrases).
#[derive(Debug, Clone, PartialEq)]
pub struct EngineerMessage {
    pub phrases: Vec<EngineerPhrase>,
    /// Higher goes first.
    pub priority: i32,
    /// The kind, so a newer version replaces an older one in the queue.
    pub topic: String,
    /// How long the message may wait for a quiet moment (s). After that it is no longer true ("box this lap" after
    /// the pit entry) and it lapses.
    pub max_delay: f32,
}

impl EngineerMessage {
    /// `new CoachMessage { Priority = p, Topic = t, MaxDelay = d }`.
    pub fn new(priority: i32, topic: impl Into<String>, max_delay: f32) -> Self {
        Self { phrases: Vec::new(), priority, topic: topic.into(), max_delay }
    }

    pub fn add(mut self, key: impl Into<String>, args: Vec<EngineerValue>) -> Self {
        self.phrases.push(EngineerPhrase { key: key.into(), args });
        self
    }

    /// [`add`](Self::add) on a message that is kept in a variable.
    pub fn push(&mut self, key: impl Into<String>, args: Vec<EngineerValue>) -> &mut Self {
        self.phrases.push(EngineerPhrase { key: key.into(), args });
        self
    }
}

/// `key(value, value) | key()`, as `CoachMessage` prints its phrases.
impl fmt::Display for EngineerMessage {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        for (i, p) in self.phrases.iter().enumerate() {
            if i > 0 {
                f.write_str(" | ")?;
            }
            write!(f, "{}(", p.key)?;
            for (j, a) in p.args.iter().enumerate() {
                if j > 0 {
                    f.write_str(", ")?;
                }
                write!(f, "{a}")?;
            }
            f.write_str(")")?;
        }
        Ok(())
    }
}

/// Where Carlo talks to (the C# `IEngineerOutput`). In the app: text and voice. In the simulation: a log.
pub trait EngineerOutput {
    fn say(&mut self, message: EngineerMessage);
    fn advice_ready(&mut self, advice: &SetupAdvice);
    fn strategy_ready(&mut self, snapshot: &StrategySnapshot);
    fn log(&mut self, text: &str);
}

/// What Carlo already knew before this session: from earlier this weekend or from earlier sessions.
#[derive(Debug, Clone, PartialEq)]
pub struct EngineerHistory {
    pub litres_per_lap: f32,
    pub fuel_multiplier: f32,
    pub avg_lap_time: f32,

    /// The best clean lap; the length of a timed race comes from it before the start (see
    /// `RaceEngineer::race_length_pace`).
    pub best_lap_time: f32,
    pub tyre_wear_per_lap: f32,
    pub tyre_multiplier: f32,

    /// "eerder dit weekend", "eerdere sessies".
    pub source: String,
}

impl Default for EngineerHistory {
    fn default() -> Self {
        Self {
            litres_per_lap: 0.0,
            fuel_multiplier: 1.0,
            avg_lap_time: 0.0,
            best_lap_time: 0.0,
            tyre_wear_per_lap: 0.0,
            tyre_multiplier: 1.0,
            source: String::new(),
        }
    }
}

/// Where Carlo's fuel figure comes from, for the screen in the chosen language.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum FuelSourceKind {
    #[default]
    None,
    Off,
    Measured,
    History,
}

/// The state of the strategy, for the screen and the AI chat.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct StrategySnapshot {
    pub plan: RacePlan,
    pub result: Option<StrategyResult>,
    pub litres_per_lap: f32,
    pub fuel_source: String,

    /// The same as `fuel_source`, for the screen: the app words it in the chosen language (the Dutch summary below
    /// was what the Carlo tab showed, also in the English app: the 0.8.2 review on overtake.gg). With `History`,
    /// `history_source` says which history; empty means earlier this weekend.
    pub fuel_source_kind: FuelSourceKind,
    pub history_source: String,

    /// The race length in laps Carlo works with (0 if unknown), the lap to show as "now", the measured pit loss (0:
    /// not yet).
    pub total_laps: f32,
    pub now_lap: i32,
    pub pit_loss: f32,
    pub avg_lap_time: f32,
    pub tyre_wear_per_lap: f32,
    pub live: bool,
    pub fuel_now: f32,
    pub lap_in_progress: i32,

    /// Readable summary (Dutch), several lines.
    pub summary: String,

    /// The same summary in English, for the AI chat with Carlo.
    pub summary_english: String,
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::setup::setup_model::{Adjust, Axle, SetupParam, Symptom};

    #[test]
    fn a_message_is_keys_and_values() {
        let change = SetupChange {
            param: SetupParam::AntiRollBar,
            axle: Axle::Rear,
            direction: Adjust::Down,
            why: Symptom::ExitOversteer,
            evidence: 0.4,
            severity: 2,
            current: None,
            verified: false,
            spots: Vec::new(),
        };
        let mut m = EngineerMessage::new(2, "stop", 25.0).add(
            "ce_box_in",
            vec![EngineerValue::LapNumber(12), StopWork::new(28.0, true, CompoundKind::Soft, 2.45).into()],
        );
        m.push("ce_change", vec![EngineerValue::SymptomRef(change.clone()), EngineerValue::ChangeRef(change)]);
        m.push("ce_ok_balance", vec![]);
        assert_eq!((m.priority, m.topic.as_str(), m.max_delay), (2, "stop", 25.0));
        assert_eq!(
            m.to_string(),
            "ce_box_in(LapNumber(12), StopWork(28, true, Soft, 2.45)) | ce_change(SymptomRef(ExitOversteer AntiRollBar \
             Rear Down), ChangeRef(AntiRollBar Rear Down)) | ce_ok_balance()"
        );
        let traffic = TrafficRef { slower: 2, slower_class: "GT4".into(), rival: None };
        assert_eq!(EngineerValue::from(traffic).to_string(), "TrafficRef(2, GT4, -)");
        assert_eq!(EngineerValue::from(86).to_string(), "86");
        assert_eq!(round_trip(0.00244140625), "0.0024414062");
        assert_eq!(round_trip(0.1), "0.1");
        assert_eq!(round_trip(2.5), "2.5");
        assert_eq!(round_trip(-0.375), "-0.375");
    }

    #[test]
    fn history_and_snapshot_start_as_the_csharp_does() {
        let h = EngineerHistory::default();
        assert_eq!((h.fuel_multiplier, h.tyre_multiplier, h.litres_per_lap), (1.0, 1.0, 0.0));
        let s = StrategySnapshot::default();
        assert!(s.result.is_none() && !s.live && s.summary.is_empty());
        assert_eq!(s.fuel_source_kind, FuelSourceKind::None);
        assert!(!s.plan.is_set());
    }
}
