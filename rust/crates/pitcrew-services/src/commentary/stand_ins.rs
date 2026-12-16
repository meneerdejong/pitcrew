//! What the commentary uses of the parts of `PitCrew.Services` that are not ported yet, as traits and plain data:
//! exactly what `RaceCommentary` calls, nothing more. The real types implement these when they are ported.
//!
//! | C# | here |
//! |---|---|
//! | `RaceCommentary.IAir` (implemented by `CoachingEngine`) | [`Air`] |
//! | `ResponseManager` (`GetRandomResponse`, `ForgetLastChoice`, `CurrentLanguage`), `Localization.L` (`Get`, `Agree`, `Culture` for whole numbers) and `CornerCoachPhrases.Value` for a `Seconds` and a `LapTimeValue` | [`PhraseBook`] |
//! | `ParticipantTracker` (`Field`, `Get`, `GapBetween`, `WhyLostPlace(s)`, `SameVehicle`, `Classes`, `Multiclass`, `GridKnown`, `HasField`) | [`FieldTracker`] |
//! | `ParticipantTracker.Driver` and its event classes | [`Driver`], [`OvertakeEvent`], [`BattleEvent`], [`FastestLapEvent`], [`DriverEvent`], [`IncidentEvent`], [`FinishEvent`] |
//! | `Ai.CalmMoments.RaceFacts`, `RaceCar` | [`RaceFacts`], [`RaceCar`] |
//! | `Func<string, RaceFacts, CancellationToken, Task<string?>>` (`AiColour`) | [`AiColour`], [`AiAnswer`], [`AiPoll`], [`AiCancel`] |
//! | `System.Random` (seeded, or `ReplayMode.NewRandom()`) | [`CommentaryRandom`], implemented for `DotNetRandom` |

use std::cell::Cell;
use std::rc::Rc;

use pitcrew_core::championship::DotNetRandom;

pub use super::text::PhraseValue;

/// The air time Fred shares with Jack and Carlo (`RaceCommentary.IAir`).
pub trait Air {
    /// Is there room for a new line?
    fn is_clear(&self) -> bool;

    /// Says a line. False when that persona is off or the frequency skips it.
    fn say(&self, text: &str, persona: &str, trigger: &str) -> bool;

    /// Another coach has just said this (the spotter called the rival into the pits): Fred leaves it.
    fn taken(&self, _topic: &str, _persona: &str) -> bool {
        false
    }

    /// Fred said it: the others leave it.
    fn claim(&self, _topic: &str, _persona: &str) {}

    /// News overtakes what this persona is saying (the lights go out during the welcome): it fades out, gone.
    fn interrupt(&self, _persona: &str) {}
}

/// The lines and the words: what the commentary asks of `ResponseManager`, `L` and `CornerCoachPhrases`.
pub trait PhraseBook {
    /// `ResponseManager.CurrentLanguage`.
    fn current_language(&self) -> String;

    /// `ResponseManager.GetRandomResponse`: a variant of a trigger's line with its `{n}` still in it; "" when there
    /// is none.
    fn random_response(&self, persona: &str, trigger: &str) -> String;

    /// `ResponseManager.ForgetLastChoice`: what is said is two lines joined, the recording of one does not fit.
    fn forget_last_choice(&self);

    /// `L.Get(key, args)`: a string of the interface language, filled in.
    fn text(&self, key: &str, args: &[PhraseValue]) -> String;

    /// `L.Agree`: counted nouns in the form their number asks for (Polish, Russian); other languages unchanged.
    fn agree(&self, text: &str) -> String;

    /// `CornerCoachPhrases.Value(new Seconds(s))`: "three tenths", "1.4 seconds".
    fn seconds_text(&self, seconds: f32) -> String;

    /// `CornerCoachPhrases.Value(new LapTimeValue(s))`: "1:42.3".
    fn lap_time_text(&self, seconds: f32) -> String;

    /// `value.ToString("0", L.Culture)`: a whole number as the language writes it.
    fn whole_number(&self, value: f32) -> String {
        super::text::fixed_f32(value, 0, 1)
    }
}

/// A driver as Fred sees him (`ParticipantTracker.Driver`).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Driver {
    pub name: String,
    pub position: i32,
    pub grid: i32,
    pub laps_completed: i32,
    pub best_lap: f32,
    pub pace: Option<f32>,
    pub in_pit: bool,
    pub pit_stops: i32,
    pub laps_led: i32,
    pub is_player: bool,
    pub finished: bool,
    pub class: String,
    pub class_position: i32,
    pub vehicle_id: String,
}

/// `ParticipantTracker.OvertakeEvent`.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct OvertakeEvent {
    /// The class of both cars in a multiclass race (empty otherwise); `new_position` is then the place in it.
    pub class: String,
    pub overtaker_name: String,
    pub passed_name: String,
    pub new_position: i32,
    pub lap_distance: f32,
    /// How much quicker a lap the overtaker was, when known.
    pub pace_delta: Option<f32>,
}

/// `ParticipantTracker.BattleEvent`.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct BattleEvent {
    /// Ahead.
    pub driver1_name: String,
    /// Behind.
    pub driver2_name: String,
    pub position: i32,
    pub class: String,
    pub gap_seconds: f32,
    pub lap_distance: f32,
    pub laps: i32,
    /// How much quicker a lap the car behind is (negative: the car ahead).
    pub pace_delta: Option<f32>,
    pub involves_player: bool,
}

/// `ParticipantTracker.FastestLapEvent`.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct FastestLapEvent {
    pub driver_name: String,
    pub lap_time: f32,
    pub previous_time: f32,
    pub previous_driver: String,
    pub is_player: bool,
    /// The class, when this is the fastest lap of a class in a multiclass race (not of the whole field).
    pub class: String,
}

/// `ParticipantTracker.DriverEvent`: retired, into the pits, out of them.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct DriverEvent {
    pub driver_name: String,
    pub position: i32,
    pub is_player: bool,
    pub class: String,
}

/// `ParticipantTracker.IncidentEvent`.
#[derive(Debug, Clone, PartialEq)]
pub struct IncidentEvent {
    pub driver_name: String,
    pub position: i32,
    /// "crash", "contact", "spin", "moment", "slowing", "dropped".
    pub kind: String,
    pub is_player: bool,
    pub class: String,
    pub other_name: String,
    pub other_is_player: bool,
    /// Cars caught up in a crash.
    pub count: i32,
    /// Where it happened (lap distance), -1 when not known.
    pub lap_distance: f32,
}

impl Default for IncidentEvent {
    fn default() -> Self {
        IncidentEvent {
            driver_name: String::new(),
            position: 0,
            kind: String::new(),
            is_player: false,
            class: String::new(),
            other_name: String::new(),
            other_is_player: false,
            count: 1,
            lap_distance: -1.0,
        }
    }
}

/// `ParticipantTracker.FinishEvent`.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct FinishEvent {
    pub driver_name: String,
    pub position: i32,
    pub is_player: bool,
    /// The grid slot, 0 when not known.
    pub grid_position: i32,
    pub laps_led: i32,
    pub gap_to_winner: Option<f32>,
    pub class: String,
    pub class_winner: bool,
}

/// The field as `ParticipantTracker` keeps it, for what the commentary reads of it.
///
/// The C# raises the tracker's events while it updates, and the commentary's handlers read the tracker right then.
/// Whoever owns both here calls [`RaceCommentary::on_overtake`](super::RaceCommentary::on_overtake) and the others
/// at that same point.
pub trait FieldTracker {
    /// `Field`: who is still running (or has finished), in order.
    fn field(&self) -> Rc<[Driver]>;
    /// `Get(name)`.
    fn get(&self, name: &str) -> Option<Driver>;
    /// `HasField`: two cars or more.
    fn has_field(&self) -> bool;
    /// `Multiclass`.
    fn multiclass(&self) -> bool;
    /// `GridKnown`.
    fn grid_known(&self) -> bool;
    /// `Classes`: the classes on the track, the fastest first.
    fn classes(&self) -> Vec<String>;
    /// `GapBetween`: the gap as timing gives it, or `None` when it cannot be measured (yet).
    fn gap_between(&self, ahead: &str, behind: &str) -> Option<f32>;
    /// `WhyLostPlace`: "pit", "contact", "incident", "slow", "battle" or `None` (a clean pass).
    fn why_lost_place(&self, name: &str) -> Option<String>;
    /// `SameVehicle`: a new driver name on the same car.
    fn same_vehicle(&self, old_name: &str, new_name: &str) -> bool;

    /// `WhyLostPlaces`: the first of these that lost its place for a reason other than a clean pass or a fight, else
    /// "battle" if one was a fight, else `None`.
    fn why_lost_places(&self, names: &[String]) -> Option<String> {
        let mut result: Option<String> = None;
        for n in names {
            let why = self.why_lost_place(n);
            if matches!(
                why.as_deref(),
                Some("pit" | "contact" | "incident" | "slow")
            ) {
                return why;
            }
            if result.is_none() {
                result = why;
            }
        }
        result
    }
}

pub use crate::ai::calm_moments::{RaceCar, RaceFacts};

/// The `CancellationToken` of a session: set when the session ends, so a request still running can stop.
#[derive(Debug, Clone, Default)]
pub struct AiCancel(Rc<Cell<bool>>);

impl AiCancel {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn cancel(&self) {
        self.0.set(true);
    }

    pub fn is_cancelled(&self) -> bool {
        self.0.get()
    }
}

/// Where an answer of the AI stands (`Task<string?>`).
#[derive(Debug, Clone, PartialEq)]
pub enum AiPoll {
    /// Not there yet.
    Pending,
    /// The line, or `None` when the AI had nothing (or the number guard left nothing).
    Done(Option<String>),
    /// It failed, with the reason.
    Failed(String),
}

/// An answer on its way.
pub trait AiAnswer {
    fn poll(&mut self) -> AiPoll;
}

/// An answer that is there at once (a fake in the sims).
impl AiAnswer for AiPoll {
    fn poll(&mut self) -> AiPoll {
        self.clone()
    }
}

/// Fred's line for a quiet spell, worded by the AI from the race as it stands: the persona and the facts in, the
/// answer out (`RaceCommentary.AiColour`). An `Err` is the C# delegate throwing.
pub trait AiColour {
    fn ask(
        &mut self,
        persona: &str,
        facts: &RaceFacts,
        cancel: &AiCancel,
    ) -> Result<Box<dyn AiAnswer>, String>;
}

/// The random numbers the commentary draws: `System.Random.Next()`, `Next(max)` and `NextDouble()`.
pub trait CommentaryRandom {
    fn next(&mut self) -> i32;
    fn next_max(&mut self, max: i32) -> i32;
    fn next_double(&mut self) -> f64;
}

impl CommentaryRandom for DotNetRandom {
    fn next(&mut self) -> i32 {
        DotNetRandom::next(self)
    }

    fn next_max(&mut self, max: i32) -> i32 {
        DotNetRandom::next_max(self, max)
    }

    fn next_double(&mut self) -> f64 {
        DotNetRandom::next_double(self)
    }
}
