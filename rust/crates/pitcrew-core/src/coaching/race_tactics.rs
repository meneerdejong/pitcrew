//! Port of `Coaching/RaceTactics.cs`.
//!
//! The C# holds the corner coach (`CornerCoach`, see `race_coach`) and subscribes to its `Incident` event. Here the
//! coach is what [`RaceCoach`] asks of it, handed to every call; the event is [`RaceTactics::on_incident`], which the
//! owner calls when the corner coach reports a pass with an incident. Turns are indices into the map's `turns`.

use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use super::coach_messages::{CoachArg, CoachMessage, CoachMode, CoachPhrase, TurnRef};
use super::driver_names::DriverNames;
use super::track_corner_map::{TrackCornerMap, TrackTurn};

/// A car in the field, as the telemetry gives it. Class empty: unknown (one class).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct RaceCar {
    pub name: String,
    pub position: i32,
    pub lap_distance: f32,
    pub in_pit: bool,
    pub is_player: bool,
    pub car_class: String,
}

impl RaceCar {
    pub fn new(
        name: impl Into<String>,
        position: i32,
        lap_distance: f32,
        in_pit: bool,
        is_player: bool,
        car_class: impl Into<String>,
    ) -> Self {
        RaceCar { name: name.into(), position, lap_distance, in_pit, is_player, car_class: car_class.into() }
    }
}

/// What Jack's race tactics need of the corner coach. The real `CornerCoach` gives it (`coaching::race_coach`); a test
/// can stand in for him.
pub trait RaceCoach {
    /// `CornerCoach.Map`: the corner map in use, the same `Arc` for as long as the map is the same one.
    fn map(&self) -> Option<Arc<TrackCornerMap>>;
    /// `CornerCoach.Mode`.
    fn mode(&self) -> CoachMode;
    /// `CornerCoach.Enqueue`: a message from outside through the coach's own planning.
    fn enqueue(&mut self, message: CoachMessage);
    /// `CornerCoach.LossRanking()`: the corners by time lost, the biggest first.
    fn loss_ranking(&self) -> Vec<(TrackTurn, f32)>;
    /// `CornerCoach.DiagnoseTurn(turn)`, each finding as its phrase (`DiagnosisKey(f.Kind)`, `DiagnosisArgs(f)`).
    fn diagnose_turn(&self, turn: &TrackTurn) -> Vec<CoachPhrase>;
}

// Per car: where it was, and when it last passed which section boundary.
#[derive(Debug, Clone)]
struct CarTimer {
    last_distance: f32,
    last_time: f32,
    /// By turn index, in the order first crossed (as the C# dictionary is walked).
    crossed: Vec<(usize, f32)>,
    segment_times: Vec<(usize, Vec<f32>)>,
}

impl Default for CarTimer {
    fn default() -> Self {
        CarTimer { last_distance: f32::NAN, last_time: 0.0, crossed: Vec::new(), segment_times: Vec::new() }
    }
}

impl CarTimer {
    fn crossed_at(&self, turn: usize) -> Option<f32> {
        self.crossed.iter().find(|(i, _)| *i == turn).map(|&(_, t)| t)
    }

    fn set_crossed(&mut self, turn: usize, t: f32) {
        match self.crossed.iter_mut().find(|(i, _)| *i == turn) {
            Some(entry) => entry.1 = t,
            None => self.crossed.push((turn, t)),
        }
    }

    fn segment(&self, turn: usize) -> Option<&Vec<f32>> {
        self.segment_times.iter().find(|(i, _)| *i == turn).map(|(_, list)| list)
    }

    fn add_segment_time(&mut self, turn: usize, time: f32) {
        let at = match self.segment_times.iter().position(|(i, _)| *i == turn) {
            Some(at) => at,
            None => {
                self.segment_times.push((turn, Vec::new()));
                self.segment_times.len() - 1
            }
        };
        let list = &mut self.segment_times[at].1;
        list.push(time);
        if list.len() > 3 {
            list.remove(0);
        }
    }
}

/// Jack in the race: tactics and encouragement instead of counting down.
///
/// Per corner he measures how long the car ahead of you and the one behind you take over it, on the same sections as
/// the corner coach (from just before the braking point to the next braking point). So he knows where you are faster
/// than the car ahead - that is where you set up a pass, into the braking zone after it - and where the car behind is
/// faster: there you must defend.
///
/// Further: the start, calm after the first laps, the fastest lap of your race, consistent driving, the last laps,
/// and after a mistake getting your head back. When you drive in clean air (nobody within a few seconds) he now and
/// then gives a short technique tip about the corner where you still leave the most time.
///
/// Multiclass: your rivals (ahead, behind, positions) are the cars of your own class. Cars of another class are
/// traffic: Jack says so when you close fast on slower traffic, and when faster traffic comes from behind.
pub struct RaceTactics {
    timers: HashMap<String, CarTimer>,
    timers_map: Option<Arc<TrackCornerMap>>,
    now: f32,

    total_laps: Option<i32>,
    start_said: bool,
    settled_said: bool,
    formation_said: bool,
    final_laps_said: bool,
    laps_done: i32,
    race_best_lap: f32,
    lap_times: Vec<f32>,
    consistent_said_lap: i32,
    clean_air_said_lap: i32,
    last_mistake: f32,

    ahead_name: Option<String>,
    behind_name: Option<String>,
    gap_history: HashMap<String, Vec<(i32, f32)>>,
    said_lap: HashMap<String, i32>,
    pulling_away_said: HashSet<String>,
    under_pressure_from: HashSet<String>,
    last_position: i32,
    last_position_message: f32,
    last_plain_praise: f32,
    pending_position: i32,
    pending_since: f32,
    yellow_at: f32,
    ahead_at_stable: HashSet<String>,
    last_traffic_check: f32,
    player_distance: f32,
    // The last time a car of another class was within a few seconds: no "clean air" tips in traffic.
    traffic_near_at: f32,
    player_name: Option<String>,
    best_lap_just_said: bool,

    /// Why the cars the player just passed lost their place: "pit", "contact", "incident", "slow", "battle" or `None`
    /// (a clean pass), from their speed and incidents (ParticipantTracker.WhyLostPlaces). Not set: every place is
    /// praised as a move.
    pub why_passed: Option<Box<dyn Fn(&[String]) -> Option<String> + Send>>,

    /// While true no clean-air tip is offered: the player has just been asked to calm down (90% laps, a ragged lap).
    /// "You are overdriving" and "carry 20 km/h more through the apex" in one breath, Kansai replay of 17 Oct.
    pub hold_tips: Option<Box<dyn Fn() -> bool + Send>>,

    /// True while Max calls the faster cars coming from behind: Jack leaves them to him. In the Laguna Seca race of 21
    /// October every faster LMDh and GT4 was called twice, Max ("Faster LMDh coming behind") and 14 to 60 s later Jack
    /// ("Faster LMDh traffic coming, 1.6 seconds behind and 16.5 seconds a lap quicker").
    pub faster_behind_by_spotter: Option<Box<dyn Fn() -> bool + Send>>,
}

impl Default for RaceTactics {
    fn default() -> Self {
        Self::new()
    }
}

const PLAIN_PRAISE_SECONDS: f32 = 90.0;
/// A new position counts once it is held this long: a place gained and given back (under yellow) is no move.
const POSITION_HOLD_SECONDS: f32 = 3.0;
/// A place gained within this time of a yellow flag is not praised: it may have to go back.
const YELLOW_PASS_SECONDS: f32 = 10.0;

// Traffic of another class: only say something at a real class difference in pace, and in time to make a plan for it
// (not when it is already in your mirror or you are already stuck behind it).
/// s per lap.
const TRAFFIC_PACE_DELTA: f32 = 1.0;
const TRAFFIC_AHEAD_MIN: f32 = 2.0;
const TRAFFIC_AHEAD_MAX: f32 = 10.0;
const FASTER_BEHIND_MAX: f32 = 6.0;

/// The cue comes this far past the apex of the corner before the one where you are quicker (m): out of that corner,
/// before the braking for the next.
const CUE_AFTER_APEX: f32 = 15.0;
/// Following this close (s) the attack is worth a word before the corner; the car behind this close, the defence.
const ATTACK_GAP: f32 = 1.2;
const DEFEND_GAP: f32 = 1.0;
/// Quicker (or slower) through a corner by at least this much (s, the last passes on average) to say so.
const CORNER_EDGE: f32 = 0.08;

fn message(priority: i32, topic: &str) -> CoachMessage {
    CoachMessage::with(priority, topic)
}

fn text(s: String) -> CoachArg {
    CoachArg::Text(s)
}

/// The surname: the voices make a mess of foreign first names ("Sasithorn Phasuk") and a listener does not need them.
fn spoken(full: &str) -> String {
    DriverNames::surname(full)
}

fn same_class(car: &RaceCar, my_class: &str) -> bool {
    my_class.is_empty() || car.car_class.is_empty() || car.car_class == my_class
}

/// A class name as it is spoken: "GT3_Gen2" → "GT3 Gen2".
fn spoken_class(car_class: &str) -> String {
    car_class.replace('_', " ").trim().to_string()
}

/// LINQ's `Average` over floats: summed as doubles.
fn average(values: &[f32]) -> f32 {
    (values.iter().map(|&v| v as f64).sum::<f64>() / values.len() as f64) as f32
}

/// The first with the highest gain (what `OrderByDescending(...).FirstOrDefault()` gives).
fn highest(gains: impl Iterator<Item = (usize, f32)>) -> Option<(usize, f32)> {
    let mut best: Option<(usize, f32)> = None;
    for g in gains {
        if best.is_none_or(|b| g.1 > b.1) {
            best = Some(g);
        }
    }
    best
}

/// The first with the lowest gain (`OrderBy(...).FirstOrDefault()`).
fn lowest(gains: impl Iterator<Item = (usize, f32)>) -> Option<(usize, f32)> {
    let mut best: Option<(usize, f32)> = None;
    for g in gains {
        if best.is_none_or(|b| g.1 < b.1) {
            best = Some(g);
        }
    }
    best
}

impl RaceTactics {
    pub fn new() -> Self {
        RaceTactics {
            timers: HashMap::new(),
            timers_map: None,
            now: 0.0,
            total_laps: None,
            start_said: false,
            settled_said: false,
            formation_said: false,
            final_laps_said: false,
            laps_done: 0,
            race_best_lap: f32::MAX,
            lap_times: Vec::new(),
            consistent_said_lap: -100,
            clean_air_said_lap: -100,
            last_mistake: -1000.0,
            ahead_name: None,
            behind_name: None,
            gap_history: HashMap::new(),
            said_lap: HashMap::new(),
            pulling_away_said: HashSet::new(),
            under_pressure_from: HashSet::new(),
            last_position: 0,
            last_position_message: -1000.0,
            last_plain_praise: -1000.0,
            pending_position: 0,
            pending_since: 0.0,
            yellow_at: -1000.0,
            ahead_at_stable: HashSet::new(),
            last_traffic_check: -1000.0,
            player_distance: f32::NAN,
            traffic_near_at: -1000.0,
            player_name: None,
            best_lap_just_said: false,
            why_passed: None,
            hold_tips: None,
            faster_behind_by_spotter: None,
        }
    }

    pub fn start_session(&mut self, total_laps: Option<i32>) {
        self.timers.clear();
        self.total_laps = total_laps.filter(|&n| n > 0);
        self.start_said = false;
        self.settled_said = false;
        self.formation_said = false;
        self.final_laps_said = false;
        self.laps_done = 0;
        self.race_best_lap = f32::MAX;
        self.lap_times.clear();
        self.consistent_said_lap = -100;
        self.clean_air_said_lap = -100;
        self.last_mistake = -1000.0;
        self.ahead_name = None;
        self.behind_name = None;
        self.gap_history.clear();
        self.said_lap.clear();
        self.pulling_away_said.clear();
        self.under_pressure_from.clear();
        self.last_position = 0;
        self.last_position_message = -1000.0;
        self.last_plain_praise = -1000.0;
        self.pending_position = 0;
        self.ahead_at_stable.clear();
        self.yellow_at = -1000.0;
        self.last_traffic_check = -1000.0;
        self.traffic_near_at = -1000.0;
        self.player_distance = f32::NAN;
    }

    /// The map when Jack is in his race mode and has one (the C#'s `Active`).
    fn active_map(coach: &dyn RaceCoach) -> Option<Arc<TrackCornerMap>> {
        if coach.mode() == CoachMode::Race {
            coach.map()
        } else {
            None
        }
    }

    /// Formation lap: tyres and brakes up to temperature.
    pub fn on_formation_lap(&mut self, coach: &mut dyn RaceCoach) {
        if self.formation_said || coach.mode() != CoachMode::Race {
            return;
        }
        self.formation_said = true;
        coach.enqueue(message(4, "race-start").add("rc_formation", vec![]));
    }

    /// Just before or at the start.
    pub fn on_race_start(&mut self, coach: &mut dyn RaceCoach) {
        if self.start_said || coach.mode() != CoachMode::Race {
            return;
        }
        self.start_said = true;
        coach.enqueue(message(4, "race-start").add("rc_start", vec![]));
    }

    /// Every measuring moment: the positions of all cars. `yellow`: a yellow or double yellow flag is out for the
    /// player.
    pub fn update(&mut self, coach: &mut dyn RaceCoach, now: f32, player_position: i32, cars: &[RaceCar], yellow: bool) {
        let Some(map) = Self::active_map(coach) else { return };
        self.now = now;
        if yellow {
            self.yellow_at = now;
        }
        // A new corner map in the session (the provisional one replaced by the saved or a rebuilt one, other corners):
        // the segment times are per corner index of the old one. Bug report #3 (10 Oct 2026): an index past the new
        // map's end crashed the app at the lap line.
        if !self.timers_map.as_ref().is_some_and(|m| Arc::ptr_eq(m, &map)) {
            self.timers.clear();
            self.timers_map = Some(Arc::clone(&map));
        }

        for car in cars {
            if car.name.is_empty() {
                continue;
            }
            let timer = self.timers.entry(car.name.clone()).or_default();
            Self::track(timer, car, &map, now);
        }

        // The car marked as the player, not the game's player name: in LMU that comes from the profile and need not
        // match the name on the car.
        let mut found = cars.iter().find(|c| c.is_player);
        if found.is_none_or(|m| m.name.is_empty()) && player_position > 0 {
            found = cars.iter().find(|c| c.position == player_position);
        }
        if let Some(m) = found {
            if !m.name.is_empty() {
                self.player_name = Some(m.name.clone());
            }
        }
        // (nobody found: the C#'s empty car, without a name, on the line, not in the pits)
        let nobody = RaceCar::default();
        let me = found.unwrap_or(&nobody);
        let my_class = me.car_class.as_str();

        if player_position > 0 {
            // Your rivals are your own class. In a multiclass race the overall order mixes the classes: passing a
            // slower class is not a position gained, and a faster class lapping you is not one lost.
            let rivals: Vec<&RaceCar> = cars
                .iter()
                .filter(|c| found.is_none_or(|m| c.name != m.name) && c.position > 0 && same_class(c, my_class))
                .collect();
            let mut ahead: Option<&RaceCar> = None;
            let mut behind: Option<&RaceCar> = None;
            for &c in &rivals {
                if c.in_pit {
                    continue;
                }
                if c.position < player_position && ahead.is_none_or(|a| c.position > a.position) {
                    ahead = Some(c);
                }
                if c.position > player_position && behind.is_none_or(|b| c.position < b.position) {
                    behind = Some(c);
                }
            }
            self.ahead_name = ahead.map(|c| c.name.clone());
            self.behind_name = behind.map(|c| c.name.clone());
            let class_position = 1 + rivals.iter().filter(|c| c.position < player_position).count() as i32;

            // A change counts once it is held (Speedland, 9 October: P5 to P3 under double yellow, given back two
            // seconds later, and Jack still said "Great move! Now build a gap").
            if class_position == self.last_position || self.last_position == 0 {
                self.pending_position = 0;
                self.last_position = class_position;
                self.remember_ahead(&rivals, player_position);
            } else if class_position != self.pending_position {
                self.pending_position = class_position;
                self.pending_since = now;
            } else if now - self.pending_since >= POSITION_HOLD_SECONDS {
                let gained = class_position < self.last_position;
                let under_yellow = now - self.yellow_at < YELLOW_PASS_SECONDS + POSITION_HOLD_SECONDS;
                if now - self.last_position_message > 20.0 && !(gained && under_yellow) {
                    self.last_position_message = now;
                    // After Fred: he calls the move, then Jack has a word on the radio (both at once made Fred late).
                    let mut gained_line = if gained { Some(self.gained_line(&rivals, player_position)) } else { None };
                    // The plain "Great move! Now build a gap" at most every 90 s: from the back of the grid it came for
                    // every pass, 20 s apart, from two variants (coaching.log: 134 times). Fred calls each move
                    // anyway; a place from a car that pitted or spun, or one won after a fight, is still said every
                    // time.
                    if gained_line.as_ref().is_some_and(|l| l.key == "rc_position_gained") {
                        if now - self.last_plain_praise < PLAIN_PRAISE_SECONDS {
                            gained_line = None;
                        } else {
                            self.last_plain_praise = now;
                        }
                    }
                    if let Some(line) = gained_line {
                        let mut m = message(4, "race-position");
                        m.delay = 3.0;
                        coach.enqueue(m.add(line.key, line.args));
                    } else if let Some(ahead) = &self.ahead_name {
                        let mut m = message(4, "race-position");
                        m.delay = 3.0;
                        coach.enqueue(m.add("rc_position_lost", vec![text(spoken(ahead))]));
                    }
                }
                self.pending_position = 0;
                self.last_position = class_position;
                self.remember_ahead(&rivals, player_position);
            }
        }

        self.traffic(coach, &map, cars, me, my_class);
        self.before_the_corner(coach, &map, me);
    }

    fn remember_ahead(&mut self, rivals: &[&RaceCar], player_position: i32) {
        self.ahead_at_stable.clear();
        for c in rivals {
            if c.position < player_position {
                self.ahead_at_stable.insert(c.name.clone());
            }
        }
    }

    /// The attack and the defence as you come to the corner where it happens, not at the lap line. The owner after
    /// RaceRoom Imola (28 Oct 2026): "Jack's corner coaching does not make use of relative speed enough"; in that race
    /// Jack had nothing to say about the cars around: with other cars near, every corner pass was traffic and did not
    /// count, and the attack ("you are faster through turn 4, look for a move into turn 5") came only on the line, at
    /// under a second, once in three laps: never in ten laps of following and being followed. Now it comes out of the
    /// corner before the one where you are quicker than the car ahead (or the car behind is quicker than you), from
    /// what both of you did there the last laps: the next exit is the one to nail, or the inside to cover.
    fn before_the_corner(&mut self, coach: &mut dyn RaceCoach, map: &Arc<TrackCornerMap>, me: &RaceCar) {
        let before = self.player_distance;
        self.player_distance = if me.in_pit { f32::NAN } else { me.lap_distance };
        if before.is_nan() || self.player_distance.is_nan() || self.player_name.as_ref().is_none_or(|n| n.is_empty()) {
            return;
        }
        let moved = map.forward(before, self.player_distance);
        if moved <= 0.01 || moved > 200.0 {
            return;
        }
        let crossed = |turn: usize| {
            let to = map.forward(before, map.turns[turn].apex + CUE_AFTER_APEX);
            to > 0.0 && to <= moved
        };

        if let Some(ahead) = self.ahead_name.clone() {
            if let Some(ga) = self.gap_to(Some(&ahead), true) {
                if ga <= ATTACK_GAP && self.said_ago(&format!("attack:{ahead}")) >= 2 {
                    let gain = highest(self.compare(map, &ahead).into_iter().filter(|x| x.1 >= CORNER_EDGE));
                    if let Some((turn, _)) = gain {
                        if let Some(pass) = Self::next_braking_zone(map, turn) {
                            if crossed(map.previous_index(turn)) {
                                self.say(
                                    coach,
                                    format!("attack:{ahead}"),
                                    {
                                        let mut m = message(5, "race-attack");
                                        m.max_delay = 5.0;
                                        m
                                    }
                                    .add(
                                        "rc_attack",
                                        vec![
                                            text(spoken(&ahead)),
                                            TurnRef::short(&map.turns[turn], map).into(),
                                            TurnRef::short(&map.turns[pass], map).into(),
                                        ],
                                    ),
                                );
                                return;
                            }
                        }
                    }
                }
            }
        }
        if let Some(behind) = self.behind_name.clone() {
            if let Some(gb) = self.gap_to(Some(&behind), false) {
                if gb <= DEFEND_GAP && self.said_ago(&format!("defend:{behind}")) >= 2 {
                    let theirs = lowest(self.compare(map, &behind).into_iter().filter(|x| x.1 <= -CORNER_EDGE));
                    if let Some((turn, _)) = theirs {
                        if let Some(defend) = Self::next_braking_zone(map, turn) {
                            if crossed(map.previous_index(turn)) {
                                self.under_pressure_from.insert(behind.clone());
                                self.say(
                                    coach,
                                    format!("defend:{behind}"),
                                    {
                                        let mut m = message(5, "race-defend");
                                        m.max_delay = 5.0;
                                        m
                                    }
                                    .add(
                                        "rc_defend",
                                        vec![
                                            text(spoken(&behind)),
                                            CoachArg::Seconds(gb),
                                            TurnRef::short(&map.turns[turn], map).into(),
                                            TurnRef::short(&map.turns[defend], map).into(),
                                        ],
                                    ),
                                );
                            }
                        }
                    }
                }
            }
        }
    }

    /// The line for places gained, by how they were gained: a fight won is praised as one, a place from a car that
    /// spun, crashed, slowed or pitted in front is not "Great move!" (LMU Spa, 9 October 2026), and a pass with
    /// contact gets a word of caution.
    fn gained_line(&self, rivals: &[&RaceCar], player_position: i32) -> CoachPhrase {
        let passed: Vec<String> = rivals
            .iter()
            .filter(|c| self.ahead_at_stable.contains(&c.name) && c.position > player_position)
            .map(|c| c.name.clone())
            .collect();
        let why = if passed.is_empty() { None } else { self.why_passed.as_ref().and_then(|f| f(&passed)) };
        let name = if passed.is_empty() { String::new() } else { spoken(&passed[0]) };
        let key = match why.as_deref() {
            Some("pit") if !name.is_empty() => "rc_position_pit",
            Some("incident" | "slow") if !name.is_empty() => "rc_position_gift",
            Some("contact") if !name.is_empty() => "rc_position_contact",
            Some("battle") if !name.is_empty() => "rc_position_battle",
            _ => return CoachPhrase::new("rc_position_gained", vec![]),
        };
        CoachPhrase::new(key, vec![text(name)])
    }

    /// Cars of another class. Closing fast on a slower class: say so while there is still time to plan where to pass
    /// (the 0.8.2 review: "not telling me that I'm catching them at 10 s per lap"). A faster class coming up behind:
    /// say so before it is in the mirrors. Once per car, at most one of each per lap.
    fn traffic(
        &mut self,
        coach: &mut dyn RaceCoach,
        map: &Arc<TrackCornerMap>,
        cars: &[RaceCar],
        me: &RaceCar,
        my_class: &str,
    ) {
        if my_class.is_empty() || me.name.is_empty() || me.in_pit || self.now - self.last_traffic_check < 2.0 {
            return;
        }
        self.last_traffic_check = self.now;

        // (the car, the gap, the pace difference)
        let mut slower: Option<(&RaceCar, f32, f32)> = None;
        let mut faster: Option<(&RaceCar, f32, f32)> = None;
        for car in cars {
            if car.name == me.name || car.in_pit || same_class(car, my_class) || car.name.is_empty() {
                continue;
            }
            let ahead = map.delta(me.lap_distance, car.lap_distance) > 0.0;
            let Some(gap) = self.gap_to(Some(&car.name), ahead) else { continue };
            if gap <= 2.5 {
                self.traffic_near_at = self.now;
            }
            let Some(pace) = self.pace_delta(map, &car.name) else { continue };

            if ahead
                && pace >= TRAFFIC_PACE_DELTA
                && (TRAFFIC_AHEAD_MIN..=TRAFFIC_AHEAD_MAX).contains(&gap)
                && slower.is_none_or(|s| gap < s.1)
            {
                slower = Some((car, gap, pace));
            } else if !ahead && pace <= -TRAFFIC_PACE_DELTA && gap <= FASTER_BEHIND_MAX && faster.is_none_or(|f| gap < f.1)
            {
                faster = Some((car, gap, -pace));
            }
        }

        if let Some((car, gap, pace)) = slower {
            if self.said_ago(&format!("slower:{}", car.name)) >= 5 && self.said_ago("slower") >= 1 {
                self.said_lap.insert("slower".to_string(), self.laps_done);
                self.say(
                    coach,
                    format!("slower:{}", car.name),
                    message(4, "race-traffic").add(
                        "rc_traffic_slower",
                        vec![text(spoken_class(&car.car_class)), CoachArg::Seconds(gap), CoachArg::Seconds(pace)],
                    ),
                );
            }
        }
        if let Some((car, gap, pace)) = faster {
            if !self.faster_behind_by_spotter.as_ref().is_some_and(|f| f())
                && self.said_ago(&format!("faster:{}", car.name)) >= 5
                && self.said_ago("faster") >= 1
            {
                self.said_lap.insert("faster".to_string(), self.laps_done);
                self.say(
                    coach,
                    format!("faster:{}", car.name),
                    message(4, "race-traffic-behind").add(
                        "rc_traffic_faster",
                        vec![text(spoken_class(&car.car_class)), CoachArg::Seconds(gap), CoachArg::Seconds(pace)],
                    ),
                );
            }
        }
    }

    /// How much quicker than the other car you are per lap (negative: slower), from the sections you both drove
    /// recently, scaled to a whole lap. `None` until you both have at least half a lap of sections.
    fn pace_delta(&self, map: &TrackCornerMap, other: &str) -> Option<f32> {
        let (mut gain, mut covered) = (0.0f32, 0.0f32);
        for (turn, g) in self.compare(map, other) {
            let length = map.forward(map.turns[turn].segment_start, map.segment_end(turn));
            gain += g;
            covered += if length > 0.0 { length } else { map.track_length };
        }
        if covered >= map.track_length * 0.5 {
            Some(gain * map.track_length / covered)
        } else {
            None
        }
    }

    fn track(timer: &mut CarTimer, car: &RaceCar, map: &TrackCornerMap, now: f32) {
        let d = car.lap_distance;
        if car.in_pit || d < 0.0 || d > map.track_length {
            timer.last_distance = f32::NAN;
            return;
        }

        if !timer.last_distance.is_nan() {
            let moved = map.forward(timer.last_distance, d);
            // Standing still, backwards or a jump: not measured.
            if moved > 0.01 && moved < 200.0 {
                let n = map.turns.len();
                for i in 0..n {
                    let b = map.turns[i].segment_start;
                    let to_b = map.forward(timer.last_distance, b);
                    if to_b > moved || to_b <= 0.0 {
                        continue;
                    }

                    let t = timer.last_time + (now - timer.last_time) * (to_b / moved);
                    // The section that ends here is that of the previous corner.
                    let prev = (i + n - 1) % n;
                    if let Some(t_prev) = timer.crossed_at(prev) {
                        if t - t_prev > 0.5 && t - t_prev < 90.0 {
                            timer.add_segment_time(prev, t - t_prev);
                        }
                    }
                    timer.set_crossed(i, t);
                }
            }
        }
        timer.last_distance = d;
        timer.last_time = now;
    }

    /// The time gap to another car at the last section boundary we both passed: positive when it is ahead of you.
    fn gap_to(&self, other: Option<&str>, other_ahead: bool) -> Option<f32> {
        let them = self.timers.get(other?)?;
        let me = self.player_timer()?;

        let mut best: Option<f32> = None;
        let mut best_age = f32::MAX;
        for &(i, t_me) in &me.crossed {
            let Some(t_them) = them.crossed_at(i) else { continue };
            let gap = if other_ahead { t_me - t_them } else { t_them - t_me };
            if gap < 0.0 || gap > 30.0 {
                continue;
            }
            let age = self.now - f32::max(t_me, t_them);
            if age < best_age {
                best_age = age;
                best = Some(gap);
            }
        }
        best
    }

    pub fn set_player(&mut self, name: &str) {
        self.player_name = Some(name.to_string());
    }

    fn player_timer(&self) -> Option<&CarTimer> {
        self.timers.get(self.player_name.as_ref()?)
    }

    /// Where am I faster than it (positive), or it than me (negative)? Per corner (its index), the average of the last
    /// passes.
    fn compare(&self, map: &TrackCornerMap, other: &str) -> Vec<(usize, f32)> {
        let mut result = Vec::new();
        let Some(me) = self.player_timer() else { return result };
        let Some(them) = self.timers.get(other) else { return result };
        for (i, mine) in &me.segment_times {
            let Some(theirs) = them.segment(*i) else { continue };
            if mine.is_empty() || theirs.is_empty() {
                continue;
            }
            // measured on an earlier map (see update)
            if *i >= map.turns.len() {
                continue;
            }
            result.push((*i, average(theirs) - average(mine)));
        }
        result
    }

    /// The next corner where the brakes are used: that is where the passing happens.
    fn next_braking_zone(map: &TrackCornerMap, after: usize) -> Option<usize> {
        let mut t = map.next_index(after);
        for _ in 0..map.turns.len() {
            if map.turns[t].braked {
                return Some(t);
            }
            t = map.next_index(t);
        }
        None
    }

    /// "Best lap of your race so far" was said for the lap just completed: the engine's general "you're getting
    /// quicker" for the same lap would only say it again.
    pub fn best_lap_just_said(&self) -> bool {
        self.best_lap_just_said
    }

    /// After every lap: gaps, pace, and what Jack says about them. `laps_completed`: the game's own count, or -1 when
    /// the caller has none.
    pub fn on_lap_completed(&mut self, coach: &mut dyn RaceCoach, lap_time: f32, valid: bool, laps_completed: i32) {
        self.best_lap_just_said = false;
        // The race's own laps, from the game's count when the caller has it: "the first laps are done" and "three to
        // go" go by the race. Counting the calls missed the first lap (the app gives the coaches no first lap) and
        // every lap before Jack had a corner map: in the AC EVO race of 22 October "three to go" came with two to go,
        // and "the first laps are done" after the flag.
        if coach.mode() == CoachMode::Race {
            self.laps_done = if laps_completed > 0 { laps_completed } else { self.laps_done + 1 };
        }
        let Some(map) = Self::active_map(coach) else { return };

        if valid && lap_time > 0.0 {
            self.lap_times.push(lap_time);
            if self.laps_done >= 3
                && lap_time < self.race_best_lap - 0.05
                && self.race_best_lap < f32::MAX
                && self.said_ago("best") >= 3
            {
                self.say(
                    coach,
                    "best".to_string(),
                    message(3, "race-pace").add("rc_best_lap", vec![CoachArg::LapTimeValue(lap_time)]),
                );
                self.best_lap_just_said = true;
            }
            self.race_best_lap = f32::min(self.race_best_lap, lap_time);
        }

        if self.laps_done == 2 && !self.settled_said {
            self.settled_said = true;
            coach.enqueue(message(2, "race-settle").add("rc_settled", vec![]));
        }

        if let Some(total) = self.total_laps {
            if !self.final_laps_said && total - self.laps_done == 3 {
                self.final_laps_said = true;
                coach.enqueue(message(5, "race-final").add("rc_final_laps", vec![CoachArg::from(3)]));
            }
        }

        let ahead_name = self.ahead_name.clone();
        let behind_name = self.behind_name.clone();
        let ahead = self.gap_to(ahead_name.as_deref(), true);
        let behind = self.gap_to(behind_name.as_deref(), false);
        self.remember(ahead_name.as_deref(), ahead);
        self.remember(behind_name.as_deref(), behind);

        // ── Attacking ──
        if let (Some(name), Some(ga)) = (&ahead_name, ahead) {
            let rate = self.closing_rate(name);
            let gain_turn = highest(self.compare(&map, name).into_iter()).filter(|x| x.1 >= 0.05).map(|x| x.0);

            if ga <= 1.0 && self.said_ago(&format!("attack:{name}")) >= 3 {
                let pass = gain_turn.and_then(|turn| Self::next_braking_zone(&map, turn));
                let msg = message(5, "race-attack");
                let msg = match (gain_turn, pass) {
                    (Some(turn), Some(pass)) => msg.add(
                        "rc_attack",
                        vec![
                            text(spoken(name)),
                            TurnRef::short(&map.turns[turn], &map).into(),
                            TurnRef::short(&map.turns[pass], &map).into(),
                        ],
                    ),
                    _ => msg.add("rc_attack_patience", vec![text(spoken(name))]),
                };
                self.say(coach, format!("attack:{name}"), msg);
            } else if ga > 1.0 && ga < 4.0 && rate >= 0.15 && self.said_ago(&format!("closing:{name}")) >= 3 {
                let msg = message(4, "race-attack");
                let msg = match gain_turn {
                    Some(turn) => msg.add(
                        "rc_closing",
                        vec![
                            text(spoken(name)),
                            CoachArg::Seconds(ga),
                            CoachArg::Seconds(rate),
                            TurnRef::short(&map.turns[turn], &map).into(),
                        ],
                    ),
                    None => {
                        msg.add("rc_closing_plain", vec![text(spoken(name)), CoachArg::Seconds(ga), CoachArg::Seconds(rate)])
                    }
                };
                self.say(coach, format!("closing:{name}"), msg);
            }
        }

        // ── Defending ──
        if let (Some(name), Some(gb)) = (&behind_name, behind) {
            if gb <= 1.0 {
                self.under_pressure_from.insert(name.clone());
                if self.said_ago(&format!("defend:{name}")) >= 3 {
                    let theirs = lowest(self.compare(&map, name).into_iter()).filter(|x| x.1 <= -0.05).map(|x| x.0);
                    let defend = theirs.and_then(|turn| Self::next_braking_zone(&map, turn));
                    let msg = message(5, "race-defend");
                    let msg = match (theirs, defend) {
                        (Some(turn), Some(defend)) => msg.add(
                            "rc_defend",
                            vec![
                                text(spoken(name)),
                                CoachArg::Seconds(gb),
                                TurnRef::short(&map.turns[turn], &map).into(),
                                TurnRef::short(&map.turns[defend], &map).into(),
                            ],
                        ),
                        _ => msg.add("rc_defend_plain", vec![text(spoken(name)), CoachArg::Seconds(gb)]),
                    };
                    self.say(coach, format!("defend:{name}"), msg);
                }
            } else if gb >= 1.8 && self.under_pressure_from.contains(name) && self.pulling_away_said.insert(name.clone()) {
                coach.enqueue(message(3, "race-defend").add("rc_pulling_away", vec![text(spoken(name))]));
            }
        }

        // ── Consistent driving ──
        if self.lap_times.len() >= 4 && self.laps_done - self.consistent_said_lap >= 8 {
            let last = &self.lap_times[self.lap_times.len() - 4..];
            let max = last.iter().copied().fold(f32::NEG_INFINITY, f32::max);
            let min = last.iter().copied().fold(f32::INFINITY, f32::min);
            if max - min <= 0.3 {
                self.consistent_said_lap = self.laps_done;
                coach.enqueue(message(2, "race-pace").add("rc_consistent", vec![]));
            }
        }

        // ── Clean air: time for a technique tip ──
        let clear_ahead = ahead.is_none_or(|a| a > 2.5);
        let clear_behind = behind.is_none_or(|b| b > 2.5);
        let no_traffic = self.now - self.traffic_near_at > 20.0;
        if clear_ahead
            && clear_behind
            && no_traffic
            && self.laps_done >= 3
            && self.laps_done - self.clean_air_said_lap >= 5
            && !self.hold_tips.as_ref().is_some_and(|f| f())
        {
            let worst =
                coach.loss_ranking().into_iter().find(|(turn, loss)| *loss >= 0.15 && !coach.diagnose_turn(turn).is_empty());
            if let Some((turn, loss)) = worst {
                self.clean_air_said_lap = self.laps_done;
                let f = coach.diagnose_turn(&turn).remove(0);
                coach.enqueue(
                    message(2, "race-tip")
                        .add("rc_clean_air", vec![TurnRef::new(&turn, &map).into(), CoachArg::Seconds(loss)])
                        .add(f.key, f.args),
                );
            }
        }
    }

    /// The corner coach reports a pass with an incident (a spin, off the track): in the race Jack has a word about it.
    /// The C#'s handler of `CornerCoach.Incident`.
    pub fn on_incident(&mut self, coach: &mut dyn RaceCoach) {
        if Self::active_map(coach).is_none() || self.now - self.last_mistake < 150.0 {
            return;
        }
        self.last_mistake = self.now;
        coach.enqueue(message(6, "race-mistake").add("rc_mistake", vec![]));
    }

    fn remember(&mut self, name: Option<&str>, gap: Option<f32>) {
        let (Some(name), Some(g)) = (name, gap) else { return };
        let list = self.gap_history.entry(name.to_string()).or_default();
        list.push((self.laps_done, g));
        if list.len() > 4 {
            list.remove(0);
        }
    }

    /// How many seconds a lap you gain on it (positive = closer).
    fn closing_rate(&self, name: &str) -> f32 {
        let Some(list) = self.gap_history.get(name) else { return 0.0 };
        if list.len() < 2 {
            return 0.0;
        }
        let first = list[list.len().saturating_sub(3)];
        let last = list[list.len() - 1];
        let laps = last.0 - first.0;
        if laps <= 0 {
            0.0
        } else {
            (first.1 - last.1) / laps as f32
        }
    }

    fn said_ago(&self, key: &str) -> i32 {
        match self.said_lap.get(key) {
            Some(&lap) => self.laps_done - lap,
            None => i32::MAX,
        }
    }

    fn say(&mut self, coach: &mut dyn RaceCoach, key: String, message: CoachMessage) {
        self.said_lap.insert(key, self.laps_done);
        coach.enqueue(message);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The corner coach as the tactics see it: a map, a mode, and what was handed to it.
    struct FakeCoach {
        map: Option<Arc<TrackCornerMap>>,
        mode: CoachMode,
        said: Vec<CoachMessage>,
        losses: Vec<(TrackTurn, f32)>,
        findings: Vec<CoachPhrase>,
    }

    impl FakeCoach {
        fn race() -> Self {
            FakeCoach { map: Some(Arc::new(map())), mode: CoachMode::Race, said: Vec::new(), losses: Vec::new(), findings: Vec::new() }
        }

        fn keys(&self) -> Vec<String> {
            self.said.iter().flat_map(|m| m.phrases.iter().map(|p| p.key.clone())).collect()
        }

        fn phrase(&self, key: &str) -> Option<&CoachPhrase> {
            self.said.iter().flat_map(|m| m.phrases.iter()).find(|p| p.key == key)
        }

        fn count(&self, key: &str) -> usize {
            self.keys().iter().filter(|k| *k == key).count()
        }
    }

    impl RaceCoach for FakeCoach {
        fn map(&self) -> Option<Arc<TrackCornerMap>> {
            self.map.clone()
        }
        fn mode(&self) -> CoachMode {
            self.mode
        }
        fn enqueue(&mut self, message: CoachMessage) {
            self.said.push(message);
        }
        fn loss_ranking(&self) -> Vec<(TrackTurn, f32)> {
            self.losses.clone()
        }
        fn diagnose_turn(&self, _turn: &TrackTurn) -> Vec<CoachPhrase> {
            self.findings.clone()
        }
    }

    /// A 3 km lap with four corners; the third is taken flat (no braking zone).
    fn map() -> TrackCornerMap {
        let turn = |number: i32, segment_start: f32, braked: bool| TrackTurn {
            number,
            segment_start,
            start: segment_start + 100.0,
            apex: segment_start + 150.0,
            end: segment_start + 200.0,
            braked,
            ..Default::default()
        };
        TrackCornerMap {
            track_length: 3000.0,
            turns: vec![turn(1, 100.0, true), turn(2, 800.0, true), turn(3, 1500.0, false), turn(4, 2300.0, true)],
            ..Default::default()
        }
    }

    /// A field at steady speeds, as tools/loc-test drives it: 20 Hz on a float clock, the order by distance covered,
    /// a lap completed every 60 s. `speed(i, time)` is the car's speed.
    fn drive(
        tactics: &mut RaceTactics,
        coach: &mut FakeCoach,
        field: &[(&str, &str, f32)],
        speed: &dyn Fn(usize, f32) -> f32,
        seconds: f32,
    ) {
        let mut progress: Vec<f32> = field.iter().map(|f| f.2).collect();
        let mut laps_done = 0;
        let mut time = 0.0f32;
        for _ in 0..20_000 {
            if time >= seconds {
                break;
            }
            let mut order: Vec<usize> = (0..field.len()).collect();
            order.sort_by(|&a, &b| progress[b].partial_cmp(&progress[a]).unwrap());
            let cars: Vec<RaceCar> = field
                .iter()
                .enumerate()
                .map(|(i, f)| {
                    let position = order.iter().position(|&o| o == i).unwrap() as i32 + 1;
                    RaceCar::new(f.0, position, ((progress[i] % 3000.0) + 3000.0) % 3000.0, false, i == 0, f.1)
                })
                .collect();
            tactics.update(coach, time, cars[0].position, &cars, false);
            if (time / 60.0) as i32 > laps_done {
                laps_done += 1;
                tactics.on_lap_completed(coach, 60.0, true, -1);
            }
            for (i, p) in progress.iter_mut().enumerate() {
                *p += speed(i, time) * 0.05;
            }
            time += 0.05;
        }
    }

    fn seconds(arg: &CoachArg) -> f32 {
        match arg {
            CoachArg::Seconds(v) => *v,
            other => panic!("not seconds: {other:?}"),
        }
    }

    #[test]
    fn another_class_is_traffic_not_a_rival() {
        // tools/loc-test: you in a GT3 at 50 m/s (60 s laps). A GT4 1.2 km up the road at 45 m/s, an LMP2 1.2 km back
        // at 58 m/s, a GT3 rival far behind. You pass the GT4 and the LMP2 passes you; the overall order changes
        // twice, your class order never.
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        tactics.set_player("Me (profile)");
        let field = [("Me", "GT3", 0.0), ("Slow", "GT4", 1200.0), ("Fast", "LMP2", -1200.0), ("Rival", "GT3", -1500.0)];
        let speeds = [50.0, 45.0, 58.0, 50.0];
        drive(&mut tactics, &mut coach, &field, &|i, _| speeds[i], 360.0);

        let keys = coach.keys();
        assert_eq!(coach.count("rc_traffic_slower"), 1, "{keys:?}");
        let slower = coach.phrase("rc_traffic_slower").unwrap();
        assert_eq!(slower.args[0], CoachArg::Text("GT4".into()));
        assert!((2.0..=10.0).contains(&seconds(&slower.args[1])), "{slower:?}");
        assert!((seconds(&slower.args[2]) - 6.67).abs() < 0.5, "{slower:?}");

        assert_eq!(coach.count("rc_traffic_faster"), 1, "{keys:?}");
        let faster = coach.phrase("rc_traffic_faster").unwrap();
        assert_eq!(faster.args[0], CoachArg::Text("LMP2".into()));
        assert!((seconds(&faster.args[2]) - 8.28).abs() < 0.5, "{faster:?}");

        assert!(!keys.iter().any(|k| k == "rc_position_gained" || k == "rc_position_lost"), "{keys:?}");
        assert!(
            !keys.iter().any(|k| k.starts_with("rc_attack") || k.starts_with("rc_defend") || k.starts_with("rc_closing")),
            "{keys:?}"
        );
        // The laps themselves: calm after two, and four laps within 0.3 s
        assert_eq!((coach.count("rc_settled"), coach.count("rc_consistent")), (1, 1));
    }

    #[test]
    fn the_spotter_takes_the_faster_class_when_he_calls_them() {
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        tactics.faster_behind_by_spotter = Some(Box::new(|| true));
        let field = [("Me", "GT3", 0.0), ("Fast", "LMP2", -1200.0)];
        drive(&mut tactics, &mut coach, &field, &|i, _| [50.0, 58.0][i], 200.0);
        assert_eq!(coach.count("rc_traffic_faster"), 0, "{:?}", coach.keys());
    }

    #[test]
    fn five_places_in_five_minutes_and_the_plain_praise_at_most_every_90_s() {
        // tools/loc-test: from the back of the grid, five GT3 cars passed, one a minute.
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        tactics.set_player("Me");
        let field =
            [("Me", "GT3", 0.0), ("A", "GT3", 300.0), ("B", "GT3", 600.0), ("C", "GT3", 900.0), ("D", "GT3", 1200.0), ("E", "GT3", 1500.0)];
        drive(&mut tactics, &mut coach, &field, &|i, _| if i == 0 { 50.0 } else { 45.0 }, 330.0);
        // Passes at 60, 120, 180, 240 and 300 s, each held 3 s: praised at 63, 183 and 303 s.
        assert_eq!(coach.count("rc_position_gained"), 3, "{:?}", coach.keys());
        // As the C# has it: a place gained inside those 90 s falls through to the line for a place lost, with the car
        // now ahead (passes two and four: C and E are ahead then).
        let lost: Vec<&CoachPhrase> =
            coach.said.iter().flat_map(|m| m.phrases.iter()).filter(|p| p.key == "rc_position_lost").collect();
        assert_eq!(lost.len(), 2);
        assert_eq!((&lost[0].args[0], &lost[1].args[0]), (&CoachArg::Text("C".into()), &CoachArg::Text("E".into())));
        let position = coach.said.iter().find(|m| m.topic == "race-position").unwrap();
        assert_eq!((position.priority, position.delay), (4, 3.0));
    }

    fn two_cars(me: i32, other: i32) -> Vec<RaceCar> {
        vec![RaceCar::new("Me", me, 500.0, false, true, "GT3"), RaceCar::new("Sasithorn Phasuk", other, 520.0, false, false, "GT3")]
    }

    #[test]
    fn a_place_counts_once_held_and_is_praised_by_how_it_was_won() {
        for (why, key) in [
            (None, "rc_position_gained"),
            (Some("pit"), "rc_position_pit"),
            (Some("incident"), "rc_position_gift"),
            (Some("slow"), "rc_position_gift"),
            (Some("contact"), "rc_position_contact"),
            (Some("battle"), "rc_position_battle"),
            (Some("something else"), "rc_position_gained"),
        ] {
            let mut coach = FakeCoach::race();
            let mut tactics = RaceTactics::new();
            tactics.start_session(None);
            tactics.why_passed = Some(Box::new(move |passed: &[String]| {
                assert_eq!(passed, ["Sasithorn Phasuk".to_string()]);
                why.map(str::to_string)
            }));
            tactics.update(&mut coach, 0.0, 2, &two_cars(2, 1), false);
            tactics.update(&mut coach, 1.0, 1, &two_cars(1, 2), false);
            tactics.update(&mut coach, 3.9, 1, &two_cars(1, 2), false);
            assert!(coach.said.is_empty(), "not held for 3 s yet");
            tactics.update(&mut coach, 4.0, 1, &two_cars(1, 2), false);
            assert_eq!(coach.keys(), [key]);
            if key != "rc_position_gained" {
                // the surname only
                assert_eq!(coach.said[0].phrases[0].args, [CoachArg::Text("Phasuk".into())]);
            }
        }

        // Gained and given back within the three seconds: no move
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        tactics.update(&mut coach, 0.0, 2, &two_cars(2, 1), false);
        tactics.update(&mut coach, 1.0, 1, &two_cars(1, 2), false);
        tactics.update(&mut coach, 3.0, 2, &two_cars(2, 1), false);
        tactics.update(&mut coach, 8.0, 2, &two_cars(2, 1), false);
        assert!(coach.said.is_empty());

        // Under a yellow a place gained is not praised (it may have to go back); a place lost is said
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        tactics.update(&mut coach, 0.0, 2, &two_cars(2, 1), true);
        tactics.update(&mut coach, 1.0, 1, &two_cars(1, 2), false);
        tactics.update(&mut coach, 4.5, 1, &two_cars(1, 2), false);
        assert!(coach.said.is_empty());
        tactics.update(&mut coach, 30.0, 2, &two_cars(2, 1), false);
        tactics.update(&mut coach, 33.5, 2, &two_cars(2, 1), false);
        assert_eq!(coach.keys(), ["rc_position_lost"]);
        assert_eq!(coach.said[0].phrases[0].args, [CoachArg::Text("Phasuk".into())]);
    }

    #[test]
    fn the_start_the_first_laps_the_best_lap_and_the_last_three() {
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(Some(8));
        tactics.on_formation_lap(&mut coach);
        tactics.on_formation_lap(&mut coach);
        tactics.on_race_start(&mut coach);
        tactics.on_race_start(&mut coach);
        assert_eq!(coach.keys(), ["rc_formation", "rc_start"]);
        coach.said.clear();

        // The game's own lap count leads: the first call is lap 2 (the app gives the coaches no first lap)
        tactics.on_lap_completed(&mut coach, 92.0, true, 2);
        assert_eq!(coach.keys(), ["rc_settled"]);
        tactics.on_lap_completed(&mut coach, 91.5, true, 3);
        assert!(tactics.best_lap_just_said());
        assert_eq!(coach.said[1].phrases[0], CoachPhrase::new("rc_best_lap", vec![CoachArg::LapTimeValue(91.5)]));
        // quicker again a lap later: said at most every three laps; an invalid lap is no best
        tactics.on_lap_completed(&mut coach, 91.0, true, 4);
        assert!(!tactics.best_lap_just_said());
        tactics.on_lap_completed(&mut coach, 80.0, false, 5);
        assert_eq!(coach.keys(), ["rc_settled", "rc_best_lap", "rc_final_laps"]);
        assert_eq!(coach.phrase("rc_final_laps").unwrap().args, [CoachArg::Int(3)]);
        tactics.on_lap_completed(&mut coach, 90.5, true, 6);
        assert_eq!(coach.count("rc_best_lap"), 2);
        assert_eq!(coach.count("rc_final_laps"), 1);

        // Outside the race mode, or without a map: nothing, and the laps are not counted
        let mut practice = FakeCoach::race();
        practice.mode = CoachMode::Technique;
        let mut tactics = RaceTactics::new();
        tactics.start_session(Some(5));
        tactics.on_race_start(&mut practice);
        tactics.on_lap_completed(&mut practice, 90.0, true, 2);
        tactics.update(&mut practice, 0.0, 1, &two_cars(1, 2), false);
        tactics.on_incident(&mut practice);
        assert!(practice.said.is_empty());
    }

    #[test]
    fn a_mistake_gets_a_word_once_in_150_s() {
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        tactics.update(&mut coach, 10.0, 1, &two_cars(1, 2), false);
        tactics.on_incident(&mut coach);
        tactics.update(&mut coach, 100.0, 1, &two_cars(1, 2), false);
        tactics.on_incident(&mut coach);
        tactics.update(&mut coach, 161.0, 1, &two_cars(1, 2), false);
        tactics.on_incident(&mut coach);
        assert_eq!(coach.keys(), ["rc_mistake", "rc_mistake"]);
        assert_eq!((coach.said[0].priority, coach.said[0].topic.as_str()), (6, "race-mistake"));
    }

    /// Two GT3 cars 45 m (0.9 s) apart at 50 m/s. The car ahead loses 0.35 s every lap in one corner's section and
    /// gets it back in another: with the player behind in the section of turn 1 (100 to 800 m, back in turn 3's);
    /// with the player ahead in that of turn 2 (800 to 1500 m, back in turn 4's).
    fn duel(player_behind: bool, seconds: f32) -> FakeCoach {
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        let slow_in_one = move |d: f32| {
            let (slow, fast) = if player_behind {
                ((100.0..800.0).contains(&d), (1500.0..2300.0).contains(&d))
            } else {
                ((800.0..1500.0).contains(&d), !(100.0..2300.0).contains(&d))
            };
            if slow {
                48.78
            } else if fast {
                51.12
            } else {
                50.0
            }
        };
        let mut d = if player_behind { [0.0f32, 45.0] } else { [45.0f32, 0.0] };
        let mut laps_done = 0;
        let mut time = 0.0f32;
        for _ in 0..20_000 {
            if time >= seconds {
                break;
            }
            let lap = |x: f32| ((x % 3000.0) + 3000.0) % 3000.0;
            let cars = vec![
                RaceCar::new("Me", if player_behind { 2 } else { 1 }, lap(d[0]), false, true, "GT3"),
                RaceCar::new("Olav Hermans", if player_behind { 1 } else { 2 }, lap(d[1]), false, false, "GT3"),
            ];
            tactics.update(&mut coach, time, cars[0].position, &cars, false);
            if (d[0] / 3000.0) as i32 > laps_done {
                laps_done += 1;
                tactics.on_lap_completed(&mut coach, 60.0, true, -1);
            }
            let ahead = if player_behind { 1 } else { 0 };
            d[ahead] += slow_in_one(lap(d[ahead])) * 0.05f32;
            d[1 - ahead] += 50.0 * 0.05;
            time += 0.05;
        }
        coach
    }

    #[test]
    fn the_attack_comes_out_of_the_corner_before_the_one_where_you_are_quicker() {
        let coach = duel(true, 200.0);
        let attack = coach.said.iter().find(|m| m.phrases[0].key == "rc_attack").expect("an attack");
        assert_eq!((attack.priority, attack.topic.as_str(), attack.max_delay), (5, "race-attack", 5.0));
        let args = &attack.phrases[0].args;
        assert_eq!(args[0], CoachArg::Text("Hermans".into()));
        // quicker through turn 1: the move is into the next braking zone, turn 2
        match (&args[1], &args[2]) {
            (CoachArg::Turn(gain), CoachArg::Turn(pass)) => {
                assert_eq!((gain.turn.number, pass.turn.number), (1, 2));
                assert!(gain.short && pass.short);
            }
            other => panic!("{other:?}"),
        }
        assert!(!coach.keys().iter().any(|k| k.starts_with("rc_defend")), "{:?}", coach.keys());
    }

    #[test]
    fn the_defence_names_the_gap_and_where_the_car_behind_is_quicker() {
        let coach = duel(false, 200.0);
        let defend = coach.said.iter().find(|m| m.phrases[0].key == "rc_defend").expect("a defence");
        assert_eq!((defend.priority, defend.topic.as_str()), (5, "race-defend"));
        let args = &defend.phrases[0].args;
        assert_eq!(args[0], CoachArg::Text("Hermans".into()));
        assert!((0.0..=1.0).contains(&seconds(&args[1])), "{args:?}");
        // the car behind gains in turn 2's section; turn 3 is taken flat, so it will try into turn 4
        match (&args[2], &args[3]) {
            (CoachArg::Turn(theirs), CoachArg::Turn(defend)) => assert_eq!((theirs.turn.number, defend.turn.number), (2, 4)),
            other => panic!("{other:?}"),
        }
        assert!(!coach.keys().iter().any(|k| k.starts_with("rc_attack")), "{:?}", coach.keys());
    }

    #[test]
    fn clean_air_is_time_for_the_corner_that_costs_most() {
        let mut coach = FakeCoach::race();
        let lost = coach.map.as_ref().unwrap().turns[1].clone();
        coach.losses = vec![(coach.map.as_ref().unwrap().turns[0].clone(), 0.1), (lost.clone(), 0.3)];
        coach.findings = vec![
            CoachPhrase::new("cc_diag_brake_early", vec![CoachArg::Meters(12.0)]),
            CoachPhrase::new("cc_diag_slow_apex", vec![]),
        ];
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        tactics.update(&mut coach, 100.0, 1, &[RaceCar::new("Me", 1, 10.0, false, true, "GT3")], false);
        tactics.on_lap_completed(&mut coach, 90.0, true, 2);
        assert!(!coach.keys().iter().any(|k| k == "rc_clean_air"), "not before lap 3");
        tactics.on_lap_completed(&mut coach, 90.4, true, 3);
        let tip = coach.said.iter().find(|m| m.topic == "race-tip").expect("a tip");
        assert_eq!(tip.priority, 2);
        assert_eq!(tip.phrases[0].key, "rc_clean_air");
        match &tip.phrases[0].args[..] {
            [CoachArg::Turn(turn), CoachArg::Seconds(loss)] => {
                assert_eq!((turn.turn.number, turn.short, *loss), (lost.number, false, 0.3));
            }
            other => panic!("{other:?}"),
        }
        assert_eq!(tip.phrases[1], CoachPhrase::new("cc_diag_brake_early", vec![CoachArg::Meters(12.0)]));
        // once in five laps, and not while the player was asked to calm down
        tactics.on_lap_completed(&mut coach, 90.2, true, 7);
        assert_eq!(coach.count("rc_clean_air"), 1);
        tactics.hold_tips = Some(Box::new(|| true));
        tactics.on_lap_completed(&mut coach, 90.2, true, 8);
        assert_eq!(coach.count("rc_clean_air"), 1);
        tactics.hold_tips = None;
        tactics.on_lap_completed(&mut coach, 90.2, true, 9);
        assert_eq!(coach.count("rc_clean_air"), 2);
    }

    #[test]
    fn a_new_map_starts_the_section_times_over() {
        let mut coach = FakeCoach::race();
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        let car = |d: f32| vec![RaceCar::new("Me", 1, d, false, true, "GT3")];
        tactics.update(&mut coach, 0.0, 1, &car(90.0), false);
        tactics.update(&mut coach, 1.0, 1, &car(110.0), false);
        assert_eq!(tactics.timers["Me"].crossed, vec![(0, 0.5)]);
        // the same map again: kept; another one (even with the same corners): started over
        tactics.update(&mut coach, 2.0, 1, &car(130.0), false);
        assert_eq!(tactics.timers["Me"].crossed.len(), 1);
        coach.map = Some(Arc::new(map()));
        tactics.update(&mut coach, 3.0, 1, &car(150.0), false);
        assert!(tactics.timers["Me"].crossed.is_empty());
        // a jump, the pits or a place off the lap: not measured
        tactics.update(&mut coach, 4.0, 1, &car(790.0), false);
        tactics.update(&mut coach, 5.0, 1, &car(1600.0), false);
        assert!(tactics.timers["Me"].crossed.is_empty());
        tactics.update(&mut coach, 6.0, 1, &car(-1.0), false);
        assert!(tactics.timers["Me"].last_distance.is_nan());
    }
}
