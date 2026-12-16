//! What Carlo's answers are made of.
//!
//! The C# answers with a `CoachMessage` whose values are the records of `Strategy/EngineerValues.cs` (`Litres`,
//! `LapCount`, `LapNumber`, `Minutes`, `DriverName`, `RacePosition`, `StopCount`, `StopWork`, `ChangeRef`) next to the
//! ones of `CoachMessages.cs`. The Rust `CoachArg` has no place for the engineer's values, and `RaceEngineer.cs` and
//! its values are being ported apart from this. Until the two meet, an answer is a [`TalkMessage`]: the same key and
//! values in the same order, text still to be made by the caller (CarloPhrases in the C#).
//!
//! Stand-ins for what lives in `Strategy/`: [`StopWork`] (`EngineerValues.cs`) and [`RainLimits`] with
//! [`RainLimits::DEFAULT`] (`RaceEngineer.RainLimits`, `RaceEngineer.DefaultRain`).

use crate::setup::setup_model::SetupChange;
use crate::strategy::CompoundKind;
use std::fmt;

/// What happens at a stop: fuel and/or tyres (`Strategy/EngineerValues.cs`).
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct StopWork {
    pub fuel: f32,
    pub tyres: bool,
    pub compound: CompoundKind,
    pub litres_per_lap: f32,
}

/// Carlo's rain limits (`RaceEngineer.RainLimits`): how much rain (0..1) is heavy, enough for wets at the front,
/// damp, and dry again.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RainLimits {
    pub heavy: f32,
    pub front: f32,
    pub damp: f32,
    pub dry: f32,
}

impl RainLimits {
    /// `RaceEngineer.DefaultRain`: `RainHeavy`, `RainFront`, `RainDamp` and `RainDry`.
    pub const DEFAULT: RainLimits = RainLimits { heavy: 0.25, front: 0.12, damp: 0.04, dry: 0.02 };
}

impl Default for RainLimits {
    fn default() -> Self {
        Self::DEFAULT
    }
}

/// One value of a phrase of Carlo's answer.
#[derive(Debug, Clone, PartialEq)]
pub enum TalkValue {
    Litres(f32),
    /// A number of laps: "three laps".
    LapCount(f32),
    /// A lap by its number: "lap 12".
    LapNumber(i32),
    Minutes(f32),
    DriverName(String),
    /// A place in the result: "P7".
    RacePosition(i32),
    StopCount(i32),
    StopWork(StopWork),
    /// A setup change, as a sentence (`ChangeRef`).
    Change(SetupChange),
    Percent(f32),
    Seconds(f32),
    LapTimeValue(f32),
    Int(i32),
    Float(f32),
    Text(String),
}

impl From<i32> for TalkValue {
    fn from(v: i32) -> Self {
        TalkValue::Int(v)
    }
}
impl From<f32> for TalkValue {
    fn from(v: f32) -> Self {
        TalkValue::Float(v)
    }
}

/// For the logs and the tests: the kind and the value ("Litres=12.5").
impl fmt::Display for TalkValue {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            TalkValue::Litres(v) => write!(f, "Litres={v}"),
            TalkValue::LapCount(v) => write!(f, "LapCount={v}"),
            TalkValue::LapNumber(v) => write!(f, "LapNumber={v}"),
            TalkValue::Minutes(v) => write!(f, "Minutes={v}"),
            TalkValue::DriverName(v) => write!(f, "DriverName={v}"),
            TalkValue::RacePosition(v) => write!(f, "RacePosition={v}"),
            TalkValue::StopCount(v) => write!(f, "StopCount={v}"),
            TalkValue::StopWork(w) => write!(
                f,
                "StopWork={}/{}/{}/{}",
                w.fuel,
                if w.tyres { "True" } else { "False" },
                w.compound.name(),
                w.litres_per_lap
            ),
            TalkValue::Change(c) => write!(f, "ChangeRef={}/{}/{}/{}", c.param, c.axle, c.direction, c.why),
            TalkValue::Percent(v) => write!(f, "Percent={v}"),
            TalkValue::Seconds(v) => write!(f, "Seconds={v}"),
            TalkValue::LapTimeValue(v) => write!(f, "LapTimeValue={v}"),
            TalkValue::Int(v) => write!(f, "Int={v}"),
            TalkValue::Float(v) => write!(f, "Float={v}"),
            TalkValue::Text(v) => write!(f, "Text={v}"),
        }
    }
}

/// A sentence of the answer as a key plus values, still without text.
#[derive(Debug, Clone, PartialEq)]
pub struct TalkPhrase {
    pub key: String,
    pub args: Vec<TalkValue>,
}

/// Carlo's answer: the C# `CoachMessage { Priority = 3, Topic = "talkback", MaxDelay = 10 }` and its phrases.
#[derive(Debug, Clone, PartialEq)]
pub struct TalkMessage {
    pub phrases: Vec<TalkPhrase>,
    pub priority: i32,
    pub topic: String,
    /// How long the answer may wait for a quiet moment (s).
    pub max_delay: f32,
}

impl TalkMessage {
    /// The message every answer starts as.
    pub fn talkback() -> Self {
        Self { phrases: Vec::new(), priority: 3, topic: "talkback".to_string(), max_delay: 10.0 }
    }

    pub fn add(mut self, key: &str, args: Vec<TalkValue>) -> Self {
        self.phrases.push(TalkPhrase { key: key.to_string(), args });
        self
    }

    /// [`add`](Self::add) on a message that is kept in a variable.
    pub fn push(&mut self, key: &str, args: Vec<TalkValue>) -> &mut Self {
        self.phrases.push(TalkPhrase { key: key.to_string(), args });
        self
    }
}

/// "key(value, value) | key()", as `CoachMessage` writes itself.
impl fmt::Display for TalkMessage {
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
