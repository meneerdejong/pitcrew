//! Not from the C#: the bridges between the three kinds of sentence the coaches hand over.
//!
//! In the C# they are one class (`CoachMessage`, whose phrases carry `object`s). The ports each got a closed list of
//! their own values: Jack's [`CoachArg`], Carlo's [`EngineerValue`] and the answers' [`TalkValue`], which has some of
//! both (a talk-back answer is said by Carlo or by Jack). Nothing is redesigned here; a value or a whole message of
//! one kind becomes one of another where every value has a place there:
//!
//! | from | to | |
//! |---|---|---|
//! | `talk_back::StopWork` | `strategy::StopWork` and back | `From`: the same four fields |
//! | [`TalkValue`] | [`EngineerValue`] | `TryFrom`: not `Seconds`, `LapTimeValue`, `Float`, `Text` (Carlo has no such value) |
//! | [`TalkValue`] | [`CoachArg`] | `TryFrom`: only `Percent`, `Seconds`, `LapTimeValue`, `Int`, `Float`, `Text` |
//! | [`TalkMessage`] | [`EngineerMessage`], [`CoachMessage`] | `TryFrom`: when every value of every phrase goes over; the value that does not comes back as the error |
//!
//! The other directions are not there: a `Turn`, a `Traffic` or a `TyreSet` has no place in an answer.

use super::answer::{StopWork, TalkMessage, TalkValue};
use crate::coaching::coach_messages::{CoachArg, CoachMessage};
use crate::strategy::engineer_values::{self, EngineerMessage, EngineerValue};

impl From<StopWork> for engineer_values::StopWork {
    fn from(s: StopWork) -> Self {
        engineer_values::StopWork { fuel: s.fuel, tyres: s.tyres, compound: s.compound, litres_per_lap: s.litres_per_lap }
    }
}

impl From<engineer_values::StopWork> for StopWork {
    fn from(s: engineer_values::StopWork) -> Self {
        StopWork { fuel: s.fuel, tyres: s.tyres, compound: s.compound, litres_per_lap: s.litres_per_lap }
    }
}

/// A value of an answer as Carlo's own value; the value itself comes back when he has no such kind.
impl TryFrom<TalkValue> for EngineerValue {
    type Error = TalkValue;

    fn try_from(value: TalkValue) -> Result<Self, TalkValue> {
        Ok(match value {
            TalkValue::Litres(v) => EngineerValue::Litres(v),
            TalkValue::LapCount(v) => EngineerValue::LapCount(v),
            TalkValue::LapNumber(v) => EngineerValue::LapNumber(v),
            TalkValue::Minutes(v) => EngineerValue::Minutes(v),
            TalkValue::DriverName(v) => EngineerValue::DriverName(v),
            TalkValue::RacePosition(v) => EngineerValue::RacePosition(v),
            TalkValue::StopCount(v) => EngineerValue::StopCount(v),
            TalkValue::StopWork(v) => EngineerValue::StopWork(v.into()),
            TalkValue::Change(v) => EngineerValue::ChangeRef(v),
            TalkValue::Percent(v) => EngineerValue::Percent(v),
            TalkValue::Int(v) => EngineerValue::Int(v),
            other @ (TalkValue::Seconds(_) | TalkValue::LapTimeValue(_) | TalkValue::Float(_) | TalkValue::Text(_)) => return Err(other),
        })
    }
}

/// A value of an answer as one of Jack's; the value itself comes back when it is one of Carlo's kinds.
impl TryFrom<TalkValue> for CoachArg {
    type Error = TalkValue;

    fn try_from(value: TalkValue) -> Result<Self, TalkValue> {
        Ok(match value {
            TalkValue::Percent(v) => CoachArg::Percent(v),
            TalkValue::Seconds(v) => CoachArg::Seconds(v),
            TalkValue::LapTimeValue(v) => CoachArg::LapTimeValue(v),
            TalkValue::Int(v) => CoachArg::Int(i64::from(v)),
            TalkValue::Float(v) => CoachArg::Float(f64::from(v)),
            TalkValue::Text(v) => CoachArg::Text(v),
            other => return Err(other),
        })
    }
}

/// An answer as one of Carlo's sentences: the same phrases, priority, topic and longest wait.
impl TryFrom<TalkMessage> for EngineerMessage {
    type Error = TalkValue;

    fn try_from(message: TalkMessage) -> Result<Self, TalkValue> {
        let mut out = EngineerMessage::new(message.priority, message.topic, message.max_delay);
        for phrase in message.phrases {
            let args = phrase.args.into_iter().map(EngineerValue::try_from).collect::<Result<Vec<_>, _>>()?;
            out = out.add(phrase.key, args);
        }
        Ok(out)
    }
}

/// An answer as one of Jack's sentences: the same phrases, priority, topic and longest wait; not timed, about no
/// corner.
impl TryFrom<TalkMessage> for CoachMessage {
    type Error = TalkValue;

    fn try_from(message: TalkMessage) -> Result<Self, TalkValue> {
        let mut out = CoachMessage::with(message.priority, message.topic);
        out.max_delay = message.max_delay;
        for phrase in message.phrases {
            let args = phrase.args.into_iter().map(CoachArg::try_from).collect::<Result<Vec<_>, _>>()?;
            out = out.add(phrase.key, args);
        }
        Ok(out)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strategy::CompoundKind;

    #[test]
    fn an_answer_becomes_carlos_or_jacks_sentence_when_its_values_fit() {
        let stop = StopWork { fuel: 42.0, tyres: true, compound: CompoundKind::Soft, litres_per_lap: 2.8 };
        let carlo = TalkMessage::talkback()
            .add("tb_fuel", vec![TalkValue::Litres(31.5), TalkValue::LapCount(11.2)])
            .add("tb_stop", vec![TalkValue::StopWork(stop), TalkValue::LapNumber(14), TalkValue::Int(2)]);
        let said = EngineerMessage::try_from(carlo.clone()).unwrap();
        assert_eq!((said.priority, said.topic.as_str(), said.max_delay), (3, "talkback", 10.0));
        assert_eq!(said.phrases.len(), 2);
        assert_eq!(said.phrases[0].key, "tb_fuel");
        assert_eq!(said.phrases[0].args, [EngineerValue::Litres(31.5), EngineerValue::LapCount(11.2)]);
        let back: StopWork = match &said.phrases[1].args[0] {
            EngineerValue::StopWork(work) => (*work).into(),
            other => panic!("{other:?}"),
        };
        assert_eq!(back, stop);
        // Jack has no litres: the value that does not fit comes back
        assert_eq!(CoachMessage::try_from(carlo).unwrap_err(), TalkValue::Litres(31.5));

        let jack = TalkMessage::talkback().add("tb_corner", vec![TalkValue::Seconds(0.3), TalkValue::Text("Eau Rouge".into()), TalkValue::Percent(80.0)]);
        let said = CoachMessage::try_from(jack.clone()).unwrap();
        assert_eq!((said.priority, said.topic.as_str(), said.max_delay, said.timed), (3, "talkback", 10.0, false));
        assert_eq!(said.phrases[0].args, [CoachArg::Seconds(0.3), CoachArg::Text("Eau Rouge".into()), CoachArg::Percent(80.0)]);
        assert_eq!(EngineerMessage::try_from(jack).unwrap_err(), TalkValue::Seconds(0.3));

        // A percentage and a whole number are both coaches'
        assert_eq!(EngineerValue::try_from(TalkValue::Percent(5.0)), Ok(EngineerValue::Percent(5.0)));
        assert_eq!(CoachArg::try_from(TalkValue::Int(7)), Ok(CoachArg::Int(7)));
    }
}
