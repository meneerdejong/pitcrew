//! Port of `Coaching/CoachMessages.cs`: what a coach says as keys and values, still without text. The text (and the
//! translation) comes from the response manager: the same logic can talk in every language, and the core stays apart
//! from text and sound.

use std::fmt;
use std::sync::atomic::{AtomicI32, Ordering};
use std::sync::Arc;

use super::car_health::WheelRef;
use super::track_corner_map::{TrackCornerMap, TrackTurn};

/// How the coach works, depending on the session.
/// Technique: practice, test, qualifying, time trial - lines, braking, counting down.
/// Race: tactics and encouragement; no count-downs between other cars.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum CoachMode {
    #[default]
    Off,
    Technique,
    Race,
}

/// The short words of the count-down. They are ready as sound, without delay.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum CueWord {
    Three,
    Two,
    One,
    Brake,
    TurnIn,
    Power,
    Flat,
    Lift,
}

/// A reference to a corner in a sentence. Short: only the name or the number (for the count-down).
///
/// The C# holds the turn and the map by reference; here the phrase carries a copy of the turn and the map it was on
/// when the phrase was made.
#[derive(Debug, Clone, PartialEq)]
pub struct TurnRef {
    pub turn: TrackTurn,
    pub map: Arc<TrackCornerMap>,
    pub short: bool,
}

impl TurnRef {
    pub fn new(turn: &TrackTurn, map: &Arc<TrackCornerMap>) -> Self {
        Self { turn: turn.clone(), map: Arc::clone(map), short: false }
    }

    pub fn short(turn: &TrackTurn, map: &Arc<TrackCornerMap>) -> Self {
        Self { turn: turn.clone(), map: Arc::clone(map), short: true }
    }
}

/// Which note of a track guide's corner: where to brake, the apex, the exit, the usual mistake.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum GuideField {
    Brake,
    Apex,
    Exit,
    Mistakes,
}

impl GuideField {
    pub const ALL: [GuideField; 4] = [GuideField::Brake, GuideField::Apex, GuideField::Exit, GuideField::Mistakes];
}

/// A track guide's note for a corner, spoken in the player's language (TrackGuides.Note). When the guide has no note
/// in that language the whole phrase is left out. Corner is the guide's own number (CornerCoach.GuideTurn), not the
/// map's.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct GuideNote {
    pub track: String,
    pub variation: String,
    pub corner: i32,
    pub field: GuideField,
}

/// One value of a phrase. The C# passes `object`s; these are the kinds the coaches pass: the value types of
/// `CoachMessages.cs` (`Meters`, `Percent`, `Kph`, `Seconds`, `GearNo`, `LapTimeValue`, `Times`, `TurnRef`,
/// `GuideNote`), `CarHealth.WheelRef`, and plain text and numbers.
#[derive(Debug, Clone, PartialEq)]
pub enum CoachArg {
    Turn(TurnRef),
    Meters(f32),
    Percent(f32),
    Kph(f32),
    Seconds(f32),
    GearNo(i32),
    LapTimeValue(f32),
    /// How often something happened: "twice", "three times".
    Times(i32),
    GuideNote(GuideNote),
    Wheel(WheelRef),
    Text(String),
    Int(i64),
    Float(f64),
    Bool(bool),
}

impl From<TurnRef> for CoachArg {
    fn from(v: TurnRef) -> Self {
        CoachArg::Turn(v)
    }
}
impl From<GuideNote> for CoachArg {
    fn from(v: GuideNote) -> Self {
        CoachArg::GuideNote(v)
    }
}
impl From<WheelRef> for CoachArg {
    fn from(v: WheelRef) -> Self {
        CoachArg::Wheel(v)
    }
}
impl From<&str> for CoachArg {
    fn from(v: &str) -> Self {
        CoachArg::Text(v.to_string())
    }
}
impl From<String> for CoachArg {
    fn from(v: String) -> Self {
        CoachArg::Text(v)
    }
}
impl From<i32> for CoachArg {
    fn from(v: i32) -> Self {
        CoachArg::Int(v as i64)
    }
}
impl From<f32> for CoachArg {
    fn from(v: f32) -> Self {
        CoachArg::Float(v as f64)
    }
}

/// As the C# values print themselves (`string.Join(", ", p.Args)` over records), for the logs.
impl fmt::Display for CoachArg {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            CoachArg::Turn(t) => write!(
                f,
                "TurnRef {{ Turn = PitCrewSharp.Core.Coaching.TrackTurn, Map = PitCrewSharp.Core.Coaching.TrackCornerMap, Short = {} }}",
                if t.short { "True" } else { "False" }
            ),
            CoachArg::Meters(v) => write!(f, "Meters {{ Value = {v} }}"),
            CoachArg::Percent(v) => write!(f, "Percent {{ Value = {v} }}"),
            CoachArg::Kph(v) => write!(f, "Kph {{ Value = {v} }}"),
            CoachArg::Seconds(v) => write!(f, "Seconds {{ Value = {v} }}"),
            CoachArg::GearNo(v) => write!(f, "GearNo {{ Value = {v} }}"),
            CoachArg::LapTimeValue(v) => write!(f, "LapTimeValue {{ Value = {v} }}"),
            CoachArg::Times(v) => write!(f, "Times {{ Value = {v} }}"),
            CoachArg::GuideNote(n) => write!(
                f,
                "GuideNote {{ Track = {}, Variation = {}, Corner = {}, Field = {:?} }}",
                n.track, n.variation, n.corner, n.field
            ),
            CoachArg::Wheel(w) => write!(f, "WheelRef {{ Index = {}, Key = {} }}", w.index, w.key()),
            CoachArg::Text(s) => f.write_str(s),
            CoachArg::Int(v) => write!(f, "{v}"),
            CoachArg::Float(v) => write!(f, "{v}"),
            CoachArg::Bool(v) => f.write_str(if *v { "True" } else { "False" }),
        }
    }
}

/// A sentence of the coach as a key plus values, still without text.
#[derive(Debug, Clone, PartialEq)]
pub struct CoachPhrase {
    pub key: String,
    pub args: Vec<CoachArg>,
}

impl CoachPhrase {
    pub fn new(key: impl Into<String>, args: Vec<CoachArg>) -> Self {
        Self { key: key.into(), args }
    }
}

static NEXT_ID: AtomicI32 = AtomicI32::new(0);

#[derive(Debug, Clone, PartialEq)]
pub struct CoachMessage {
    id: i32,
    pub phrases: Vec<CoachPhrase>,
    /// Higher goes first. Feedback on the corner being worked on goes before general talk.
    pub priority: i32,
    /// The kind, so a newer version replaces an older one in the queue.
    pub topic: String,
    /// Belongs on the beat (the cue for the count-down): play at once, not at the back of the normal speech queue.
    pub timed: bool,
    /// How long the message may wait for a quiet moment (s). After that it is no longer true ("box this lap" after the
    /// pit entry) and it lapses.
    pub max_delay: f32,
    /// The corner this is about, when the text does not name it itself ("Same again. You braked 20 metres late."). If
    /// the message has to wait a few seconds, the coach puts the corner in front: otherwise you hear it at the next
    /// corner and think it is about that one.
    pub about: Option<TurnRef>,
    /// The message waits at least this long (s) before it is said. Jack's reaction to a place won or lost came at
    /// once, and Fred (who reports the overtake) 6 to 21 s later because of it (Spa, 1 October): Jack now waits for
    /// Fred.
    pub delay: f32,
}

impl Default for CoachMessage {
    fn default() -> Self {
        Self::new()
    }
}

impl CoachMessage {
    pub fn new() -> Self {
        Self {
            id: NEXT_ID.fetch_add(1, Ordering::SeqCst) + 1,
            phrases: Vec::new(),
            priority: 0,
            topic: String::new(),
            timed: false,
            max_delay: 30.0,
            about: None,
            delay: 0.0,
        }
    }

    /// A message with the two things nearly every one sets: `new CoachMessage { Priority = p, Topic = t }`.
    pub fn with(priority: i32, topic: impl Into<String>) -> Self {
        Self { priority, topic: topic.into(), ..Self::new() }
    }

    /// The number of this message: every message made gets the next one.
    pub fn id(&self) -> i32 {
        self.id
    }

    pub fn add(mut self, key: impl Into<String>, args: Vec<CoachArg>) -> Self {
        self.phrases.push(CoachPhrase::new(key, args));
        self
    }

    /// [`add`](Self::add) on a message that is kept in a variable.
    pub fn push(&mut self, key: impl Into<String>, args: Vec<CoachArg>) -> &mut Self {
        self.phrases.push(CoachPhrase::new(key, args));
        self
    }
}

impl fmt::Display for CoachMessage {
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

/// Where the coach talks to. In the app: text through the response manager and sound through the speech service and
/// the cue player. In the simulation: a log.
pub trait CornerCoachOutput {
    /// How long saying it takes (s). After `prepare` the real length.
    fn estimate(&mut self, message: &CoachMessage) -> f32;

    /// Is someone (another coach) talking now, or is speech waiting? Then Jack waits himself, instead of joining the
    /// back of the queue and starting about a corner twenty seconds late.
    fn busy(&self) -> bool {
        false
    }

    /// Speak it in advance, so it can sound later without waiting.
    fn prepare(&mut self, message: &CoachMessage);

    /// Say it now; the coach has chosen the moment.
    fn say(&mut self, message: &CoachMessage);

    /// A count-down word, now.
    fn cue(&mut self, word: CueWord);

    /// The count-down is running: other coaches quiet for a moment.
    fn cue_window(&mut self, active: bool);

    /// The corner map has been built (again); keep it.
    fn map_ready(&mut self, map: &TrackCornerMap);

    fn log(&mut self, text: &str);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_message_is_keys_and_values_with_the_csharp_defaults() {
        let first = CoachMessage::new();
        let second = CoachMessage::with(7, "tech-focus")
            .add("cc_focus", vec![CoachArg::Seconds(0.25), CoachArg::Meters(20.0)])
            .add("ch_puncture", vec![WheelRef::new(1).into()]);
        assert!(second.id() > first.id());
        assert_eq!((first.max_delay, first.delay, first.priority, first.timed), (30.0, 0.0, 0, false));
        assert_eq!(first.topic, "");
        assert_eq!((second.priority, second.topic.as_str()), (7, "tech-focus"));
        assert_eq!(second.phrases.len(), 2);
        assert_eq!(
            second.to_string(),
            "cc_focus(Seconds { Value = 0.25 }, Meters { Value = 20 }) | ch_puncture(WheelRef { Index = 1, Key = speech.tyre_fr })"
        );
        assert_eq!(first.to_string(), "");
    }

    #[test]
    fn values_print_as_the_csharp_records_do() {
        let map = Arc::new(TrackCornerMap::default());
        let turn = TrackTurn { number: 3, ..Default::default() };
        assert!(CoachArg::from(TurnRef::short(&turn, &map)).to_string().ends_with("Short = True }"));
        assert!(!TurnRef::new(&turn, &map).short);
        let note = GuideNote { track: "Spa".into(), variation: "GP".into(), corner: 5, field: GuideField::Brake };
        assert_eq!(CoachArg::from(note).to_string(), "GuideNote { Track = Spa, Variation = GP, Corner = 5, Field = Brake }");
        assert_eq!(CoachArg::from("Verstappen").to_string(), "Verstappen");
        assert_eq!(CoachArg::from(8).to_string(), "8");
        assert_eq!(CoachArg::Times(2).to_string(), "Times { Value = 2 }");
    }
}
