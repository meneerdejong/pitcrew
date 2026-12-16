//! Port of `ParticipantTracker.cs`: the whole field for Fred. Places, gaps, pace, pit stops, incidents, retirements
//! and the finish, of everyone.
//!
//! The player is one of the drivers here. Who the player is comes from the telemetry (`player_name`).
//!
//! Gaps are measured the way timing does it: a measure point every 100 metres, and the gap is the difference in
//! crossing time at the same point. Distance divided by speed gave nonsense in braking zones, and "0.0 s" side by
//! side.
//!
//! Overtakes, fights and pit stops only count in the race: in practice and qualifying the place is the order on the
//! timesheet, and who drives a quicker lap "passes" nobody.
//!
//! The player's own overtakes the tracker does not report: `RaceCommentary` sees those in the player's own place,
//! also in games without a list of participants.
//!
//! # How it differs in shape from the C#
//!
//! The C# raises its events while it updates, and the handlers read the tracker right then. Here
//! [`ParticipantTracker::update`] takes the listener ([`TrackerEvents`]) and calls it at the same points, with the
//! tracker readable (through `&self`, so through an `Rc` too) for as long as the call lasts. The clock gives seconds
//! and is read once per call of the tracker; the C# reads `DateTime.Now` at every use (the same moment in a
//! simulation, microseconds apart live).

use std::cell::{RefCell, RefMut};
use std::collections::{HashMap, HashSet, VecDeque};
use std::rc::Rc;

use pitcrew_core::models::{ParticipantData, PitMode, RaceState, SessionState, TelemetryData};

use super::clock::{self, Clock, Ticks, NEVER};
use super::name_map::NameMap;

pub use crate::commentary::{
    BattleEvent, Driver, DriverEvent, FastestLapEvent, FinishEvent, IncidentEvent, OvertakeEvent,
};

/// Who hears the tracker's events (the C# `event EventHandler<...>` members), at the moment they happen inside
/// [`ParticipantTracker::update`].
pub trait TrackerEvents {
    fn on_overtake(&mut self, _e: &OvertakeEvent) {}
    fn on_battle(&mut self, _e: &BattleEvent) {}
    fn on_fastest_lap(&mut self, _e: &FastestLapEvent) {}
    fn on_driver_retired(&mut self, _e: &DriverEvent) {}
    fn on_driver_pitting(&mut self, _e: &DriverEvent) {}
    fn on_driver_left_pits(&mut self, _e: &DriverEvent) {}
    fn on_incident(&mut self, _e: &IncidentEvent) {}
    fn on_driver_finished(&mut self, _e: &FinishEvent) {}
    /// The leader is over the line: the number of the lap he just finished.
    fn on_leader_lap(&mut self, _lap: i32) {}
}

/// Nobody listens.
pub struct NoEvents;

impl TrackerEvents for NoEvents {}

#[derive(Debug, Clone)]
struct TrackedDriver {
    name: String,
    vehicle_id: String,
    position: i32,
    previous_position: i32,
    /// The class, and the place that counts: in the class in a multiclass race, overall otherwise.
    class: String,
    rank: i32,
    previous_rank: i32,
    racing_rank: i32,
    grid: i32,
    lap_distance: f32,
    speed: f32,
    laps_completed: i32,
    best_lap: f32,
    laps: Vec<f32>,
    pitted_this_lap: bool,
    in_pit: bool,
    was_in_pit: bool,
    pit_stops: i32,
    active: bool,
    state: RaceState,
    last_seen: Ticks,
    retired: bool,
    finished: bool,
    return_baseline: bool,
    laps_led: i32,

    // Timing: crossing times per measure point (seconds since the start of the session).
    cross: Vec<f32>,
    prev_cross: Vec<f32>,
    point_speed: Vec<f32>,
    /// The speed on this stretch a lap earlier.
    ref_speed: f32,
    last_dist: f32,
    last_time: f32,

    // The fight with the car ahead.
    battle_with: String,
    battle_since: Ticks,
    battle_since_lap: i32,
    battle_reported: Ticks,

    last_incident: Ticks,
    /// What the last incident was ("spin", "contact", ...) and with whom (contact, crash).
    last_incident_kind: String,
    last_incident_with: String,
    /// Last time he was near the player at well under the player's speed, and how fast he was then.
    slow_near_player_at: Ticks,
    slow_near_player_since: Ticks,
    slow_near_player_speed: f32,
    /// Since when he has been well below his own speed over this stretch a lap ago (never: not slow).
    slow_since: Ticks,
    /// Speed against a lap ago at the last check: a sudden drop is from about normal to far below in one check.
    last_ratio: f32,
    last_speed: f32,
    /// When the speed suddenly fell away (never: not now), and whether that has been reported.
    sudden_at: Ticks,
    sudden_said: bool,
    left_pits: Ticks,
    /// The last place while he was still driving.
    racing_position: i32,
    class_finished: bool,
}

impl Default for TrackedDriver {
    fn default() -> Self {
        TrackedDriver {
            name: String::new(),
            vehicle_id: String::new(),
            position: 0,
            previous_position: 0,
            class: String::new(),
            rank: 0,
            previous_rank: 0,
            racing_rank: 0,
            grid: 0,
            lap_distance: 0.0,
            speed: 0.0,
            laps_completed: 0,
            best_lap: 0.0,
            laps: Vec::new(),
            pitted_this_lap: false,
            in_pit: false,
            was_in_pit: false,
            pit_stops: 0,
            active: false,
            state: RaceState::default(),
            last_seen: NEVER,
            retired: false,
            finished: false,
            return_baseline: false,
            laps_led: 0,
            cross: Vec::new(),
            prev_cross: Vec::new(),
            point_speed: Vec::new(),
            ref_speed: 0.0,
            last_dist: f32::NAN,
            last_time: 0.0,
            battle_with: String::new(),
            battle_since: NEVER,
            battle_since_lap: 0,
            battle_reported: NEVER,
            last_incident: NEVER,
            last_incident_kind: String::new(),
            last_incident_with: String::new(),
            slow_near_player_at: NEVER,
            slow_near_player_since: NEVER,
            slow_near_player_speed: 0.0,
            slow_since: NEVER,
            last_ratio: 1.0,
            last_speed: 0.0,
            sudden_at: NEVER,
            sudden_said: false,
            left_pits: NEVER,
            racing_position: 0,
            class_finished: false,
        }
    }
}

#[derive(Debug, Clone)]
struct PendingSwap {
    /// Which one this is (the C# removes a swap by reference).
    id: u64,
    overtaker: String,
    passed: String,
    since: Ticks,
    lap_distance: f32,
}

const MAX_NAME_ALIASES: usize = 512;
const FIELD_SPEEDS: usize = 3;
/// After the green this long (s) the field is spread enough to tell a car in trouble from a slow getaway.
const START_SETTLE: f64 = 15.0;
const POINT_SPACING: f32 = 100.0;
/// Seconds.
const BATTLE_GAP: f32 = 0.8;
/// This long close together before it is a fight.
const BATTLE_CONFIRM: f64 = 8.0;
/// The same fight is not reported more often.
const BATTLE_REPEAT: f64 = 120.0;
/// An overtake has to stand for a moment.
const SWAP_CONFIRM: f64 = 2.0;
const INCIDENT_PER_DRIVER: f64 = 30.0;
/// Seconds (almost) standing still before it is a spin.
const INCIDENT_STOPPED_FOR: f64 = 1.5;
/// Seconds well below the speed of a lap ago before it is "slowing". Measured on the player's own stops: the
/// pit-mode flag rises only at the pit entry line, after about six seconds of braking down to 50-60 km/h, and until
/// then the car looks like one in trouble.
const INCIDENT_SLOWING_FOR: f64 = 7.0;
/// A sudden drop: from at least `SUDDEN_FROM` of the speed a lap ago to below `SUDDEN_TO` of it from one check to
/// the next (about a second).
const SUDDEN_FROM: f32 = 0.7;
const SUDDEN_TO: f32 = 0.4;
/// Another car this close when the speed falls away: contact.
const CONTACT_METERS: f32 = 12.0;
/// Cars falling away this close together within `CRASH_SECONDS`: one crash.
const CRASH_METERS: f32 = 250.0;
const CRASH_SECONDS: f64 = 6.0;
/// Back above the speed this soon: a moment, caught.
const MOMENT_AFTER: f64 = 2.0;
/// Metres before the pit entry: cars brake for the lane there.
const PIT_ENTRY_ZONE: f32 = 400.0;
const RETIRE_AFTER_GONE: f64 = 5.0;
const NEAR_PLAYER_METERS: f32 = 150.0;
/// Under this share of the player's speed there: not racing him.
const SLOW_VS_PLAYER: f32 = 0.5;
/// That long: a spin or a crippled car, not one slow corner.
const SLOW_VS_PLAYER_FOR: f64 = 1.5;
/// How long before a pass a spin, contact or sudden loss of speed still explains it (s).
const GIFT_SECONDS: f64 = 15.0;

struct State {
    /// Every driver ever seen this session; the dictionaries below point into it.
    cars: Vec<TrackedDriver>,
    drivers: NameMap<usize>,
    vehicles: HashMap<String, usize>,
    name_aliases: HashMap<String, String>,
    alias_order: VecDeque<String>,
    swaps: Vec<PendingSwap>,
    next_swap: u64,
    session_fastest_lap: f32,
    session_fastest_driver: String,
    last_events: Ticks,
    session_start: Ticks,
    track_length: f32,
    points: usize,
    spacing: f32,

    // The opening lap has no lap before it to measure a car against: then the field is the measure, the three latest
    // speeds of any car at each point since the green flag.
    green_at: Ticks,
    field_speed: Vec<f32>,
    player_name: String,
    is_race: bool,
    grid_seen: bool,
    winner_line: f32,
    passes: i32,
    /// Where the cars turn into the pit lane, as seen when one of them did (NaN: not seen yet).
    pit_entry_distance: f32,
    infer_retirement_when_missing: bool,
    field: Option<Rc<[Driver]>>,
    multiclass: bool,
    /// Fastest lap per class in a multiclass race.
    class_fastest: HashMap<String, (f32, String)>,
    /// The player's speed per 10 m of the lap: this lap, and the lap before (the reference).
    my_speed_at: Vec<f32>,
    my_speed_last_lap: Vec<f32>,
    my_speed_lap: i32,
    quiet: bool,
}

fn total_seconds(now: Ticks, since: Ticks) -> f64 {
    clock::seconds(now - since)
}

fn forward(track_length: f32, from: f32, to: f32) -> f32 {
    let d = (to - from) % track_length;
    if d < 0.0 {
        d + track_length
    } else {
        d
    }
}

/// The pace: the average of the last two real laps. A lap with a spin or a moment in it is no pace.
fn pace(d: &TrackedDriver) -> Option<f32> {
    if d.laps.len() < 2 {
        return None;
    }
    let best = d.laps.iter().copied().fold(f32::INFINITY, f32::min);
    let real: Vec<f32> = d
        .laps
        .iter()
        .copied()
        .filter(|l| *l <= best * 1.03)
        .collect();
    (real.len() >= 2).then(|| (real[real.len() - 1] + real[real.len() - 2]) / 2.0)
}

/// How much quicker a lap `a` is than `b` (positive: `a` is quicker).
fn pace_delta(a: &TrackedDriver, b: &TrackedDriver) -> Option<f32> {
    match (pace(a), pace(b)) {
        (Some(pa), Some(pb)) => Some(pb - pa),
        _ => None,
    }
}

fn racing(d: &TrackedDriver) -> bool {
    d.active && !d.retired && !d.finished && !d.in_pit && !d.was_in_pit && d.position > 0
}

/// The order `OrderBy(d => d.Class)` gives class names in the C# (the current culture's comparison), as far as class
/// names go: letters and digits without regard to case first (other characters before digits, digits before
/// letters), then lower case before upper case. Not the whole Unicode collation.
fn class_order(a: &str, b: &str) -> std::cmp::Ordering {
    fn key(c: char) -> (u8, char) {
        let group = if c.is_alphabetic() {
            2
        } else if c.is_numeric() {
            1
        } else {
            0
        };
        (group, c.to_lowercase().next().unwrap_or(c))
    }
    a.chars()
        .map(key)
        .cmp(b.chars().map(key))
        .then_with(|| {
            // lower case sorts before upper case
            a.chars()
                .map(char::is_uppercase)
                .cmp(b.chars().map(char::is_uppercase))
        })
}

impl State {
    fn new() -> State {
        State {
            cars: Vec::new(),
            drivers: NameMap::default(),
            vehicles: HashMap::new(),
            name_aliases: HashMap::new(),
            alias_order: VecDeque::new(),
            swaps: Vec::new(),
            next_swap: 0,
            session_fastest_lap: 0.0,
            session_fastest_driver: String::new(),
            last_events: NEVER,
            session_start: NEVER,
            track_length: 0.0,
            points: 0,
            spacing: 0.0,
            green_at: NEVER,
            field_speed: Vec::new(),
            player_name: String::new(),
            is_race: false,
            grid_seen: false,
            winner_line: -1.0,
            passes: 0,
            pit_entry_distance: f32::NAN,
            infer_retirement_when_missing: true,
            field: None,
            multiclass: false,
            class_fastest: HashMap::new(),
            my_speed_at: Vec::new(),
            my_speed_last_lap: Vec::new(),
            my_speed_lap: -1,
            quiet: false,
        }
    }

    fn start_session(&mut self, track_length: f32, is_race: bool, now: Ticks) {
        self.cars.clear();
        self.drivers.clear();
        self.vehicles.clear();
        self.name_aliases.clear();
        self.alias_order.clear();
        self.swaps.clear();
        self.session_fastest_lap = 0.0;
        self.session_fastest_driver.clear();
        self.last_events = NEVER;
        self.session_start = now;
        self.green_at = NEVER;
        self.field_speed.iter_mut().for_each(|v| *v = 0.0);
        self.player_name.clear();
        self.is_race = is_race;
        self.grid_seen = false;
        self.winner_line = -1.0;
        self.passes = 0;
        self.field = None;
        self.multiclass = false;
        self.class_fastest.clear();
        self.my_speed_at = Vec::new();
        self.my_speed_last_lap = Vec::new();
        self.my_speed_lap = -1;
        self.set_track_length(track_length);
    }

    fn set_track_length(&mut self, length: f32) {
        if length < 100.0 || (length - self.track_length).abs() < 1.0 && self.points > 0 {
            return;
        }
        self.track_length = length;
        self.points = ((length / POINT_SPACING) as i32).max(1) as usize;
        self.spacing = length / self.points as f32;
        self.field_speed = vec![0.0; self.points * FIELD_SPEEDS];
        for di in self.drivers.values() {
            self.reset_timing(di);
        }
    }

    fn reset_timing(&mut self, di: usize) {
        let points = self.points;
        let d = &mut self.cars[di];
        d.cross = vec![-1.0; points];
        d.prev_cross = vec![-1.0; points];
        d.point_speed = vec![0.0; points];
        d.ref_speed = 0.0;
        d.last_dist = f32::NAN;
    }

    fn seconds(&self, now: Ticks) -> f32 {
        total_seconds(now, self.session_start) as f32
    }

    fn find(&self, name: &str) -> Option<usize> {
        self.drivers.get(name).or_else(|| {
            self.name_aliases
                .get(name)
                .and_then(|id| self.vehicles.get(id).copied())
        })
    }

    fn snapshot(&self, d: &TrackedDriver) -> Driver {
        Driver {
            name: d.name.clone(),
            position: d.position,
            grid: d.grid,
            laps_completed: d.laps_completed,
            best_lap: d.best_lap,
            pace: pace(d),
            in_pit: d.in_pit,
            pit_stops: d.pit_stops,
            laps_led: d.laps_led,
            is_player: d.name == self.player_name,
            finished: d.finished,
            class: d.class.clone(),
            class_position: d.rank,
            vehicle_id: d.vehicle_id.clone(),
        }
    }

    fn identify_player(&mut self, t: &TelemetryData, now: Ticks) {
        if !t.player_name.is_empty() {
            if let Some(player) = t
                .participants
                .iter()
                .find(|p| p.is_active && p.name == t.player_name)
            {
                let di = self.get_or_add(player, now);
                self.player_name = self.cars[di].name.clone();
                return;
            }
        }
        let by_position = t
            .participants
            .iter()
            .find(|p| p.is_active && p.race_position == t.position);
        if let Some(p) = by_position {
            if !p.name.is_empty() {
                let di = self.get_or_add(p, now);
                self.player_name = self.cars[di].name.clone();
            }
        }
    }

    fn get_or_add(&mut self, p: &ParticipantData, now: Ticks) -> usize {
        let id = p.vehicle_id.as_str();
        if !id.is_empty() {
            if let Some(&vehicle) = self.vehicles.get(id) {
                self.rename(vehicle, &p.name);
                self.prepare_return(vehicle, p, now);
                return vehicle;
            }
        }
        if let Some(di) = self.drivers.get(&p.name) {
            let known = &self.cars[di].vehicle_id;
            if id.is_empty() || known.is_empty() || id == known {
                if !id.is_empty() {
                    self.cars[di].vehicle_id = id.to_string();
                    self.vehicles.insert(id.to_string(), di);
                }
                self.prepare_return(di, p, now);
                return di;
            }
        }
        let watching = !self.infer_retirement_when_missing;
        let in_pit = watching && p.pit_mode != PitMode::None;
        let d = TrackedDriver {
            name: self.unique_name(&p.name, id, None),
            vehicle_id: id.to_string(),
            position: p.race_position,
            previous_position: p.race_position,
            class: p.car_class.clone(),
            laps_completed: p.laps_completed,
            active: true,
            last_seen: now,
            return_baseline: watching,
            in_pit,
            was_in_pit: in_pit,
            pitted_this_lap: watching,
            ..TrackedDriver::default()
        };
        let di = self.cars.len();
        let name = d.name.clone();
        self.cars.push(d);
        self.reset_timing(di);
        self.drivers.set(&name, di);
        if !id.is_empty() {
            self.vehicles.insert(id.to_string(), di);
        }
        di
    }

    fn prepare_return(&mut self, di: usize, p: &ParticipantData, now: Ticks) {
        if self.infer_retirement_when_missing || self.cars[di].active {
            return;
        }
        // The omitted interval has no observed action. Establish current position/lap/pit state without inventing a
        // pass, a completed lap or a pit entry/exit between the last visible row and its return.
        let d = &mut self.cars[di];
        d.active = true;
        d.return_baseline = true;
        d.position = p.race_position;
        d.previous_position = p.race_position;
        d.rank = 0;
        d.previous_rank = 0;
        d.laps_completed = p.laps_completed;
        d.in_pit = p.pit_mode != PitMode::None;
        d.was_in_pit = d.in_pit;
        d.pitted_this_lap = true;
        d.last_seen = now;
        self.reset_timing(di);
        self.field = None;
    }

    fn unique_name(&self, name: &str, id: &str, owner: Option<usize>) -> String {
        let taken = |n: &str| match self.drivers.get(n) {
            Some(existing) => Some(existing) != owner,
            None => false,
        };
        if !taken(name) {
            return name.to_string();
        }
        let qualified = format!("{name} [{id}]");
        if !taken(&qualified) {
            return qualified;
        }
        // Distinct native IDs normally make this impossible; keep an ambiguous source from merging two entries.
        let mut suffix = 2;
        while self.drivers.contains(&format!("{qualified} {suffix}")) {
            suffix += 1;
        }
        format!("{qualified} {suffix}")
    }

    fn rename(&mut self, di: usize, raw_name: &str) {
        let name = self.unique_name(raw_name, &self.cars[di].vehicle_id, Some(di));
        if name == self.cars[di].name {
            return;
        }
        let previous = std::mem::replace(&mut self.cars[di].name, name.clone());
        self.drivers.remove(&previous);
        self.drivers.set(&name, di);
        if !self.name_aliases.contains_key(&previous) {
            self.alias_order.push_back(previous.clone());
        }
        self.name_aliases
            .insert(previous.clone(), self.cars[di].vehicle_id.clone());
        while self.alias_order.len() > MAX_NAME_ALIASES {
            if let Some(oldest) = self.alias_order.pop_front() {
                self.name_aliases.remove(&oldest);
            }
        }
        if self.player_name == previous {
            self.player_name = name.clone();
        }
        for other in self.drivers.values() {
            let other = &mut self.cars[other];
            if other.battle_with == previous {
                other.battle_with = name.clone();
            }
            if other.last_incident_with == previous {
                other.last_incident_with = name.clone();
            }
        }
        for swap in &mut self.swaps {
            if swap.overtaker == previous {
                swap.overtaker = name.clone();
            }
            if swap.passed == previous {
                swap.passed = name.clone();
            }
        }
        self.field = None;
    }

    /// Crossings of the measure points between the place before and now.
    fn time(&mut self, di: usize, dist: f32, speed: f32, in_pit: bool, now: f32) {
        let track_length = self.track_length;
        let points = self.points;
        let spacing = self.spacing;
        let field = self.green_at != NEVER && self.field_speed.len() == points * FIELD_SPEEDS;
        let State {
            cars, field_speed, ..
        } = self;
        let d = &mut cars[di];
        if in_pit || dist < 0.0 || dist > track_length {
            d.last_dist = f32::NAN;
            return;
        }
        if !d.last_dist.is_nan() {
            let moved = forward(track_length, d.last_dist, dist);
            // Standing still, backwards or a jump: no measurement.
            if moved > 0.01 && moved < 400.0 {
                let mut k = (((d.last_dist / spacing) as i32 + 1) % points as i32) as usize;
                for _ in 0..points {
                    let to_point = forward(track_length, d.last_dist, k as f32 * spacing);
                    if to_point <= 0.0 || to_point > moved {
                        break;
                    }
                    let at = d.last_time + (now - d.last_time) * (to_point / moved);
                    d.prev_cross[k] = d.cross[k];
                    d.cross[k] = at;
                    d.ref_speed = d.point_speed[k];
                    d.point_speed[k] = speed;
                    if field {
                        // the oldest of the three goes
                        let at0 = k * FIELD_SPEEDS;
                        field_speed[at0 + 2] = field_speed[at0 + 1];
                        field_speed[at0 + 1] = field_speed[at0];
                        field_speed[at0] = speed;
                    }
                    k = (k + 1) % points;
                }
            }
        }
        // A field that arrives a few times a second and is copied into every frame in between (ACC's broadcasting)
        // shows a car standing still for four frames and then jumping. The measurement stands until the car has
        // moved (or really stands still: half a second).
        if d.last_dist.is_nan()
            || forward(track_length, d.last_dist, dist) > 0.01
            || now - d.last_time > 0.5
        {
            d.last_dist = dist;
            d.last_time = now;
        }
    }

    fn forward(&self, from: f32, to: f32) -> f32 {
        forward(self.track_length, from, to)
    }

    fn apart(&self, a: f32, b: f32) -> f32 {
        self.forward(a, b).min(self.forward(b, a))
    }

    fn gap(&self, ahead: usize, behind: usize, now: Ticks) -> Option<f32> {
        let (ahead, behind) = (&self.cars[ahead], &self.cars[behind]);
        if self.points == 0 || behind.last_dist.is_nan() {
            return None;
        }
        let k = ((behind.last_dist / self.spacing) as i32 % self.points as i32) as usize;
        let tb = behind.cross[k];
        if tb < 0.0 || self.seconds(now) - tb > 30.0 {
            return None;
        }
        let ta = if ahead.cross[k] <= tb {
            ahead.cross[k]
        } else {
            ahead.prev_cross[k]
        };
        if ta < 0.0 {
            return None;
        }
        let gap = tb - ta;
        (0.0..120.0).contains(&gap).then_some(gap)
    }

    /// The place that counts for every car, from this tick's order: in a multiclass race the place within the class,
    /// otherwise the overall place. Also whether there is more than one class.
    fn update_ranks(&mut self, t: &TelemetryData, now: Ticks) {
        let active: Vec<&ParticipantData> = t
            .participants
            .iter()
            .filter(|p| p.is_active && !p.name.is_empty() && p.race_position > 0)
            .collect();
        let mut classes: Vec<&str> = Vec::new();
        for p in &active {
            if !p.car_class.is_empty() && !classes.contains(&p.car_class.as_str()) {
                classes.push(&p.car_class);
            }
        }
        self.multiclass = classes.len() >= 2;
        for p in &active {
            let di = self.get_or_add(p, now);
            let rank = if self.multiclass {
                1 + active
                    .iter()
                    .filter(|o| o.race_position < p.race_position && o.car_class == p.car_class)
                    .count() as i32
            } else {
                p.race_position
            };
            let d = &mut self.cars[di];
            if !p.car_class.is_empty() {
                d.class = p.car_class.clone();
            }
            d.previous_rank = d.rank;
            d.rank = rank;
            if d.previous_rank == 0 || d.return_baseline {
                d.previous_rank = d.rank;
            }
            if p.race_state == RaceState::Racing {
                d.racing_rank = d.rank;
            }
        }
    }

    fn same_class(&self, a: usize, b: usize) -> bool {
        !self.multiclass || self.cars[a].class == self.cars[b].class
    }

    /// The cars close to the player that go far slower than he does, right now: a car spinning or crawling in front
    /// is passed at twice its speed, a car fighting for the place is not.
    fn note_slow_near_player(&mut self, now: Ticks) {
        if !self.is_race || self.track_length < 100.0 {
            return;
        }
        let Some(me) = self.drivers.get(&self.player_name) else {
            return;
        };
        if self.cars[me].in_pit {
            return;
        }
        let bins = (self.track_length / 10.0) as i32 as usize + 1;
        if self.my_speed_at.len() != bins {
            self.my_speed_at = vec![0.0; bins];
            self.my_speed_last_lap = Vec::new();
        }
        let (my_laps, my_distance, my_speed) = {
            let me = &self.cars[me];
            (me.laps_completed, me.lap_distance, me.speed)
        };
        if my_laps != self.my_speed_lap {
            // A new lap: the one just driven becomes the reference (the first, from the grid, is not one).
            self.my_speed_last_lap = if self.my_speed_lap >= 1 {
                self.my_speed_at.clone()
            } else {
                Vec::new()
            };
            self.my_speed_lap = my_laps;
        }
        if my_distance >= 0.0 && my_distance <= self.track_length {
            self.my_speed_at[(my_distance / 10.0) as i32 as usize] = my_speed;
        }
        if self.my_speed_last_lap.len() != bins {
            return;
        }

        for di in self.drivers.values() {
            let d = &self.cars[di];
            if di == me
                || !d.active
                || d.in_pit
                || d.retired
                || d.finished
                || d.lap_distance < 0.0
                || d.lap_distance > self.track_length
            {
                continue;
            }
            let gap = self.apart(my_distance, d.lap_distance);
            if gap > NEAR_PLAYER_METERS {
                continue;
            }
            // The player's own speed at that spot on his last full lap: a car braking for a corner the player brakes
            // for too is not slow.
            let i = (d.lap_distance / 10.0) as i32 as usize;
            let r = &self.my_speed_last_lap;
            let mine = r[i].max(r[i.saturating_sub(1)].max(r[(bins - 1).min(i + 1)]));
            // And slow next to the player now: when the player crawls too (a yellow, a queue) it says nothing.
            let speed = d.speed;
            let d = &mut self.cars[di];
            if mine < 12.0 || speed >= mine * SLOW_VS_PLAYER || speed >= my_speed * 0.6 {
                d.slow_near_player_since = NEVER;
                continue;
            }
            if d.slow_near_player_since == NEVER {
                d.slow_near_player_since = now;
            }
            if total_seconds(now, d.slow_near_player_since) < SLOW_VS_PLAYER_FOR {
                continue;
            }
            d.slow_near_player_at = now;
            d.slow_near_player_speed = d.speed;
        }
    }

    fn why_lost_place(&self, name: &str, now: Ticks) -> Option<&'static str> {
        if name.is_empty() {
            return None;
        }
        let d = &self.cars[self.drivers.get(name)?];
        if d.in_pit || d.was_in_pit || total_seconds(now, d.left_pits) < 20.0 {
            return Some("pit");
        }
        if total_seconds(now, d.last_incident) < GIFT_SECONDS {
            return Some(
                if d.last_incident_kind == "contact" && d.last_incident_with == self.player_name {
                    "contact"
                } else {
                    "incident"
                },
            );
        }
        if d.sudden_at != NEVER && total_seconds(now, d.sudden_at) < GIFT_SECONDS {
            return Some("incident");
        }
        if d.slow_near_player_at != NEVER
            && total_seconds(now, d.slow_near_player_at) < GIFT_SECONDS
        {
            return Some(if d.slow_near_player_speed < 8.0 {
                "incident"
            } else {
                "slow"
            });
        }
        if d.slow_since != NEVER || d.last_ratio < 0.6 {
            return Some("slow");
        }
        if let Some(me) = self.drivers.get(&self.player_name) {
            let me = &self.cars[me];
            if me.battle_with == name && total_seconds(now, me.battle_since) >= BATTLE_CONFIRM {
                return Some("battle");
            }
        }
        None
    }

    /// His speed a lap ago over the stretch ahead: the lowest of the next three measure points (0: not measured
    /// yet).
    fn reference_speed(&self, d: &TrackedDriver) -> f32 {
        let points = self.points;
        if points == 0
            || self.spacing <= 0.0
            || d.last_dist.is_nan()
            || d.point_speed.len() != points
        {
            return 0.0;
        }
        let k = ((d.last_dist / self.spacing) as i32 % points as i32) as usize;
        // On the opening lap the car's own speeds ahead are from the grid or the formation lap: the field's instead
        if self.is_race && d.laps_completed < 1 {
            if self.field_speed.len() != points * FIELD_SPEEDS {
                return 0.0;
            }
            let mut field = f32::MAX;
            for n in 1..=3 {
                let at0 = (k + n) % points * FIELD_SPEEDS;
                let fastest = self.field_speed[at0]
                    .max(self.field_speed[at0 + 1].max(self.field_speed[at0 + 2]));
                if fastest > 0.5 {
                    field = field.min(fastest);
                }
            }
            return if field == f32::MAX { 0.0 } else { field };
        }
        let mut lowest = f32::MAX;
        for n in 1..=3 {
            let v = d.point_speed[(k + n) % points];
            if v > 0.5 {
                lowest = lowest.min(v);
            }
        }
        if lowest == f32::MAX {
            0.0
        } else {
            lowest
        }
    }

    /// Within a few hundred metres before the pit entry, where every car that will stop is already slowing.
    fn near_pit_entry(&self, d: &TrackedDriver) -> bool {
        !self.pit_entry_distance.is_nan()
            && self.track_length > 0.0
            && self.forward(d.lap_distance, self.pit_entry_distance) < PIT_ENTRY_ZONE
    }

    /// The closest other car on the track within `CONTACT_METERS` that lost speed too: the one he touched.
    fn nearest(&self, di: usize, cars: &[usize]) -> Option<usize> {
        let mut best = None;
        let mut best_gap = CONTACT_METERS;
        for &o in cars {
            if o == di || self.cars[o].last_ratio >= 0.85 {
                continue;
            }
            let gap = self.apart(self.cars[di].lap_distance, self.cars[o].lap_distance);
            if gap < best_gap {
                best_gap = gap;
                best = Some(o);
            }
        }
        best
    }

    fn classes(&self) -> Vec<String> {
        // GroupBy keeps the classes in the order they are first met
        let mut groups: Vec<(String, f32, i32)> = Vec::new();
        for di in self.drivers.values() {
            let d = &self.cars[di];
            if !d.active || d.class.is_empty() {
                continue;
            }
            let best = if d.best_lap > 0.0 {
                d.best_lap
            } else {
                f32::MAX
            };
            let position = if d.position > 0 { d.position } else { i32::MAX };
            match groups.iter_mut().find(|g| g.0 == d.class) {
                Some(g) => {
                    g.1 = g.1.min(best);
                    g.2 = g.2.min(position);
                }
                None => groups.push((d.class.clone(), best, position)),
            }
        }
        groups.sort_by(|a, b| a.1.total_cmp(&b.1).then(a.2.cmp(&b.2)));
        groups.into_iter().map(|g| g.0).collect()
    }
}

/// One call of [`ParticipantTracker::update`]: the state, held except while a listener is told of an event.
struct Run<'a> {
    cell: &'a RefCell<State>,
    held: Option<RefMut<'a, State>>,
    events: &'a mut dyn TrackerEvents,
    now: Ticks,
}

impl Run<'_> {
    fn s(&mut self) -> &mut State {
        self.held
            .as_mut()
            .expect("the tracker's state is held outside an event")
    }

    /// `Raise`: tells the listener, unless this is the first look at the field. The state is free while he hears
    /// it, so he can read the tracker.
    fn raise(&mut self, tell: impl FnOnce(&mut dyn TrackerEvents)) {
        if self.s().quiet {
            return;
        }
        self.held = None;
        tell(self.events);
        self.held = Some(self.cell.borrow_mut());
    }

    fn update(&mut self, t: &TelemetryData) {
        let now = self.now;
        let s = self.s();
        if t.participants.len() < 2 && s.infer_retirement_when_missing {
            return;
        }
        if t.track_length > 100.0 {
            s.set_track_length(t.track_length);
        }
        if s.points == 0 {
            return;
        }

        s.is_race = matches!(
            t.session_state,
            SessionState::Race | SessionState::FormationLap
        );
        s.identify_player(t, now);

        let seconds = s.seconds(now);
        for p in &t.participants {
            if !p.is_active || p.name.is_empty() {
                continue;
            }
            let di = s.get_or_add(p, now);
            s.time(
                di,
                p.current_lap_distance,
                p.speed,
                p.pit_mode != PitMode::None,
                seconds,
            );
        }

        if total_seconds(now, s.last_events) < 1.0 {
            return;
        }
        s.last_events = now;
        self.update_drivers(t);
    }

    fn update_drivers(&mut self, t: &TelemetryData) {
        let now = self.now;
        // The first time is the state as we find it: best laps, pit status and retirements from before we looked
        // are no news.
        let s = self.s();
        s.quiet = s.passes == 0;
        s.passes += 1;
        s.field = None;

        let mut seen: HashSet<String> = HashSet::new();
        let mut finished_now: Vec<usize> = Vec::new();
        s.update_ranks(t, now);
        for p in &t.participants {
            if !p.is_active || p.name.is_empty() {
                continue;
            }
            let s = self.s();
            let di = s.get_or_add(p, now);
            seen.insert(s.cars[di].name.clone());

            let is_race = s.is_race;
            let d = &mut s.cars[di];
            d.previous_position = d.position;
            d.was_in_pit = d.in_pit;
            d.position = p.race_position;
            if !p.car_class.is_empty() {
                d.class = p.car_class.clone();
            }
            d.lap_distance = p.current_lap_distance;
            d.speed = p.speed;
            d.in_pit = p.pit_mode != PitMode::None;
            let entered = d.in_pit && !d.was_in_pit && p.current_lap_distance >= 0.0;
            d.active = true;
            d.state = p.race_state;
            d.last_seen = now;
            if d.in_pit {
                d.pitted_this_lap = true;
            }
            if !d.in_pit && d.was_in_pit {
                d.left_pits = now;
            }
            if p.race_state == RaceState::Racing && p.race_position > 0 {
                d.racing_position = p.race_position;
            }
            // The grid: the place while the race has not started yet.
            let on_grid = is_race && p.race_state == RaceState::NotStarted && p.race_position > 0;
            if on_grid {
                d.grid = p.race_position;
            }
            let lap_done = !d.return_baseline && p.laps_completed > d.laps_completed;
            if entered {
                s.pit_entry_distance = p.current_lap_distance;
            }
            if is_race && p.race_state == RaceState::Racing && s.green_at == NEVER {
                s.green_at = now;
            }
            if on_grid {
                s.grid_seen = true;
            }

            if lap_done {
                self.lap_completed(di, p);
            }
            let s = self.s();
            let d = &mut s.cars[di];
            d.laps_completed = p.laps_completed;

            if p.fastest_lap_time > 0.0
                && (d.best_lap <= 0.0 || p.fastest_lap_time < d.best_lap - 0.0005)
            {
                d.best_lap = p.fastest_lap_time;
                // The opening lap (a standing start) is no measure for the fastest lap.
                if !is_race || p.laps_completed >= 2 {
                    let baseline = d.return_baseline;
                    let previous_quiet = s.quiet;
                    s.quiet |= baseline;
                    self.check_fastest_lap(di);
                    self.s().quiet = previous_quiet;
                }
            }

            let d = &self.s().cars[di];
            if is_race
                && !d.retired
                && !d.finished
                && matches!(
                    p.race_state,
                    RaceState::Retired | RaceState::DNF | RaceState::Disqualified
                )
            {
                self.retire(di);
            }

            let d = &mut self.s().cars[di];
            if is_race && !d.finished && p.race_state == RaceState::Finished {
                if d.return_baseline {
                    d.finished = true;
                    d.class_finished = true;
                } else {
                    finished_now.push(di);
                }
            }
            d.return_baseline = false;
        }

        // Two cars over the line in the same tick: in the order of the result, not that of the list of participants
        // (otherwise the wrong one "wins").
        let s = self.s();
        finished_now.sort_by_key(|&di| s.cars[di].position);
        for di in finished_now {
            self.finish(di);
        }

        // Gone from the list: in the race that is retiring (or the connection lost).
        for di in self.s().drivers.values() {
            let s = self.s();
            let d = &s.cars[di];
            if seen.contains(&d.name) || !d.active {
                continue;
            }
            if !s.infer_retirement_when_missing {
                let name = d.name.clone();
                let d = &mut s.cars[di];
                d.active = false;
                d.battle_with.clear();
                d.laps.clear();
                s.reset_timing(di);
                s.swaps.retain(|w| w.overtaker != name && w.passed != name);
                for other in s.drivers.values() {
                    if s.cars[other].battle_with == name {
                        s.cars[other].battle_with.clear();
                    }
                }
                continue;
            }
            if total_seconds(now, d.last_seen) < RETIRE_AFTER_GONE {
                continue;
            }
            let is_race = s.is_race;
            let d = &mut s.cars[di];
            d.active = false;
            if is_race && !d.retired && !d.finished {
                self.retire(di);
            }
        }

        // The order is updated: build the overview again when someone asks for it.
        let s = self.s();
        s.field = None;

        if !s.is_race {
            self.check_incidents(t.session_state == SessionState::Qualify);
            return;
        }

        self.check_pit_stops();
        self.check_overtakes();
        self.s().note_slow_near_player(now);
        self.check_battles();
        self.check_incidents(false);
    }

    fn lap_completed(&mut self, di: usize, p: &ParticipantData) {
        let s = self.s();
        let is_race = s.is_race;
        let d = &mut s.cars[di];
        // The lap time for the pace: no opening lap, no in or out lap.
        if p.last_lap_time > 0.0 && d.laps_completed >= 1 && !d.pitted_this_lap {
            d.laps.push(p.last_lap_time);
            if d.laps.len() > 4 {
                d.laps.remove(0);
            }
        }
        d.pitted_this_lap = d.in_pit;

        if is_race && d.position == 1 && !d.finished {
            d.laps_led += 1;
            let lap = p.laps_completed;
            self.raise(|events| events.on_leader_lap(lap));
        }
    }

    fn check_fastest_lap(&mut self, di: usize) {
        let s = self.s();
        let (name, class, best) = {
            let d = &s.cars[di];
            (d.name.clone(), d.class.clone(), d.best_lap)
        };
        let is_player = name == s.player_name;
        if s.multiclass && !class.is_empty() {
            let had = s.class_fastest.get(&class).cloned();
            if had.as_ref().is_none_or(|cls| best < cls.0) {
                s.class_fastest
                    .insert(class.clone(), (best, name.clone()));
                // The overall record is reported below; this is for the other classes.
                let overall = s.session_fastest_lap <= 0.0 || best < s.session_fastest_lap;
                if let (Some(cls), false) = (had, overall) {
                    let e = FastestLapEvent {
                        driver_name: name.clone(),
                        lap_time: best,
                        previous_time: cls.0,
                        previous_driver: cls.1,
                        is_player,
                        class,
                    };
                    self.raise(|events| events.on_fastest_lap(&e));
                }
            }
        }
        let s = self.s();
        if s.session_fastest_lap > 0.0 && best >= s.session_fastest_lap {
            return;
        }

        // The very first time of the session is no news: there is nothing to improve on yet.
        let was_set = s.session_fastest_lap > 0.0;
        let previous = s.session_fastest_lap;
        let previous_driver = std::mem::replace(&mut s.session_fastest_driver, name.clone());
        s.session_fastest_lap = best;

        if was_set {
            let e = FastestLapEvent {
                driver_name: name,
                lap_time: best,
                previous_time: previous,
                previous_driver,
                is_player,
                class: String::new(),
            };
            self.raise(|events| events.on_fastest_lap(&e));
        }
    }

    fn retire(&mut self, di: usize) {
        let s = self.s();
        let multiclass = s.multiclass;
        let player = s.player_name.clone();
        let d = &mut s.cars[di];
        d.retired = true;
        let e = DriverEvent {
            driver_name: d.name.clone(),
            // A retired car slides to the back of the list: the place that counts is where he was driving.
            position: if multiclass {
                if d.racing_rank > 0 {
                    d.racing_rank
                } else {
                    d.rank
                }
            } else if d.racing_position > 0 {
                d.racing_position
            } else {
                d.position
            },
            is_player: d.name == player,
            class: if multiclass {
                d.class.clone()
            } else {
                String::new()
            },
        };
        self.raise(|events| events.on_driver_retired(&e));
    }

    fn finish(&mut self, di: usize) {
        let s = self.s();
        s.cars[di].finished = true;
        let mut gap = None;
        let line = s.cars[di].cross.first().copied().unwrap_or(-1.0);
        if s.winner_line < 0.0 {
            s.winner_line = line;
        } else if line >= s.winner_line {
            gap = Some(line - s.winner_line);
        }

        let class = s.cars[di].class.clone();
        let class_winner = s.multiclass
            && !class.is_empty()
            && !s.drivers.values().into_iter().any(|o| {
                o != di && s.cars[o].class_finished && s.cars[o].class == class
            });
        let multiclass = s.multiclass;
        let player = s.player_name.clone();
        let d = &mut s.cars[di];
        d.class_finished = true;
        let e = FinishEvent {
            driver_name: d.name.clone(),
            position: if multiclass { d.rank } else { d.position },
            class: if multiclass { class } else { String::new() },
            class_winner,
            is_player: d.name == player,
            grid_position: d.grid,
            laps_led: d.laps_led,
            gap_to_winner: gap,
        };
        self.raise(|events| events.on_driver_finished(&e));
    }

    fn check_pit_stops(&mut self) {
        for di in self.s().drivers.values() {
            let s = self.s();
            let multiclass = s.multiclass;
            let player = &s.player_name;
            let d = &s.cars[di];
            if !d.active || d.retired || d.finished || &d.name == player {
                continue;
            }
            let class = if multiclass {
                d.class.clone()
            } else {
                String::new()
            };

            if d.in_pit && !d.was_in_pit {
                let d = &mut s.cars[di];
                d.pit_stops += 1;
                let e = DriverEvent {
                    driver_name: d.name.clone(),
                    position: if multiclass {
                        d.previous_rank
                    } else {
                        d.previous_position
                    },
                    is_player: false,
                    class,
                };
                self.raise(|events| events.on_driver_pitting(&e));
            } else if !d.in_pit && d.was_in_pit && d.pit_stops > 0 {
                let e = DriverEvent {
                    driver_name: d.name.clone(),
                    position: if multiclass { d.rank } else { d.position },
                    is_player: false,
                    class,
                };
                self.raise(|events| events.on_driver_left_pits(&e));
            }
        }
    }

    /// Two drivers who swap places, without the pits in between. It has to stand for two seconds: side by side
    /// through a corner the order sometimes changes a few times.
    fn check_overtakes(&mut self) {
        let now = self.now;
        let s = self.s();
        // In a multiclass race by the place in the class: a car of another class going by is traffic.
        let all = s.drivers.values();
        for &di in &all {
            let d = &s.cars[di];
            if !racing(d) || d.name == s.player_name {
                continue;
            }
            if d.rank != d.previous_rank - 1 {
                continue;
            }
            let passed = all.iter().copied().find(|&o| {
                let other = &s.cars[o];
                o != di
                    && racing(other)
                    && s.same_class(o, di)
                    && other.rank == d.previous_rank
                    && other.previous_rank == d.rank
            });
            let Some(passed) = passed else { continue };
            let passed = &s.cars[passed];
            if passed.name == s.player_name {
                continue;
            }
            // (the C# also keeps the place in the swap, and never reads it)
            let (overtaker, passed, lap_distance) =
                (d.name.clone(), passed.name.clone(), d.lap_distance);

            s.swaps
                .retain(|w| !(w.overtaker == passed && w.passed == overtaker));
            if !s
                .swaps
                .iter()
                .any(|w| w.overtaker == overtaker && w.passed == passed)
            {
                s.next_swap += 1;
                let id = s.next_swap;
                s.swaps.push(PendingSwap {
                    id,
                    overtaker,
                    passed,
                    since: now,
                    lap_distance,
                });
            }
        }

        let pending: Vec<PendingSwap> = s.swaps.clone();
        for w in pending {
            let s = self.s();
            let a = s.drivers.get(&w.overtaker);
            let b = s.drivers.get(&w.passed);
            let standing = match (a, b) {
                (Some(a), Some(b)) => {
                    racing(&s.cars[a]) && racing(&s.cars[b]) && s.cars[a].rank <= s.cars[b].rank
                }
                _ => false,
            };
            let (Some(a), Some(b), true) = (a, b, standing) else {
                s.swaps.retain(|x| x.id != w.id);
                continue;
            };
            if total_seconds(now, w.since) < SWAP_CONFIRM {
                continue;
            }

            s.swaps.retain(|x| x.id != w.id);
            let (a, b) = (&s.cars[a], &s.cars[b]);
            let e = OvertakeEvent {
                overtaker_name: a.name.clone(),
                passed_name: b.name.clone(),
                new_position: a.rank,
                class: if s.multiclass {
                    a.class.clone()
                } else {
                    String::new()
                },
                lap_distance: w.lap_distance,
                pace_delta: pace_delta(a, b),
            };
            self.raise(|events| events.on_overtake(&e));
        }
    }

    /// Consecutive places within 0.8 s, for a while. The player included.
    fn check_battles(&mut self) {
        let now = self.now;
        let s = self.s();
        // In a multiclass race two cars of the same class, one place apart in that class.
        let mut order: Vec<usize> = s
            .drivers
            .values()
            .into_iter()
            .filter(|&di| racing(&s.cars[di]))
            .collect();
        let multiclass = s.multiclass;
        order.sort_by(|&a, &b| {
            let (a, b) = (&s.cars[a], &s.cars[b]);
            let by_class = if multiclass {
                class_order(&a.class, &b.class)
            } else {
                std::cmp::Ordering::Equal
            };
            by_class.then(a.rank.cmp(&b.rank))
        });
        for i in 0..order.len().saturating_sub(1) {
            let s = self.s();
            let (ahead, behind) = (order[i], order[i + 1]);
            if !s.same_class(ahead, behind) || s.cars[behind].rank != s.cars[ahead].rank + 1 {
                continue;
            }

            let gap = s.gap(ahead, behind, now);
            let ahead_name = s.cars[ahead].name.clone();
            let g = match gap {
                Some(g) if g < BATTLE_GAP => g,
                _ => {
                    if s.cars[behind].battle_with == ahead_name
                        && gap.is_some_and(|open| open > BATTLE_GAP * 1.5)
                    {
                        s.cars[behind].battle_with.clear();
                    }
                    continue;
                }
            };

            let b = &mut s.cars[behind];
            if b.battle_with != ahead_name {
                b.battle_with = ahead_name;
                b.battle_since = now;
                b.battle_since_lap = b.laps_completed;
                b.battle_reported = NEVER;
                continue;
            }

            if total_seconds(now, b.battle_since) < BATTLE_CONFIRM {
                continue;
            }
            if total_seconds(now, b.battle_reported) < BATTLE_REPEAT {
                continue;
            }

            b.battle_reported = now;
            let (a, b) = (&s.cars[ahead], &s.cars[behind]);
            let e = BattleEvent {
                driver1_name: a.name.clone(),
                driver2_name: b.name.clone(),
                position: a.rank,
                class: if multiclass {
                    a.class.clone()
                } else {
                    String::new()
                },
                gap_seconds: g,
                lap_distance: a.lap_distance,
                laps: b.laps_completed - b.battle_since_lap,
                pace_delta: pace_delta(b, a),
                involves_player: a.name == s.player_name || b.name == s.player_name,
            };
            self.raise(|events| events.on_battle(&e));
        }
    }

    /// Looks for drivers who have just got into trouble, and reports who.
    ///
    /// Three signals: standing still or almost (a spin, or off the track), much slower than a lap earlier at the
    /// same place (a problem), and in the race three places or more lost in one tick. Comparing with the driver's
    /// own lap before at the same place keeps a hairpin from sounding like drama.
    fn check_incidents(&mut self, qualifying: bool) {
        let now = self.now;
        let s = self.s();
        if !s.is_race && !qualifying {
            return;
        }

        // Who may take part: in the race from fifteen seconds after the green flag (on the grid and on the formation
        // lap everyone stands or crawls, and at the start a car gets away a little slower), and not just after the
        // pits. On the first lap the field is the measure (`reference_speed`).
        let settled = s.green_at != NEVER && total_seconds(now, s.green_at) >= START_SETTLE;
        let is_race = s.is_race;
        let candidates: Vec<usize> = s
            .drivers
            .values()
            .into_iter()
            .filter(|&di| {
                let d = &s.cars[di];
                d.active
                    && !d.retired
                    && !d.finished
                    && !d.in_pit
                    && total_seconds(now, d.left_pits) > 30.0
                    && (!is_race
                        || d.state == RaceState::Racing && (d.laps_completed >= 1 || settled))
            })
            .collect();

        for &di in &candidates {
            // Well below what he did over this stretch a lap ago, and not simply braking for the pit lane.
            let reference = s.reference_speed(&s.cars[di]);
            let known = reference > 20.0 && !s.near_pit_entry(&s.cars[di]);
            let d = &mut s.cars[di];
            let ratio = if known { d.speed / reference } else { 1.0 };
            let slow = known && ratio < 0.5;
            if !slow {
                d.slow_since = NEVER;
            } else if d.slow_since == NEVER {
                d.slow_since = now;
            }

            // Suddenly: from about his normal speed here to far below it in one check (a second), or less than half
            // the speed of a second ago while well below normal.
            let halved = d.last_speed > 30.0 && d.speed < d.last_speed * 0.45 && ratio < 0.5;
            if known && (d.last_ratio >= SUDDEN_FROM && ratio < SUDDEN_TO || halved) {
                d.sudden_at = now;
                d.sudden_said = false;
            }
            d.last_ratio = if known { ratio } else { 1.0 };
            d.last_speed = d.speed;
        }

        // Crashes first: two or more cars whose speed fell away at about the same time and place.
        if self.check_crash(&candidates) {
            return;
        }

        // When a large part of the field suddenly drives slowly, that is a yellow flag or a safety car, no incident
        // of one driver.
        let s = self.s();
        if candidates
            .iter()
            .filter(|&&di| s.cars[di].slow_since != NEVER)
            .count()
            >= 3
        {
            return;
        }

        for &di in &candidates {
            let d = &s.cars[di];
            if total_seconds(now, d.last_incident) < INCIDENT_PER_DRIVER {
                continue;
            }

            let mut other = None;
            let slow_for = if d.slow_since != NEVER {
                total_seconds(now, d.slow_since)
            } else {
                0.0
            };
            let since_sudden = if d.sudden_at != NEVER {
                total_seconds(now, d.sudden_at)
            } else {
                f64::MAX
            };
            let kind = if !d.sudden_said && since_sudden <= 1.5 && {
                other = s.nearest(di, &candidates);
                other.is_some()
            } {
                "contact"
            } else if slow_for >= INCIDENT_STOPPED_FOR && d.speed < 8.0 {
                "spin"
            } else if !d.sudden_said
                && since_sudden >= MOMENT_AFTER
                && since_sudden < 8.0
                && d.last_ratio > 0.6
            {
                "moment"
            } else if slow_for >= INCIDENT_SLOWING_FOR {
                "slowing"
            } else if is_race && !d.was_in_pit && d.rank - d.previous_rank >= 3 {
                "dropped"
            } else {
                continue;
            };

            let other_name = other
                .map(|o| s.cars[o].name.clone())
                .unwrap_or_default();
            let name = d.name.clone();
            let d = &mut s.cars[di];
            d.last_incident = now;
            d.last_incident_kind = kind.to_string();
            d.last_incident_with = other_name.clone();
            d.slow_since = NEVER;
            d.sudden_said = true;
            if let Some(o) = other {
                let o = &mut s.cars[o];
                o.last_incident = now;
                o.last_incident_kind = kind.to_string();
                o.last_incident_with = name.clone();
                o.sudden_said = true;
            }
            let d = &s.cars[di];
            let e = IncidentEvent {
                driver_name: name,
                position: if d.rank > 0 { d.rank } else { d.position },
                kind: kind.to_string(),
                is_player: d.name == s.player_name,
                class: if s.multiclass {
                    d.class.clone()
                } else {
                    String::new()
                },
                other_is_player: other.is_some() && other_name == s.player_name,
                other_name,
                count: 1,
                lap_distance: d.lap_distance,
            };
            self.raise(|events| events.on_incident(&e));
            return; // one incident a tick
        }
    }

    /// Two or more cars whose speed fell away within `CRASH_SECONDS` and `CRASH_METERS` of each other, none
    /// reported yet: one crash, called once with the first two names and how many cars.
    fn check_crash(&mut self, candidates: &[usize]) -> bool {
        let now = self.now;
        let s = self.s();
        let mut fresh: Vec<usize> = candidates
            .iter()
            .copied()
            .filter(|&di| {
                let d = &s.cars[di];
                !d.sudden_said
                    && d.sudden_at != NEVER
                    && total_seconds(now, d.sudden_at) < CRASH_SECONDS
                    && total_seconds(now, d.last_incident) >= INCIDENT_PER_DRIVER
            })
            .collect();
        fresh.sort_by_key(|&di| s.cars[di].sudden_at);
        for &first in &fresh {
            let group: Vec<usize> = fresh
                .iter()
                .copied()
                .filter(|&o| {
                    s.apart(s.cars[first].lap_distance, s.cars[o].lap_distance) < CRASH_METERS
                })
                .collect();
            if group.len() < 2 {
                continue;
            }
            // Most of the field losing its speed at one place at one moment is no crash: it is a restart, a
            // full-course yellow or a pause in the game's data. Nothing is called, and none of these cars gets an
            // incident of its own from this either.
            if group.len() > 6usize.max(candidates.len() / 3) {
                for &g in &group {
                    s.cars[g].sudden_said = true;
                    s.cars[g].slow_since = NEVER;
                }
                return true;
            }
            let second = group
                .iter()
                .copied()
                .find(|&g| g != first)
                .unwrap_or(first);
            // Two cars side by side or nose to tail: they touched. Three or more, or two apart: a crash.
            let contact = group.len() == 2
                && s.apart(s.cars[first].lap_distance, s.cars[second].lap_distance) < 30.0;
            let kind = if contact { "contact" } else { "crash" };
            let (first_name, second_name) =
                (s.cars[first].name.clone(), s.cars[second].name.clone());
            for &g in &group {
                let d = &mut s.cars[g];
                d.sudden_said = true;
                d.last_incident = now;
                d.last_incident_kind = kind.to_string();
                d.last_incident_with = if g == first {
                    second_name.clone()
                } else {
                    first_name.clone()
                };
                d.slow_since = NEVER;
            }
            let d = &s.cars[first];
            let e = IncidentEvent {
                driver_name: first_name,
                position: if d.rank > 0 { d.rank } else { d.position },
                kind: kind.to_string(),
                is_player: d.name == s.player_name,
                class: if s.multiclass {
                    d.class.clone()
                } else {
                    String::new()
                },
                other_is_player: second_name == s.player_name,
                other_name: second_name,
                count: group.len() as i32,
                lap_distance: d.lap_distance,
            };
            self.raise(|events| events.on_incident(&e));
            return true;
        }
        false
    }
}

/// The field (`ParticipantTracker`). Shared through an `Rc`: the commentary reads it while it is updated.
pub struct ParticipantTracker {
    clock: RefCell<Clock>,
    state: RefCell<State>,
}

impl Default for ParticipantTracker {
    fn default() -> Self {
        Self::new()
    }
}

impl ParticipantTracker {
    /// With the wall clock, and retirements inferred from cars that disappear.
    pub fn new() -> Self {
        Self::with_clock(clock::wall_clock())
    }

    /// `new ParticipantTracker { Clock = ... }`: a simulation gives the game's time here (seconds).
    pub fn with_clock(clock: Clock) -> Self {
        ParticipantTracker {
            clock: RefCell::new(clock),
            state: RefCell::new(State::new()),
        }
    }

    /// `Clock = ...`.
    pub fn set_clock(&self, clock: Clock) {
        *self.clock.borrow_mut() = clock;
    }

    fn now(&self) -> Ticks {
        let clock = self.clock.borrow().clone();
        clock::ticks(clock())
    }

    /// Live scoring may infer a retirement after disappearance; partial replay rows never prove a DNF.
    pub fn infer_retirement_when_missing(&self) -> bool {
        self.state.borrow().infer_retirement_when_missing
    }

    pub fn set_infer_retirement_when_missing(&self, value: bool) {
        self.state.borrow_mut().infer_retirement_when_missing = value;
    }

    pub fn player_name(&self) -> String {
        self.state.borrow().player_name.clone()
    }

    pub fn is_race(&self) -> bool {
        self.state.borrow().is_race
    }

    /// Whether the grid was seen (otherwise "places gained" cannot be said).
    pub fn grid_known(&self) -> bool {
        self.state.borrow().grid_seen
    }

    pub fn has_field(&self) -> bool {
        let s = self.state.borrow();
        s.drivers
            .values()
            .into_iter()
            .filter(|&di| s.cars[di].active)
            .count()
            >= 2
    }

    /// Who is still running (or has finished), in order. Updated once a second.
    pub fn field(&self) -> Rc<[Driver]> {
        let mut s = self.state.borrow_mut();
        if let Some(field) = &s.field {
            return field.clone();
        }
        let mut list: Vec<&TrackedDriver> = s
            .drivers
            .values()
            .into_iter()
            .map(|di| &s.cars[di])
            .filter(|d| d.active && !d.retired && d.position > 0)
            .collect();
        list.sort_by_key(|d| d.position);
        let field: Rc<[Driver]> = list.into_iter().map(|d| s.snapshot(d)).collect();
        s.field = Some(field.clone());
        field
    }

    pub fn get(&self, name: &str) -> Option<Driver> {
        let s = self.state.borrow();
        s.find(name).map(|di| s.snapshot(&s.cars[di]))
    }

    /// A new driver name on the same native entry is no overtake, retirement or change of race leader.
    pub fn same_vehicle(&self, old_name: &str, new_name: &str) -> bool {
        if old_name.is_empty() || new_name.is_empty() {
            return false;
        }
        if old_name == new_name {
            return true;
        }
        let s = self.state.borrow();
        match (s.find(old_name), s.find(new_name)) {
            (Some(old), Some(current)) => {
                !s.cars[old].vehicle_id.is_empty()
                    && s.cars[old].vehicle_id == s.cars[current].vehicle_id
            }
            _ => false,
        }
    }

    /// More than one class on the track. Then a car of another class passing is traffic, not an overtake; places,
    /// battles and fastest laps count within the class.
    pub fn multiclass(&self) -> bool {
        self.state.borrow().multiclass
    }

    /// The classes on the track, the fastest first (by their best laps), for the intro and the class updates.
    pub fn classes(&self) -> Vec<String> {
        self.state.borrow().classes()
    }

    /// Initialize the tracker for a new session.
    pub fn start_session(&self, track_length: f32, is_race: bool) {
        let now = self.now();
        self.state
            .borrow_mut()
            .start_session(track_length, is_race, now);
    }

    /// Reset all state.
    pub fn reset(&self) {
        let now = self.now();
        let mut s = self.state.borrow_mut();
        let (track_length, is_race) = (s.track_length, s.is_race);
        s.start_session(track_length, is_race, now);
    }

    /// Every frame. The timing runs on every frame; the events are looked at once a second, and `events` hears
    /// them as they happen.
    pub fn update(&self, t: &TelemetryData, events: &mut dyn TrackerEvents) {
        let mut run = Run {
            cell: &self.state,
            held: Some(self.state.borrow_mut()),
            events,
            now: self.now(),
        };
        run.update(t);
    }

    /// The gap between two drivers as timing gives it, or `None` when it cannot be measured (yet).
    pub fn gap_between(&self, ahead: &str, behind: &str) -> Option<f32> {
        let s = self.state.borrow();
        let a = s.find(ahead)?;
        let b = s.find(behind)?;
        s.gap(a, b, self.now())
    }

    /// Why `name` just lost a place to the player, from his own speed and the incidents seen: "pit" (in or just out
    /// of the pit lane), "contact" (he and the player touched), "incident" (a spin, a crash, a sudden loss of
    /// speed), "slow" (well below his own pace here, a problem), "battle" (no trouble, and the player had been
    /// within 0.8 s of him for at least 8 s: a fight won), or `None` (a clean pass).
    pub fn why_lost_place(&self, name: &str) -> Option<String> {
        self.state
            .borrow()
            .why_lost_place(name, self.now())
            .map(str::to_string)
    }

    /// The first of these that lost its place for a reason other than a clean pass or a fight, else "battle" if one
    /// was a fight, else `None`.
    pub fn why_lost_places<'a>(&self, names: impl IntoIterator<Item = &'a str>) -> Option<String> {
        let mut result = None;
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

/// What a test may see of the inside (the C# generator reads the same private fields by reflection).
#[cfg(test)]
pub(super) mod inside {
    use super::*;

    pub struct DriverInside {
        pub snapshot: Driver,
        pub active: bool,
        pub retired: bool,
        pub why: Option<String>,
        pub cross: Vec<f32>,
        pub prev_cross: Vec<f32>,
        pub last_dist: f32,
    }

    impl ParticipantTracker {
        pub fn field_is_cached(&self) -> bool {
            self.state.borrow().field.is_some()
        }

        pub fn points(&self) -> usize {
            self.state.borrow().points
        }

        pub fn spacing(&self) -> f32 {
            self.state.borrow().spacing
        }

        /// The drivers in the dictionary's order.
        pub fn drivers_inside(&self) -> Vec<DriverInside> {
            let now = self.now();
            let s = self.state.borrow();
            s.drivers
                .values()
                .into_iter()
                .map(|di| {
                    let d = &s.cars[di];
                    DriverInside {
                        snapshot: s.snapshot(d),
                        active: d.active,
                        retired: d.retired,
                        why: s.why_lost_place(&d.name, now).map(str::to_string),
                        cross: d.cross.clone(),
                        prev_cross: d.prev_cross.clone(),
                        last_dist: d.last_dist,
                    }
                })
                .collect()
        }
    }
}
