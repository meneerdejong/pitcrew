//! Port of `Ai/CalmMoments.cs`.
//!
//! The C# asks the AI with a `Task`; here the question runs on a thread of its own ([`CalmMoments::new`]) or, for a
//! fake that answers at once, on the caller's ([`CalmMoments::inline`]), as a finished task is taken at once there.
//! The clock is seconds as a number where the C# has a `DateTime`.

use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

use pitcrew_core::coaching::{CornerFinding, FindingKind};
use pitcrew_core::strategy::StrategySnapshot;

use super::number_guard::NumberGuard;
use super::text::{fixed_f32, fixed_f64, lap_time, one_optional_decimal, NEW_LINE};

/// One corner of the lap just driven, against the driver's best pass there (CornerCoach).
#[derive(Debug, Clone, PartialEq)]
pub struct CornerLoss {
    pub corner: i32,
    pub name: Option<String>,
    pub lost_s: f32,
    /// What Jack's diagnosis found different, ready to read: "apex_slow 8.6 km/h (best 120.9)".
    pub differs: Vec<String>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct LapFacts {
    pub lap: i32,
    pub lap_time: f32,
    pub valid: bool,
    /// The session's best valid lap before this one; 0 for none yet.
    pub best_lap: f32,
    /// The lap before; 0 for none.
    pub previous_lap: f32,
    /// The lap had an off or a big moment.
    pub offs: bool,
    /// The corners where this lap lost most against the best pass, worst first (at most two).
    pub corners: Vec<CornerLoss>,
    /// The corner Jack works on now, if any.
    pub focus_corner: Option<i32>,
}

/// Carlo's numbers when he made a call (RaceEngineer's StrategySnapshot); 0 or `None` where he has none.
#[derive(Debug, Clone, PartialEq)]
pub struct StrategyFacts {
    /// Laps completed (the engine's count: spacing and a new session); the question says the lap being driven.
    pub lap: i32,
    /// What Carlo just said, as he said it.
    pub call: String,
    pub race_started: bool,
    pub fuel_now: f32,
    pub litres_per_lap: f32,
    pub laps_to_go: f32,
    pub litres_to_finish: f32,
    pub margin_at_flag: Option<f32>,
    pub save_per_lap: f32,
    /// The planned stops, ready to read: "in at the end of lap 14, add 12.5 l, for fuel".
    pub stops: Vec<String>,
    pub pit_loss: f32,
    /// Litres short of the flag (with the margin) without a stop: the "save 2.8 a lap or box" calls.
    pub short_without_stop: f32,
}

/// One car in the race, for Fred and Ed (ParticipantTracker): its place, name and gap to the car ahead.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct RaceCar {
    pub position: i32,
    /// The place in its class in a multiclass race; 0 otherwise.
    pub class_position: i32,
    pub name: String,
    pub car_class: Option<String>,
    pub gap_ahead_s: Option<f32>,
    pub in_pit: bool,
    pub pit_stops: i32,
    pub is_player: bool,
    pub completed_laps: i32,
    pub recent_pace_seconds: Option<f32>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct RaceFacts {
    pub track: String,
    /// The lap the leader is on; `total_laps` 0 when the race runs on time or isn't known.
    pub leader_lap: i32,
    pub total_laps: i32,
    pub field_size: i32,
    pub player: String,
    /// The leaders and the cars around the player, in order.
    pub cars: Vec<RaceCar>,
    pub replay: bool,
    pub elapsed_seconds: Option<f64>,
    pub remaining_seconds: Option<f64>,
    pub rain_density: Option<f32>,
    pub track_temperature: Option<f32>,
    pub recent_events: Vec<String>,
    pub recent_commentary: Vec<String>,
    pub background: Vec<String>,
    pub angle: String,
}

/// One line to say: who says it and what.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Line {
    pub coach: String,
    pub text: String,
}

/// A question for the AI: the coach, the question, and the facts it was made from (for the fakes in the tests).
#[derive(Debug, Clone, PartialEq)]
pub struct Request {
    pub coach: String,
    pub question: String,
    pub lap: Option<LapFacts>,
    pub strategy: Option<StrategyFacts>,
}

/// Why the AI gave no line: the session was reset while it was asked (the C#'s OperationCanceledException), or it
/// failed with this message.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum AskError {
    Cancelled,
    Failed(String),
}

/// The AI: the question in, the line out (`Ok(None)` when it failed or the number guard left nothing). The flag is
/// set when the session is reset while the question is out.
pub type Ask = Arc<dyn Fn(&Request, &AtomicBool) -> Result<Option<String>, AskError> + Send + Sync>;
/// The engine's speech clock in seconds (a replay's own time in the sims).
pub type Clock = Arc<dyn Fn() -> f64 + Send + Sync>;

struct Pending {
    id: u64,
    coach: String,
    lap: i32,
    asked_at: f64,
    text: Option<String>,
    ready: bool,
}

struct State {
    session: Arc<AtomicBool>,
    /// At most one line waiting per coach, in the slots of the C# `Dictionary`: a new coach takes the slot freed
    /// last, else a new one at the end, and they are gone through in slot order.
    pending: Vec<Option<Pending>>,
    free: Vec<usize>,
    last_asked_lap: HashMap<String, i32>,
    spoken_by: HashMap<String, i32>,
    /// `None`: `DateTime.MinValue`.
    last_spoken_at: Option<f64>,
    session_lap: i32,
    next_id: u64,
}

impl State {
    fn slot_of(&self, coach: &str) -> Option<usize> {
        self.pending.iter().position(|p| p.as_ref().is_some_and(|p| p.coach == coach))
    }

    fn remove(&mut self, coach: &str) {
        if let Some(slot) = self.slot_of(coach) {
            self.pending[slot] = None;
            self.free.push(slot);
        }
    }

    fn reset(&mut self) {
        self.session.store(true, Ordering::SeqCst);
        self.session = Arc::new(AtomicBool::new(false));
        self.pending.clear();
        self.free.clear();
        self.last_asked_lap.clear();
        self.spoken_by.clear();
        self.last_spoken_at = None;
        self.session_lap = 0;
    }
}

struct Inner {
    ask: Ask,
    clock: Clock,
    on_thread: bool,
    state: Mutex<State>,
    log: Mutex<Option<Box<dyn Fn(&str) + Send + Sync>>>,
}

/// Layer 2 of the AI coaching (Docs/PLAN-AI-COACHING.md part 5): in a calm moment on track a coach's AI says one
/// short line. The rules pick the moment and give the facts, the AI only words them:
///  - Jack, after a lap with something to change: the one thing to change on the next lap ([`Self::on_lap`]);
///  - Carlo, after a strategy call (a stop, fuel): why, from his race engineer's numbers
///    ([`Self::on_strategy_call`]);
///  - Fred and Ed fill the commentary's quiet spells with a line about the race (RaceCommentary.AiColour, with
///    [`Self::colour_question`]): that goes through the commentary's own air, not through here.
///
/// The AI is asked right away, without tools (one fast request), so the line is ready by the time a calm moment
/// comes. It is spoken only when the engine says it's calm for as long as the line takes to say (no other coach
/// talking, no countdown cue window, no spotter call, no car close ahead, a straight long enough to finish before
/// the next braking zone), at least [`Self::MIN_SECONDS_BETWEEN_LINES`] after the last AI line; not ready, or no such
/// moment within [`Self::MAX_AGE_SECONDS`]: dropped, never said late. Each coach has its own limits.
/// Off unless the driver switches it on in the AI tab (it speaks while driving, and live data goes to the provider).
pub struct CalmMoments {
    inner: Arc<Inner>,
}

const CARLO_NUMBERS: &str = "YOUR NUMBERS:";
const NUMBERS_RULE: &str = "only numbers from the facts below";

fn system_clock() -> Clock {
    Arc::new(|| std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0.0, |d| d.as_secs_f64()))
}

impl CalmMoments {
    /// Jack: at most one line every this many laps, and this many a session.
    pub const LAPS_BETWEEN_LINES: i32 = 2;
    pub const MAX_LINES_PER_SESSION: i32 = 15;
    /// Carlo: at most one explanation every this many laps, and this many a session.
    pub const CARLO_LAPS_BETWEEN: i32 = 3;
    pub const CARLO_MAX_PER_SESSION: i32 = 6;
    /// Between two AI lines, whoever says them: the coaches don't take turns at the microphone.
    pub const MIN_SECONDS_BETWEEN_LINES: f64 = 25.0;
    /// A line older than this is about something else by now.
    pub const MAX_AGE_SECONDS: f64 = 40.0;

    /// The AI is asked on a thread of its own.
    pub fn new(ask: Ask, clock: Option<Clock>) -> Self {
        Self::build(ask, clock, true)
    }

    /// The AI is asked on the caller's thread: for a fake that answers at once, so a replay sees the answer when it
    /// happens.
    pub fn inline(ask: Ask, clock: Option<Clock>) -> Self {
        Self::build(ask, clock, false)
    }

    fn build(ask: Ask, clock: Option<Clock>, on_thread: bool) -> Self {
        let state = State {
            session: Arc::new(AtomicBool::new(false)),
            pending: Vec::new(),
            free: Vec::new(),
            last_asked_lap: HashMap::new(),
            spoken_by: HashMap::new(),
            last_spoken_at: None,
            session_lap: 0,
            next_id: 0,
        };
        CalmMoments {
            inner: Arc::new(Inner { ask, clock: clock.unwrap_or_else(system_clock), on_thread, state: Mutex::new(state), log: Mutex::new(None) }),
        }
    }

    /// What happened, for sync.log and the tests: asked, answered after, spoken after, dropped and why. The listener
    /// is called while the calm moments are busy: it must not call back into them.
    pub fn on_log(&self, listener: Option<Box<dyn Fn(&str) + Send + Sync>>) {
        *self.inner.log.lock().unwrap_or_else(|e| e.into_inner()) = listener;
    }

    /// Lines spoken this session, every coach.
    pub fn spoken(&self) -> i32 {
        self.inner.state().spoken_by.values().sum()
    }

    pub fn spoken_by(&self, coach: &str) -> i32 {
        self.inner.state().spoken_by.get(coach).copied().unwrap_or(0)
    }

    /// Jack, at the lap line: asks when the lap has something to change and his limits allow.
    pub fn on_lap(&self, facts: &LapFacts) {
        if !Self::worth_saying(facts) {
            return;
        }
        let request = Request { coach: "Jack".to_string(), question: Self::question(facts), lap: Some(facts.clone()), strategy: None };
        self.ask(request, facts.lap, Self::LAPS_BETWEEN_LINES, Self::MAX_LINES_PER_SESSION, &summary(facts));
    }

    /// Carlo, right after he said a strategy call: asks for the why when his limits allow.
    pub fn on_strategy_call(&self, facts: &StrategyFacts) {
        if !Self::explains(facts) {
            self.inner.log(&format!("Carlo, lap {}: not asked, his plan doesn't hold the numbers of the call ({})", facts.lap, facts.call));
            return;
        }
        let request = Request { coach: "Carlo".to_string(), question: Self::carlo_question(facts), lap: None, strategy: Some(facts.clone()) };
        self.ask(request, facts.lap, Self::CARLO_LAPS_BETWEEN, Self::CARLO_MAX_PER_SESSION, &facts.call);
    }

    /// Whether Carlo's numbers can explain his call: a plan with a fuel use per lap, and every number of the call in
    /// it. Right after a stop the call has the new plan ("next stop at the end of lap 12") while the published one
    /// still says lap 6 until the lap ends (carlo-sim 401 --calm): the why would contradict the call, so it isn't
    /// asked.
    pub fn explains(f: &StrategyFacts) -> bool {
        if f.litres_per_lap <= 0.0 {
            return false;
        }
        let question = Self::carlo_question(f);
        let numbers = question.find(CARLO_NUMBERS).map_or("", |at| &question[at..]);
        NumberGuard::new([numbers]).unbacked(&f.call).is_empty()
    }

    fn ask(&self, request: Request, lap: i32, laps_between: i32, max_per_session: i32, summary: &str) {
        let inner = &self.inner;
        let coach = request.coach.clone();
        let (id, session) = {
            let mut state = inner.state();
            // Lap numbers going back: a new session
            if lap < state.session_lap - 1 {
                state.reset();
            }
            state.session_lap = state.session_lap.max(lap);
            if state.spoken_by.get(&coach).copied().unwrap_or(0) >= max_per_session {
                return;
            }
            if state.last_asked_lap.get(&coach).is_some_and(|last| lap - last < laps_between) {
                return;
            }
            let slot = state.slot_of(&coach);
            if slot.and_then(|s| state.pending[s].as_ref()).is_some_and(|waiting| !waiting.ready) {
                return; // his last question is still out
            }
            state.last_asked_lap.insert(coach.clone(), lap);
            state.next_id += 1;
            let id = state.next_id;
            let pending = Pending { id, coach: coach.clone(), lap, asked_at: (inner.clock)(), text: None, ready: false };
            match slot.or_else(|| state.free.pop()) {
                Some(slot) => state.pending[slot] = Some(pending),
                None => state.pending.push(Some(pending)),
            }
            inner.log(&format!("{coach}, lap {lap}: asked ({summary})"));
            (id, state.session.clone())
        };
        let run = {
            let inner = inner.clone();
            move || {
                let text = match (inner.ask)(&request, &session) {
                    Ok(text) => text.map(|t| t.trim().to_string()),
                    Err(AskError::Cancelled) => None,
                    Err(AskError::Failed(message)) => {
                        inner.log(&format!("{}, lap {lap}: the AI failed: {message}", request.coach));
                        None
                    }
                };
                inner.answer(id, &request.coach, text);
            }
        };
        if inner.on_thread {
            std::thread::spawn(run);
        } else {
            run();
        }
    }

    /// Every frame: the line to say now, or `None`. `calm_for` answers whether nothing else needs the air for that
    /// many seconds (the time the line takes to say) and that coach may speak. The oldest ready line goes first.
    pub fn take(&self, calm_for: impl Fn(&str, f64) -> bool) -> Option<Line> {
        let inner = &self.inner;
        let mut state = inner.state();
        let now = (inner.clock)();
        let waiting: Vec<(String, i32, f64, bool, bool)> = state
            .pending
            .iter()
            .flatten()
            .map(|p| (p.coach.clone(), p.lap, p.asked_at, p.ready, p.text.as_deref().unwrap_or("").is_empty()))
            .collect();
        for (coach, lap, asked_at, ready, empty) in waiting {
            if now - asked_at > Self::MAX_AGE_SECONDS {
                inner.log(&format!(
                    "{coach}, lap {lap}: dropped, {} within {} s",
                    if ready { "no calm moment" } else { "no answer" },
                    fixed_f64(Self::MAX_AGE_SECONDS, 0, 1)
                ));
                state.remove(&coach);
            } else if ready && empty {
                state.remove(&coach);
            }
        }
        if state.last_spoken_at.is_some_and(|last| now - last < Self::MIN_SECONDS_BETWEEN_LINES) {
            return None;
        }
        // A coach who can't speak now (asked to be quiet) doesn't hold up the other's line
        let mut ready: Vec<&Pending> = state.pending.iter().flatten().filter(|p| p.ready).collect();
        ready.sort_by(|a, b| a.asked_at.partial_cmp(&b.asked_at).unwrap_or(std::cmp::Ordering::Equal));
        let next = ready.into_iter().find(|p| calm_for(&p.coach, Self::speak_seconds(p.text.as_deref().unwrap_or(""))))?;
        let (coach, lap, asked_at, text) = (next.coach.clone(), next.lap, next.asked_at, next.text.clone().unwrap_or_default());
        state.remove(&coach);
        *state.spoken_by.entry(coach.clone()).or_insert(0) += 1;
        state.last_spoken_at = Some(now);
        inner.log(&format!("{coach}, lap {lap}: spoken {} s after it was asked: {text}", fixed_f64(now - asked_at, 1, 1)));
        Some(Line { coach, text })
    }

    /// Forget the session: the questions out are cancelled, the limits start again.
    pub fn reset(&self) {
        self.inner.state().reset();
    }

    /// How long a line takes to say: about 2.7 words a second, and a second to start.
    pub fn speak_seconds(text: &str) -> f64 {
        1.0 + text.split(' ').filter(|w| !w.is_empty()).count() as f64 / 2.7
    }

    /// A lap with something to change: an off, a corner that lost a tenth against the best pass, or a lap three
    /// tenths off the best. A lap close to the best everywhere gets nothing: Jack's rules have the praise.
    pub fn worth_saying(f: &LapFacts) -> bool {
        f.offs || f.corners.iter().any(|c| c.lost_s >= 0.1) || (f.best_lap > 0.0 && f.lap_time - f.best_lap >= 0.3)
    }

    /// Jack's question: the instruction (English, like PitCrew's other rules) and the lap's facts.
    pub fn question(f: &LapFacts) -> String {
        let mut sb = String::new();
        line(
            &mut sb,
            &format!(
                "CALM MOMENT ON TRACK: the driver is on a straight right now, between corners. Say the one thing to change \
                 on the next lap, in one or two short spoken sentences (about 12 words), as you would on the radio. \
                 No greeting, no list, no lap time read out; {NUMBERS_RULE}, corners by their number."
            ),
        );
        line(&mut sb, "");
        line(&mut sb, "FACTS OF THE LAP JUST DRIVEN:");
        sb.push_str(&format!("lap {}: {}{}", f.lap, lap_time(f.lap_time), if f.valid { "" } else { " (not valid)" }));
        if f.best_lap > 0.0 {
            sb.push_str(&format!(", {} s against the best ({})", signed(f.lap_time - f.best_lap), lap_time(f.best_lap)));
        }
        if f.previous_lap > 0.0 {
            sb.push_str(&format!(", previous lap {}", lap_time(f.previous_lap)));
        }
        line(&mut sb, ".");
        if f.offs {
            line(&mut sb, "The lap had an off or a big moment.");
        }
        for c in &f.corners {
            let name = c.name.as_deref().filter(|n| !n.is_empty()).map_or(String::new(), |n| format!(" ({n})"));
            let differs = if c.differs.is_empty() { String::new() } else { format!("; differs: {}", c.differs.join(", ")) };
            line(&mut sb, &format!("Corner {}{name}: {} s lost against the best pass{differs}.", c.corner, fixed_f32(c.lost_s, 2, 1)));
        }
        if let Some(focus) = f.focus_corner {
            line(&mut sb, &format!("Jack's current focus: corner {focus}."));
        }
        sb.trim_end().to_string()
    }

    /// Carlo's question: why the call he just made, from his numbers. The call itself is not repeated: he said it
    /// already.
    pub fn carlo_question(f: &StrategyFacts) -> String {
        let mut sb = String::new();
        line(
            &mut sb,
            &format!(
                "CALM MOMENT ON TRACK: the driver is on a straight right now. You just told them on the radio: \"{}\". \
                 In one or two short spoken sentences (about 12 words), say why, from your numbers below. Don't repeat the \
                 call itself, no greeting; {NUMBERS_RULE}.",
                f.call
            ),
        );
        line(&mut sb, "");
        line(&mut sb, CARLO_NUMBERS);
        // The lap being driven, numbered as the game shows it and as Carlo's calls say it ("box at the end of lap 14")
        let mut parts =
            vec![if f.race_started { format!("driving lap {}", f.lap.wrapping_add(1)) } else { "before the race (the plan is for the race ahead)".to_string() }];
        if f.fuel_now > 0.0 {
            parts.push(format!("fuel now {} l", fixed_f32(f.fuel_now, 1, 1)));
        }
        if f.litres_per_lap > 0.0 {
            parts.push(format!("{} l per lap", fixed_f32(f.litres_per_lap, 2, 1)));
        }
        if f.fuel_now > 0.0 && f.litres_per_lap > 0.0 {
            parts.push(format!("{} laps of fuel", fixed_f32(f.fuel_now / f.litres_per_lap, 1, 1)));
        }
        if f.laps_to_go > 0.0 {
            parts.push(format!("{} laps to go", fixed_f32(f.laps_to_go, 1, 1)));
        }
        if f.litres_to_finish > 0.0 {
            parts.push(format!("{} l needed to the flag", fixed_f32(f.litres_to_finish, 1, 1)));
        }
        if let Some(margin) = f.margin_at_flag {
            parts.push(format!("margin at the flag {} l", fixed_f32(margin, 1, 1)));
        }
        if f.save_per_lap > 0.0 {
            parts.push(format!("save {} l per lap", fixed_f32(f.save_per_lap, 2, 1)));
        }
        if f.short_without_stop > 0.0 {
            parts.push(format!("without a stop {} l short", fixed_f32(f.short_without_stop, 1, 1)));
        }
        if f.pit_loss > 0.0 {
            parts.push(format!("a stop costs {} s", fixed_f32(f.pit_loss, 0, 1)));
        }
        line(&mut sb, &format!("{}.", parts.join("; ")));
        for stop in &f.stops {
            line(&mut sb, &format!("Planned stop: {stop}."));
        }
        sb.trim_end().to_string()
    }

    /// Carlo's numbers from his latest plan (RaceEngineer.LatestSnapshot) when he said `said`.
    pub fn facts(s: &StrategySnapshot, lap: i32, said: &str) -> StrategyFacts {
        let plan = s.result.as_ref();
        let stops = plan.map_or(Vec::new(), |plan| {
            plan.stops
                .iter()
                .map(|p| {
                    format!(
                        "in at the end of lap {}, add {} l{}, for {}",
                        p.lap,
                        fixed_f32(p.fuel_to_add, 1, 1),
                        if p.change_tyres { ", new tyres" } else { "" },
                        p.reason.to_string().to_lowercase()
                    )
                })
                .collect()
        });
        StrategyFacts {
            lap,
            call: said.to_string(),
            race_started: plan.map(|p| p.pre_race) != Some(true),
            fuel_now: s.fuel_now,
            litres_per_lap: s.litres_per_lap,
            laps_to_go: plan.map_or(0.0, |p| p.laps_to_go),
            litres_to_finish: plan.map_or(0.0, |p| p.litres_to_finish),
            margin_at_flag: plan.map(|p| p.margin_at_flag),
            save_per_lap: plan.map_or(0.0, |p| p.fuel_save_per_lap),
            stops,
            pit_loss: s.pit_loss,
            short_without_stop: plan.map_or(0.0, |p| p.litres_short_without_stop),
        }
    }

    /// Fred's or Ed's question for a quiet spell in the race: a line about the race from the field. They commentate
    /// the race and its drivers; the player is one of them, in the third person, never spoken to and never coached
    /// (the owner).
    pub fn colour_question(f: &RaceFacts, persona: &str) -> String {
        let mut sb = String::new();
        line(
            &mut sb,
            &format!(
                "QUIET SPELL IN THE RACE: you are {persona} in the commentary booth. \
                 In two connected spoken sentences (about 35 words), tell the viewers something about the race from the facts \
                 below: a gap closing, a battle, the leader, the pit stops. You commentate the race and all its drivers; {player} \
                 is one of them: speak of {player} in the third person, never to them, and never give advice. No greeting; \
                 {NUMBERS_RULE}; names as given.",
                player = f.player
            ),
        );
        line(
            &mut sb,
            "Be lively, curious and specific: build anticipation around a real unresolved contest, then connect an observed \
             event to its consequence. Save the explosive delivery for decisive action; don't keep shouting. \
             Never invent driver intentions, tyre compounds or changes, fuel loads, mechanical causes, forecasts, \
             real-world driver biographies or circuit history. Describe possible explanations as possibilities. \
             Different pit counts do not prove an undercut, an overcut or a net lead. No catchphrases, sources or other presenters.",
        );
        if f.replay {
            line(&mut sb, "REPLAY: report only what has been observed up to this frame. Never use knowledge of a later result or unseen earlier action.");
        }
        if !f.angle.is_empty() {
            line(&mut sb, &format!("EDITORIAL ANGLE (use only if supported): {}", f.angle));
        }
        line(&mut sb, "");
        line(&mut sb, "THE RACE NOW:");
        if f.total_laps > 0 {
            line(&mut sb, &format!("{}, the leader on lap {} of {}, {} cars.", f.track, f.leader_lap, f.total_laps, f.field_size));
        } else {
            line(&mut sb, &format!("{}, the leader on lap {}, {} cars.", f.track, f.leader_lap, f.field_size));
        }
        if let Some(elapsed) = f.elapsed_seconds {
            line(&mut sb, &format!("Race clock: {} seconds elapsed.", fixed_f64(elapsed, 0, 1)));
        }
        if let Some(remaining) = f.remaining_seconds {
            line(&mut sb, &format!("Race clock: {} seconds remaining; a finishing lap may follow.", fixed_f64(remaining, 0, 1)));
        }
        if let Some(rain) = f.rain_density {
            line(&mut sb, &format!("Measured rain density {} (0 dry, 1 maximum); this is not a forecast.", fixed_f32(rain, 2, 1)));
        }
        if let Some(temp) = f.track_temperature {
            line(&mut sb, &format!("Measured track temperature {} C.", fixed_f32(temp, 0, 1)));
        }
        for c in &f.cars {
            let mut text = format!("P{} {}{}", c.position, c.name, if c.is_player { " (the player)" } else { "" });
            if let Some(class) = c.car_class.as_deref().filter(|c| !c.is_empty()) {
                text.push_str(&if c.class_position > 0 { format!(", P{} in {class}", c.class_position) } else { format!(", {class}") });
            }
            if let Some(gap) = c.gap_ahead_s {
                text.push_str(&format!(", {} s behind the car ahead", fixed_f32(gap, 1, 1)));
            }
            if c.in_pit {
                text.push_str(", in the pits");
            }
            if c.pit_stops > 0 {
                text.push_str(&format!(", {} stop{}", c.pit_stops, if c.pit_stops > 1 { "s" } else { "" }));
            }
            if c.completed_laps > 0 {
                text.push_str(&format!(", {} completed laps", c.completed_laps));
            }
            if let Some(pace) = c.recent_pace_seconds {
                text.push_str(&format!(", observed recent pace {} s/lap", fixed_f32(pace, 2, 1)));
            }
            text.push('.');
            line(&mut sb, &text);
        }
        if !f.recent_events.is_empty() {
            line(&mut sb, "EARLIER OBSERVED EVENTS (past observations, not necessarily the current order):");
            for fact in &f.recent_events[f.recent_events.len().saturating_sub(12)..] {
                line(&mut sb, fact);
            }
        }
        if !f.background.is_empty() {
            line(&mut sb, "SUPPLIED CIRCUIT BACKGROUND (the only historical claims you may use):");
            for fact in f.background.iter().take(4) {
                line(&mut sb, fact);
            }
        }
        if !f.recent_commentary.is_empty() {
            line(&mut sb, "RECENTLY SAID (avoid repeating these lines or the same angle without a new development):");
            for said in &f.recent_commentary[f.recent_commentary.len().saturating_sub(6)..] {
                line(&mut sb, said);
            }
        }
        sb.trim_end().to_string()
    }

    /// What a finding of Jack's diagnosis says, ready for the question: "apex_slow 8.6 km/h (best 120.9)".
    pub fn describe(f: &CornerFinding) -> String {
        let text = format!("{} {} {}", snake(&format!("{:?}", f.kind)), one_optional_decimal(f.value), finding_unit(f.kind));
        if f.reference != 0.0 {
            format!("{text} (best {})", one_optional_decimal(f.reference))
        } else {
            text
        }
    }
}

impl Inner {
    fn state(&self) -> std::sync::MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn log(&self, text: &str) {
        if let Some(listener) = self.log.lock().unwrap_or_else(|e| e.into_inner()).as_ref() {
            listener(text);
        }
    }

    fn answer(&self, id: u64, coach: &str, text: Option<String>) {
        let mut state = self.state();
        let now = (self.clock)();
        let Some(pending) = state.slot_of(coach).and_then(|slot| state.pending[slot].as_mut()).filter(|p| p.id == id) else {
            return;
        };
        pending.text = text;
        pending.ready = true;
        let nothing = pending.text.as_deref().unwrap_or("").is_empty();
        self.log(&format!(
            "{}, lap {}: answered after {} s{}",
            pending.coach,
            pending.lap,
            fixed_f64(now - pending.asked_at, 1, 1),
            if nothing { ", nothing to say" } else { "" }
        ));
    }
}

/// `StringBuilder.AppendLine`.
fn line(sb: &mut String, text: &str) {
    sb.push_str(text);
    sb.push_str(NEW_LINE);
}

fn signed(v: f32) -> String {
    format!("{}{}", if v >= 0.0 { "+" } else { "" }, fixed_f32(v, 3, 1))
}

fn summary(f: &LapFacts) -> String {
    let corners = if f.corners.is_empty() {
        String::new()
    } else {
        format!(", {}", f.corners.iter().map(|c| format!("T{} {}", c.corner, fixed_f32(c.lost_s, 2, 1))).collect::<Vec<_>>().join(" "))
    };
    format!("{}{}{corners}", fixed_f32(f.lap_time, 3, 1), if f.offs { ", off" } else { "" })
}

/// "ApexSlow" as "apex_slow".
pub(crate) fn snake(pascal: &str) -> String {
    let mut out = String::new();
    for (i, c) in pascal.chars().enumerate() {
        if c.is_uppercase() && i > 0 {
            out.push('_');
        }
        out.extend(c.to_lowercase());
    }
    out
}

/// The unit of a finding's difference (CornerDiagnosis: metres, percent of pedal or lock, km/h, a gear).
pub(crate) fn finding_unit(kind: FindingKind) -> &'static str {
    match kind {
        FindingKind::BrakeTooSoft | FindingKind::BrakeTooHard => "% brake pedal",
        FindingKind::BrakeWhileTurning => "% steering lock",
        FindingKind::LiftInFlat | FindingKind::LiftTooMuch => "% throttle",
        FindingKind::ApexSlow | FindingKind::ApexFast | FindingKind::ExitSlow => "km/h",
        FindingKind::Gear => "gear",
        _ => "m",
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicU64;

    fn lap(n: i32, time: f32) -> LapFacts {
        LapFacts {
            lap: n,
            lap_time: time,
            valid: true,
            best_lap: 89.0,
            previous_lap: 0.0,
            offs: false,
            corners: vec![CornerLoss { corner: 5, name: None, lost_s: 0.42, differs: vec![] }],
            focus_corner: None,
        }
    }

    struct Rig {
        calm: CalmMoments,
        now: Arc<AtomicU64>,
        log: Arc<Mutex<Vec<String>>>,
    }

    fn rig(answer: impl Fn(&Request) -> Result<Option<String>, AskError> + Send + Sync + 'static) -> Rig {
        let now = Arc::new(AtomicU64::new(1000));
        let clock_now = now.clone();
        let calm = CalmMoments::inline(Arc::new(move |r, _| answer(r)), Some(Arc::new(move || clock_now.load(Ordering::SeqCst) as f64)));
        let log = Arc::new(Mutex::new(Vec::new()));
        let seen = log.clone();
        calm.on_log(Some(Box::new(move |l| seen.lock().unwrap().push(l.to_string()))));
        Rig { calm, now, log }
    }

    #[test]
    fn a_line_is_asked_answered_and_spoken_once_it_is_calm() {
        let r = rig(|_| Ok(Some("  Brake later into five.  ".to_string())));
        r.calm.on_lap(&lap(3, 90.2));
        assert_eq!(r.calm.take(|_, _| false), None);
        r.now.store(1012, Ordering::SeqCst);
        let line = r.calm.take(|coach, seconds| coach == "Jack" && (seconds - (1.0 + 4.0 / 2.7)).abs() < 1e-9);
        assert_eq!(line, Some(Line { coach: "Jack".to_string(), text: "Brake later into five.".to_string() }));
        assert_eq!((r.calm.spoken(), r.calm.spoken_by("Jack"), r.calm.spoken_by("Carlo")), (1, 1, 0));
        assert_eq!(
            *r.log.lock().unwrap(),
            [
                "Jack, lap 3: asked (90.200, T5 0.42)",
                "Jack, lap 3: answered after 0.0 s",
                "Jack, lap 3: spoken 12.0 s after it was asked: Brake later into five.",
            ]
        );
    }

    #[test]
    fn the_limits_hold_and_old_lines_are_dropped() {
        let r = rig(|req| if req.coach == "Jack" { Ok(Some("Line.".to_string())) } else { Err(AskError::Failed("no model".to_string())) });
        r.calm.on_lap(&lap(3, 90.2));
        r.calm.on_lap(&lap(4, 90.2)); // too soon after lap 3
        let mut carlo = StrategyFacts {
            lap: 4,
            call: "Box at the end of lap 14.".to_string(),
            race_started: true,
            fuel_now: 30.0,
            litres_per_lap: 2.5,
            laps_to_go: 20.0,
            litres_to_finish: 52.0,
            margin_at_flag: Some(2.0),
            save_per_lap: 0.0,
            stops: vec!["in at the end of lap 14, add 25.0 l, for fuel".to_string()],
            pit_loss: 31.4,
            short_without_stop: 0.0,
        };
        r.calm.on_strategy_call(&carlo);
        carlo.call = "Box at the end of lap 13.".to_string();
        r.calm.on_strategy_call(&carlo);
        r.now.store(1041, Ordering::SeqCst);
        assert_eq!(r.calm.take(|_, _| true), None);
        assert_eq!(
            *r.log.lock().unwrap(),
            [
                "Jack, lap 3: asked (90.200, T5 0.42)",
                "Jack, lap 3: answered after 0.0 s",
                "Carlo, lap 4: asked (Box at the end of lap 14.)",
                "Carlo, lap 4: the AI failed: no model",
                "Carlo, lap 4: answered after 0.0 s, nothing to say",
                "Carlo, lap 4: not asked, his plan doesn't hold the numbers of the call (Box at the end of lap 13.)",
                "Jack, lap 3: dropped, no calm moment within 40 s",
                "Carlo, lap 4: dropped, no calm moment within 40 s",
            ]
        );
        // A lap number going back by more than one: a new session
        r.calm.on_lap(&lap(1, 90.2));
        assert!(r.log.lock().unwrap().iter().any(|l| l.starts_with("Jack, lap 1: asked")));
    }

    #[test]
    fn the_questions_read_as_the_coaches_get_them() {
        let nl = NEW_LINE;
        let mut facts = lap(7, 91.234);
        facts.valid = false;
        facts.previous_lap = 59.5;
        facts.offs = true;
        facts.focus_corner = Some(2);
        facts.corners[0].name = Some("Old Hairpin".to_string());
        facts.corners[0].differs = vec!["apex_slow 8.6 km/h (best 120.9)".to_string(), "brake_early 12 m".to_string()];
        let question = CalmMoments::question(&facts);
        assert!(question.starts_with("CALM MOMENT ON TRACK: the driver is on a straight right now, between corners. Say the one thing"));
        assert!(question.ends_with(&format!(
            "corners by their number.{nl}{nl}FACTS OF THE LAP JUST DRIVEN:{nl}lap 7: 1:31.234 (not valid), +2.234 s against the best (1:29.000), previous lap 59.500.{nl}\
             The lap had an off or a big moment.{nl}Corner 5 (Old Hairpin): 0.42 s lost against the best pass; differs: apex_slow 8.6 km/h (best 120.9), brake_early 12 m.{nl}\
             Jack's current focus: corner 2."
        )));
        assert!(CalmMoments::worth_saying(&facts));
        assert!(!CalmMoments::worth_saying(&LapFacts { corners: vec![], lap_time: 89.2, ..lap(1, 0.0) }));

        assert_eq!(CalmMoments::describe(&CornerFinding::new(FindingKind::ApexSlow, 8.64, 120.94, 2.0)), "apex_slow 8.6 km/h (best 120.9)");
        assert_eq!(CalmMoments::describe(&CornerFinding::new(FindingKind::BrakeEarly, 12.0, 0.0, 2.0)), "brake_early 12 m");
        assert_eq!(CalmMoments::describe(&CornerFinding::new(FindingKind::BrakeWhileTurning, 30.26, 5.0, 2.0)), "brake_while_turning 30.3 % steering lock (best 5)");
    }
}
