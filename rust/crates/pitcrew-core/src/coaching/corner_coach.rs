//! Port of `Coaching/CornerCoach.cs` and its partials: Jack as the corner coach.
//!
//! One type, [`CornerCoach`], with its `impl` blocks over this file and the files of the folder `corner_coach/`. The
//! C# partials keep their own file (`car_lap`, `combined`, `limit`, `memory`, `talk`, `verdicts`); the long
//! `CornerCoach.cs` itself is cut along its own section headings: this file (the session, the laps, the measuring and
//! what counts), `focus` (the corner being worked on), `track` (the whole lap, the fastest driver, the track guide),
//! `feedback` (right after the corner, the personal best), `cues` (the count-down) and `speech` (speaking, not through
//! the count-down).
//!
//! Where the C# differs in kind:
//!  - the C# events (`FocusChosen`, `RunMeasured`, `Incident`, `LapSpoiled`) are [`CornerCoachEvent`]s the caller
//!    takes with [`CornerCoach::take_events`] after an update;
//!  - a `CornerRun` is one object in several of the coach's lists: here an `Arc<CornerRun>`, with the few things the
//!    coach still changes on it in [`Slot`](super::corner_run::Slot)s;
//!  - the map is an `Arc<TrackCornerMap>` (a phrase's `TurnRef` carries it); "the same map" is told by a number that
//!    goes up whenever another map is taken into use.

mod brake_talk;
mod car_lap;
mod combined;
mod cues;
mod feedback;
mod focus;
mod limit;
mod memory;
mod speech;
mod talk;
mod track;
mod verdicts;

use std::collections::{BTreeMap, HashMap, HashSet};
use std::sync::Arc;

use super::car_limits::CarLimit;
use super::coach_messages::{CoachArg, CoachMessage, CoachMode, CornerCoachOutput, GuideField, TurnRef};
use super::combined_lap::{CombinedLap, GridLap};
use super::community_insights::CommunityCorner;
use super::corner_diagnosis::{by_value, CornerDiagnosis, CornerFinding, FindingKind, PressureBand};
use super::corner_run::{CornerMeasure, CornerRun};
use super::field_lap::FieldLap;
use super::ideal_lap::IdealLap;
use super::limit_use::LimitVerdictKind;
use super::session_memory::SessionRecall;
use super::session_trace::{CoachSample, SessionTrace};
use super::shared::GripBand;
use super::skill_ladder::{ControlScore, SkillLadder, SkillRung};
use super::text::fixed;
use super::track_corner_map::{TrackCornerMap, TrackTurn};
use super::track_overview::TrackOverview;
use super::track_verdicts::{LostLapSpot, TrackVerdicts};

use cues::CuePlan;
use focus::Focus;

pub use talk::CornerRequestResult;

/// A number for the logs with a fixed count of decimals (`{x:F2}`).
fn f(x: f32, decimals: usize) -> String {
    fixed(x as f64, decimals)
}

/// `Enumerable.Sum` over floats: added up as doubles, given back as a float.
fn sum(values: impl IntoIterator<Item = f32>) -> f32 {
    values.into_iter().map(f64::from).sum::<f64>() as f32
}

/// The median of values already sorted: the middle one, or the mean of the two in the middle.
fn median_sorted(sorted: &[f32]) -> f32 {
    if sorted.len() % 2 == 1 {
        sorted[sorted.len() / 2]
    } else {
        (sorted[sorted.len() / 2 - 1] + sorted[sorted.len() / 2]) / 2.0
    }
}

/// A small map that keeps its entries in the order they came in, as the C# `Dictionary` gives them back while nothing
/// is taken out: the order of the turns decides sums and ties.
#[derive(Debug, Clone)]
struct OrderedMap<K, V> {
    entries: Vec<(K, V)>,
}

impl<K: PartialEq + Copy, V> OrderedMap<K, V> {
    fn new() -> Self {
        Self { entries: Vec::new() }
    }

    fn get(&self, key: K) -> Option<&V> {
        self.entries.iter().find(|e| e.0 == key).map(|e| &e.1)
    }

    fn get_mut(&mut self, key: K) -> Option<&mut V> {
        self.entries.iter_mut().find(|e| e.0 == key).map(|e| &mut e.1)
    }

    /// Sets the value; a key already there keeps its place.
    fn insert(&mut self, key: K, value: V) {
        match self.get_mut(key) {
            Some(slot) => *slot = value,
            None => self.entries.push((key, value)),
        }
    }

    fn remove(&mut self, key: K) -> Option<V> {
        let at = self.entries.iter().position(|e| e.0 == key)?;
        Some(self.entries.remove(at).1)
    }

    fn clear(&mut self) {
        self.entries.clear();
    }

    fn keys(&self) -> impl Iterator<Item = K> + '_ {
        self.entries.iter().map(|e| e.0)
    }

    fn values(&self) -> impl Iterator<Item = &V> {
        self.entries.iter().map(|e| &e.1)
    }

    fn values_mut(&mut self) -> impl Iterator<Item = &mut V> {
        self.entries.iter_mut().map(|e| &mut e.1)
    }

    fn iter(&self) -> impl Iterator<Item = (K, &V)> {
        self.entries.iter().map(|e| (e.0, &e.1))
    }
}

impl<K: PartialEq + Copy, V: Default> OrderedMap<K, V> {
    fn entry(&mut self, key: K) -> &mut V {
        let at = match self.entries.iter().position(|e| e.0 == key) {
            Some(at) => at,
            None => {
                self.entries.push((key, V::default()));
                self.entries.len() - 1
            }
        };
        &mut self.entries[at].1
    }
}

impl<K: PartialEq + Copy, V> Default for OrderedMap<K, V> {
    fn default() -> Self {
        Self::new()
    }
}

/// Settings of the coach. The default values come from testing with recordings; the times around the count-down depend
/// on the sound card and the driver and can be adjusted in the app.
#[derive(Debug, Clone, PartialEq)]
pub struct CornerCoachOptions {
    /// From "play" to sound in the headphones.
    pub audio_latency: f32,
    /// The player's own correction on the count-down (seconds, positive is earlier): a Bluetooth headset adds 0.1 to
    /// 0.3 s to every word, and some drivers want the word a touch before or after where the default puts it. It
    /// moves the instruction, the counts and the action word together, so the rhythm between them stays the same.
    pub cue_shift: f32,
    /// Reaction time to one single word (with a count-down you know when it comes).
    pub reaction_lead: f32,
    /// Between the counts to the brake point.
    pub brake_count_spacing: f32,
    /// Between the counts to turning in and throttle: shorter, for there is less time there.
    pub quick_count_spacing: f32,
    /// Two words not closer together than this.
    pub min_cue_gap: f32,
    /// Less time lost in a corner than this is not worth the work.
    pub min_focus_loss: f32,
    /// This many tries before a corner is left to rest.
    pub max_attempts: i32,
    /// A corner that is done or rests does not come back for this many laps.
    pub cooldown_laps: i32,
    /// More loss than this in one corner is an incident, not technique.
    pub incident_loss: f32,
    /// Count-down on or off (in the technique mode).
    pub countdown_enabled: bool,
    /// Short explanations (the player's choice, 10 November 2026): when Jack starts on a corner he names it, the one
    /// thing to change and (the first time) how the count-down goes, and leaves out the background: the rung of the
    /// skill ladder, what the difference is worth, what the tyres say about it, the corner's place on the lap, the
    /// track guide's note and what the fastest lap does there. The overview of a new track is left out too. His lines
    /// took 11 seconds on average in the owner's replayed practices, with the explanation of a new corner at 20 to
    /// 25: more than any straight is long.
    pub brief: bool,
}

impl CornerCoachOptions {
    pub const CUE_SHIFT_MOST: f32 = 0.3;
}

impl Default for CornerCoachOptions {
    fn default() -> Self {
        Self {
            audio_latency: 0.15,
            cue_shift: 0.0,
            reaction_lead: 0.25,
            brake_count_spacing: 1.0,
            quick_count_spacing: 0.65,
            min_cue_gap: 0.6,
            min_focus_loss: 0.08,
            max_attempts: 5,
            cooldown_laps: 8,
            incident_loss: 1.5,
            countdown_enabled: true,
            brief: false,
        }
    }
}

/// What the C# coach raises as events; the caller takes them with [`CornerCoach::take_events`].
/// The comparison that prompted Jack to choose this corner.
#[derive(Debug,Clone)]
pub struct FocusEvidence{
 pub turn:i32,pub label:i32,pub kind:FindingKind,pub rung:SkillRung,pub loss:f32,
 pub rival:Option<String>,pub ref_lap:i32,pub from_history:bool,pub ref_seconds:f32,pub clean:usize,pub passes:usize,
}
#[derive(Debug, Clone)]
pub enum CornerCoachEvent {
    FocusEvidence(FocusEvidence),
    /// A new corner to work on: the turn, the point, the rung. The app saves it for the next session.
    FocusChosen { turn: i32, kind: FindingKind, rung: SkillRung },
    /// Every pass measured live, after Jack decided whether it counts (valid, no traffic that cost time, no
    /// incident): the proef of the week follows its corner with this (CoachingEngine.Experiment). Passes measured
    /// again for a new map do not come here.
    RunMeasured { run: Arc<CornerRun>, counted: bool },
    /// A pass with an incident (spin, off the track) - in the race Jack wants to say something about that.
    Incident(Arc<CornerRun>),
    /// In this lap it went wrong (off the track, a spin): the lap time says nothing about how consistently you drive.
    /// In every mode; the app leaves that lap out of "too much difference between your laps" (Spa, 1 October: after
    /// 250 metres of grass at the Bus Stop Jack said "Too much variation. Over a second between your laps"). With the
    /// lap of the trace it happened in (see `SessionTrace::lap_index`).
    LapSpoiled(i32),
}

/// Events nobody takes are not kept without end.
const MAX_EVENTS: usize = 4096;

const MAX_CANDIDATES: usize = 8;

/// Traffic or a yellow in the focus corner is named twice in this long at most; after that the pass is left out
/// quietly. On a busy server it was every lap: "Traffic in Corkscrew, so that one doesn't count" five times in twelve
/// minutes (Laguna Seca practice, 21 October).
const BAD_LUCK_WINDOW: f32 = 300.0;
const BAD_LUCK_PER_WINDOW: usize = 2;

/// How much slower than the best (s, at least) a run in traffic must be before the traffic counts as in the way.
const TRAFFIC_TOLERANCE: f32 = 0.15;

// Per corner the laps with an incident. Only the last INCIDENT_WINDOW laps count: three moments spread over a race of
// an hour is no pattern.
const INCIDENT_WINDOW: i32 = 10;

/// What is kept of a combined lap, with what it was made from (`CornerCoach.Combined`).
type CombinedKept = (usize, usize, u64, Option<Arc<CombinedLap>>);

/// Jack as corner coach.
///
/// How it works:
///  1. All corners are measured every lap ([`CornerMeasure`]), and per corner we remember the fastest pass ever in
///     this car - from this session or from earlier ones (the app loads those from the local database).
///  2. After a few laps we know per corner how much time you leave: the median of your last three passes against your
///     best. Jack takes the corner where the most lies and says what goes differently ([`CornerDiagnosis`]).
///  3. For that corner he says the brake pedal pressure, counts down to the brake point, calls the turn-in and the
///     throttle. Those are the points from your best pass: where you yourself were once the fastest.
///  4. Right after the corner you hear how it went: what was hit and what was not.
///  5. Twice in a row within reach of your best: the corner is done. Jack says what you do well now, and goes on to
///     the next corner with the most loss. Does it not work after five tries, then he lets the corner rest for a
///     while and comes back to it later.
///
/// In the race there is no count-down; the measurements run on for `RaceTactics`, and now and then a short tip when
/// you drive free.
///
/// What he says never comes through the count-down: messages wait until there is room before the next count-down
/// begins.
pub struct CornerCoach<O: CornerCoachOutput> {
    out: O,
    pub options: CornerCoachOptions,

    trace: Option<SessionTrace>,
    map: Option<Arc<TrackCornerMap>>,
    /// Goes up whenever another map is taken into use (the C# compares the map objects).
    map_id: u64,
    mode: CoachMode,
    track_length: f32,

    // Measurements per corner: all valid passes in this session, the fastest ever (candidates) and from those the
    // best we trust.
    session_runs: OrderedMap<i32, Vec<Arc<CornerRun>>>,
    candidates: OrderedMap<i32, Vec<Arc<CornerRun>>>,
    best: HashMap<i32, Arc<CornerRun>>,
    history_turns: HashSet<i32>,
    focus_intros: i32,

    // The skill ladder (SkillLadder, Docs/research/driving-coaching.md): the rung Jack is coaching now, the clean lap
    // times for the control score, and the corner from last time (spaced review: that one is checked first).
    rung: Option<SkillRung>,
    /// The rungs Jack has introduced this session: each one only once, also when the ladder comes back to it.
    rungs_introduced: HashSet<SkillRung>,
    clean_laps: Vec<f32>,
    preferred_used: bool,

    /// The corner Jack worked on last time at this track with this car: chosen first when it still has something on
    /// the current rung. Set after [`start_session`](Self::start_session); `None` for none.
    pub preferred_turn: Option<i32>,

    events: Vec<CornerCoachEvent>,

    /// While it gives true no new corner is started, and the one being worked on has no countdown and no feedback:
    /// the player has been asked for calm laps. In the Kansai practice replay (17 Oct) "give me three calm laps",
    /// "let's work on Hairpin now" and "S Curves Exit caught you out twice" came within 47 seconds; on 21 October, in
    /// the same replay, "brake a bit earlier" for the calm laps was followed by "25 metres early on the brakes, wait
    /// for my call".
    pub hold_new_work: Option<Box<dyn Fn() -> bool + Send>>,

    // Which corner we measure next.
    measure_turn: i32,
    measure_lap: i32,

    last_lap_index: i32,
    completed_laps: i32,
    map_candidate_laps: Vec<i32>,

    focus: Option<Focus>,
    cooldown_until: HashMap<i32, i32>,
    all_good_said_lap: i32,
    /// The lap of the last line that named a gear (count-down or feedback), for `GEAR_LINE_LAPS`.
    gear_line_lap: i32,
    /// The last pass counted, of any corner (CornerCoach.Talk: "what about the gear?" after a corner not worked on).
    last_run: Option<Arc<CornerRun>>,
    /// The corner of the last feedback after a pass, and when (trace time): what "what about the gear?" is about.
    last_judged: Option<(TrackTurn, f32)>,
    learning_said: bool,

    plan: Option<CuePlan>,
    cue_window: bool,
    /// In which lap the count-down for the focus corner really sounded.
    countdown_lap: i32,

    pending: Vec<CoachMessage>,
    pending_since: HashMap<i32, f32>,
    speech_busy_until: f32,

    yellow: bool,
    was_in_pit: bool,
    /// The lap in which you came out of the pits: that one does not count.
    out_lap: i32,
    /// Up to and including this lap everything is measured and judged.
    evaluated_lap: i32,

    // What happened on the way: off the track, four wheels over the line, the end of the session.
    spoiled_laps: HashSet<i32>,
    off_said_lap: i32,
    wide_laps: HashMap<i32, Vec<i32>>,
    wide_said_lap: HashMap<i32, i32>,
    invalid_said_lap: i32,
    /// When Jack last said a pass did not count because of traffic or a yellow (the clock).
    bad_luck_said_at: Vec<f32>,

    // The clock of the session (practice, qualifying): seconds left, NaN when the game gives none.
    time_left: f32,
    clock_seen: bool,
    last_lap_said: bool,
    session_over: bool,
    /// What was fixed this session, for the wrap.
    fixed_turns: Vec<(TrackTurn, f32)>,

    /// A qualifying session (set with the session): the same corner work as in practice, without the practice talk.
    /// The owner, 28 October 2026: Jack "does not seem to know what the driver is doing, practice, qualify or race";
    /// in qualifying at Imola he opened with the skill ladder ("consistency first: brake at the same point every
    /// lap"), "last time we worked on this one", and "a car near you in turn 2, that one does not count, again next
    /// lap". In qualifying the corner and what it is worth are enough, a pass spoiled by traffic is just gone, and
    /// the memory line is the time to beat.
    pub qualifying: bool,

    /// The track of the session (name and layout from the caller), to know a provisional map may carry over.
    track_key: Option<String>,
    /// Clean laps for the provisional map from earlier sessions on this track.
    carried_clean_laps: i32,

    wet: bool,
    /// This session's runs that could be a best, per condition (wet or not).
    condition_runs: HashMap<bool, Vec<Arc<CornerRun>>>,

    clock: f32,

    // Recent lap times, to know how many laps still fit in the clock.
    recent_laps: Vec<f32>,
    lap_estimate: f32,

    provisional_lap_time: f32,
    /// The lap waiting to be tried for the map, until the trace is past its end.
    map_pending_lap: Option<i32>,
    /// The provisional map is from a lap the game called invalid: the first valid lap replaces it.
    map_from_invalid_lap: bool,

    // Per lap the runs, for the "personal best" explanation.
    lap_runs: BTreeMap<i32, OrderedMap<i32, Arc<CornerRun>>>,
    /// The runs that were an incident (lap, turn), so the corner after one knows its lost time came from there.
    incident_runs: HashSet<(i32, i32)>,
    /// Where the player's own offs and spins began (the trace's distance), from the engine
    /// ([`note_incident`](Self::note_incident)).
    incident_at: Vec<f32>,
    /// The best pass per corner as it was before the pass of that lap (for the feedback).
    best_before: HashMap<(i32, i32), Option<Arc<CornerRun>>>,
    incidents: HashMap<i32, Vec<i32>>,
    incident_said_lap: HashMap<i32, i32>,

    // ── The whole lap and the fastest driver (`track`) ──
    overview: Option<TrackOverview>,
    overview_for: Option<u64>,
    // Tracks briefed while the app runs (length and corners): practice, qualifying and race of a weekend hear it once.
    overview_said: HashSet<String>,
    brake_talk: brake_talk::BrakeTalk,
    key_turn_said: bool,
    rival_name: Option<String>,
    rival_is_own: bool,
    /// The rival is the reference lap from the archive (the fast laps folded into one), not one driver's lap.
    rival_is_group: bool,
    rival_lap_time: f32,
    rival_lap: Option<Vec<CoachSample>>,
    rival: HashMap<i32, Arc<CornerRun>>,
    rival_for: Option<u64>,
    track_name: String,
    track_variation: String,
    guide_notes_said: HashSet<(i32, GuideField)>,
    guide_turns: Option<(u64, String, String, HashMap<i32, i32>)>,

    // ── The personal best (`feedback`) ──
    last_personal_best: Option<(i32, f32)>,
    pending_personal_best: Option<(i32, f32)>,

    // ── `car_lap` ──
    car_lap: Option<Arc<IdealLap>>,

    // ── `combined` ──
    grid_laps: Vec<(bool, Arc<GridLap>)>,
    history_laps: Vec<Arc<GridLap>>,
    field_lap: Option<Arc<FieldLap>>,
    grid_lap_next: i32,
    combined: HashMap<bool, CombinedKept>,

    // ── `limit` ──
    /// The limit of the car being driven; set by the app with the session, `None` when the car has none.
    pub car_limit: Option<Arc<CarLimit>>,
    limit_said: bool,
    limit_wet: bool,
    limit_logged: String,
    /// What Jack said about a car while the app runs (game and car → the verdict, the band and the share): a string
    /// of short sessions hears it once, and again only when it changed.
    limit_said_for: HashMap<String, (LimitVerdictKind, GripBand, f32)>,

    // ── `memory` ──
    recall: Option<SessionRecall>,
    memory_briefed: bool,
    memory_best_said: bool,
    community: Option<Vec<CommunityCorner>>,
    community_said: bool,
    last_lap_beat_memory: bool,

    // ── `talk` ──
    /// A corner the driver asked for that has no clean pass yet: chosen as soon as it has one.
    wanted_turn: Option<i32>,
    wanted_since_lap: i32,
    /// The stretches of track (unrolled distance) where the driver said a car was in the way.
    traffic_said: Vec<(f32, f32)>,

    // ── `verdicts` ──
    verdicts: Option<Arc<TrackVerdicts>>,
    verdicts_id: u64,
    verdict_spots: Option<(u64, u64, Vec<LostLapSpot>)>,
    // Layouts whose corners were named while the app runs: practice, qualifying and race of a weekend hear it once
    verdicts_briefed: HashSet<String>,
    verdict_spot_said: HashSet<i32>,
}

impl<O: CornerCoachOutput> CornerCoach<O> {
    pub fn new(output: O) -> Self {
        Self::with_options(output, CornerCoachOptions::default())
    }

    pub fn with_options(output: O, options: CornerCoachOptions) -> Self {
        Self {
            out: output,
            options,
            trace: None,
            map: None,
            map_id: 0,
            mode: CoachMode::Off,
            track_length: 0.0,
            session_runs: OrderedMap::new(),
            candidates: OrderedMap::new(),
            best: HashMap::new(),
            history_turns: HashSet::new(),
            focus_intros: 0,
            rung: None,
            rungs_introduced: HashSet::new(),
            clean_laps: Vec::new(),
            preferred_used: false,
            preferred_turn: None,
            events: Vec::new(),
            hold_new_work: None,
            measure_turn: -1,
            measure_lap: 0,
            last_lap_index: i32::MIN,
            completed_laps: 0,
            map_candidate_laps: Vec::new(),
            focus: None,
            cooldown_until: HashMap::new(),
            all_good_said_lap: -100,
            gear_line_lap: -100,
            last_run: None,
            last_judged: None,
            learning_said: false,
            plan: None,
            cue_window: false,
            countdown_lap: i32::MIN,
            pending: Vec::new(),
            pending_since: HashMap::new(),
            speech_busy_until: 0.0,
            yellow: false,
            was_in_pit: false,
            out_lap: i32::MIN,
            evaluated_lap: i32::MIN,
            spoiled_laps: HashSet::new(),
            off_said_lap: i32::MIN,
            wide_laps: HashMap::new(),
            wide_said_lap: HashMap::new(),
            invalid_said_lap: i32::MIN,
            bad_luck_said_at: Vec::new(),
            time_left: f32::NAN,
            clock_seen: false,
            last_lap_said: false,
            session_over: false,
            fixed_turns: Vec::new(),
            qualifying: false,
            track_key: None,
            carried_clean_laps: 0,
            wet: false,
            condition_runs: HashMap::new(),
            clock: 0.0,
            recent_laps: Vec::new(),
            lap_estimate: 0.0,
            provisional_lap_time: 0.0,
            map_pending_lap: None,
            map_from_invalid_lap: false,
            lap_runs: BTreeMap::new(),
            incident_runs: HashSet::new(),
            incident_at: Vec::new(),
            best_before: HashMap::new(),
            incidents: HashMap::new(),
            incident_said_lap: HashMap::new(),
            overview: None,
            overview_for: None,
            overview_said: HashSet::new(),
            brake_talk: Default::default(),
            key_turn_said: false,
            rival_name: None,
            rival_is_own: false,
            rival_is_group: false,
            rival_lap_time: 0.0,
            rival_lap: None,
            rival: HashMap::new(),
            rival_for: None,
            track_name: String::new(),
            track_variation: String::new(),
            guide_notes_said: HashSet::new(),
            guide_turns: None,
            last_personal_best: None,
            pending_personal_best: None,
            car_lap: None,
            grid_laps: Vec::new(),
            history_laps: Vec::new(),
            field_lap: None,
            grid_lap_next: i32::MIN,
            combined: HashMap::new(),
            car_limit: None,
            limit_said: false,
            limit_wet: false,
            limit_logged: String::new(),
            limit_said_for: HashMap::new(),
            recall: None,
            memory_briefed: false,
            memory_best_said: false,
            community: None,
            community_said: false,
            last_lap_beat_memory: false,
            wanted_turn: None,
            wanted_since_lap: 0,
            traffic_said: Vec::new(),
            verdicts: None,
            verdicts_id: 0,
            verdict_spots: None,
            verdicts_briefed: HashSet::new(),
            verdict_spot_said: HashSet::new(),
        }
    }

    /// Where the coach talks to.
    pub fn output(&self) -> &O {
        &self.out
    }

    pub fn output_mut(&mut self) -> &mut O {
        &mut self.out
    }

    /// What happened since the last time this was asked (the C# events), in the order it happened.
    pub fn take_events(&mut self) -> Vec<CornerCoachEvent> {
        std::mem::take(&mut self.events)
    }

    fn raise(&mut self, event: CornerCoachEvent) {
        if self.events.len() >= MAX_EVENTS {
            self.events.remove(0);
        }
        self.events.push(event);
    }

    /// `HoldNewWork?.Invoke() == true`.
    fn hold(&self) -> bool {
        self.hold_new_work.as_ref().is_some_and(|hold| hold())
    }

    pub fn map(&self) -> Option<&Arc<TrackCornerMap>> {
        self.map.as_ref()
    }

    /// The map where the C# takes it for granted (`_map!`).
    fn map_arc(&self) -> Arc<TrackCornerMap> {
        Arc::clone(self.map.as_ref().expect("the corner map is there"))
    }

    /// A final map: `_map is { Provisional: false }`.
    fn final_map(&self) -> Option<Arc<TrackCornerMap>> {
        self.map.as_ref().filter(|m| !m.provisional).cloned()
    }

    pub fn mode(&self) -> CoachMode {
        self.mode
    }

    pub fn trace(&self) -> Option<&SessionTrace> {
        self.trace.as_ref()
    }

    pub fn focus_turn(&self) -> Option<&TrackTurn> {
        self.focus.as_ref().map(|f| &f.turn)
    }

    pub fn cue_window_active(&self) -> bool {
        self.cue_window
    }

    pub fn completed_laps(&self) -> i32 {
        self.completed_laps
    }

    pub fn session_runs(&self, turn: i32) -> &[Arc<CornerRun>] {
        self.session_runs.get(turn).map_or(&[], |list| list.as_slice())
    }

    pub fn best_run(&self, turn: i32) -> Option<&Arc<CornerRun>> {
        self.best.get(&turn)
    }

    /// The lap the trace is on, where the C# takes the trace for granted (`_trace!.LapIndex`).
    fn trace_lap(&self) -> i32 {
        self.trace.as_ref().map_or(0, |t| t.lap_index())
    }

    /// New session. A saved map can come along; otherwise the coach builds one himself after the first clean lap.
    ///
    /// A provisional map of the session before on the same track (`track_key`, the same length) comes along, with the
    /// clean laps it already counted: a race weekend of short sessions (AC EVO, 22 October: practice, qualifying and
    /// warm-up of two or three flying laps each) otherwise never reached the three clean laps, and Jack did not get
    /// to his corners all weekend.
    pub fn start_session(&mut self, track_length: f32, map: Option<TrackCornerMap>, mode: CoachMode, track_key: Option<&str>) {
        let carried = match (&map, &self.map) {
            (None, Some(old))
                if old.provisional
                    && track_key.is_some()
                    && track_key == self.track_key.as_deref()
                    && (old.track_length - track_length).abs() < 5.0 =>
            {
                Some((Arc::clone(old), self.carried_clean_laps + self.map_candidate_laps.len() as i32, self.provisional_lap_time))
            }
            _ => None,
        };
        self.track_key = track_key.map(str::to_string);
        self.reset_memory();
        self.reset_talk();
        self.reset_limit();
        self.track_length = track_length;
        self.trace = if track_length >= 500.0 { Some(SessionTrace::new(track_length)) } else { None };
        self.use_map(map.filter(|m| (m.track_length - track_length).abs() < 5.0).map(Arc::new));
        self.mode = mode;
        self.session_runs.clear();
        self.condition_runs.clear();
        self.wet = false;
        self.candidates.clear();
        self.best.clear();
        self.history_turns.clear();
        self.focus_intros = 0;
        self.measure_turn = -1;
        self.last_lap_index = i32::MIN;
        self.completed_laps = 0;
        self.map_candidate_laps.clear();
        self.map_pending_lap = None;
        self.map_from_invalid_lap = false;
        self.focus = None;
        self.cooldown_until.clear();
        self.all_good_said_lap = -100;
        self.gear_line_lap = -100;
        self.last_run = None;
        self.last_judged = None;
        self.learning_said = false;
        self.plan = None;
        self.set_cue_window(false);
        self.pending.clear();
        self.pending_since.clear();
        self.speech_busy_until = 0.0;
        self.last_personal_best = None;
        self.pending_personal_best = None;
        self.lap_runs.clear();
        self.incident_runs.clear();
        self.incident_at.clear();
        self.incidents.clear();
        self.incident_said_lap.clear();
        self.was_in_pit = false;
        self.out_lap = i32::MIN;
        self.evaluated_lap = i32::MIN;
        self.countdown_lap = i32::MIN;
        self.spoiled_laps.clear();
        self.off_said_lap = i32::MIN;
        self.wide_laps.clear();
        self.wide_said_lap.clear();
        self.invalid_said_lap = i32::MIN;
        self.bad_luck_said_at.clear();
        self.best_before.clear();
        self.time_left = f32::NAN;
        self.clock_seen = false;
        self.last_lap_said = false;
        self.session_over = false;
        self.recent_laps.clear();
        self.lap_estimate = 0.0;
        self.fixed_turns.clear();
        self.rung = None;
        self.rungs_introduced.clear();
        self.clean_laps.clear();
        self.preferred_used = false;
        self.brake_talk = Default::default();
        self.key_turn_said = false;
        self.rival_name = None;
        self.rival_is_group = false;
        self.rival_lap = None;
        self.rival_for = None;
        self.rival.clear();
        self.car_lap = None;
        self.reset_combined();
        self.reset_verdicts();
        self.carried_clean_laps = 0;
        if let Some((map, clean_laps, lap_time)) = carried {
            let turns = map.turns.len();
            self.use_map(Some(map));
            self.carried_clean_laps = clean_laps;
            self.provisional_lap_time = lap_time;
            self.out.log(&format!("voorlopige kaart uit de vorige sessie: {turns} bochten, {clean_laps} schone ronden"));
        }
    }

    /// The clock of the session, every moment of measurement: how many seconds are left (0 or less: the time is up).
    /// It only counts when the game ever gave a positive time: a session without a clock gives 0 or -1.
    ///
    /// Jack did not know when a practice ended: six seconds before the end he started on a new corner (Spa, 1
    /// October). Now: in the last laps no new homework, at the last lap he says so, and when the flag falls he sums
    /// up the session.
    pub fn set_session_clock(&mut self, seconds_left: f32) {
        if seconds_left > 0.0 {
            self.clock_seen = true;
        }
        self.time_left = if self.clock_seen { seconds_left } else { f32::NAN };
    }

    /// How many laps still fit in the clock (roomy), or `None` without a clock or lap time.
    fn laps_left(&self) -> Option<f32> {
        if self.time_left.is_nan() || self.lap_estimate <= 0.0 {
            None
        } else {
            Some(self.time_left / self.lap_estimate)
        }
    }

    /// Passes from earlier sessions with this car: those set the bar.
    pub fn add_history(&mut self, runs: impl IntoIterator<Item = CornerRun>) {
        for r in runs {
            // A run in traffic may have had a tow: not the mark to measure against.
            if !r.valid() || r.in_traffic {
                continue;
            }
            self.history_turns.insert(r.turn_number);
            self.add_candidate(Arc::new(r));
        }
        self.out.log(&format!("history: {} bochten met eerdere doorkomsten", self.history_turns.len()));
    }

    pub fn has_history(&self) -> bool {
        !self.history_turns.is_empty()
    }

    /// The conditions changed (rain started or stopped): a dry pass is no yardstick in the wet. The best runs of the
    /// other conditions are put aside, this session's runs in the new conditions come back (a shower of four minutes
    /// at Spa, 18 October, made Jack forget the whole session twice), and the history for the new conditions is added
    /// after this.
    pub fn switch_conditions(&mut self, wet: bool) {
        if wet == self.wet {
            return;
        }
        self.wet = wet;
        self.candidates.clear();
        self.best.clear();
        self.history_turns.clear();
        self.forget_history_laps();
        let mut back = 0;
        if let Some(runs) = self.condition_runs.get(&wet).cloned() {
            for run in runs {
                self.add_candidate(run);
                back += 1;
            }
        }
        self.out.log(&format!(
            "andere omstandigheden ({}): {back} doorkomsten van deze sessie in deze omstandigheden terug",
            if wet { "nat" } else { "droog" }
        ));
    }

    /// Kept for the old callers: switch to the other conditions.
    pub fn reset_bests(&mut self) {
        self.switch_conditions(!self.wet);
    }

    /// A quick pass more, and deciding again which best we trust.
    ///
    /// The very fastest pass is not always a good example: a cut chicane, a fault of measurement or luck once. So a
    /// best only counts once you have (nearly) driven it again: within a few hundredths of another pass. Otherwise we
    /// take the next one.
    fn add_candidate(&mut self, run: Arc<CornerRun>) {
        let turn = run.turn_number;
        let list = self.candidates.entry(turn);
        match list.iter().position(|c| c.tech_time() > run.tech_time()) {
            Some(at) => list.insert(at, run),
            None => list.push(run),
        }
        if list.len() > MAX_CANDIDATES {
            list.pop();
        }
        let best = Arc::clone(Self::confirmed_best(list));
        best.pressure.set(Self::quick_pressures(list, &best));
        self.best.insert(turn, best);
    }

    /// The brake pressures of the passes about as quick as the best (within 0.15 s or 2.5%, a little wider than
    /// "driven again" in `confirmed_best`), when there are at least two of them that braked. On Barcelona's turn 1
    /// (22 November) the five quickest passes, 6.96 to 7.15 s, used 82, 86, 60, 69 and 90 percent.
    pub(crate) fn quick_pressures(sorted: &[Arc<CornerRun>], best: &CornerRun) -> Option<PressureBand> {
        if !best.braked() {
            return None;
        }
        let tol = 0.15f32.max(best.tech_time() * 0.025);
        let quick: Vec<f32> = sorted
            .iter()
            .filter(|r| r.braked() && (r.tech_time() - best.tech_time()).abs() <= tol)
            .map(|r| r.peak_brake)
            .collect();
        if quick.len() < 2 {
            return None;
        }
        let low = quick.iter().copied().fold(f32::INFINITY, f32::min);
        let high = quick.iter().copied().fold(f32::NEG_INFINITY, f32::max);
        Some(PressureBand::new(low, high))
    }

    fn confirmed_best(sorted: &[Arc<CornerRun>]) -> &Arc<CornerRun> {
        if sorted.len() < 2 {
            return &sorted[0];
        }
        let mut i = 0;
        while i + 1 < sorted.len() && i < 4 {
            let tol = 0.12f32.max(sorted[i].tech_time() * 0.02);
            if sorted[i + 1].tech_time() - sorted[i].tech_time() <= tol {
                return &sorted[i];
            }
            i += 1;
        }
        &sorted[1]
    }

    fn is_candidate_with_trace(&self, run: &Arc<CornerRun>) -> bool {
        self.candidates
            .get(run.turn_number)
            .and_then(|list| list.iter().position(|c| Arc::ptr_eq(c, run)))
            .is_some_and(|at| at < 4)
    }

    pub fn set_mode(&mut self, mode: CoachMode) {
        if mode == self.mode {
            return;
        }
        self.mode = mode;
        self.plan = None;
        self.set_cue_window(false);
        if mode != CoachMode::Technique {
            self.focus = None;
        }
        self.pending.retain(|m| !m.topic.starts_with("tech"));
    }

    /// A message from outside (race tactics) through the same planning.
    pub fn enqueue(&mut self, message: CoachMessage) {
        if !message.topic.is_empty() {
            self.pending.retain(|m| m.topic != message.topic);
        }
        self.pending_since.insert(message.id(), self.clock);
        self.pending.push(message);
    }

    /// Every moment of measurement (20 Hz live).
    ///
    /// `clock`: real time in seconds, for planning speech (that takes real seconds, also when the game stands still,
    /// as on the grid). Without: the game time - that is how a recorded session runs in the simulation.
    pub fn update(&mut self, sample: &CoachSample, yellow_flag: bool, clock: Option<f32>) {
        if self.mode == CoachMode::Off {
            return;
        }
        let Some(trace) = self.trace.as_mut() else {
            return;
        };
        self.yellow = yellow_flag;
        // The yellow flag goes along in the trace: a pass under yellow does not count.
        let s = if yellow_flag && !sample.yellow { CoachSample { yellow: true, ..*sample } } else { *sample };

        trace.add(&s);
        self.clock = clock.unwrap_or(trace.latest_time());
        let (latest_u, lap_index) = (trace.latest_u(), trace.lap_index());

        if !latest_u.is_nan() {
            if s.in_pit && !self.was_in_pit {
                self.on_pit_entry();
            }
            if !s.in_pit && self.was_in_pit {
                self.out_lap = lap_index;
            }
            self.was_in_pit = s.in_pit;

            if lap_index != self.last_lap_index {
                if self.last_lap_index != i32::MIN && lap_index == self.last_lap_index + 1 {
                    self.on_lap_crossed(self.last_lap_index);
                }
                self.last_lap_index = lap_index;
            }

            // The lap just finished goes to the map once the trace is a few metres past the line: at the crossing
            // itself the 2 m grid often lacks the lap's last point (the first sample after the line under 2 m in),
            // and the lap was "not whole" (RaceRoom Imola, 28 October: no map in 20 minutes of practice, so no corner
            // coaching).
            if let Some(pending) = self.map_pending_lap {
                if latest_u >= (pending + 1) as f32 * self.track_length + 2.0 * SessionTrace::STEP {
                    self.map_pending_lap = None;
                    if self.map.as_ref().map_or(true, |m| m.provisional) {
                        self.try_build_map(pending);
                    }
                }
            }

            if self.map.is_some() {
                self.measure_completed_turns();

                if self.mode == CoachMode::Technique && self.options.countdown_enabled {
                    self.run_cues(&s);
                } else if self.cue_window {
                    self.set_cue_window(false);
                }
            }
        }

        self.flush_speech(&s);
    }

    /// The game gives no driving telemetry for a moment (menu, pause, back to the pits): stop a running count-down,
    /// otherwise the other coaches stay silent.
    pub fn pause(&mut self) {
        self.plan = None;
        self.set_cue_window(false);

        // The time was up and the game goes to the menu: AMS2 ends a practice at the line after the flag and jumps
        // straight to the menu, no moment of measurement over the line comes any more. Then the wrap now.
        if self.mode == CoachMode::Technique && self.clock_seen && self.time_left <= 0.0 && !self.session_over && self.map.is_some() {
            self.end_of_session();
        }
    }

    /// The saved map and the passes from earlier sessions, when those are in (the app loads them in the background
    /// while you are already driving). A map the coach had built provisionally himself makes way.
    pub fn set_map_and_history(&mut self, map: Option<TrackCornerMap>, history: Vec<CornerRun>) {
        if let Some(map) = map {
            if (map.track_length - self.track_length).abs() < 5.0 && self.map.as_ref().map_or(true, |m| m.provisional) {
                let turns = map.turns.len();
                self.use_map(Some(Arc::new(map)));
                if self.trace.is_some() {
                    self.remeasure_session();
                }
                self.out.log(&format!("kaart geladen: {turns} bochten"));
            }
        }
        if self.map.is_some() && !history.is_empty() {
            self.add_history(history);
        }
        self.brief_memory(false);
        self.brief_community();
    }

    // ═══════════════════════════════════════════════════════════════
    // A lap past the line
    // ═══════════════════════════════════════════════════════════════

    fn on_lap_crossed(&mut self, finished_lap: i32) {
        self.completed_laps += 1;

        if self.map.as_ref().map_or(true, |m| m.provisional) {
            self.map_pending_lap = Some(finished_lap);
        }

        // The lap on the ten-metre grid, for the best corners together (CornerCoach.Combined): before the trace lets
        // go of it
        self.note_grid_laps(finished_lap);

        // Old pieces of trace away; what has to be kept is in the runs.
        let before = (finished_lap - 3) as f32 * self.track_length;
        if let Some(trace) = self.trace.as_mut() {
            trace.trim_before(before);
        }

        // The memory line, without the corners if the map is not there by now
        if self.mode == CoachMode::Technique && !self.session_clock_at_line_done() {
            self.brief_memory(true);
        }
        if self.mode == CoachMode::Technique {
            self.brief_community();
        }

        if self.map.is_none() || self.mode != CoachMode::Technique {
            return;
        }

        if self.session_clock_at_line() {
            return;
        }

        let overview = self.brief_track();
        self.brief_limit();
        if !overview {
            self.brief_verdicts(); // where the game takes the lap here: not in the same breath as the overview
        }
        if self.focus.is_none() {
            self.choose_focus(true, None, None);
        }
    }

    /// The session is over or on its last lap: no memory line any more.
    fn session_clock_at_line_done(&self) -> bool {
        self.session_over || self.last_lap_said
    }

    /// Enough time to start on a new corner (that asks a few tries)?
    fn time_for_new_work(&self) -> bool {
        !self.session_over && !self.last_lap_said && !self.laps_left().is_some_and(|left| left < 2.2) && !self.hold()
    }

    /// At the line: how does the clock stand? True when no new work comes any more (last laps, or past it).
    fn session_clock_at_line(&mut self) -> bool {
        if self.session_over {
            return true;
        }
        if self.time_left.is_nan() {
            return false;
        }

        if self.time_left <= 0.0 {
            // Games that drive on after the flag (a cool-down lap): the lap with the flag is done.
            self.end_of_session();
            return true;
        }
        if self.laps_left().is_some_and(|left| left < 1.0) && !self.last_lap_said {
            // The clock runs out in this lap: this is the last one. No new homework any more, but still the
            // count-down for the corner we are working on.
            self.last_lap_said = true;
            self.pending.retain(|m| m.topic != "tech-focus" && m.topic != "tech-learning");
            self.enqueue(CoachMessage::with(7, "session-end").add("cc_last_lap", vec![]));
            self.out.log(&format!("laatste ronde: {} s over, ronde {} s", f(self.time_left, 0), f(self.lap_estimate, 1)));
        }
        !self.time_for_new_work()
    }

    /// The session is over: what was fixed, and where the next time begins. Said at once, not through the queue:
    /// after the flag no moment of measurement comes in AMS2 that could send it.
    fn end_of_session(&mut self) {
        if self.session_over {
            return;
        }
        self.session_over = true;
        self.focus = None;
        self.plan = None;
        self.set_cue_window(false);
        self.pending.retain(|m| !(m.topic.starts_with("tech") || m.topic == "session-end"));

        let mut msg = CoachMessage::with(8, "session-end");
        msg.max_delay = 60.0;
        msg.push("cc_wrap_intro", vec![]);
        self.add_memory_wrap(&mut msg);
        self.add_combined_wrap(&mut msg);
        // Control first, lap time underneath (research §10.3): how the same the brake points were, and the minimum
        // speed still on the table.
        let control = self.control();
        if let Some(c) = control.filter(|c| c.corners >= 3 && !c.brake_point_spread.is_nan()) {
            msg.push(
                if c.min_speed_delta >= 1.0 { "cc_wrap_control" } else { "cc_wrap_control_clean" },
                vec![CoachArg::Meters(c.brake_point_spread), CoachArg::Kph(c.min_speed_delta)],
            );
        }
        if let Some(control) = control {
            self.out.log(&format!(
                "control: rempunt-spreiding {} m over {} bochten, ronden {} s, minimumsnelheid -{} km/h",
                f(control.brake_point_spread, 1),
                control.corners,
                f(control.lap_spread, 2),
                f(control.min_speed_delta, 1)
            ));
        }
        let mut fixed_turns = self.fixed_turns.clone();
        fixed_turns.sort_by(|a, b| by_value(&b.1, &a.1));
        for (turn, gained) in fixed_turns.iter().take(2) {
            msg.push("cc_wrap_fixed", vec![TurnRef::short(turn, &self.map_arc()).into(), CoachArg::Seconds(0.05f32.max(*gained))]);
        }
        self.add_limit_wrap(&mut msg);
        let next = if self.final_map().is_some() {
            let least = self.options.min_focus_loss;
            self.grouped_ranking().into_iter().find(|x| x.1 >= least).map(|x| x.0)
        } else {
            None
        };
        match &next {
            Some(turn) => msg.push("cc_wrap_next", vec![TurnRef::new(turn, &self.map_arc()).into()]),
            None => msg.push("cc_wrap_plain", vec![]),
        };
        self.out.log(&format!(
            "sessie voorbij: {} bochten opgelost, volgende keer {}",
            self.fixed_turns.len(),
            next.as_ref().map_or("-".to_string(), |t| format!("T{}", t.number))
        ));
        self.speech_busy_until = self.clock + self.out.estimate(&msg) + 0.4;
        self.out.say(&msg);
    }

    /// Without a saved map the coach builds one himself: first provisionally from the first clean lap, and every
    /// faster clean lap replaces it (also when a corner then comes or goes - the first lap is often messy). After
    /// three clean laps it is fixed: only then Jack names the number of corners, and it is saved.
    fn try_build_map(&mut self, lap: i32) {
        let u0 = lap as f32 * self.track_length;
        let Some(w) = self.trace.as_ref().and_then(|t| t.try_get_window(u0, u0 + self.track_length)) else {
            self.out.log(&format!("ronde {lap} niet voor de kaart: niet heel in het spoor"));
            return;
        };
        let n = (self.track_length / SessionTrace::STEP).floor() as usize;
        // A lap invalid for track limits still shows where the corners are: RaceRoom calls most practice laps invalid
        // (Imola, 28 October: 3 valid laps of 11, the map came in the ninth lap). Such a lap makes the map only until
        // a valid one can.
        let mut invalid = false;
        if let Some(why) = TrackCornerMap::why_not_clean(&w, n, false) {
            if let Some(worse) = TrackCornerMap::why_not_clean(&w, n, true) {
                self.out.log(&format!("ronde {lap} niet voor de kaart: {worse}"));
                return;
            }
            invalid = true;
            self.out.log(&format!("ronde {lap} voor de kaart, al is hij ongeldig ({why})"));
        }

        self.map_candidate_laps.push(lap);
        let lap_time = w.time[w.count() - 1] - w.time[0];

        if self.map.is_none()
            || (self.map_from_invalid_lap && !invalid)
            || (invalid == self.map_from_invalid_lap && lap_time < self.provisional_lap_time - 0.1)
        {
            let Some(mut map) = TrackCornerMap::build(&w, self.track_length) else {
                return;
            };
            map.provisional = true;
            let first = self.map.is_none();
            let turns = map.turns.len();
            self.use_map(Some(Arc::new(map)));
            self.provisional_lap_time = lap_time;
            self.map_from_invalid_lap = invalid;
            self.out.log(&format!(
                "kaart {} uit ronde {lap} ({}s): {turns} bochten (voorlopig)",
                if first { "gebouwd" } else { "herbouwd" },
                f(lap_time, 2)
            ));
            if first {
                self.measure_turn = -1;
            } else {
                self.remeasure_session();
            }
        }

        if self.carried_clean_laps + self.map_candidate_laps.len() as i32 >= 3 && self.map.as_ref().is_some_and(|m| m.provisional) {
            if let Some(map) = self.map.as_mut() {
                Arc::make_mut(map).provisional = false;
            }
            let map = self.map_arc();
            self.out.map_ready(&map);
            if self.mode == CoachMode::Technique {
                // For the first corner he names: so you know how he counts.
                self.enqueue(CoachMessage::with(4, "map").add("cc_map_built", vec![Self::spoken_turn_count(&map).into()]));
            }
            self.brief_community();
        }
    }

    /// After a new map the old measurements no longer fit: measure again.
    fn remeasure_session(&mut self) {
        self.session_runs.clear();
        for list in self.candidates.values_mut() {
            list.retain(|r| r.source != "session");
        }
        let turns: Vec<i32> = self.candidates.keys().collect();
        for turn in turns {
            let best = match self.candidates.get(turn) {
                Some(list) if !list.is_empty() => Some(Arc::clone(Self::confirmed_best(list))),
                _ => None,
            };
            match best {
                Some(best) => {
                    self.best.insert(turn, best);
                }
                None => {
                    self.candidates.remove(turn);
                    self.best.remove(&turn);
                }
            }
        }
        self.lap_runs.clear();
        self.incident_runs.clear();
        self.focus = None;
        self.plan = None;
        let map = self.map_arc();
        let last = self.trace_lap();
        for lap in last - 3..=last {
            for turn in &map.turns {
                let run = self.trace.as_ref().and_then(|t| CornerMeasure::measure(t, &map, turn, lap, "session"));
                if let Some(run) = run {
                    self.add_run(run, false);
                }
            }
        }
        self.measure_turn = -1;
    }

    // ═══════════════════════════════════════════════════════════════
    // Measuring
    // ═══════════════════════════════════════════════════════════════

    fn measure_completed_turns(&mut self) {
        let map = self.map_arc();
        if map.turns.is_empty() {
            return;
        }
        let Some(u) = self.trace.as_ref().map(|t| t.latest_u()) else {
            return;
        };

        if self.measure_turn < 0 || self.measure_turn >= map.turns.len() as i32 {
            self.sync_measure_pointer(u);
        }

        // A few per time at most; normally it is none or one.
        for _ in 0..4 {
            let turn = &map.turns[self.measure_turn as usize];
            let p = CornerMeasure::place(&map, turn, self.measure_lap);
            let ready = p.seg_end.max(p.end + 40.0) + 4.0;
            if u < ready {
                break;
            }

            if u - ready < self.track_length {
                let run = self.trace.as_ref().and_then(|t| CornerMeasure::measure(t, &map, turn, self.measure_lap, "session"));
                if let Some(run) = run {
                    self.add_run(run, true);
                }
            }

            self.measure_turn += 1;
            if self.measure_turn >= map.turns.len() as i32 {
                self.measure_turn = 0;
                self.measure_lap += 1;
                self.evaluate_lap(self.measure_lap - 1);
            }
        }
    }

    /// All corners of a lap are measured. Was it a slow lap (cooling down, traffic, an out-lap), then the passes do
    /// not count for "where do you leave time" - otherwise the coach picks a corner on the grounds of a lap in which
    /// you were not even trying.
    fn evaluate_lap(&mut self, lap: i32) {
        if lap <= self.evaluated_lap {
            return;
        }
        self.evaluated_lap = lap;

        let runs: Vec<Arc<CornerRun>> = self.session_runs.values().flatten().filter(|r| r.lap == lap).cloned().collect();
        if !runs.is_empty() && self.map.as_ref().is_some_and(|map| runs.len() * 2 >= map.turns.len()) {
            let mine = sum(runs.iter().map(|r| r.segment_time));
            let best = sum(runs.iter().map(|r| self.best.get(&r.turn_number).map_or(r.segment_time, |b| b.segment_time)));
            if best > 0.0 && mine / best > 1.04 {
                for list in self.session_runs.values_mut() {
                    list.retain(|r| r.lap != lap);
                }
                self.out.log(&format!(
                    "ronde {lap}: {}% langzamer dan de beste bochten, telt niet mee",
                    f(mine / best * 100.0 - 100.0, 1)
                ));
            }
        }

        if let Some((pb_lap, pb_time)) = self.pending_personal_best.filter(|pb| pb.0 <= lap) {
            self.pending_personal_best = None;
            self.explain_personal_best(pb_lap, pb_time);
        }
    }

    /// Into the pits: the lap towards them does not count.
    fn on_pit_entry(&mut self) {
        let lap = self.trace_lap();
        for list in self.session_runs.values_mut() {
            list.retain(|r| r.lap < lap);
        }
        self.plan = None;
        self.set_cue_window(false);
    }

    /// Find the first corner whose stretch still lies ahead of us.
    fn sync_measure_pointer(&mut self, u: f32) {
        let map = self.map_arc();
        let lap = (u / self.track_length).floor() as i32;
        for l in lap - 1..=lap + 1 {
            for (t, turn) in map.turns.iter().enumerate() {
                let p = CornerMeasure::place(&map, turn, l);
                if p.approach_start >= u - 1.0 {
                    self.measure_turn = t as i32;
                    self.measure_lap = l;
                    return;
                }
            }
        }
        self.measure_turn = 0;
        self.measure_lap = lap + 1;
    }

    /// An off or a spin of the player began here (the engine's own check, which also counts two wheels on the grass):
    /// the corner after it does not carry the time it cost. At Daytona a two-wheel off at the exit of turn 4, 56 m
    /// before West Horseshoe, made West Horseshoe "caught you out three times" right after "wheels in the grass at
    /// Turn 4".
    pub fn note_incident(&mut self) {
        let Some(trace) = self.trace.as_ref() else {
            return;
        };
        self.incident_at.push(trace.latest_u());
        if self.incident_at.len() > 50 {
            self.incident_at.remove(0);
        }
    }

    /// The corner before this one, on its own lap, went off or was an incident.
    fn after_trouble_before(&self, run: &CornerRun) -> bool {
        let Some(map) = self.map.as_ref() else {
            return false;
        };
        let Some(index) = map.index_of_number(run.turn_number).filter(|_| map.turns.len() >= 2) else {
            return false;
        };
        let turn = &map.turns[index];
        // An off that began between the corner before and the start of this one
        let place = CornerMeasure::place(map, turn, run.lap);
        if self.incident_at.iter().any(|&u| u >= place.approach_start - 150.0 && u <= place.start) {
            return true;
        }
        let prev = &map.turns[map.previous_index(index)];
        let prev_lap = if index == 0 { run.lap - 1 } else { run.lap };
        if self.incident_runs.contains(&(prev_lap, prev.number)) {
            return true;
        }
        self.lap_runs.get(&prev_lap).and_then(|runs| runs.get(prev.number)).is_some_and(|before| before.reason_is("off"))
    }

    fn add_run(&mut self, run: CornerRun, feedback: bool) {
        let run = Arc::new(run);
        self.lap_runs.entry(run.lap).or_default().insert(run.turn_number, Arc::clone(&run));
        let oldest = run.lap - 40;
        self.lap_runs.retain(|&lap, _| lap >= oldest);

        let best_before = self.best.get(&run.turn_number).cloned();
        self.best_before.insert((run.lap, run.turn_number), best_before.clone());
        let keep_from = run.lap - 3;
        self.best_before.retain(|key, _| key.0 >= keep_from);

        let mut incident = best_before.as_ref().is_some_and(|best| {
            run.tech_time() - best.tech_time() > self.options.incident_loss
                || run.segment_time - best.segment_time > self.options.incident_loss + 0.5
        });
        // Time lost here because of the corner before: an off or a big moment at its exit slows the run into this one
        // (the approach is part of this corner's stretch). At Laguna Seca (21 October) an off at the exit of turn 10
        // made turn 11 "caught you out twice now", while the off call said "Turn 10 again" for the same moments.
        if incident && !run.reason_is("off") && self.after_trouble_before(&run) {
            incident = false;
            run.valid.set(false);
            if run.invalid_reason().is_none() {
                run.set_invalid_reason(Some("after_off"));
            }
        }
        if incident {
            self.incident_runs.insert((run.lap, run.turn_number));
        }
        // Off the track or a big slide: that lap says nothing any more about how consistently you drive. Only live:
        // measuring again after a new map is about laps that are already past.
        if feedback && (run.reason_is("off") || incident) {
            self.mark_spoiled(run.lap);
        }

        // The driver said a car was in the way here (TalkBack, CornerCoach.Talk): not counted, and not explained
        // either, as Jack answered already
        if run.valid() && self.in_traffic_said(&run) {
            run.valid.set(false);
            run.set_invalid_reason(Some("traffic_said"));
        }

        // Traffic: it only spoils the run when it cost time. A car nearby whose line and pace you kept counts as your
        // own run.
        if run.valid() && run.in_traffic && !incident {
            match Self::traffic_cost_time(&run, best_before.as_deref()) {
                Some(lost) => {
                    run.valid.set(false);
                    run.set_invalid_reason(Some("traffic"));
                    self.out.log(&format!("T{} lap {}: traffic, +{}s against the best", run.turn_number, run.lap, f(lost, 2)));
                }
                None => self.out.log(&format!("T{} lap {}: traffic, not in the way, counted", run.turn_number, run.lap)),
            }
        }

        if !run.valid() || run.lap == self.out_lap || run.lap == 0 {
            if feedback {
                self.raise(CornerCoachEvent::RunMeasured { run: Arc::clone(&run), counted: false });
            }
            if let Some(why) = run.invalid_reason().filter(|why| why != "pit") {
                self.out.log(&format!("T{} lap {}: {why}, niet meegeteld", run.turn_number, run.lap));
            }
            // Off the track with time lost: in the race that is an incident (RaceTactics), in practice Jack says it
            // himself.
            let off_incident = incident && run.reason_is("off");
            if off_incident {
                if let Some(best) = best_before.as_ref() {
                    if self.repeated_incident(&run, best) {
                        return;
                    }
                }
            }
            if off_incident && self.mode == CoachMode::Race {
                self.raise(CornerCoachEvent::Incident(Arc::clone(&run)));
            } else if feedback {
                self.explain_not_counted(&run);
            }
            return;
        }

        // An incident is no pass to learn from.
        if incident {
            if feedback {
                self.raise(CornerCoachEvent::RunMeasured { run: Arc::clone(&run), counted: false });
            }
            let best = best_before.as_ref().expect("an incident is measured against a best");
            self.out.log(&format!(
                "T{} lap {}: incident (+{}s), niet meegeteld",
                run.turn_number,
                run.lap,
                f(run.segment_time - best.segment_time, 2)
            ));
            let said = self.repeated_incident(&run, best);
            if !said && self.mode == CoachMode::Race {
                self.raise(CornerCoachEvent::Incident(Arc::clone(&run)));
            } else if !said && feedback && self.mode == CoachMode::Technique {
                self.say_off(&run, "cc_moment");
            }
            return;
        }

        self.session_runs.entry(run.turn_number).push(Arc::clone(&run));
        self.last_run = Some(Arc::clone(&run));
        if feedback {
            self.raise(CornerCoachEvent::RunMeasured { run: Arc::clone(&run), counted: true });
        }
        // A run in traffic counts for the feedback and the consistency. It becomes the mark to measure against too,
        // unless a car was close in front: its tow may have helped. Excluding every run with a car anywhere near left
        // Jack without a single best on a busy server (Spa practice, 18 October: traffic in 30 of 36 corners, no
        // corner work all session).
        if !run.towed {
            self.add_candidate(Arc::clone(&run));
            self.condition_runs.entry(self.wet).or_default().push(Arc::clone(&run));
        }

        // Of older passes only the trace of the fastest is still needed.
        let old = self.session_runs.get(run.turn_number).filter(|list| list.len() > 4).map(|list| Arc::clone(&list[list.len() - 5]));
        if let Some(old) = old {
            if !self.is_candidate_with_trace(&old) {
                old.window.set(None);
            }
        }

        // The corner we are working on: feedback when it is measured in full (with a chicane: after the last part).
        let last_part = self.focus.as_ref().and_then(|focus| focus.parts.last()).map(|part| part.number);
        if feedback
            && self.mode == CoachMode::Technique
            && last_part == Some(run.turn_number)
            && (!self.options.countdown_enabled || self.countdown_lap == run.lap)
            && !self.hold()
        {
            self.focus_feedback(run.lap);
        }
    }

    /// The time a run in traffic lost against the best run before it, when that is more than a run varies by itself
    /// (the same margin as two runs that confirm a best); `None` when it lost nothing worth naming, or when there is
    /// no best yet to compare with: then nothing says the car was in the way.
    fn traffic_cost_time(run: &CornerRun, best: Option<&CornerRun>) -> Option<f32> {
        let best = best?;
        let lost = run.tech_time() - best.tech_time();
        (lost > TRAFFIC_TOLERANCE.max(best.tech_time() * 0.02)).then_some(lost)
    }

    fn mark_spoiled(&mut self, lap: i32) {
        if self.spoiled_laps.insert(lap) {
            self.raise(CornerCoachEvent::LapSpoiled(lap));
        }
    }

    /// Does this corner belong to what we are working on (the corner itself, or a part of the chicane)?
    fn is_focus_part(&self, turn_number: i32) -> bool {
        self.focus.as_ref().is_some_and(|focus| focus.parts.iter().any(|p| p.number == turn_number))
    }

    /// A pass that does not count, and why. Jack said nothing about that (Spa, 1 October): after 250 metres of grass
    /// at the Bus Stop he talked on as if nothing had happened, and traffic or a yellow flag in the corner we were
    /// working on stayed unnamed. Only in practice: in the race it is about the race.
    fn explain_not_counted(&mut self, run: &Arc<CornerRun>) {
        if self.mode != CoachMode::Technique {
            return;
        }
        let Some(turn) = self.map.as_ref().and_then(|m| m.turn_by_number(run.turn_number)).cloned() else {
            return;
        };
        if run.reason_is("off") {
            self.say_off(run, "cc_off");
            return;
        }
        // The game took the lap here, in a corner where it takes laps from more drivers than this one
        // (CornerCoach.Verdicts): that is worth knowing whichever corner is being worked on
        if run.reason_is("limits") && self.say_verdict_spot(run, &turn) {
            return;
        }

        let focus = self.is_focus_part(run.turn_number);
        if run.reason_is("wide") {
            if focus {
                self.say_not_counted(run, "cc_fb_wide");
            } else {
                self.wide_habit(run, &turn);
            }
            return;
        }
        if !focus {
            return;
        }
        let key = match run.invalid_reason().as_deref() {
            Some("limits") => Some("cc_fb_track_limits"),
            Some("traffic") => Some("cc_fb_traffic"),
            Some("yellow") => Some("cc_fb_yellow"),
            _ => None,
        };
        if let Some(key) = key {
            self.say_not_counted(run, key);
        }
    }

    /// The pass of the corner we are working on does not count: say briefly why, once per pass.
    fn say_not_counted(&mut self, run: &CornerRun, key: &str) {
        if self.invalid_said_lap == run.lap {
            return;
        }
        let Some(focus_turn) = self.focus.as_ref().map(|focus| focus.turn.clone()) else {
            return;
        };
        if key == "cc_fb_traffic" || key == "cc_fb_yellow" {
            if self.qualifying {
                self.invalid_said_lap = run.lap;
                return;
            }
            let clock = self.clock;
            self.bad_luck_said_at.retain(|at| clock - at <= BAD_LUCK_WINDOW);
            if self.bad_luck_said_at.len() >= BAD_LUCK_PER_WINDOW {
                return;
            }
            self.bad_luck_said_at.push(clock);
        }
        self.invalid_said_lap = run.lap;
        let turn_ref = TurnRef::short(&focus_turn, &self.map_arc());
        let mut msg = CoachMessage::with(6, "tech-feedback");
        msg.about = Some(turn_ref.clone());
        self.enqueue(msg.add(key, vec![turn_ref.into()]));
        // Traffic and yellow are bad luck; off the track or over the line is a try that did not work.
        if key == "cc_fb_wide" || key == "cc_fb_track_limits" {
            self.count_spoiled_pass();
        }
    }

    /// A try in the corner we are working on that does not count (off the track, over the line). Does that happen
    /// three times, then Jack lets the corner rest for a while: otherwise he stayed on it without end, never able to
    /// say anything back.
    fn count_spoiled_pass(&mut self) {
        let max_attempts = self.options.max_attempts;
        let Some(focus) = self.focus.as_mut() else {
            return;
        };
        focus.attempts += 1;
        focus.spoiled += 1;
        if focus.spoiled < 3 && focus.attempts < max_attempts {
            return;
        }
        let (turn, parts) = (focus.turn.clone(), focus.parts.clone());
        let move_on = CoachMessage::with(6, "tech-feedback").add("cc_move_on", vec![TurnRef::new(&turn, &self.map_arc()).into()]);
        self.rest(&parts);
        if self.time_for_new_work() {
            self.choose_focus(true, Some(move_on), None);
        } else {
            self.enqueue(move_on);
        }
    }

    /// Off the track or a big slide: once per lap, with the corner to it.
    fn say_off(&mut self, run: &Arc<CornerRun>, _key: &str) {
        if self.off_said_lap == run.lap {
            return;
        }
        let Some(turn) = self.map.as_ref().and_then(|m| m.turn_by_number(run.turn_number)).cloned() else {
            return;
        };
        self.off_said_lap = run.lap;
        self.invalid_said_lap = run.lap;
        if self.is_focus_part(run.turn_number) {
            self.count_spoiled_pass();
        }

        // The driver knows he went off; "You went off at Turn 8" tells him nothing (voice notes, 9 Oct 2026: "I don't
        // need to hear that, I just drove off"). What he wants to hear is how the lap was going until then, if it was
        // going well ("I'd have liked to hear that it was going a lot better just before"): the corners of this lap
        // against his best.
        let mut gained = 0.0f32;
        let mut counted = 0;
        for list in self.session_runs.values() {
            for r in list {
                if r.lap != run.lap || !r.valid() {
                    continue;
                }
                if let Some(best) = self.best.get(&r.turn_number).filter(|best| !Arc::ptr_eq(best, r)) {
                    gained += best.tech_time() - r.tech_time();
                    counted += 1;
                }
            }
        }
        self.out.log(&format!(
            "T{} lap {}: off, {counted} corners before it {}{}s against the best",
            run.turn_number,
            run.lap,
            if gained >= 0.0 { "-" } else { "+" },
            f(gained.abs(), 2)
        ));
        if counted < 2 || gained < 0.1 {
            return;
        }
        // The corner where it happened, not the first part of the chicane: "Off at Turn 5" for a trip at the exit of
        // Les Combes (turn 7) was not right.
        let map = self.map_arc();
        self.enqueue(
            CoachMessage::with(7, "incident").add("cc_off_good_lap", vec![CoachArg::Seconds(gained), TurnRef::short(&turn, &map).into()]),
        );
    }

    /// Four wheels over the line in a corner we are not working on: once is nothing, but when it happens most laps it
    /// is a habit (the run-off in the middle of Les Combes, nearly every lap). Then Jack says it: in a race that
    /// costs a penalty, and those passes do not count as your best.
    fn wide_habit(&mut self, run: &CornerRun, turn: &TrackTurn) {
        let named = self.first_part(turn);
        let laps = self.wide_laps.entry(named.number).or_default();
        if !laps.contains(&run.lap) {
            laps.push(run.lap);
        }
        laps.retain(|l| run.lap - l < 3);
        if laps.len() < 2 {
            return;
        }
        if self.wide_said_lap.get(&named.number).is_some_and(|said| run.lap - said < 8) {
            return;
        }
        self.wide_said_lap.insert(named.number, run.lap);
        let map = self.map_arc();
        self.enqueue(CoachMessage::with(4, "tech-wide").add("cc_wide_habit", vec![TurnRef::new(&named, &map).into()]));
    }

    /// The first part of the chicane this corner belongs to (or the corner itself).
    fn first_part(&self, turn: &TrackTurn) -> TrackTurn {
        let Some(map) = self.map.as_ref().filter(|_| turn.group_part > 1) else {
            return turn.clone();
        };
        match map.index_of_number(turn.number) {
            Some(index) if index as i32 >= turn.group_part - 1 => map.turns[index - (turn.group_part - 1) as usize].clone(),
            _ => turn.clone(),
        }
    }

    /// All parts of the chicane that begins with this first part (or only the corner itself).
    fn parts_of(&self, first: &TrackTurn) -> Vec<TrackTurn> {
        let Some(map) = self.map.as_ref().filter(|_| first.group_size >= 2) else {
            return vec![first.clone()];
        };
        let Some(i) = map.index_of_number(self.first_part(first).number) else {
            return vec![first.clone()];
        };
        map.turns.iter().skip(i).take(first.group_size as usize).cloned().collect()
    }

    /// The three corners before this one that lost big time too (an incident, an off, or slowed by the one before).
    /// Two or more is a slow spell, not this corner: a damaged car limping to the pits, a cool-down lap, a slow zone.
    /// In another player's Sebring race (replayed 23 Oct 2026) a crash was followed by a lap and a half at reduced
    /// pace into the pits, and Jack said "Turn N has caught you out twice now" at nine corners in a row.
    fn trouble_before(&self, run: &CornerRun) -> Vec<(i32, i32)> {
        let mut found = Vec::new();
        let Some(map) = self.map.as_ref() else {
            return found;
        };
        let Some(mut index) = map.index_of_number(run.turn_number).filter(|_| map.turns.len() >= 4) else {
            return found;
        };
        let mut lap = run.lap;
        for _ in 0..3 {
            if index == 0 {
                lap -= 1;
            }
            index = map.previous_index(index);
            let number = map.turns[index].number;
            let trouble = self.incident_runs.contains(&(lap, number))
                || self
                    .lap_runs
                    .get(&lap)
                    .and_then(|runs| runs.get(number))
                    .is_some_and(|r| r.reason_is("off") || r.reason_is("after_off"));
            if trouble {
                found.push((lap, number));
            }
        }
        found
    }

    /// Does it go wrong in the same corner for the second time, then that is no bad luck any more. Jack names the
    /// corner, and from the telemetry what went differently than on your best pass: too deep on the brake, too early
    /// (too much) throttle, turned in too early. True when he says something about it.
    fn repeated_incident(&mut self, run: &Arc<CornerRun>, best: &Arc<CornerRun>) -> bool {
        self.incidents.entry(run.turn_number).or_default();
        // Slow everywhere, not in this corner: nothing to say about the corner, and the spell does not count towards
        // a "caught you out" later either
        let spell = self.trouble_before(run);
        if spell.len() >= 2 {
            for (lap, turn_number) in spell {
                if let Some(laps) = self.incidents.get_mut(&turn_number) {
                    if let Some(at) = laps.iter().position(|&l| l == lap) {
                        laps.remove(at);
                    }
                }
            }
            return true;
        }
        let laps = self.incidents.entry(run.turn_number).or_default();
        laps.push(run.lap);
        laps.retain(|l| run.lap - l < INCIDENT_WINDOW);
        let count = laps.len() as i32;
        if count < 2 {
            return false;
        }
        let map = self.map_arc();
        let Some(turn) = map.turn_by_number(run.turn_number) else {
            return false;
        };
        if self.incident_said_lap.get(&run.turn_number).is_some_and(|said| run.lap - said < 3) {
            return false;
        }
        self.incident_said_lap.insert(run.turn_number, run.lap);

        let mut msg = CoachMessage::with(6, "incident");
        msg.push("cc_repeat_incident", vec![TurnRef::short(turn, &map).into(), CoachArg::Times(count)]);
        let cause = CornerDiagnosis::diagnose(&[run.as_ref()], best, turn, &map).into_iter().find(|finding| {
            matches!(
                finding.kind,
                FindingKind::BrakeLate | FindingKind::ApexFast | FindingKind::ThrottleEarly | FindingKind::TurnInEarly | FindingKind::BrakeTooHard
            )
        });
        if let Some(cause) = cause {
            msg.push(
                match cause.kind {
                    FindingKind::BrakeLate | FindingKind::ApexFast => "cc_cause_too_deep",
                    FindingKind::ThrottleEarly => "cc_cause_throttle",
                    FindingKind::TurnInEarly => "cc_cause_turn_in",
                    _ => "cc_cause_brake_hard",
                },
                vec![],
            );
        }
        msg.push("cc_margin", vec![]);
        self.enqueue(msg);
        true
    }

    /// Time you leave in a corner now: the median of the last three passes against the best. `None` when there is too
    /// little to say anything.
    pub fn recent_loss(&self, turn: i32, max_runs: usize) -> Option<f32> {
        let best = self.best.get(&turn)?;
        let runs = self.session_runs.get(turn).filter(|runs| !runs.is_empty())?;
        let history = self.history_turns.contains(&turn);
        if runs.len() < 2 && !history {
            return None;
        }

        let mut losses: Vec<f32> = runs[runs.len().saturating_sub(max_runs)..].iter().map(|r| r.tech_time() - best.tech_time()).collect();
        losses.sort_by(by_value);
        Some(median_sorted(&losses))
    }

    /// How much of a corner's recent loss is lost on the straight after the exit (first 250 m, when the straight is at
    /// least 100 m long), median of the last `max_runs` passes. `None` without a straight or enough passes.
    pub fn recent_straight_loss(&self, turn: i32, max_runs: usize) -> Option<f32> {
        let best = self.best.get(&turn).filter(|best| best.straight_length >= 100.0)?;
        let runs = self.session_runs.get(turn).filter(|runs| !runs.is_empty())?;
        let history = self.history_turns.contains(&turn);
        if runs.len() < 2 && !history {
            return None;
        }

        let mut losses: Vec<f32> = runs[runs.len().saturating_sub(max_runs)..].iter().map(|r| r.straight_loss(best)).collect();
        losses.sort_by(by_value);
        Some(median_sorted(&losses))
    }

    /// The control score of the session so far (research §10.3): the median brake-point spread over the braked
    /// corners, the spread of the clean laps (within 107% of the best: a lap with a spin says nothing about
    /// consistency), and how much minimum speed the last passes left against the best pass. `None` without a corner
    /// map.
    pub fn control(&self) -> Option<ControlScore> {
        let map = self.map.as_ref()?;
        let mut spreads: Vec<f32> = Vec::new();
        let mut deltas: Vec<f32> = Vec::new();
        for turn in &map.turns {
            let runs = self.session_runs(turn.number);
            if let Some(s) = SkillLadder::brake_point_spread(runs, map) {
                spreads.push(s);
            }
            if let Some(best) = self.best.get(&turn.number) {
                if runs.len() >= 2 && (best.braked() || best.lift_point.is_some() || best.throttle_on.is_some()) {
                    let mut last: Vec<f32> = runs[runs.len().saturating_sub(3)..].iter().map(|r| r.min_speed_kph()).collect();
                    last.sort_by(by_value);
                    deltas.push(0.0f32.max(best.min_speed_kph() - last[last.len() / 2]));
                }
            }
        }
        let lap_spread = SkillLadder::lap_spread(&self.clean_laps);
        spreads.sort_by(by_value);
        Some(ControlScore {
            brake_point_spread: if spreads.is_empty() { f32::NAN } else { spreads[spreads.len() / 2] },
            lap_spread,
            min_speed_delta: if deltas.is_empty() { 0.0 } else { (deltas.iter().map(|&d| d as f64).sum::<f64>() / deltas.len() as f64) as f32 },
            corners: spreads.len() as i32,
        })
    }

    /// Corners sorted by loss, big first.
    pub fn loss_ranking(&self) -> Vec<(TrackTurn, f32)> {
        let Some(map) = self.map.as_ref() else {
            return Vec::new();
        };
        let mut list: Vec<(TrackTurn, f32)> =
            map.turns.iter().filter_map(|turn| self.recent_loss(turn.number, 3).map(|loss| (turn.clone(), loss))).collect();
        list.sort_by(|a, b| by_value(&b.1, &a.1));
        list
    }

    /// What goes differently in a corner than on your best pass.
    pub fn diagnose_turn(&self, turn: &TrackTurn) -> Vec<CornerFinding> {
        let (Some(best), Some(map)) = (self.best.get(&turn.number), self.map.as_ref()) else {
            return Vec::new();
        };
        let runs = self.session_runs(turn.number);
        let recent: Vec<&CornerRun> =
            runs[runs.len().saturating_sub(3)..].iter().filter(|r| !Arc::ptr_eq(r, best)).map(|r| r.as_ref()).collect();
        if recent.is_empty() {
            return Vec::new();
        }
        CornerDiagnosis::diagnose(&recent, best, turn, map)
    }
}

#[cfg(test)]
mod tests;
