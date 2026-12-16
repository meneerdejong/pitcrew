//! Port of `Coaching/RaceSpotter.cs`.
//!
//! The C# keeps everything in one class. Here what the spotter learns about the track (the field's usual speed and
//! line, the player's own pace, the classes' pace, where the pit entry is) sits in a private struct of its own, so a
//! car can be worked on while that knowledge is read and added to; the rules and their order are the C#'s.
//!
//! The cars are kept in a table that is walked in the order .NET's `Dictionary` walks them (a freed place is taken
//! by the next new car), so the log text that lists the cars alongside reads as the C#'s does.

use std::collections::{HashMap, HashSet, VecDeque};
use std::ops::{BitAnd, BitOr};

use crate::models::{ParticipantData, PitMode, RaceState, SessionState, TelemetryData, YellowFlagState};

use super::text::fixed;

/// Which calls the spotter makes (the setting). The C# `[Flags] enum RaceSpotter.Calls`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct SpotterCalls(pub u32);

#[allow(non_upper_case_globals)]
impl SpotterCalls {
    pub const None: SpotterCalls = SpotterCalls(0);
    /// "Car left", "car right", "three wide".
    pub const Sides: SpotterCalls = SpotterCalls(1);
    /// "Still there" and "clear" after a side call.
    pub const StillAndClear: SpotterCalls = SpotterCalls(2);
    /// Slow car, stopped car, accident ahead.
    pub const Hazards: SpotterCalls = SpotterCalls(4);
    /// The cars around you in the race going in and out of the pits.
    pub const Pits: SpotterCalls = SpotterCalls(8);
    /// A faster car coming up from behind: another class, a car lapping you, or one closing fast (18 October 2026).
    pub const FasterBehind: SpotterCalls = SpotterCalls(16);
    /// The flags (yellow, blue, green, red, full-course yellow): RaceAwareness finds them, the spotter says them (18
    /// October 2026, before that Carlo did).
    pub const Flags: SpotterCalls = SpotterCalls(32);
    pub const All: SpotterCalls = SpotterCalls(1 | 2 | 4 | 8 | 16 | 32);

    /// `Enum.HasFlag`.
    pub fn has_flag(self, flag: SpotterCalls) -> bool {
        self.0 & flag.0 == flag.0
    }
}

impl BitOr for SpotterCalls {
    type Output = SpotterCalls;
    fn bitor(self, rhs: SpotterCalls) -> SpotterCalls {
        SpotterCalls(self.0 | rhs.0)
    }
}

impl BitAnd for SpotterCalls {
    type Output = SpotterCalls;
    fn bitand(self, rhs: SpotterCalls) -> SpotterCalls {
        SpotterCalls(self.0 & rhs.0)
    }
}

impl Default for SpotterCalls {
    fn default() -> Self {
        SpotterCalls::All
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum SpotterKind {
    Side,
    Hazard,
    Pit,
    Behind,
}

/// A line for the spotter: the trigger, the driver's full name (pit calls; he says the surname), why (for the log),
/// what kind, and when the moment the call is about began (the first frame of the overlap, the frame the hazard was
/// confirmed) for the latency.
#[derive(Debug, Clone, PartialEq)]
pub struct SpotterCall {
    pub trigger: &'static str,
    pub driver: Option<String>,
    pub why: String,
    pub kind: SpotterKind,
    pub since: f64,
}

/// The state of the sides, as last called.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum SpotterSides {
    #[default]
    Clear,
    Left,
    Right,
    ThreeWideMiddle,
    ThreeWideLeft,
    ThreeWideRight,
}

/// One car in the mirror ([`RaceSpotter::mirror`]): the same key every frame (the game's own id for the car where it
/// gives one), where it is from the middle of your car (m: `lon` ahead, `lat` to your left), and how close, 0 to 1 (a
/// hand's breadth away); `near` is its nearness by distance only, for the glow's size ([`RaceSpotter::mirror_near`]).
#[derive(Debug, Clone, PartialEq)]
pub struct MirrorCar {
    pub key: String,
    pub lon: f32,
    pub lat: f32,
    pub strength: f32,
    pub near: f32,
}

#[derive(Debug, Clone)]
struct Car {
    last_seen: f64,
    // where it was in your frame, last frame
    prev_lon: f32,
    prev_lat: f32,
    rel_at: f64,
    // m/s in your frame (smoothed): ahead (+) / behind, left (+) / right
    v_lon: f32,
    v_lat: f32,
    /// Frames its relative speed is known for.
    tracked: i32,
    /// m/s, the lengthwise gap shrinking (positive) or growing.
    closing: f32,
    /// The same over `CLOSING_SLOW_SECONDS`, for the fast-traffic glow.
    closing_slow: f32,
    alongside: bool,
    /// +1 left, -1 right, while alongside.
    side: i32,
    lat: f32,
    alongside_since: f64,
    left_at: f64,
    edge_frames: i32,
    name: String,
    lon: f32,
    // hazards
    slow_since: f64,
    hazard_said_at: f64,
    last_lap_distance: f32,
    last_lap_distance_at: f64,
    // pits
    in_pit: bool,
    pit_candidate: bool,
    pit_candidate_since: f64,
    /// The pit state was seen settled once: the first frame of a session is no "pitting".
    pit_seen: bool,
    speed: f32,
    left_pits_at: f64,
    pit_in_called: bool,
    hazard_said_where: f32,
    hazard_said_count: i32,
    // faster behind
    /// m along the lap, positive: behind you.
    gap_behind: f32,
    /// s behind you at the timing point it passes now.
    time_behind: f32,
    /// s gained per s over the last `CLOSING_WINDOW`, 0 until that much was seen.
    closing_behind: f32,
    gap_history: VecDeque<(f64, f32)>,
    faster_said: bool,
    // its pace against the player's normal pace
    /// Its travel in the time the player normally takes for it (s).
    normal_clock: f64,
    pace_history: VecDeque<(f64, f64)>,
    /// Quicker than the player's normal pace over the last `CLOSING_WINDOW` (0.1: 10%).
    pace_gain: f32,
}

impl Car {
    fn new(now: f64) -> Car {
        Car {
            last_seen: 0.0,
            prev_lon: 0.0,
            prev_lat: 0.0,
            rel_at: f64::NAN,
            v_lon: 0.0,
            v_lat: 0.0,
            tracked: 0,
            closing: 0.0,
            closing_slow: 0.0,
            alongside: false,
            side: 0,
            lat: 0.0,
            alongside_since: 0.0,
            left_at: f64::NEG_INFINITY,
            edge_frames: 0,
            name: String::new(),
            lon: 0.0,
            slow_since: f64::NAN,
            hazard_said_at: f64::NEG_INFINITY,
            last_lap_distance: f32::NAN,
            last_lap_distance_at: f64::NAN,
            in_pit: false,
            pit_candidate: false,
            pit_candidate_since: now,
            pit_seen: false,
            speed: 0.0,
            left_pits_at: f64::NEG_INFINITY,
            pit_in_called: false,
            hazard_said_where: f32::NAN,
            hazard_said_count: 0,
            gap_behind: f32::NAN,
            time_behind: f32::NAN,
            closing_behind: 0.0,
            gap_history: VecDeque::new(),
            faster_said: false,
            normal_clock: 0.0,
            pace_history: VecDeque::new(),
            pace_gain: f32::NAN,
        }
    }
}

/// The cars by key, walked as .NET's `Dictionary<string, Car>` walks them: in the order they came, a place freed by a
/// car that left taken by the next new one (the last freed first).
#[derive(Debug, Clone, Default)]
struct CarTable {
    slots: Vec<Option<(String, Car)>>,
    free: Vec<usize>,
    index: HashMap<String, usize>,
}

impl CarTable {
    fn clear(&mut self) {
        self.slots.clear();
        self.free.clear();
        self.index.clear();
    }

    fn slot_of(&self, key: &str) -> Option<usize> {
        self.index.get(key).copied()
    }

    fn slot_or_insert(&mut self, key: &str, now: f64) -> usize {
        if let Some(&slot) = self.index.get(key) {
            return slot;
        }
        let entry = Some((key.to_string(), Car::new(now)));
        let slot = match self.free.pop() {
            Some(slot) => {
                self.slots[slot] = entry;
                slot
            }
            None => {
                self.slots.push(entry);
                self.slots.len() - 1
            }
        };
        self.index.insert(key.to_string(), slot);
        slot
    }

    fn car(&self, slot: usize) -> &Car {
        &self.slots[slot].as_ref().expect("a slot that holds a car").1
    }

    fn car_mut(&mut self, slot: usize) -> &mut Car {
        &mut self.slots[slot].as_mut().expect("a slot that holds a car").1
    }

    fn values(&self) -> impl Iterator<Item = &Car> {
        self.slots.iter().flatten().map(|(_, car)| car)
    }

    fn values_mut(&mut self) -> impl Iterator<Item = &mut Car> {
        self.slots.iter_mut().flatten().map(|(_, car)| car)
    }

    /// Takes out every car the test picks, in the table's order.
    fn remove_where(&mut self, gone: impl Fn(&str, &Car) -> bool) {
        for slot in 0..self.slots.len() {
            let remove = matches!(&self.slots[slot], Some((key, car)) if gone(key, car));
            if remove {
                if let Some((key, _)) = self.slots[slot].take() {
                    self.index.remove(&key);
                    self.free.push(slot);
                }
            }
        }
    }
}

/// What the spotter learns about the track as the session goes.
#[derive(Debug, Clone)]
struct TrackKnowledge {
    /// When you passed each timing point.
    passed_at: Vec<f64>,
    ref_speed: Vec<f32>,
    ref_count: Vec<i32>,
    /// Where the field drives (world X and Z), per bin: the racing line, to tell a car on the track from one beside
    /// it.
    ref_x: Vec<f32>,
    ref_z: Vec<f32>,
    pos_count: Vec<i32>,
    /// Where cars are first marked as driving into the pits (the pit-lane line), learnt from the field; NaN until
    /// seen.
    pit_entry: f32,
    track_length: f32,
    // the player's own normal pace per timing point
    own_speed: Vec<f32>,
    own_passes: Vec<i32>,
    own_slow_passes: Vec<i32>,
    own_point: i32,
    // per class: the cars' travel in the player's normal time, and the time it took (their pace = the ratio)
    class_pace: HashMap<String, (f64, f64)>,
}

impl Default for TrackKnowledge {
    fn default() -> Self {
        TrackKnowledge {
            passed_at: Vec::new(),
            ref_speed: Vec::new(),
            ref_count: Vec::new(),
            ref_x: Vec::new(),
            ref_z: Vec::new(),
            pos_count: Vec::new(),
            pit_entry: f32::NAN,
            track_length: 0.0,
            own_speed: Vec::new(),
            own_passes: Vec::new(),
            own_slow_passes: Vec::new(),
            own_point: -1,
            class_pace: HashMap::new(),
        }
    }
}

impl TrackKnowledge {
    fn new_track(&mut self, length: f32) {
        self.track_length = length;
        let points = (length / RaceSpotter::TIMING_METRES).ceil() as usize + 1;
        self.passed_at = vec![f64::NAN; points];
        self.own_speed = vec![0.0; points];
        self.own_passes = vec![0; points];
        self.own_slow_passes = vec![0; points];
        self.own_point = -1;
        self.class_pace.clear();
        let bins = (length / RaceSpotter::BIN_METRES).ceil() as usize + 1;
        self.ref_speed = vec![0.0; bins];
        self.ref_count = vec![0; bins];
        self.ref_x = vec![0.0; bins];
        self.ref_z = vec![0.0; bins];
        self.pos_count = vec![0; bins];
        self.pit_entry = f32::NAN;
    }

    fn bin(&self, lap_distance: f32) -> i32 {
        if self.ref_speed.is_empty() {
            -1
        } else {
            ((lap_distance / RaceSpotter::BIN_METRES) as i32).clamp(0, self.ref_speed.len() as i32 - 1)
        }
    }

    /// The field's usual speed at a point: a running mean of the cars going normally there (a slow one does not pull
    /// it down).
    fn learn(&mut self, lap_distance: f32, speed: f32, world: &[f32; 3]) {
        let b = self.bin(lap_distance);
        if b < 0 || speed < 1.0 {
            return;
        }
        let b = b as usize;
        if self.ref_count[b] >= RaceSpotter::BIN_SAMPLES_NEEDED && speed < self.ref_speed[b] * 0.7 {
            return;
        }
        self.ref_count[b] += 1;
        let w = f32::max(0.02, 1.0 / self.ref_count[b] as f32);
        self.ref_speed[b] += (speed - self.ref_speed[b]) * w;
        // The line, from cars at the field's speed here (not one crawling on the pit-entry road)
        if self.ref_count[b] >= RaceSpotter::BIN_SAMPLES_NEEDED && speed < self.ref_speed[b] * 0.85 {
            return;
        }
        self.pos_count[b] += 1;
        let wp = f32::max(0.02, 1.0 / self.pos_count[b] as f32);
        self.ref_x[b] += (world[0] - self.ref_x[b]) * wp;
        self.ref_z[b] += (world[2] - self.ref_z[b]) * wp;
    }

    /// The car is well to the side of where the field drives here (`OFF_LINE_METRES`): the distance across the track,
    /// from the line through the bins before and after. False when the line is not known well enough yet.
    fn off_the_line(&self, lap_distance: f32, world: &[f32; 3]) -> bool {
        let b = self.bin(lap_distance);
        if b < 0 || self.pos_count.len() < 3 {
            return false;
        }
        let b = b as usize;
        let n = self.pos_count.len();
        let (before, after) = ((b + n - 1) % n, (b + 1) % n);
        let needed = RaceSpotter::BIN_SAMPLES_NEEDED;
        if self.pos_count[b] < needed || self.pos_count[before] < needed || self.pos_count[after] < needed {
            return false;
        }
        let (dx, dz) = (self.ref_x[after] - self.ref_x[before], self.ref_z[after] - self.ref_z[before]);
        let len = (dx * dx + dz * dz).sqrt();
        if len < 1.0 {
            return false;
        }
        let (vx, vz) = (world[0] - self.ref_x[b], world[2] - self.ref_z[b]);
        let across = (vx * dz - vz * dx).abs() / len;
        across > RaceSpotter::OFF_LINE_METRES
    }

    /// At pit speed in the stretch before where the field enters the pits (`PIT_APPROACH_METRES`).
    fn on_pit_approach(&self, lap_distance: f32, speed: f32) -> bool {
        if self.pit_entry.is_nan()
            || self.track_length <= 0.0
            || speed < RaceSpotter::PIT_SPEED_MIN
            || speed > RaceSpotter::PIT_SPEED_MAX
        {
            return false;
        }
        let mut to_entry = self.pit_entry - lap_distance;
        if to_entry < -self.track_length / 2.0 {
            to_entry += self.track_length;
        } else if to_entry > self.track_length / 2.0 {
            to_entry -= self.track_length;
        }
        (-50.0..=RaceSpotter::PIT_APPROACH_METRES).contains(&to_entry)
    }

    fn usual_speed_at(&self, lap_distance: f32) -> f32 {
        let b = self.bin(lap_distance);
        if b >= 0 && self.ref_count[b as usize] >= RaceSpotter::BIN_SAMPLES_NEEDED {
            self.ref_speed[b as usize]
        } else {
            f32::NAN
        }
    }

    fn is_slow_here(&self, lap_distance: f32, speed: f32) -> bool {
        let usual = self.usual_speed_at(lap_distance);
        if usual.is_nan() {
            return false;
        }
        if speed < RaceSpotter::STOPPED_SPEED && usual > RaceSpotter::STOPPED_SPEED * 3.0 {
            return true;
        }
        speed < usual * RaceSpotter::SLOW_SHARE && usual - speed > RaceSpotter::SLOW_MARGIN
    }

    fn normal_speed_at(&self, lap_distance: f32) -> f32 {
        let point = self.timing_point(lap_distance);
        if point < 0 {
            return f32::NAN;
        }
        let point = point as usize;
        if self.own_passes[point] >= RaceSpotter::OWN_PASSES_NEEDED {
            return self.own_speed[point];
        }
        // One pass so far (the first lap): the player's own speed there unless it is far below the field's (that pass
        // went wrong); the field's mixes every class and what it learned while the cars were still getting up to
        // speed
        let field = self.usual_speed_at(lap_distance);
        if self.own_passes[point] == 1 && (field.is_nan() || self.own_speed[point] >= field * RaceSpotter::OWN_SLOW_SHARE)
        {
            return self.own_speed[point];
        }
        field
    }

    /// The player's own pace per timing point. Quicker passes count fully, slower ones a little: the normal pace is
    /// the pace the player has when nothing goes wrong. A pass below `OWN_SLOW_SHARE` of it is not counted (an off, a
    /// spin, a car in the way), unless it happens three passes in a row there (rain, damage: the pace has changed).
    fn learn_own(&mut self, point: i32, speed: f32, normal: bool) {
        if point < 0 || point as usize >= self.own_speed.len() {
            self.own_point = -1;
            return;
        }
        let entered = point != self.own_point;
        self.own_point = point;
        if !normal || speed < RaceSpotter::MIN_PLAYER_SPEED {
            return;
        }
        let point = point as usize;
        let known = self.own_speed[point];
        if self.own_passes[point] >= RaceSpotter::OWN_PASSES_NEEDED && speed < known * RaceSpotter::OWN_SLOW_SHARE {
            if entered {
                self.own_slow_passes[point] += 1;
                if self.own_slow_passes[point] >= 3 {
                    self.own_speed[point] = speed;
                    self.own_slow_passes[point] = 0;
                }
            }
            return;
        }
        if entered {
            self.own_passes[point] += 1;
            self.own_slow_passes[point] = 0;
        }
        let w = if self.own_passes[point] <= 1 {
            1.0
        } else if speed > known {
            0.5
        } else {
            0.1
        };
        self.own_speed[point] = known + (speed - known) * w;
    }

    /// Is that class quicker than the player and the player's own class (over the session so far)?
    fn faster_class(&self, cls: &str, my_class: &str) -> bool {
        let Some(&(normal, time)) = self.class_pace.get(cls) else { return false };
        if time < 20.0 {
            return false;
        }
        let mine = match self.class_pace.get(my_class) {
            Some(&(n, t)) if t >= 20.0 => n / t,
            _ => 1.0,
        };
        normal / time >= f64::max(1.0, mine) * (1.0 + RaceSpotter::FASTER_CLASS_MARGIN as f64)
    }

    fn timing_point(&self, lap_distance: f32) -> i32 {
        if self.passed_at.is_empty() || lap_distance < 0.0 {
            -1
        } else {
            ((lap_distance / RaceSpotter::TIMING_METRES) as i32).min(self.passed_at.len() as i32 - 1)
        }
    }
}

/// The spotter (Jack since 23 October 2026, Max before): "car left", "car right", "three wide", "still there" and
/// "clear", a slow or stopped car or an accident on the track ahead, and the cars around you in the race going into
/// and coming out of the pits, by name. Asked for by a user who wants to drive without CrewChief (17 October 2026).
///
/// Who is alongside comes from the world positions of the cars, in the player's frame: ahead along the player's
/// direction of travel, and to the side across it. Checked on recordings of both games that give the field (AMS2
/// Sebring, LMU Spa): with x and z the ground plane, the 2D cross product forward × other > 0 is the left in both (the
/// path bends that way when the steering goes left and the lateral g points left). The direction is the world
/// velocity, not the orientation angles: AMS2's heading is the direction of travel plus π, LMU's (as the parser builds
/// it) the direction itself.
///
/// A car counts as alongside when the two cars overlap lengthwise (centres less than a car length apart) and it is no
/// further than [`max_side_distance`](Self::max_side_distance) to the side; it stays alongside until the gap is clearly
/// open (hysteresis on both), and "clear" waits [`CLEAR_SETTLE_SECONDS`](Self::CLEAR_SETTLE_SECONDS) so a car hovering
/// at your rear wheel does not make "clear, car left, clear". A new overlap is called on the frame it is seen, or the
/// frame before ([`LEAD_SECONDS`](Self::LEAD_SECONDS) of closing speed): at the app's 20 Hz that keeps the logic under
/// 100 ms. (From 22 to 23 October 2026 it looked 0.35 s ahead at each car's speed in your frame; in Le Mans Ultimate,
/// whose car positions jump, the same car came out left, right and left again within seconds, and the owner found it
/// no better than this: back to the overlap.)
///
/// Every car around you, where it is and how close, is the [`mirror`](Self::mirror): the HUD glows at its place on the
/// edge, yellow to red (23 October 2026, the owner; one glow per car since 28 October).
///
/// Slow and stopped cars are slow for where they are: the speed the field normally has at that point of the lap is
/// learned as the race goes, so a car at the apex of a hairpin while you are still braking for it is not "slow".
///
/// Pure logic, fed one frame at a time (live, or a simulated field: tools/spotter-sim). The caller speaks the calls,
/// before every other coach (CoachingEngine.Spotter.cs).
#[derive(Debug, Clone)]
pub struct RaceSpotter {
    // ── the geometry ──
    /// Length of a car (m), centre to centre for an overlap. A kart: [`for_car`](Self::for_car).
    pub car_length: f32,
    pub car_width: f32,
    pub enabled: SpotterCalls,

    cars: CarTable,
    called: SpotterSides,
    raw: SpotterSides,
    raw_since: f64,
    last_side_call: f64,
    /// When the overlap of the current called state began.
    side_since: f64,
    still_said: i32,
    last_hazard_call: f64,
    last_faster_call: f64,
    race_started_at: f64,
    first_frame_at: f64,
    own_slow_since: f64,
    recovering_until: f64,
    track: TrackKnowledge,
    mirror: Vec<MirrorCar>,
}

impl Default for RaceSpotter {
    fn default() -> Self {
        Self::new()
    }
}

impl RaceSpotter {
    /// Further above or below than this is another level (Suzuka's crossover).
    pub const MAX_HEIGHT_DIFFERENCE: f32 = 4.0;
    /// Lengthwise the overlap must be open this much (m) before the car has gone: little, so "clear" is quick ...
    pub const LENGTH_HYSTERESIS: f32 = 0.1;
    /// ... and the hysteresis is on the way back instead: a car that went less than
    /// [`RETURN_SECONDS`](Self::RETURN_SECONDS) ago is alongside again only this much (m) into the overlap.
    pub const RETURN_MARGIN: f32 = 0.15;
    pub const RETURN_SECONDS: f64 = 1.0;
    /// An overlap less deep than this (m) must show in two frames running before it is called.
    pub const EDGE_DEPTH: f32 = 0.2;
    pub const SIDE_HYSTERESIS: f32 = 0.2;
    /// A new overlap is looked for this far ahead in time, at the closing speed: the frame before it is reached.
    pub const LEAD_SECONDS: f64 = 0.06;
    /// How close a car is for the mirror: by the room between the two cars' bodies, lengthwise against this many
    /// metres behind you and ahead of you, sideways against [`MIRROR_SIDE_REACH`](Self::MIRROR_SIDE_REACH); nothing
    /// past them. (Until 28 October 2026 a car beside you glowed from 3 m before the overlap and 2.3 car widths out
    /// only: the owner, "3 metres to the sides is not enough". Now a car in the next lane shows faintly from about 15
    /// m back, yellow from about 10 m.) Ahead reaches less far: you see that traffic through the windscreen.
    pub const MIRROR_BEHIND_REACH: f32 = 16.0;
    pub const MIRROR_AHEAD_REACH: f32 = 10.0;
    pub const MIRROR_SIDE_REACH: f32 = 5.0;
    /// With this little room between the bodies (m) a car is fully red: lengthwise, and the space between the sides.
    pub const MIRROR_RED_LENGTH: f32 = 1.0;
    pub const GLOW_RED_ROOM: f32 = 0.3;
    /// How fast the glow grows as the room closes: 1 - room share to this power (a metre between the sides is orange,
    /// two metres yellow, a car following 5 m back between).
    pub const MIRROR_CURVE: f32 = 1.8;
    /// Fast traffic from far off (the owner, 26 October 2026: "from 15 or even 100 metres, very fast traffic coming up
    /// should glow yellow, so you can see whether it goes by on the left or the right"): a car in your lane or the
    /// next one ([`GLOW_APPROACH_LANES`](Self::GLOW_APPROACH_LANES) car widths to either side), up to
    /// `GLOW_APPROACH_METRES` away, glows from [`GLOW_APPROACH_SECONDS`](Self::GLOW_APPROACH_SECONDS) to contact at
    /// the speed it closes (at least [`GLOW_APPROACH_MIN_CLOSING`](Self::GLOW_APPROACH_MIN_CLOSING)), yellow at once
    /// and red at [`GLOW_APPROACH_RED_SECONDS`](Self::GLOW_APPROACH_RED_SECONDS), where it is: left or right of you.
    pub const GLOW_APPROACH_METRES: f32 = 100.0;
    pub const GLOW_APPROACH_SECONDS: f32 = 4.0;
    pub const GLOW_APPROACH_RED_SECONDS: f32 = 0.5;
    pub const GLOW_APPROACH_MIN_CLOSING: f32 = 2.0;
    pub const GLOW_APPROACH_LANES: f32 = 2.5;
    /// The fast-traffic glow fades in and out over the edge of where it applies instead of switching (27 Oct 2026,
    /// RaceRoom: "the glow pulses sometimes"): a car closing at about `GLOW_APPROACH_MIN_CLOSING` or about
    /// `GLOW_APPROACH_SECONDS` away went on and off from one frame to the next. Over this many metres to the side ...
    pub const GLOW_EDGE_METRES: f32 = 0.5;
    /// ... this much closing speed (m/s) and this many seconds to contact.
    pub const GLOW_EDGE_CLOSING: f32 = 1.0;
    pub const GLOW_EDGE_SECONDS: f32 = 1.0;
    /// The fast-traffic glow follows the closing speed over this long (s), not the last few frames (28 Oct 2026, the
    /// owner after RaceRoom Imola: "it still overreacts to the relative speed"): a car behind that brakes a few metres
    /// later than you closes 10 m/s for a second and then drops back, and that is no fast traffic.
    pub const CLOSING_SLOW_SECONDS: f32 = 0.8;
    /// How far the glow's size reaches ([`mirror_near`](Self::mirror_near)): lengthwise and sideways (m between the
    /// bodies). The owner, 28 October 2026: "the spotter glow needs to get bigger as the car gets closer"; until then
    /// the size followed the strength, so fast traffic far back was as big as a car a few metres off.
    pub const NEAR_REACH: f32 = 30.0;
    pub const NEAR_SIDE_REACH: f32 = 8.0;
    /// The relative speed is smoothed over a few frames: from positions 50 ms apart a few centimetres are a metre a
    /// second.
    const VELOCITY_SMOOTHING: f32 = 0.4;
    /// A car going by this much faster or slower (m/s) is not "alongside": a stopped car, a car in a slow zone. The
    /// hazard calls cover those.
    pub const MAX_PASSING_SPEED: f32 = 15.0;
    /// The player slower than this (a standing start, a spin): nothing is called for the sides.
    pub const MIN_PLAYER_SPEED: f32 = 8.0;

    // ── the timing ──
    /// Fewer cars alongside (a clear, three wide to one side) must hold this long before it is said. At 0.1 s a car
    /// hovering at the edge of the overlap was "car left, clear, car left, clear" within a second, and three wide
    /// flickered with one side five times in a second: "the spotter audio is broken" (voice note, LMU Monza, 23
    /// October). At 0.5 s spotter-sim with 0.3-0.4 m of position noise has a half to a quarter of the same-side flips
    /// (20 to 5, 31 to 10); car calls are not later.
    pub const CLEAR_SETTLE_SECONDS: f64 = 0.5;
    /// "Still there" after this long with a side still taken since the last side call.
    pub const STILL_THERE_SECONDS: f64 = 3.0;
    /// Side by side for long (two by two behind the safety car, a long battle): "still there" at most this often in a
    /// row, then quiet until the sides change.
    pub const MAX_STILL_THERE: i32 = 4;
    /// A car not seen for this long is forgotten (left the session, a frame without it).
    const FORGET_SECONDS: f64 = 1.0;

    // ── the hazards ──
    /// m/s, 18 km/h.
    pub const STOPPED_SPEED: f32 = 5.0;
    /// Slow: below this share of the speed the field has at that point, and at least
    /// [`SLOW_MARGIN`](Self::SLOW_MARGIN) under it.
    pub const SLOW_SHARE: f32 = 0.5;
    /// m/s.
    pub const SLOW_MARGIN: f32 = 15.0;
    /// A slow or stopped car must stay so this long: a car that brakes hard for a moment is not one.
    pub const HAZARD_SETTLE_SECONDS: f64 = 0.6;
    /// Called when it is this many seconds away at the closing speed, or nearer than
    /// [`HAZARD_MIN_RANGE`](Self::HAZARD_MIN_RANGE).
    pub const HAZARD_WARN_SECONDS: f64 = 7.0;
    pub const HAZARD_MIN_RANGE: f32 = 120.0;
    pub const HAZARD_MAX_RANGE: f32 = 600.0;
    /// Two or more slow or stopped cars this close together (m) are an accident.
    pub const ACCIDENT_SPREAD: f32 = 80.0;
    /// The same car is not called again for this long.
    pub const HAZARD_PER_CAR_SECONDS: f64 = 30.0;
    /// This many slow cars at once (or a third of the field) is a caution, a safety car or the start: no hazard calls.
    pub const CAUTION_CARS: i32 = 4;
    const BIN_METRES: f32 = 25.0;
    const BIN_SAMPLES_NEEDED: i32 = 15;
    /// A slow car further than this (m) to the side of where the field drives is not on the track: on the pit-entry
    /// road, or out in the run-off. At Monza (LMU, 23 October) "slow car ahead" was said for two cars on the pit-entry
    /// road, which LMU marks as in the pits only from the pit-lane line on: "that slow car is in the pit".
    pub const OFF_LINE_METRES: f32 = 10.0;
    /// A car at pit speed this far (m) before that point is on its way in, not a slow car on the track.
    pub const PIT_APPROACH_METRES: f32 = 400.0;
    // m/s: 29-115 km/h, the pit limiters and the braking towards them
    pub const PIT_SPEED_MIN: f32 = 8.0;
    pub const PIT_SPEED_MAX: f32 = 32.0;

    // ── the pits ──
    /// Pit calls for the cars this many places ahead or behind in your class.
    pub const PIT_PLACES: i32 = 2;
    /// A car coming out of the pits this close on the track (m) is called whatever its place.
    pub const PIT_EXIT_NEAR: f32 = 250.0;
    /// A pit state must hold this long (AMS2 flips pit modes for a frame on a teleport).
    pub const PIT_SETTLE_SECONDS: f64 = 1.0;
    /// The start of a race: no pit calls (pit-lane starters, the garage).
    pub const PIT_QUIET_AFTER_START: f64 = 20.0;

    // ── faster cars behind ──
    // The gap is in time, at timing points every TIMING_METRES: the time since you passed the point the other car
    // passes now. In metres it shrinks in every slow corner (the car behind is still fast while you are already slow),
    // and a car of the same pace was "closing 10 m/s" once a lap at the same hairpin (spotter-sim, 18 October).
    /// Called when the car behind is this close in time ...
    pub const FASTER_WARN_SECONDS: f64 = 2.0;
    /// ... and not nearer than this: then it is (nearly) alongside and the side calls take it.
    pub const FASTER_MIN_SECONDS: f64 = 0.15;
    /// Gaining at least this many seconds per second (0.05: 5% quicker), measured over the last
    /// [`CLOSING_WINDOW`](Self::CLOSING_WINDOW) ...
    pub const FASTER_CLOSING: f32 = 0.05;
    pub const CLOSING_WINDOW: f64 = 3.0;
    /// ... and at that rate it reaches you within this long: a car a second back gaining 3% is half a minute away, not
    /// news yet.
    pub const FASTER_CATCH_SECONDS: f64 = 6.0;
    /// ... and a car of your own class racing you for the place only when it is this much quicker than your normal
    /// pace (fresh tyres against your old ones, a far quicker driver): a battle for position is the commentary's and
    /// Jack's, not "faster car", and a car that gains because you went off is no faster car either.
    pub const FASTER_CLOSING_ANY: f32 = 0.2;
    const TIMING_METRES: f32 = 10.0;
    /// Further behind than this (m), or past you, and the next approach of that car is a new one.
    pub const FASTER_RESET_GAP: f32 = 400.0;
    /// Two faster-car calls at least this far apart (a train of prototypes is one call).
    pub const FASTER_GAP_SECONDS: f64 = 8.0;
    // "Faster" is against the player's normal pace at the place the other car is, not against what the player did
    // there this lap: after an off, a spin or a slow car in the way every car behind gains on you, and Max called them
    // all (22 October 2026, the owner; 42 of the 174 calls of 18-21 October came while the player was below 85% of
    // their own pace there).
    /// The player's own speed at a timing point counts as their normal pace after this many passes; before that the
    /// field's usual speed there stands in.
    pub const OWN_PASSES_NEEDED: i32 = 2;
    /// Slower than this share of the own pace at a point is no normal driving there (an off, a spin, a car in the
    /// way): not learned. Three such passes in a row and the pace there has changed (rain, damage).
    pub const OWN_SLOW_SHARE: f32 = 0.8;
    /// Another class is a faster class (the "faster LMDh" line) when its cars go at least this much quicker than the
    /// player's pace and the player's own class; a slower class that happens to catch you is a plain "faster car".
    pub const FASTER_CLASS_MARGIN: f32 = 0.03;
    /// No faster-car calls in the first this many seconds of a session: what the player's pace and the field's are is
    /// not known yet (the out-lap, the start).
    pub const FASTER_QUIET_SECONDS: f64 = 30.0;
    /// While the player recovers from an off, a spin or a slow rejoin (below `OWN_SLOW_SHARE` of their own pace where
    /// they are, for at least [`RECOVERING_AFTER_SECONDS`](Self::RECOVERING_AFTER_SECONDS)) and this long after (the
    /// closing window still holds the slow stretch), the spotter says nothing about cars behind: the sides call
    /// whoever comes by.
    pub const RECOVERY_SECONDS: f64 = Self::CLOSING_WINDOW;
    pub const RECOVERING_AFTER_SECONDS: f64 = 0.5;

    pub fn new() -> Self {
        RaceSpotter {
            car_length: 4.7,
            car_width: 1.9,
            enabled: SpotterCalls::All,
            cars: CarTable::default(),
            called: SpotterSides::Clear,
            raw: SpotterSides::Clear,
            raw_since: 0.0,
            last_side_call: f64::NEG_INFINITY,
            side_since: 0.0,
            still_said: 0,
            last_hazard_call: f64::NEG_INFINITY,
            last_faster_call: f64::NEG_INFINITY,
            race_started_at: f64::NAN,
            first_frame_at: f64::NAN,
            own_slow_since: f64::NAN,
            recovering_until: f64::NEG_INFINITY,
            track: TrackKnowledge::default(),
            mirror: Vec::new(),
        }
    }

    /// Further to the side than this (centre to centre) is not alongside: a lane and a half.
    pub fn max_side_distance(&self) -> f32 {
        self.car_width * 2.3
    }

    /// Closer to the side than this (centre to centre) the car is in line, ahead or behind, not alongside: with an
    /// overlap as well the two would be in the same place (contact, a teleport, a glitch).
    pub fn min_side_distance(&self) -> f32 {
        self.car_width * 0.7
    }

    /// For the logs and tools/spotter-sim: where the field enters the pits, NaN until seen.
    pub fn pit_entry(&self) -> f32 {
        self.track.pit_entry
    }

    /// A car is alongside now (as called): the other coaches hold their lines.
    pub fn alongside(&self) -> bool {
        self.called != SpotterSides::Clear
    }

    /// The spotter's mirror this frame: every car around you that is close enough to see (the window's glow,
    /// MainWindow.SpotterGlow.cs), whatever is called.
    ///
    /// The owner, 28 October 2026, after RaceRoom: the glow still flickered, "it sometimes looks like there are two
    /// glow effects going on at the same time", and "I want to be able to use the spotter glow as a mirror that shows
    /// traffic around me". Until then each of the HUD's four edges showed the one nearest car for that edge: a car
    /// behind and to the side lit the bottom and the side edge at once, a car coming alongside went out on one edge
    /// and came up on the other, and two cars on one edge took the glow from each other. Now every car is one glow of
    /// its own, at its place round the edge ([`mirror_point`](Self::mirror_point)), as strong as it is close
    /// ([`mirror_strength`](Self::mirror_strength)).
    pub fn mirror(&self) -> &[MirrorCar] {
        &self.mirror
    }

    /// The sides as last called.
    pub fn state(&self) -> SpotterSides {
        self.called
    }

    pub fn reset(&mut self) {
        self.cars.clear();
        self.called = SpotterSides::Clear;
        self.raw = SpotterSides::Clear;
        self.mirror = Vec::new();
        self.last_side_call = f64::NEG_INFINITY;
        self.last_hazard_call = f64::NEG_INFINITY;
        self.last_faster_call = f64::NEG_INFINITY;
        self.race_started_at = f64::NAN;
        self.first_frame_at = f64::NAN;
        self.own_slow_since = f64::NAN;
        self.recovering_until = f64::NEG_INFINITY;
        self.track = TrackKnowledge::default();
    }

    /// Car size: a kart is about 1.9 by 1.4 m, everything else about 4.7 by 1.9.
    pub fn for_car(&mut self, kart: bool) {
        if kart {
            self.car_length = 1.9;
            self.car_width = 1.4;
        } else {
            self.car_length = 4.7;
            self.car_width = 1.9;
        }
    }

    /// One frame of the player's own live driving. `now` in seconds on any clock that runs with the game. The player
    /// is found in the field by name, or else as the car at the player's position.
    ///
    /// A game that gives the other cars as positions only (`TelemetryData::other_cars`, Assetto Corsa EVO): for those
    /// the sides are called and nothing else. A slow car, a faster car and the pits need where a car is on the lap,
    /// its class and its name, and none of that is given.
    pub fn update(&mut self, t: &TelemetryData, now: f64) -> Vec<SpotterCall> {
        let mut calls = Vec::new();
        self.mirror = Vec::new();
        let nameless = t.participants.len() < 2 && !t.other_cars.is_empty();
        let positions_only: Vec<ParticipantData>;
        let field: &[ParticipantData] = if nameless {
            positions_only = t
                .other_cars
                .iter()
                .map(|c| ParticipantData { is_active: true, world_position: [c.x, c.y, c.z], ..Default::default() })
                .collect();
            &positions_only
        } else {
            &t.participants
        };
        if field.len() < if nameless { 1 } else { 2 } {
            self.quiet();
            return calls;
        }

        // Not in the field (the others only), so not looked for: by position the nearest car in contact would be
        // "you".
        let me: i32 = if nameless { -1 } else { Self::player_index(t) };
        let pos = t.world_position;

        if self.first_frame_at.is_nan() {
            self.first_frame_at = now;
        }
        let race = t.session_state == SessionState::Race;
        let racing = race && t.race_state == RaceState::Racing;
        if racing && self.race_started_at.is_nan() {
            self.race_started_at = now;
        } else if !racing && t.race_state != RaceState::Finished {
            self.race_started_at = f64::NAN;
        }

        if t.track_length > 100.0 && (t.track_length - self.track.track_length).abs() > 1.0 {
            self.track.new_track(t.track_length);
        }

        let player_in_pit = matches!(t.pit_mode, PitMode::DrivingIntoPits | PitMode::InPit | PitMode::InGarage);
        let (fx, fz, have_heading) = Self::heading(t);
        let player_speed = t.speed;

        let my_point = self.track.timing_point(t.lap_distance);
        if my_point >= 0 && !player_in_pit {
            self.track.passed_at[my_point as usize] = now;
        }
        self.track.learn_own(
            my_point,
            player_speed,
            !player_in_pit
                && t.session_state != SessionState::FormationLap
                && matches!(t.yellow_flag_state, YellowFlagState::NoFlag | YellowFlagState::Invalid),
        );
        // Your own off, spin or slow rejoin: well below your own pace where you are (a moment of early braking is not
        // one)
        let own_slow = !player_in_pit
            && my_point >= 0
            && self.track.own_passes[my_point as usize] >= Self::OWN_PASSES_NEEDED
            && player_speed < self.track.own_speed[my_point as usize] * Self::OWN_SLOW_SHARE;
        if !own_slow {
            self.own_slow_since = f64::NAN;
        } else if self.own_slow_since.is_nan() {
            self.own_slow_since = now;
        } else if now - self.own_slow_since >= Self::RECOVERING_AFTER_SECONDS {
            self.recovering_until = now + Self::RECOVERY_SECONDS;
        }

        // Left is where the cross product says, in a world that is not the mirror image of AMS2's
        let left_sign: f32 = if t.world_mirrored { -1.0 } else { 1.0 };
        // The mirror fades in as the player gets going (a standing start: the grid all round is no traffic to watch)
        let mirror_share = fade(player_speed, Self::MIN_PLAYER_SPEED - 3.0, Self::MIN_PLAYER_SPEED);
        let mut mirror: Vec<MirrorCar> = Vec::new();
        let mut seen: HashSet<String> = HashSet::new();
        let (car_length, max_side, min_side) = (self.car_length, self.max_side_distance(), self.min_side_distance());
        for (i, p) in field.iter().enumerate() {
            if i as i32 == me || !p.is_active || (!nameless && p.name.is_empty()) {
                continue;
            }
            // The game's own id for the car where it gives one: RaceRoom lists the field in race order, so by its
            // place in the list a car became another one whenever two cars anywhere swapped places, and lost its
            // overlap, its speed in your frame and its glow for that moment (28 October 2026, the glow flickered in
            // RaceRoom)
            let key = if nameless {
                format!("#{}", t.other_cars[i].id)
            } else if !p.vehicle_id.is_empty() {
                p.vehicle_id.clone()
            } else {
                format!("{}#{}", p.name, i)
            };
            seen.insert(key.clone());
            let slot = self.cars.slot_or_insert(&key, now);
            let (car_len, car_wid) = (self.car_length, self.car_width);
            let car = self.cars.car_mut(slot);
            car.last_seen = now;
            car.name = if nameless { format!("car {}", i + 1) } else { p.name.clone() };

            let other_in_pit = p.pit_mode != PitMode::None;
            // How far it went along the lap since the last frame (NaN: not seen just before); its speed is the game's,
            // or else from that
            let mut moved = f32::NAN;
            let moved_for = now - car.last_lap_distance_at;
            if !car.last_lap_distance.is_nan() && moved_for > 0.0 && moved_for < 0.5 {
                moved = p.current_lap_distance - car.last_lap_distance;
                if self.track.track_length > 0.0 && moved < -self.track.track_length / 2.0 {
                    moved += self.track.track_length;
                }
            }
            let mut speed = p.speed;
            if speed <= 0.0 && !moved.is_nan() {
                speed = f32::max(0.0, moved / moved_for as f32);
            }
            car.last_lap_distance = p.current_lap_distance;
            car.last_lap_distance_at = now;
            car.speed = speed;

            let (rx, rz, ry) =
                (p.world_position[0] - pos[0], p.world_position[2] - pos[2], p.world_position[1] - pos[1]);

            // ── alongside ──
            if have_heading {
                let lon = fx * rx + fz * rz;
                let lat = (fx * rz - fz * rx) * left_sign; // > 0: left (see the summary)
                // How it moves in your frame: from where it was in your frame of the last frame, so a car side by side
                // with you through a corner stays where it is (your turning is not its speed). Smoothed over a few
                // frames.
                let dt = now - car.rel_at;
                if !car.rel_at.is_nan() && dt > 0.005 && dt < 0.5 {
                    let (v_lon, v_lat) = ((lon - car.prev_lon) / dt as f32, (lat - car.prev_lat) / dt as f32);
                    if v_lon.abs() > 80.0 || v_lat.abs() > 40.0 {
                        // a teleport
                        car.v_lon = 0.0;
                        car.v_lat = 0.0;
                        car.tracked = 0;
                    } else {
                        let k = if car.tracked == 0 { 1.0 } else { Self::VELOCITY_SMOOTHING };
                        car.v_lon += (v_lon - car.v_lon) * k;
                        car.v_lat += (v_lat - car.v_lat) * k;
                        car.tracked += 1;
                    }
                } else if car.rel_at.is_nan() || dt >= 0.5 {
                    car.v_lon = 0.0;
                    car.v_lat = 0.0;
                    car.tracked = 0;
                }
                car.closing = if lon < 0.0 { car.v_lon } else { -car.v_lon };
                if car.tracked == 0 {
                    car.closing_slow = 0.0;
                } else if dt > 0.0 && dt < 0.5 {
                    car.closing_slow +=
                        (car.closing - car.closing_slow) * (1.0 - (-(dt as f32) / Self::CLOSING_SLOW_SECONDS).exp());
                }
                let level = ry.abs() < Self::MAX_HEIGHT_DIFFERENCE;
                // A car known by its position only has no speed of its own: how fast it goes by in your frame stands
                // in
                let passing = if nameless { car.v_lon.abs() } else { (speed - player_speed).abs() };
                let eligible = level
                    && !other_in_pit
                    && !player_in_pit
                    && player_speed >= Self::MIN_PLAYER_SPEED
                    && passing < Self::MAX_PASSING_SPEED;
                let (abs_lon, abs_lat) = (lon.abs(), lat.abs());
                let side_now = abs_lat >= min_side && abs_lat <= max_side;
                // A car that has just gone must come back properly: one hovering at the rear wheel is no "clear, car
                // left, clear"
                let overlap =
                    if now - car.left_at < Self::RETURN_SECONDS { car_length - Self::RETURN_MARGIN } else { car_length };
                // In the mirror at any speed (a slow car you close on is the one to see, a fast one going by is
                // traffic too)
                if level && !other_in_pit && !player_in_pit && mirror_share > 0.0 {
                    let strength =
                        mirror_strength_for(car_len, car_wid, lon, lat, car.closing_slow) * mirror_share;
                    if strength > 0.01 {
                        mirror.push(MirrorCar {
                            key: key.clone(),
                            lon,
                            lat,
                            strength,
                            near: mirror_near_for(car_len, car_wid, lon, lat) * mirror_share,
                        });
                    }
                }

                if car.alongside {
                    if !eligible
                        || abs_lon > car_length + Self::LENGTH_HYSTERESIS
                        || abs_lat > max_side + Self::SIDE_HYSTERESIS
                        || abs_lat < min_side
                    {
                        car.alongside = false;
                        car.left_at = now;
                    } else {
                        car.lat = lat;
                        car.lon = lon;
                    }
                } else if eligible && side_now {
                    let soon =
                        if car.closing > 1.0 { abs_lon - car.closing * Self::LEAD_SECONDS as f32 } else { abs_lon };
                    // Right at the edge it must be there two frames running (a few centimetres of noise are no car
                    // alongside); clearly inside, at once.
                    let inside = soon < overlap;
                    car.edge_frames = if inside && soon > overlap - Self::EDGE_DEPTH { car.edge_frames + 1 } else { 0 };
                    if inside && (soon <= overlap - Self::EDGE_DEPTH || car.edge_frames >= 2) {
                        car.alongside = true;
                        car.side = if lat > 0.0 { 1 } else { -1 };
                        car.lat = lat;
                        car.lon = lon;
                        car.alongside_since = now;
                    }
                }
                car.prev_lon = lon;
                car.prev_lat = lat;
                car.rel_at = now;
            } else {
                car.alongside = false;
            }

            // Known by its position only: the sides are all there is for it
            if nameless {
                continue;
            }

            // ── how far behind on the track, and how fast it comes ──
            let track_length = self.track.track_length;
            if track_length > 0.0 {
                let mut behind = t.lap_distance - p.current_lap_distance;
                if behind > track_length / 2.0 {
                    behind -= track_length;
                }
                if behind < -track_length / 2.0 {
                    behind += track_length;
                }
                // In time: since you passed the point where it is now (only for a car a little behind you on the
                // track)
                let point = self.track.timing_point(p.current_lap_distance);
                let time_behind = if behind > 0.0
                    && behind < Self::FASTER_RESET_GAP
                    && point >= 0
                    && !self.track.passed_at[point as usize].is_nan()
                {
                    (now - self.track.passed_at[point as usize]) as f32
                } else {
                    f32::NAN
                };
                let history = &mut car.gap_history;
                // A jump (a teleport, the pits, a frame lost for long) starts the history over
                if other_in_pit
                    || time_behind.is_nan()
                    || time_behind > 30.0
                    || history.back().is_some_and(|&(at, gap)| now - at > 0.5 || (gap - time_behind).abs() > 3.0)
                {
                    history.clear();
                }
                if !time_behind.is_nan() && time_behind <= 30.0 {
                    history.push_back((now, time_behind));
                }
                while history.len() > 2 && history.front().is_some_and(|&(at, _)| now - at > Self::CLOSING_WINDOW) {
                    history.pop_front();
                }
                car.closing_behind = match history.front() {
                    Some(&(at, gap)) if history.len() >= 2 && now - at >= Self::CLOSING_WINDOW * 0.8 => {
                        (gap - time_behind) / (now - at) as f32
                    }
                    _ => 0.0,
                };
                car.time_behind = time_behind;
                car.gap_behind = behind;
                if behind > Self::FASTER_RESET_GAP || behind < -10.0 || other_in_pit {
                    car.faster_said = false;
                }

                // Its pace against the player's normal pace where it is: the time the player normally takes for the
                // metres it covered, per second. Not what the player did there this lap: an off of yours makes nobody
                // faster.
                let normal = self.track.normal_speed_at(p.current_lap_distance);
                if other_in_pit
                    || moved.is_nan()
                    || moved < -5.0
                    || moved as f64 > moved_for * 120.0
                    || normal.is_nan()
                    || normal < 5.0
                {
                    car.pace_history.clear();
                } else {
                    car.normal_clock += (f32::max(0.0, moved) / normal) as f64;
                    car.pace_history.push_back((now, car.normal_clock));
                    while car.pace_history.len() > 2
                        && car.pace_history.front().is_some_and(|&(at, _)| now - at > Self::CLOSING_WINDOW)
                    {
                        car.pace_history.pop_front();
                    }
                    // The class's pace: its cars going normally (not slow, not just out of the pits)
                    if car.slow_since.is_nan() && now - car.left_pits_at > 20.0 && speed > Self::MIN_PLAYER_SPEED {
                        let sum = self.track.class_pace.entry(p.car_class.clone()).or_insert((0.0, 0.0));
                        *sum = (sum.0 + (speed / normal) as f64 * moved_for, sum.1 + moved_for);
                    }
                }
                car.pace_gain = match car.pace_history.front() {
                    Some(&(at, clock)) if car.pace_history.len() >= 2 && now - at >= Self::CLOSING_WINDOW * 0.8 => {
                        ((car.normal_clock - clock) / (now - at)) as f32 - 1.0
                    }
                    _ => f32::NAN,
                };
            }

            // ── the speed the field has here, and slow cars ──
            if !other_in_pit {
                self.track.learn(p.current_lap_distance, speed, &p.world_position);
            }
            let pit_now = matches!(
                p.pit_mode,
                PitMode::DrivingIntoPits
                    | PitMode::InPit
                    | PitMode::InGarage
                    | PitMode::DrivingOutOfPits
                    | PitMode::DrivingOutOfGarage
            );
            if pit_now != car.pit_candidate {
                if !pit_now {
                    car.left_pits_at = now;
                } else if matches!(p.pit_mode, PitMode::DrivingIntoPits | PitMode::InPit) {
                    self.track.pit_entry = p.current_lap_distance;
                }
                car.pit_candidate = pit_now;
                car.pit_candidate_since = now;
            }
            // A car just out of the pits is still getting up to speed: that is the pit-out call, not a slow car
            let slow = !other_in_pit
                && now - car.left_pits_at > 20.0
                && self.track.is_slow_here(p.current_lap_distance, speed)
                && !self.track.off_the_line(p.current_lap_distance, &p.world_position)
                && !self.track.on_pit_approach(p.current_lap_distance, speed);
            if slow {
                if car.slow_since.is_nan() {
                    car.slow_since = now;
                }
            } else {
                car.slow_since = f64::NAN;
            }

            // ── the pits ──
            if now - car.pit_candidate_since >= Self::PIT_SETTLE_SECONDS {
                // The first settled state of a car is where it is, not a change (the app started with cars in the
                // pits)
                if !car.pit_seen {
                    car.pit_seen = true;
                    car.in_pit = car.pit_candidate;
                } else if car.in_pit != car.pit_candidate {
                    car.in_pit = car.pit_candidate;
                    Self::pit_call(
                        self.enabled,
                        self.race_started_at,
                        self.track.track_length,
                        t,
                        field,
                        i,
                        me,
                        car,
                        now,
                        &mut calls,
                    );
                }
            }
        }
        self.cars.remove_where(|key, car| !seen.contains(key) && now - car.last_seen > Self::FORGET_SECONDS);
        self.mirror = mirror;

        self.side_calls(now, &mut calls);
        if nameless {
            return calls;
        }
        self.hazard_calls(t, field, now, player_in_pit, &mut calls);
        self.faster_calls(t, field, me, now, player_in_pit, &mut calls);
        calls
    }

    /// No field this frame: a side that was taken is let go quietly (no "clear" for a car we lost).
    fn quiet(&mut self) {
        for c in self.cars.values_mut() {
            c.alongside = false;
        }
        self.called = SpotterSides::Clear;
        self.raw = SpotterSides::Clear;
        self.mirror = Vec::new();
    }

    /// How close a car is for the mirror, 0 to 1, from where it is (m from the middle of your car: `lon` ahead, `lat`
    /// to the left) and how fast it comes closer (`closing`, m/s in your frame).
    ///  - Near: the room between the two bodies, lengthwise against `MIRROR_BEHIND_REACH` or `MIRROR_AHEAD_REACH` and
    ///    sideways against `MIRROR_SIDE_REACH`, together (a car diagonally behind is further than one straight behind
    ///    at the same length): a metre between the sides is orange, two metres yellow, `GLOW_RED_ROOM` red; in your
    ///    line 5 m back yellow, `MIRROR_RED_LENGTH` red.
    ///  - Coming fast from behind: yellow from `GLOW_APPROACH_SECONDS` to contact, red as it arrives (from up to
    ///    `GLOW_APPROACH_METRES`, in your lane or the next). Not ahead (28 October 2026, the owner after RaceRoom
    ///    Imola: it overreacted "when there are cars far in front hard braking for a corner": a car 80 m ahead braking
    ///    20 m/s harder than you is "4 s to contact", but you brake too; traffic ahead you see through the
    ///    windscreen).
    ///
    /// No step anywhere: every edge of where a part applies fades.
    pub fn mirror_strength(&self, lon: f32, lat: f32, closing: f32) -> f32 {
        mirror_strength_for(self.car_length, self.car_width, lon, lat, closing)
    }

    /// How near a car is by distance only, 0 (`NEAR_REACH` m lengthwise or `NEAR_SIDE_REACH` m sideways between the
    /// bodies) to 1 (touching): the glow's size, while [`mirror_strength`](Self::mirror_strength) gives its colour.
    /// Fast traffic far back is a small yellow glow that grows as it comes.
    pub fn mirror_near(&self, lon: f32, lat: f32) -> f32 {
        mirror_near_for(self.car_length, self.car_width, lon, lat)
    }

    /// Where a car shows in the mirror: a point on the HUD's edge, X from -1 (the left edge) to 1 (the right), Y from
    /// -1 (the bottom: behind you) to 1 (the top: ahead). It is the direction from the middle of your car to the
    /// other's, with a car width sideways counting as much as a car length lengthwise: a car alongside is on the side
    /// edge (its nose high when it is ahead of yours), one a few metres back round the corner on the bottom edge, and
    /// further back nearer the middle. Past 10 m the distance counts less and less, so fast traffic 60 m back still
    /// shows on the side it comes by. A car moving round you moves round the edge without a jump.
    pub fn mirror_point(&self, lon: f32, lat: f32) -> (f32, f32) {
        let d = lon.abs();
        let along = if d <= 10.0 { d } else { 10.0 + 4.0 * (1.0 + (d - 10.0) / 4.0).ln() };
        let (x, y) = (-lat / self.car_width, sign(lon) * along / self.car_length);
        let m = f32::max(x.abs(), y.abs());
        if m < 1e-4 {
            return (if lat >= 0.0 { -1.0 } else { 1.0 }, 0.0);
        }
        (x / m, y / m)
    }

    fn player_index(t: &TelemetryData) -> i32 {
        let field = &t.participants;
        if !t.player_name.is_empty() {
            for (i, p) in field.iter().enumerate() {
                if p.is_active && p.name == t.player_name {
                    return i as i32;
                }
            }
        }
        // No name (or a name the game spells otherwise): the car where the player is.
        let mut best = -1;
        let mut best_d = 4.0f32; // 2 m
        let pos = t.world_position;
        for (i, p) in field.iter().enumerate() {
            if !p.is_active {
                continue;
            }
            let w = p.world_position;
            let (dx, dy, dz) = (w[0] - pos[0], w[1] - pos[1], w[2] - pos[2]);
            let d = dx * dx + dy * dy + dz * dz;
            if d < best_d {
                best_d = d;
                best = i as i32;
            }
        }
        best
    }

    /// The player's direction of travel on the ground plane (unit), from the world velocity.
    fn heading(t: &TelemetryData) -> (f32, f32, bool) {
        let v = t.world_velocity;
        let len = (v[0] * v[0] + v[2] * v[2]).sqrt();
        if len < 2.0 {
            return (0.0, 0.0, false);
        }
        (v[0] / len, v[2] / len, true)
    }

    // ── sides ───────────────────────────────────────────────────────────────

    fn raw_sides(&self) -> SpotterSides {
        let left: Vec<&Car> = self.cars.values().filter(|c| c.alongside && c.side > 0).collect();
        let right: Vec<&Car> = self.cars.values().filter(|c| c.alongside && c.side < 0).collect();
        if !left.is_empty() && !right.is_empty() {
            return SpotterSides::ThreeWideMiddle;
        }
        // Two cars on one side, a lane apart (not two cars nose to tail, each half alongside): you are on the outside.
        if self.two_lanes(&left, self.called == SpotterSides::ThreeWideRight) {
            return SpotterSides::ThreeWideRight;
        }
        if self.two_lanes(&right, self.called == SpotterSides::ThreeWideLeft) {
            return SpotterSides::ThreeWideLeft;
        }
        if !left.is_empty() {
            return SpotterSides::Left;
        }
        if !right.is_empty() {
            return SpotterSides::Right;
        }
        SpotterSides::Clear
    }

    /// Who is alongside and where, for the log: "Visser 3.4 m left, 1.2 m ahead".
    fn describe(&self) -> String {
        let along: Vec<String> = self
            .cars
            .values()
            .filter(|c| c.alongside)
            .map(|c| {
                format!(
                    "{} {} m {}, {} m {}",
                    c.name,
                    fixed(c.lat.abs() as f64, 1),
                    if c.side > 0 { "left" } else { "right" },
                    fixed(c.lon.abs() as f64, 1),
                    if c.lon >= 0.0 { "ahead" } else { "behind" }
                )
            })
            .collect();
        if along.is_empty() {
            String::new()
        } else {
            format!(": {}", along.join(", "))
        }
    }

    /// Two cars side by side with each other are at least a car's width apart across; nearer than that they are nose
    /// to tail. Called three wide, it stays so until they are well under that (no "three wide, car left, three wide").
    fn two_lanes(&self, cars: &[&Car], already: bool) -> bool {
        if cars.len() < 2 {
            return false;
        }
        let max = cars.iter().map(|c| c.lat.abs()).fold(f32::NEG_INFINITY, f32::max);
        let min = cars.iter().map(|c| c.lat.abs()).fold(f32::INFINITY, f32::min);
        max - min > self.car_width * if already { 0.7 } else { 1.0 }
    }

    fn count(s: SpotterSides) -> i32 {
        match s {
            SpotterSides::Clear => 0,
            SpotterSides::Left | SpotterSides::Right => 1,
            _ => 2,
        }
    }

    fn has_left(s: SpotterSides) -> bool {
        matches!(s, SpotterSides::Left | SpotterSides::ThreeWideMiddle | SpotterSides::ThreeWideRight)
    }

    fn has_right(s: SpotterSides) -> bool {
        matches!(s, SpotterSides::Right | SpotterSides::ThreeWideMiddle | SpotterSides::ThreeWideLeft)
    }

    fn side_calls(&mut self, now: f64, calls: &mut Vec<SpotterCall>) {
        let raw = self.raw_sides();
        if raw != self.raw {
            self.raw = raw;
            self.raw_since = now;
        }
        if raw == self.called {
            if raw != SpotterSides::Clear
                && now - self.last_side_call >= Self::STILL_THERE_SECONDS
                && self.still_said < Self::MAX_STILL_THERE
            {
                self.last_side_call = now;
                self.still_said += 1;
                if self.enabled.has_flag(SpotterCalls::Sides) && self.enabled.has_flag(SpotterCalls::StillAndClear) {
                    calls.push(SpotterCall {
                        trigger: "spot_still_there",
                        driver: None,
                        why: format!("{:?} for {} s", raw, fixed(now - self.side_since, 1)),
                        kind: SpotterKind::Side,
                        since: self.side_since,
                    });
                }
            }
            return;
        }

        // More cars alongside (or another side): at once. Fewer: once it has held a moment.
        let fewer = Self::count(raw) < Self::count(self.called) || raw == SpotterSides::Clear;
        if fewer && now - self.raw_since < Self::CLEAR_SETTLE_SECONDS {
            return;
        }

        let before = self.called;
        self.called = raw;
        let since = if raw == SpotterSides::Clear {
            self.raw_since
        } else {
            let mut alongside = self.cars.values().filter(|c| c.alongside).map(|c| c.alongside_since).peekable();
            if alongside.peek().is_none() {
                now
            } else {
                alongside.fold(f64::NEG_INFINITY, f64::max)
            }
        };
        self.side_since = since;
        self.last_side_call = now;
        self.still_said = 0;
        if !self.enabled.has_flag(SpotterCalls::Sides) {
            return;
        }

        let mut trigger: &'static str = match raw {
            // three wide → one on the left
            SpotterSides::Left if Self::has_left(before) && before != SpotterSides::Clear => "spot_clear_right",
            SpotterSides::Right if Self::has_right(before) && before != SpotterSides::Clear => "spot_clear_left",
            SpotterSides::Left => "spot_car_left",
            SpotterSides::Right => "spot_car_right",
            SpotterSides::ThreeWideMiddle => "spot_three_wide_middle",
            SpotterSides::ThreeWideLeft => "spot_three_wide_left",
            SpotterSides::ThreeWideRight => "spot_three_wide_right",
            SpotterSides::Clear => match before {
                SpotterSides::Left => "spot_clear_left",
                SpotterSides::Right => "spot_clear_right",
                _ => "spot_clear",
            },
        };
        // Two on your right with you on the left, one of them gone: still a car right (not "clear left", there was
        // none).
        if raw == SpotterSides::Right && before == SpotterSides::ThreeWideLeft {
            trigger = "spot_car_right";
        }
        if raw == SpotterSides::Left && before == SpotterSides::ThreeWideRight {
            trigger = "spot_car_left";
        }
        if trigger.starts_with("spot_clear") && !self.enabled.has_flag(SpotterCalls::StillAndClear) {
            return;
        }
        calls.push(SpotterCall {
            trigger,
            driver: None,
            why: format!("{:?} -> {:?}{}", before, raw, self.describe()),
            kind: SpotterKind::Side,
            since,
        });
    }

    // ── slow cars, stopped cars, accidents ahead ───────────────────────────

    /// The usual speed at a point, or NaN when too little was seen there yet.
    pub fn usual_speed_at(&self, lap_distance: f32) -> f32 {
        self.track.usual_speed_at(lap_distance)
    }

    fn hazard_calls(
        &mut self,
        t: &TelemetryData,
        field: &[ParticipantData],
        now: f64,
        player_in_pit: bool,
        calls: &mut Vec<SpotterCall>,
    ) {
        let track_length = self.track.track_length;
        if !self.enabled.has_flag(SpotterCalls::Hazards) || track_length <= 0.0 || player_in_pit || t.speed < 12.0 {
            return;
        }
        // full-course yellow: all slow
        if !matches!(t.yellow_flag_state, YellowFlagState::NoFlag | YellowFlagState::Invalid) {
            return;
        }
        if t.session_state == SessionState::FormationLap {
            return;
        }
        if t.session_state == SessionState::Race
            && (self.race_started_at.is_nan() || now - self.race_started_at < 15.0)
        {
            return;
        }

        // (the car's place in the table, its place in the field, how far ahead)
        let mut slow: Vec<(usize, usize, f32)> = Vec::new();
        let mut slow_anywhere = 0;
        let range =
            (t.speed * Self::HAZARD_WARN_SECONDS as f32).clamp(Self::HAZARD_MIN_RANGE, Self::HAZARD_MAX_RANGE);
        let me = Self::player_index(t);
        for (i, p) in field.iter().enumerate() {
            if i as i32 == me {
                continue;
            }
            let Some(slot) = self.cars.slot_of(&format!("{}#{}", p.name, i)) else { continue };
            let car = self.cars.car(slot);
            if car.slow_since.is_nan() {
                continue;
            }
            slow_anywhere += 1;
            if now - car.slow_since < Self::HAZARD_SETTLE_SECONDS {
                continue;
            }
            let mut gap = p.current_lap_distance - t.lap_distance;
            if gap < 0.0 {
                gap += track_length;
            }
            if gap <= 2.0 || gap > range + Self::ACCIDENT_SPREAD {
                continue;
            }
            slow.push((slot, i, gap));
        }
        let active = field.iter().filter(|p| p.is_active).count() as i32;
        if slow_anywhere >= Self::CAUTION_CARS || (slow_anywhere >= 3 && slow_anywhere * 3 >= active) {
            return;
        }
        if slow.is_empty() || now - self.last_hazard_call < 5.0 {
            return;
        }

        // A car parked at the same place (retired at the side) is called twice, not every lap
        let mut fresh: Vec<(usize, usize, f32)> = slow
            .iter()
            .copied()
            .filter(|&(slot, i, gap)| {
                let car = self.cars.car(slot);
                gap <= range
                    && now - car.hazard_said_at >= Self::HAZARD_PER_CAR_SECONDS
                    && !(car.hazard_said_count >= 2
                        && (field[i].current_lap_distance - car.hazard_said_where).abs() < 100.0)
            })
            .collect();
        fresh.sort_by(|a, b| a.2.partial_cmp(&b.2).unwrap_or(std::cmp::Ordering::Equal));
        let Some(&nearest) = fresh.first() else { return };
        let group: Vec<(usize, usize, f32)> =
            slow.iter().copied().filter(|s| (s.2 - nearest.2).abs() <= Self::ACCIDENT_SPREAD).collect();
        let nearest_speed = self.cars.car(nearest.0).speed;
        let trigger = if group.len() >= 2 {
            "spot_accident_ahead"
        } else if nearest_speed < Self::STOPPED_SPEED {
            "spot_stopped_ahead"
        } else {
            "spot_slow_car_ahead"
        };
        let mut since = f64::NEG_INFINITY;
        for &(slot, i, _) in &group {
            let where_now = field[i].current_lap_distance;
            let car = self.cars.car_mut(slot);
            if !car.hazard_said_where.is_nan() && (where_now - car.hazard_said_where).abs() < 100.0 {
                car.hazard_said_count += 1;
            } else {
                car.hazard_said_count = 1;
            }
            car.hazard_said_where = where_now;
            car.hazard_said_at = now;
            since = f64::max(since, car.slow_since);
        }
        self.last_hazard_call = now;
        let since = since + Self::HAZARD_SETTLE_SECONDS;
        let name = &field[nearest.1].name;
        let mut why = format!(
            "{} {} km/h, {} m ahead",
            name,
            fixed((nearest_speed * 3.6) as f64, 0),
            fixed(nearest.2 as f64, 0)
        );
        if group.len() >= 2 {
            why.push_str(&format!(", {} cars", group.len()));
        }
        calls.push(SpotterCall { trigger, driver: Some(name.clone()), why, kind: SpotterKind::Hazard, since });
    }

    // ── faster cars coming from behind ─────────────────────────────────────

    /// "Faster car behind": a car of another class, a car about to lap you, or (in practice and qualifying, or when it
    /// closes very fast) any car, coming up quickly within `FASTER_WARN_SECONDS`. Asked for by the owner after the
    /// first laps with Max (18 October): the spotter worked, but nobody said a word about the cars coming from behind
    /// until they were alongside. Once per approach of each car.
    fn faster_calls(
        &mut self,
        t: &TelemetryData,
        field: &[ParticipantData],
        me: i32,
        now: f64,
        player_in_pit: bool,
        calls: &mut Vec<SpotterCall>,
    ) {
        let track_length = self.track.track_length;
        if !self.enabled.has_flag(SpotterCalls::FasterBehind) || track_length <= 0.0 || player_in_pit || t.speed < 15.0
        {
            return;
        }
        if !matches!(t.yellow_flag_state, YellowFlagState::NoFlag | YellowFlagState::Invalid) {
            return;
        }
        if t.session_state == SessionState::FormationLap {
            return;
        }
        let race = t.session_state == SessionState::Race;
        if (race && (self.race_started_at.is_nan() || now - self.race_started_at < 30.0))
            || now - self.first_frame_at < Self::FASTER_QUIET_SECONDS
        {
            return;
        }
        // you are getting going again after an off: not now
        if now < self.recovering_until {
            return;
        }
        if now - self.last_faster_call < Self::FASTER_GAP_SECONDS || self.called != SpotterSides::Clear {
            return;
        }

        let my_class: &str = if me >= 0 { &field[me as usize].car_class } else { &t.car_class };
        let multi = field.iter().filter(|x| x.is_active).map(|x| x.car_class.as_str()).collect::<HashSet<_>>().len() >= 2;
        let my_laps = t.laps_completed as f32 + t.lap_distance / track_length;

        // (the car's place in the table, its place in the field, another class)
        let mut pick: Option<(usize, usize, bool)> = None;
        for (i, p) in field.iter().enumerate() {
            if i as i32 == me {
                continue;
            }
            if !p.is_active || p.pit_mode != PitMode::None {
                continue;
            }
            let Some(slot) = self.cars.slot_of(&format!("{}#{}", p.name, i)) else { continue };
            let car = self.cars.car(slot);
            if car.faster_said || car.alongside || car.time_behind.is_nan() || car.pace_gain.is_nan() {
                continue;
            }
            // Quicker than your normal pace, coming closer now, and at your gearbox soon at your normal pace
            if (car.time_behind as f64) < Self::FASTER_MIN_SECONDS
                || car.time_behind as f64 > Self::FASTER_WARN_SECONDS
                || car.pace_gain < Self::FASTER_CLOSING
                || car.closing_behind < Self::FASTER_CLOSING / 2.0
                || (car.time_behind / car.pace_gain) as f64 > Self::FASTER_CATCH_SECONDS
            {
                continue;
            }
            let other_class = multi && p.car_class != my_class;
            // A lap or more up on you in the race (the race order counts laps, the track position alone does not)
            let lapping =
                race && p.laps_completed as f32 + p.current_lap_distance / track_length - my_laps > 0.5;
            if race && !other_class && !lapping && car.pace_gain < Self::FASTER_CLOSING_ANY {
                continue;
            }
            if pick.is_none_or(|(best, _, _)| car.gap_behind < self.cars.car(best).gap_behind) {
                pick = Some((slot, i, other_class));
            }
        }
        let Some((slot, i, other_class)) = pick else { return };
        self.cars.car_mut(slot).faster_said = true;
        self.last_faster_call = now;
        let p = &field[i];
        let cls = p.car_class.as_str();
        // "Faster LMDh" only for a class that is faster; a GT4 that catches your GT3 is "a faster car"
        let faster_class = other_class && !cls.is_empty() && self.track.faster_class(cls, my_class);
        let car = self.cars.car(slot);
        calls.push(SpotterCall {
            trigger: if faster_class { "spot_faster_class_behind" } else { "spot_faster_behind" },
            driver: if faster_class { Some(cls.to_string()) } else { None },
            why: format!(
                "{} ({}) {} s ({} m) behind, {}% quicker than your pace, gaining {} s/s",
                p.name,
                cls,
                fixed(car.time_behind as f64, 2),
                fixed(car.gap_behind as f64, 0),
                fixed((car.pace_gain * 100.0) as f64, 0),
                fixed(car.closing_behind as f64, 2)
            ),
            kind: SpotterKind::Behind,
            since: now,
        });
    }

    /// The player's normal speed at a point of the lap: their own once they drove there normally `OWN_PASSES_NEEDED`
    /// times (or once, when that was not far below the field), else the field's usual speed; NaN when neither is known
    /// yet.
    pub fn normal_speed_at(&self, lap_distance: f32) -> f32 {
        self.track.normal_speed_at(lap_distance)
    }

    // ── the pits ───────────────────────────────────────────────────────────

    #[allow(clippy::too_many_arguments)]
    fn pit_call(
        enabled: SpotterCalls,
        race_started_at: f64,
        track_length: f32,
        t: &TelemetryData,
        field: &[ParticipantData],
        i: usize,
        me: i32,
        car: &mut Car,
        now: f64,
        calls: &mut Vec<SpotterCall>,
    ) {
        if !enabled.has_flag(SpotterCalls::Pits) || t.session_state != SessionState::Race {
            return;
        }
        if race_started_at.is_nan() || now - race_started_at < Self::PIT_QUIET_AFTER_START {
            return;
        }
        // Not while you are in the pit lane yourself: your box is next to the exit, so every car leaving was "close"
        // (28 Oct 2026, RaceRoom Imola: nine "comes out of the pits, ahead of you" during the player's own stop). On
        // the track again the spotter shows the cars that came out with you.
        if t.pit_mode != PitMode::None {
            car.pit_in_called = false;
            return;
        }
        let p = &field[i];
        if matches!(
            p.race_state,
            RaceState::Finished | RaceState::Retired | RaceState::DNF | RaceState::Disqualified
        ) {
            return;
        }

        // The places in the player's class (in a single-class race: the whole field)
        let cls: &str = if me >= 0 { &field[me as usize].car_class } else { &t.car_class };
        let multi = field.iter().filter(|x| x.is_active).map(|x| x.car_class.as_str()).collect::<HashSet<_>>().len() >= 2;
        let same_class = !multi || p.car_class == cls;
        let my_pos = if t.position > 0 {
            t.position
        } else if me >= 0 {
            field[me as usize].race_position
        } else {
            0
        };
        let rank = |race_pos: i32| -> i32 {
            if !multi {
                race_pos
            } else {
                1 + field
                    .iter()
                    .filter(|x| x.is_active && x.car_class == cls && x.race_position > 0 && x.race_position < race_pos)
                    .count() as i32
            }
        };
        let (theirs, mine) = (rank(p.race_position), rank(my_pos));
        let near = same_class && my_pos > 0 && p.race_position > 0 && (theirs - mine).abs() <= Self::PIT_PLACES;

        if car.in_pit {
            car.pit_in_called = near;
            if !near {
                return;
            }
            calls.push(SpotterCall {
                trigger: "spot_pit_in",
                driver: Some(p.name.clone()),
                why: format!("{} P{} in, you P{}", p.name, theirs, mine),
                kind: SpotterKind::Pit,
                since: car.pit_candidate_since,
            });
            return;
        }

        let mut on_track = p.current_lap_distance - t.lap_distance;
        if track_length > 0.0 {
            if on_track > track_length / 2.0 {
                on_track -= track_length;
            }
            if on_track < -track_length / 2.0 {
                on_track += track_length;
            }
        }
        let close = on_track.abs() < Self::PIT_EXIT_NEAR;
        // Out again: the car that was called going in (it lost places in the stop), a car near you in the race, or one
        // that comes out on the track near you
        let called_in = car.pit_in_called;
        car.pit_in_called = false;
        if !near && !close && !called_in {
            return;
        }
        // Ahead or behind: on the track when it is close (that is the car you will meet), else in the race order
        let ahead = if close { on_track > 0.0 } else { p.race_position < my_pos };
        calls.push(SpotterCall {
            trigger: if ahead { "spot_pit_out_ahead" } else { "spot_pit_out_behind" },
            driver: Some(p.name.clone()),
            why: format!("{} P{} out, {} m on the track, you P{}", p.name, theirs, fixed(on_track as f64, 0), mine),
            kind: SpotterKind::Pit,
            since: car.pit_candidate_since,
        });
    }
}

fn mirror_strength_for(car_length: f32, car_width: f32, lon: f32, lat: f32, closing: f32) -> f32 {
    type S = RaceSpotter;
    let (abs_lat, gap) = (lat.abs(), lon.abs() - car_length);
    let length_reach = if lon >= 0.0 { S::MIRROR_AHEAD_REACH } else { S::MIRROR_BEHIND_REACH };
    let length_room = f32::max(0.0, gap - S::MIRROR_RED_LENGTH) / (length_reach - S::MIRROR_RED_LENGTH);
    let side_room = f32::max(0.0, abs_lat - car_width - S::GLOW_RED_ROOM) / (S::MIRROR_SIDE_REACH - S::GLOW_RED_ROOM);
    let far = (length_room * length_room + side_room * side_room).sqrt();
    let mut glow = if far >= 1.0 { 0.0 } else { (1.0 - far).powf(S::MIRROR_CURVE) };

    let band = S::GLOW_APPROACH_LANES * car_width;
    if lon < 0.0
        && gap > 0.0
        && closing > S::GLOW_APPROACH_MIN_CLOSING - S::GLOW_EDGE_CLOSING / 2.0
        && abs_lat < band + S::GLOW_EDGE_METRES
        && gap < S::GLOW_APPROACH_METRES
    {
        let to_contact = gap / closing;
        let soon = 1.0
            - ((to_contact - S::GLOW_APPROACH_RED_SECONDS) / (S::GLOW_APPROACH_SECONDS - S::GLOW_APPROACH_RED_SECONDS))
                .clamp(0.0, 1.0);
        let fade_in = fade(to_contact, S::GLOW_APPROACH_SECONDS, S::GLOW_APPROACH_SECONDS - S::GLOW_EDGE_SECONDS)
            * fade(
                closing,
                S::GLOW_APPROACH_MIN_CLOSING - S::GLOW_EDGE_CLOSING / 2.0,
                S::GLOW_APPROACH_MIN_CLOSING + S::GLOW_EDGE_CLOSING / 2.0,
            )
            * (1.0 - fade(abs_lat, band - S::GLOW_EDGE_METRES, band + S::GLOW_EDGE_METRES));
        // yellow from the first moment (after the fade), red as it arrives
        if fade_in > 0.0 {
            glow = f32::max(glow, fade_in * (0.35 + 0.65 * soon));
        }
    }
    glow
}

fn mirror_near_for(car_length: f32, car_width: f32, lon: f32, lat: f32) -> f32 {
    type S = RaceSpotter;
    let length_room =
        f32::max(0.0, lon.abs() - car_length - S::MIRROR_RED_LENGTH) / (S::NEAR_REACH - S::MIRROR_RED_LENGTH);
    let side_room = f32::max(0.0, lat.abs() - car_width - S::GLOW_RED_ROOM) / (S::NEAR_SIDE_REACH - S::GLOW_RED_ROOM);
    let far = (length_room * length_room + side_room * side_room).sqrt();
    if far >= 1.0 {
        0.0
    } else {
        (1.0 - far).powf(1.5)
    }
}

/// 0 at `from`, 1 at `to` (either way round), smooth in between.
fn fade(x: f32, from: f32, to: f32) -> f32 {
    let k = ((x - from) / (to - from)).clamp(0.0, 1.0);
    k * k * (3.0 - 2.0 * k)
}

/// `MathF.Sign` as a number: -1, 0 or 1.
fn sign(x: f32) -> f32 {
    if x > 0.0 {
        1.0
    } else if x < 0.0 {
        -1.0
    } else {
        0.0
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{CarPosition, GameState};

    // The scenarios of tools/loc-test ("The spotter"), with what it checks. RaceSpotter gets frames as the app does (20
    // Hz); the player drives along +z, so a car at -x is on the left (forward × other > 0).

    const V: f32 = 50.0;

    #[derive(Clone)]
    struct Other {
        name: &'static str,
        x: f32,
        z: f32,
        speed: f32,
        lap_ahead: f32,
        pit: PitMode,
        pos: i32,
        y: f32,
    }

    fn car(name: &'static str, x: f32, z: f32) -> Other {
        Other { name, x, z, speed: V, lap_ahead: 2000.0, pit: PitMode::None, pos: 6, y: 0.0 }
    }

    fn car_at(name: &'static str, x: f32, z: f32, speed: f32) -> Other {
        Other { speed, ..car(name, x, z) }
    }

    /// One frame: the player at z = V * now, the others given relative to the player (x across, z along, y up).
    fn spot_frame(now: f64, others: &[Other]) -> TelemetryData {
        let pz = (V as f64 * now) as f32;
        let mut parts = vec![ParticipantData {
            is_active: true,
            name: "Me".into(),
            world_position: [0.0, 0.0, pz],
            speed: V,
            current_lap_distance: 100.0,
            race_position: 4,
            ..Default::default()
        }];
        for o in others {
            parts.push(ParticipantData {
                is_active: true,
                name: o.name.into(),
                world_position: [o.x, o.y, pz + o.z],
                speed: o.speed,
                current_lap_distance: (100.0 + o.lap_ahead + 4000.0) % 4000.0,
                pit_mode: o.pit,
                race_position: o.pos,
                race_state: RaceState::Racing,
                ..Default::default()
            });
        }
        TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            player_name: "Me".into(),
            track_length: 4000.0,
            lap_distance: 100.0,
            speed: V,
            position: 4,
            world_position: [0.0, 0.0, pz],
            world_velocity: [0.0, 0.0, V],
            participants: parts,
            ..Default::default()
        }
    }

    /// The moments of a scenario at 20 Hz, as the C# loop `for (double now = from; now < to; now += 0.05)` has them.
    fn times(from: f64, to: f64) -> Vec<f64> {
        let mut out = Vec::new();
        let mut now = from;
        while now < to && out.len() < 100_000 {
            out.push(now);
            now += 0.05;
        }
        out
    }

    /// Run a scenario at 20 Hz: the others' places at each moment; the calls with their times.
    fn run(s: &mut RaceSpotter, from: f64, to: f64, field: impl Fn(f64) -> Vec<Other>) -> Vec<(f64, &'static str)> {
        let mut got = Vec::new();
        for now in times(from, to) {
            for c in s.update(&spot_frame(now, &field(now)), now) {
                got.push((now, c.trigger));
            }
        }
        got
    }

    fn triggers(calls: &[(f64, &'static str)]) -> Vec<&'static str> {
        calls.iter().map(|c| c.1).collect()
    }

    fn without_still(calls: &[(f64, &'static str)]) -> Vec<&'static str> {
        calls.iter().map(|c| c.1).filter(|t| *t != "spot_still_there").collect()
    }

    fn passing_left(now: f64) -> Vec<Other> {
        vec![car_at("Visser", -3.5, -15.0 + 3.0 * now as f32, V + 3.0)]
    }

    #[test]
    fn a_car_passing_on_the_left_is_car_left_at_the_overlap_and_clear_left_after_it() {
        // A car comes up on the left 3 m/s faster and goes by: overlap from z = -4.7 (t = 3.43 s) to z = +4.7 (t =
        // 6.57 s). Called at the overlap, at most a frame early; "clear" after 0.5 s of clear.
        let mut spotter = RaceSpotter::new();
        let mut calls = Vec::new();
        for now in times(0.0, 10.0) {
            for c in spotter.update(&spot_frame(now, &passing_left(now)), now) {
                calls.push((now, c));
            }
        }
        let got: Vec<&str> = calls.iter().map(|c| c.1.trigger).collect();
        assert_eq!(got, ["spot_car_left", "spot_still_there", "spot_clear_left"]);
        assert!((3.3..=3.53).contains(&calls[0].0), "{}", calls[0].0);
        assert!((6.57..=7.22).contains(&calls[2].0), "{}", calls[2].0);
        // the log line, the kind and the moment the call is about
        assert!(calls[0].1.why.starts_with("Clear -> Left: Visser 3.5 m left, 4."), "{}", calls[0].1.why);
        assert!(calls[0].1.why.ends_with(" m behind"), "{}", calls[0].1.why);
        assert_eq!(calls[1].1.why, "Left for 3.0 s");
        assert_eq!(calls[2].1.why, "Left -> Clear");
        assert!(calls.iter().all(|c| c.1.kind == SpotterKind::Side && c.1.driver.is_none()));
        assert_eq!(calls[0].1.since, calls[0].0);
        assert_eq!(calls[1].1.since, calls[0].0);
        assert!((calls[2].0 - calls[2].1.since - 0.5).abs() < 0.051);
        assert!(!spotter.alongside() && spotter.state() == SpotterSides::Clear);
    }

    /// (strength, x, y, how many glows) for one car standing at a place beside the player.
    fn mirror_for(x: f32, z: f32) -> (f32, f32, f32, usize) {
        let mut g = RaceSpotter::new();
        g.update(&spot_frame(0.0, &[car("Visser", x, z)]), 0.0);
        g.update(&spot_frame(0.05, &[car("Visser", x, z)]), 0.05);
        match g.mirror().first() {
            None => (0.0, 0.0, 0.0, 0),
            Some(m) => {
                let (px, py) = g.mirror_point(m.lon, m.lat);
                (m.strength, px, py, g.mirror().len())
            }
        }
    }

    #[test]
    fn the_mirror_is_as_strong_as_the_car_is_close() {
        let touch = mirror_for(-2.1, 0.0); // 0.2 m between the sides, alongside on the left
        let metre_off = mirror_for(3.0, 0.0); // the next lane on the right, 1.1 m between the sides
        let two_lanes = mirror_for(-6.5, 0.0); // two lanes out
        let next_lane5 = mirror_for(-3.0, -9.7); // the next lane on the left, 5 m between the bumpers
        let next_lane10 = mirror_for(-3.0, -15.3); // 10 m back
        let following = mirror_for(0.2, -9.7); // in your line, 5 m back
        let far_behind = mirror_for(0.2, -20.7); // in your line, 16 m back
        let ten_ahead = mirror_for(0.0, 14.7); // in your line, 10 m ahead
        assert!(touch.0 > 0.9 && touch.1 == -1.0 && touch.2.abs() < 0.1, "{touch:?}");
        assert!(metre_off.0 > 0.6 && metre_off.0 < 0.85 && metre_off.1 == 1.0, "{metre_off:?}");
        assert!(two_lanes.0 < 0.15, "{two_lanes:?}");
        assert!(next_lane5.0 > 0.35 && next_lane5.0 < 0.6 && next_lane5.2 == -1.0 && next_lane5.1 < -0.3, "{next_lane5:?}");
        assert!(next_lane10.0 > 0.08 && next_lane10.0 < 0.3, "{next_lane10:?}");
        assert!(following.0 > 0.4 && following.0 < 0.65 && following.2 == -1.0, "{following:?}");
        assert!(far_behind.0 < 0.05 && ten_ahead.0 < 0.05, "{far_behind:?} {ten_ahead:?}");

        // One car is one glow: diagonally behind on the left it lights one place (the corner)
        let diagonal = mirror_for(-3.0, -7.0);
        assert!(diagonal.3 == 1 && diagonal.1 < -0.8 && diagonal.2 < -0.8, "{diagonal:?}");

        // Coming by in the next lane from 30 m back to 15 m ahead: round the edge without a jump, bottom, left side,
        // top
        let (mut path_step, mut strength_step) = (0.0f32, 0.0f32);
        let (mut prev_x, mut prev_y, mut prev_s) = (0.0f32, 0.0f32, 0.0f32);
        let (mut saw_bottom, mut saw_side, mut saw_top) = (false, false, false);
        for step in 0..=450 {
            let m = mirror_for(-3.0, -30.0 + 0.1 * step as f32);
            if m.3 == 0 {
                prev_s = 0.0;
                continue;
            }
            if step > 0 && prev_s > 0.0 {
                path_step = path_step.max((m.1 - prev_x).abs() + (m.2 - prev_y).abs());
                strength_step = strength_step.max((m.0 - prev_s).abs());
            }
            saw_bottom |= m.2 == -1.0 && m.0 > 0.1;
            saw_side |= m.1 == -1.0 && m.0 > 0.5;
            saw_top |= m.2 == 1.0 && m.0 > 0.1;
            (prev_x, prev_y, prev_s) = (m.1, m.2, m.0);
        }
        assert!(path_step < 0.15 && strength_step < 0.05, "place {path_step}, strength {strength_step}");
        assert!(saw_bottom && saw_side && saw_top);
    }

    /// (strength, x) of a car that comes closer at a steady speed for a while.
    fn coming(x: f32, start_z: f32, closing: f32, seconds: f64) -> (f32, f32) {
        let mut g = RaceSpotter::new();
        for now in times(0.0, seconds + 1e-6 + 1e-9) {
            g.update(&spot_frame(now, &[car_at("Visser", x, start_z + closing * now as f32, V + closing)]), now);
        }
        match g.mirror().first() {
            None => (0.0, 0.0),
            Some(m) => (m.strength, g.mirror_point(m.lon, m.lat).0),
        }
    }

    #[test]
    fn fast_traffic_from_far_off_glows_on_its_side_and_braking_cars_do_not() {
        let hypercar = coming(3.5, -110.0, 30.0, 1.5); // the next lane on the right, 30 m/s faster, 2 s away by now
        let slow_closer = coming(3.5, -45.0, 3.0, 1.0); // the next lane, 3 m/s faster, 12 s away
        assert!(hypercar.0 > 0.35 && hypercar.0 < 0.8 && hypercar.1 > 0.2, "{hypercar:?}");
        assert!(slow_closer.0 < 0.05, "{slow_closer:?}");

        // In your line 60 m ahead, braking 18 m/s harder than you: no glow
        let braking_ahead = coming(0.3, 60.0, -18.0, 1.0);
        assert!(braking_ahead.0 < 0.05, "{braking_ahead:?}");

        // A car behind that brakes a little later than you: 0.6 s closing 12 m/s, then the same pace again
        let mut g = RaceSpotter::new();
        let mut z = -40.0f32;
        let mut late_braker = 0.0f32;
        for now in times(0.0, 3.0 + 1e-6 + 1e-9) {
            let closing = if (1.0..1.6).contains(&now) { 12.0f32 } else { 0.0 };
            z += closing * 0.05;
            g.update(&spot_frame(now, &[car_at("Visser", 0.3, z, V + closing)]), now);
            if (1.0..1.65).contains(&now) && g.mirror().first().is_some_and(|m| m.strength > 0.2) {
                late_braker = g.mirror()[0].strength;
                break;
            }
        }
        assert!(late_braker < 0.2, "{late_braker}");

        // The size follows the distance only
        let sizer = RaceSpotter::new();
        let (door, near5, near20, near40) =
            (sizer.mirror_near(0.5, 2.3), sizer.mirror_near(-9.7, 3.0), sizer.mirror_near(-25.0, 3.0), sizer.mirror_near(-45.0, 3.0));
        assert!(door > 0.9 && near5 > near20 && near20 > 0.02 && door > near5 && near40 == 0.0, "{door} {near5} {near20} {near40}");
    }

    #[test]
    fn a_car_keeps_its_glow_and_its_overlap_when_the_game_reorders_the_field() {
        // RaceRoom lists the field in race order: two cars swapping places in the list keep their glow and their
        // overlap, no second "car left"
        let ordered = |now: f64, swapped: bool| {
            let pz = (V as f64 * now) as f32;
            let other = |id: &str, name: &str, x: f32, z: f32| ParticipantData {
                is_active: true,
                name: name.into(),
                vehicle_id: id.into(),
                world_position: [x, 0.0, pz + z],
                speed: V,
                current_lap_distance: 2100.0,
                race_state: RaceState::Racing,
                ..Default::default()
            };
            let me = ParticipantData {
                is_active: true,
                name: "Me".into(),
                world_position: [0.0, 0.0, pz],
                speed: V,
                current_lap_distance: 100.0,
                ..Default::default()
            };
            let (a, b) = (other("RR:7", "Visser", -3.0, 0.0), other("RR:9", "Bakker", 0.0, 60.0));
            let mut frame = spot_frame(now, &[]);
            frame.participants = if swapped { vec![b, me, a] } else { vec![me, a, b] };
            frame
        };
        let mut keeper = RaceSpotter::new();
        let mut calls = Vec::new();
        let mut keys = HashSet::new();
        for now in times(0.0, 3.0) {
            let swapped = now >= 1.5 && (now * 20.0) as i32 % 2 == 0;
            calls.extend(keeper.update(&ordered(now, swapped), now).into_iter().map(|c| c.trigger));
            keys.extend(keeper.mirror().iter().map(|m| m.key.clone()));
        }
        assert_eq!(calls.iter().filter(|c| **c == "spot_car_left").count(), 1, "{calls:?}");
        assert_eq!(keys, HashSet::from(["RR:7".to_string()]));
    }

    #[test]
    fn close_but_not_alongside_is_no_call() {
        // Closing in at 3 m/s, then braking (6 m/s²) to stay a metre short of the overlap, in the next lane
        let short_z = |now: f64| -> f32 {
            // at 3 m/s from -15 until -6.45, then 0.5 s of braking (0.75 m): it stops closing at -5.7
            let t0 = (15.0 - 6.45) / 3.0;
            if now < t0 {
                return -15.0 + 3.0 * now as f32;
            }
            let b = f64::min(now - t0, 0.5);
            -6.45 + (3.0 * b - 3.0 * b * b) as f32
        };
        let short_of = run(&mut RaceSpotter::new(), 0.0, 8.0, |now| vec![car("Visser", -3.5, short_z(now))]);
        assert!(short_of.is_empty(), "{short_of:?}");

        // Right behind in your lane, on a bridge above, in the pit lane, or going by 30 m/s faster
        let none = run(&mut RaceSpotter::new(), 0.0, 3.0, |now| {
            vec![
                car("Behind", 0.3, -4.2),
                Other { y: 8.0, ..car("Bridge", -3.0, 0.0) },
                Other { pit: PitMode::DrivingIntoPits, ..car("PitLane", 3.5, 0.0) },
                car_at("Fast", -3.5, -40.0 + 30.0 * now as f32, V + 30.0),
            ]
        });
        assert!(none.is_empty(), "{none:?}");

        // A standing start (the player below 8 m/s) and the player in the pit lane: nothing for the sides
        let mut spotter = RaceSpotter::new();
        let mut calls = Vec::new();
        for now in times(0.0, 2.0) {
            let mut slow = spot_frame(now, &[car_at("Grid", -3.0, 0.0, 5.0)]);
            slow.speed = 5.0;
            slow.world_velocity = [0.0, 0.0, 5.0];
            calls.extend(spotter.update(&slow, now));
            assert!(spotter.mirror().is_empty(), "the grid all round is no traffic to watch");
            let mut pit = spot_frame(now, &[car("Next", -3.0, 0.0)]);
            pit.pit_mode = PitMode::InPit;
            calls.extend(spotter.update(&pit, now));
        }
        assert!(calls.is_empty(), "{calls:?}");
    }

    #[test]
    fn the_sides_as_they_change() {
        // Right behind you in your lane, 3 m/s faster, pulling out to the left at 2 m/s from t = 2 s: alongside across
        // at t = 2.67 s (1.33 m out, the car already overlapping lengthwise): called then
        let pull_out = run(&mut RaceSpotter::new(), 0.0, 6.0, |now| {
            vec![car_at("Visser", -(2.0 * (now as f32 - 2.0)).clamp(0.0, 3.5), -12.0 + 3.0 * now as f32, V + 3.0)]
        });
        assert!(pull_out[0].1 == "spot_car_left" && (2.6..=2.8).contains(&pull_out[0].0), "{pull_out:?}");

        let right =
            run(&mut RaceSpotter::new(), 0.0, 10.0, |now| vec![car_at("Visser", 3.5, 15.0 - 3.0 * now as f32, V - 3.0)]);
        assert_eq!(without_still(&right), ["spot_car_right", "spot_clear_right"]);

        // Three wide: both sides at once, then the left car drops back, then the right one
        let three = run(&mut RaceSpotter::new(), 0.0, 8.0, |now| {
            vec![
                car_at("Left", -3.5, if now < 2.0 { 0.0 } else { -((now - 2.0) as f32) * 4.0 }, if now < 2.0 { V } else { V - 4.0 }),
                car_at(
                    "Right",
                    3.5,
                    if now < 4.0 { 1.0 } else { -((now - 4.0) as f32) * 4.0 + 1.0 },
                    if now < 4.0 { V } else { V - 4.0 },
                ),
            ]
        });
        assert_eq!(without_still(&three), ["spot_three_wide_middle", "spot_clear_left", "spot_clear_right"]);

        // Two cars on the left, a lane apart: three wide with the player on the right
        let outside = run(&mut RaceSpotter::new(), 0.0, 1.0, |_| vec![car("Inner", -2.1, 1.0), car("Outer", -4.3, -1.0)]);
        assert_eq!(triggers(&outside), ["spot_three_wide_right"]);
        // Two cars nose to tail on the left, each half alongside: one lane, just "car left"
        let nose_to_tail = run(&mut RaceSpotter::new(), 0.0, 1.0, |_| vec![car("Front", -3.5, 3.0), car("Back", -3.6, -3.0)]);
        assert_eq!(triggers(&nose_to_tail), ["spot_car_left"]);

        // Side by side for 20 s: "still there" every 3 s, at most four in a row
        let still = run(&mut RaceSpotter::new(), 0.0, 20.0, |_| vec![car("Mulder", 3.4, 0.5)]);
        assert_eq!(triggers(&still), ["spot_car_right", "spot_still_there", "spot_still_there", "spot_still_there", "spot_still_there"]);
        assert!(still.windows(2).all(|w| w[1].0 - w[0].0 >= 2.95), "{still:?}");

        // A car hovering at the rear wheel, 5 cm either side of the overlap, for 10 s after it dropped back: no
        // flicker
        let hover = run(&mut RaceSpotter::new(), 0.0, 12.0, |now| {
            vec![car("Bos", -3.5, if now < 2.0 { -2.0 } else { -4.7 + 0.05 * (now as f32 * 3.0).sin() })]
        });
        assert!(without_still(&hover).len() <= 3, "{hover:?}");

        // Two on the right with the player on the left, the outer one gone: still "car right", not "clear left"
        let two_right = run(&mut RaceSpotter::new(), 0.0, 4.0, |now| {
            vec![
                car("Inner", 2.1, 1.0),
                car_at(
                    "Outer",
                    4.3,
                    if now < 1.0 { -1.0 } else { -1.0 - 6.0 * (now as f32 - 1.0) },
                    if now < 1.0 { V } else { V - 6.0 },
                ),
            ]
        });
        assert_eq!(without_still(&two_right), ["spot_three_wide_left", "spot_car_right"]);
    }

    #[test]
    fn the_setting_decides_which_calls_are_made() {
        let mut spotter = RaceSpotter::new();
        spotter.enabled = SpotterCalls::Hazards;
        let off = run(&mut spotter, 0.0, 10.0, passing_left);
        let mut spotter = RaceSpotter::new();
        spotter.enabled = SpotterCalls::Sides;
        let no_clear = run(&mut spotter, 0.0, 10.0, passing_left);
        assert!(off.is_empty(), "{off:?}");
        assert_eq!(triggers(&no_clear), ["spot_car_left"]);

        assert!(SpotterCalls::All.has_flag(SpotterCalls::Flags) && !SpotterCalls::Sides.has_flag(SpotterCalls::StillAndClear));
        assert_eq!(SpotterCalls::Sides | SpotterCalls::Pits, SpotterCalls(9));
        assert_eq!(SpotterCalls::All & SpotterCalls::Hazards, SpotterCalls::Hazards);
        assert_eq!(SpotterCalls::default(), SpotterCalls::All);
    }

    #[test]
    fn a_stopped_car_is_called_seconds_before_you_reach_it_and_a_slow_corner_is_no_hazard() {
        // The field learns what speed is usual where (a slow corner at 1000-1100 m at 15 m/s), then a car stops at
        // 2500 m. A car at the slow corner is no hazard; the stopped one is called with seconds to spare.
        let mut spotter = RaceSpotter::new();
        let mut hazards: Vec<(f64, SpotterCall)> = Vec::new();
        let usual = |d: f32| if d > 1000.0 && d < 1100.0 { 15.0 } else { 55.0 };
        for now in times(0.0, 170.0) {
            let me = (V as f64 * now) as f32 % 4000.0;
            let mut parts = vec![ParticipantData {
                is_active: true,
                name: "Me".into(),
                speed: V,
                current_lap_distance: me,
                race_position: 1,
                ..Default::default()
            }];
            for i in 0..6 {
                let mut d = ((i as f64 * 650.0 + 55.0 * now) % 4000.0) as f32;
                let stopped = i == 3 && now > 90.0;
                if stopped {
                    d = 2500.0;
                }
                parts.push(ParticipantData {
                    is_active: true,
                    name: format!("Car {i}"),
                    world_position: [5000.0 + i as f32 * 100.0, 0.0, 0.0],
                    current_lap_distance: d,
                    speed: if stopped { 0.0 } else { usual(d) },
                    race_position: i + 2,
                    race_state: RaceState::Racing,
                    ..Default::default()
                });
            }
            let t = TelemetryData {
                game_state: GameState::IngamePlaying,
                session_state: SessionState::Race,
                race_state: RaceState::Racing,
                player_name: "Me".into(),
                track_length: 4000.0,
                lap_distance: me,
                speed: V,
                position: 1,
                world_velocity: [0.0, 0.0, V],
                participants: parts,
                ..Default::default()
            };
            for c in spotter.update(&t, now) {
                hazards.push((now, c));
            }
        }
        assert_eq!(hazards.len(), 1, "{hazards:?}");
        let (at, call) = &hazards[0];
        assert_eq!((call.trigger, call.driver.as_deref(), call.kind), ("spot_stopped_ahead", Some("Car 3"), SpotterKind::Hazard));
        let seconds_away = (2500.0 - (V as f64 * at % 4000.0)) / V as f64;
        assert!(seconds_away > 5.0 && seconds_away < 9.0, "{seconds_away}");
        assert!(call.why.starts_with("Car 3 0 km/h, ") && call.why.ends_with(" m ahead"), "{}", call.why);
        assert!((spotter.usual_speed_at(1050.0) - 15.0).abs() < 0.5 && (spotter.usual_speed_at(3000.0) - 55.0).abs() < 0.5);
    }

    #[test]
    fn a_rival_is_called_into_the_pits_and_out_by_name() {
        // The car one place ahead goes in and comes out (called by name); one ten places back is not called; nothing
        // in the first 20 s of the race (pit-lane starters)
        let mut spotter = RaceSpotter::new();
        let mut pits = Vec::new();
        for now in times(0.0, 60.0) {
            let rival = if now > 30.0 && now < 45.0 { PitMode::InPit } else { PitMode::None };
            let back = if now > 10.0 && now < 50.0 { PitMode::InPit } else { PitMode::None };
            let early = if now < 15.0 { PitMode::InPit } else { PitMode::None };
            let other = |name, x, lap_ahead, pit, pos| Other { name, x, z: 0.0, speed: V, lap_ahead, pit, pos, y: 0.0 };
            pits.extend(spotter.update(
                &spot_frame(
                    now,
                    &[
                        other("Bas Hendriks", 900.0, 600.0, rival, 3),
                        other("Wouter Bos", 950.0, 1200.0, back, 14),
                        other("Sem Vos", 980.0, 1800.0, early, 5),
                    ],
                ),
                now,
            ));
        }
        let said: Vec<String> =
            pits.iter().map(|c| format!("{} {} ({})", c.trigger, c.driver.as_deref().unwrap_or(""), c.why)).collect();
        assert_eq!(
            said,
            [
                "spot_pit_in Bas Hendriks (Bas Hendriks P3 in, you P4)",
                "spot_pit_out_ahead Bas Hendriks (Bas Hendriks P3 out, 600 m on the track, you P4)"
            ]
        );
        assert!(pits.iter().all(|c| c.kind == SpotterKind::Pit));
        // the moment the call is about: when the pit state changed, a second before it was believed
        assert!((pits[0].since - 30.0).abs() < 0.06 && (pits[1].since - 45.0).abs() < 0.06, "{pits:?}");
        assert!((spotter.pit_entry() - 700.0).abs() < 0.01);
    }

    /// tools/loc-test, "Sebring 18 October": the player at 50 m/s; an LMDh and a GT3 behind at the given gaps (m).
    fn behind_field(t: f64, lmdh_gap: f32, gt3_gap: f32) -> TelemetryData {
        let track = 4000.0f32;
        let z = (100.0 + 50.0 * t) as f32;
        let me = z % track;
        let car = |name: &str, cls: &str, gap: f32, speed: f32| ParticipantData {
            is_active: true,
            name: name.into(),
            car_class: cls.into(),
            race_state: RaceState::Racing,
            race_position: 3,
            speed,
            current_lap_distance: ((me - gap) % track + track) % track,
            laps_completed: 0,
            world_position: [0.0, 0.0, z - gap],
            ..Default::default()
        };
        TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            player_name: "Me".into(),
            track_length: track,
            lap_distance: me,
            speed: 50.0,
            position: 4,
            car_class: "GT3".into(),
            world_position: [0.0, 0.0, z],
            world_velocity: [0.0, 0.0, 50.0],
            participants: vec![
                ParticipantData {
                    is_active: true,
                    name: "Me".into(),
                    car_class: "GT3".into(),
                    race_state: RaceState::Racing,
                    race_position: 4,
                    speed: 50.0,
                    current_lap_distance: me,
                    world_position: [0.0, 0.0, z],
                    ..Default::default()
                },
                car("Proto", "LMDh", lmdh_gap, 60.0),
                car("Same", "GT3", gt3_gap, 50.0),
            ],
            ..Default::default()
        }
    }

    #[test]
    fn the_other_class_closing_fast_is_called_once_by_its_class() {
        let mut sp = RaceSpotter::new();
        let mut behind = Vec::new();
        for t in times(0.0, 60.0) {
            // the LMDh holds 400 m back for 40 s (the start quiet), then closes at 10 m/s from 125 m
            let lmdh = if t < 40.0 { 400.0 } else { f32::max(15.0, 125.0 - 10.0 * (t - 40.0) as f32) };
            behind.extend(sp.update(&behind_field(t, lmdh, 50.0), t).into_iter().filter(|c| c.kind == SpotterKind::Behind));
        }
        assert_eq!(behind.len(), 1, "{behind:?}");
        assert_eq!((behind[0].trigger, behind[0].driver.as_deref()), ("spot_faster_class_behind", Some("LMDh")));
        assert!(behind[0].why.starts_with("Proto (LMDh) "), "{}", behind[0].why);
    }

    #[test]
    fn after_your_own_off_a_car_of_your_pace_is_not_faster() {
        // Practice (any car may be called), a 3 km lap at 50 m/s: on lap 3 you go over the grass (down to 20 m/s for 4
        // s, back up at 5 m/s²); a GT3 of your pace 2 s behind comes up on you, an LMDh 15% quicker 3 s back goes by
        // while you recover (the sides take it, no "faster car" then), another LMDh comes from far back later.
        const LAP: f64 = 3000.0;
        let (mut me, mut gt3, mut proto, mut proto2) = (0.0f64, -100.0f64, -1500.0f64, -1125.0f64);
        let mut off_sp = RaceSpotter::new();
        let mut off_calls = Vec::new();
        let other = |name: &str, cls: &str, d: f64, speed: f32| ParticipantData {
            is_active: true,
            name: name.into(),
            car_class: cls.into(),
            race_state: RaceState::Racing,
            speed,
            current_lap_distance: (((d % LAP) + LAP) % LAP) as f32,
            laps_completed: (d / LAP).floor() as i32,
            world_position: [0.0, 0.0, d as f32],
            ..Default::default()
        };
        for t in times(0.0, 200.0) {
            let off = t - 130.0;
            let my_speed = if off < 0.0 {
                50.0
            } else if off < 1.0 {
                50.0 - 30.0 * off
            } else if off < 5.0 {
                20.0
            } else {
                f64::min(50.0, 20.0 + 5.0 * (off - 5.0))
            };
            me += my_speed * 0.05;
            gt3 += 50.0 * 0.05;
            proto += 57.5 * 0.05;
            proto2 += 57.5 * 0.05;
            let frame = TelemetryData {
                game_state: GameState::IngamePlaying,
                session_state: SessionState::Practice,
                race_state: RaceState::Racing,
                player_name: "Me".into(),
                track_length: LAP as f32,
                lap_distance: (me % LAP) as f32,
                laps_completed: (me / LAP) as i32,
                speed: my_speed as f32,
                car_class: "GT3".into(),
                world_position: [0.0, 0.0, me as f32],
                world_velocity: [0.0, 0.0, my_speed as f32],
                participants: vec![
                    ParticipantData {
                        is_active: true,
                        name: "Me".into(),
                        car_class: "GT3".into(),
                        race_state: RaceState::Racing,
                        speed: my_speed as f32,
                        current_lap_distance: (me % LAP) as f32,
                        world_position: [0.0, 0.0, me as f32],
                        ..Default::default()
                    },
                    other("Same", "GT3", gt3, 50.0),
                    other("Proto", "LMDh", proto, 57.5),
                    other("Near", "LMDh", proto2, 57.5),
                ],
                ..Default::default()
            };
            off_calls.extend(off_sp.update(&frame, t).into_iter().filter(|c| c.kind == SpotterKind::Behind));
        }
        let said: Vec<String> = off_calls.iter().map(|c| format!("{} {:?} ({})", c.trigger, c.driver, c.why)).collect();
        assert!(!off_calls.iter().any(|c| c.why.starts_with("Same")), "{said:?}");
        assert!(!off_calls.iter().any(|c| (130.0..=145.0).contains(&c.since)), "{said:?}");
        assert!(
            off_calls.iter().any(|c| c.why.starts_with("Proto") && c.trigger == "spot_faster_class_behind" && c.since > 145.0),
            "{said:?}"
        );
    }

    #[test]
    fn cars_known_by_their_position_only_get_the_sides_and_the_mirror() {
        // Assetto Corsa EVO: no field, only where the other cars are. The sides are called, nothing else.
        let frame = |now: f64| {
            let pz = (V as f64 * now) as f32;
            TelemetryData {
                game_state: GameState::IngamePlaying,
                session_state: SessionState::Race,
                race_state: RaceState::Racing,
                track_length: 4000.0,
                lap_distance: 100.0,
                speed: V,
                world_position: [0.0, 0.0, pz],
                world_velocity: [0.0, 0.0, V],
                other_cars: vec![
                    CarPosition { id: "7".into(), x: 3.5, y: 0.0, z: pz + 15.0 - 3.0 * now as f32 },
                    CarPosition { id: "9".into(), x: 0.0, y: 0.0, z: pz + 300.0 },
                ],
                ..Default::default()
            }
        };
        let mut spotter = RaceSpotter::new();
        let mut calls = Vec::new();
        let mut keys = HashSet::new();
        for now in times(0.0, 10.0) {
            calls.extend(spotter.update(&frame(now), now));
            keys.extend(spotter.mirror().iter().map(|m| m.key.clone()));
        }
        let got: Vec<&str> = calls.iter().map(|c| c.trigger).filter(|t| *t != "spot_still_there").collect();
        assert_eq!(got, ["spot_car_right", "spot_clear_right"]);
        assert!(calls[0].why.starts_with("Clear -> Right: car 1 3.5 m right, 4."), "{}", calls[0].why);
        assert_eq!(keys, HashSet::from(["#7".to_string()]));

        // In a mirrored world (the cross product the other way round) the same car is on the left
        let mut spotter = RaceSpotter::new();
        let mut first = None;
        for now in times(0.0, 5.0) {
            let mut t = frame(now);
            t.world_mirrored = true;
            first = first.or(spotter.update(&t, now).into_iter().next());
        }
        assert_eq!(first.map(|c| c.trigger), Some("spot_car_left"));
    }

    #[test]
    fn no_field_lets_a_side_go_quietly_and_a_kart_is_smaller() {
        let mut spotter = RaceSpotter::new();
        for now in times(0.0, 1.0) {
            spotter.update(&spot_frame(now, &[car("Mulder", 3.4, 0.5)]), now);
        }
        assert!(spotter.alongside() && !spotter.mirror().is_empty());
        // a frame without the field: no "clear" for a car we lost
        let mut alone = spot_frame(1.0, &[]);
        alone.participants.clear();
        assert!(spotter.update(&alone, 1.0).is_empty());
        assert!(!spotter.alongside() && spotter.mirror().is_empty());

        spotter.reset();
        assert!(spotter.pit_entry().is_nan() && spotter.usual_speed_at(100.0).is_nan() && spotter.normal_speed_at(100.0).is_nan());

        let mut kart = RaceSpotter::new();
        kart.for_car(true);
        assert_eq!((kart.car_length, kart.car_width), (1.9, 1.4));
        assert!((kart.max_side_distance() - 3.22).abs() < 1e-5 && (kart.min_side_distance() - 0.98).abs() < 1e-5);
        // 3.5 m to the side is alongside a car, and too far out for a kart
        let beside = run(&mut kart, 0.0, 1.0, |_| vec![car("Kart", -3.5, 0.0)]);
        assert!(beside.is_empty(), "{beside:?}");
        kart.for_car(false);
        assert_eq!((kart.car_length, kart.car_width), (4.7, 1.9));

        // the edge point for a car exactly on top of you is the side it would be on
        let s = RaceSpotter::new();
        assert_eq!((s.mirror_point(0.0, 0.0), s.mirror_point(0.0, -0.00001)), ((-1.0, 0.0), (1.0, 0.0)));
    }

    // ── against the C# ──────────────────────────────────────────────────────
    //
    // tools/spotter-sim drives a made-up race through the C# RaceSpotter. A copy of that tool with one addition wrote
    // down every frame it fed the spotter and what came back (the calls and the mirror), numbers as their bits:
    //   H  car|kart  session  track length  name|class ...
    //   F  now  lap distance  laps  position  speed  pit mode  x  z  vx  vz  then per car x|z|lap distance|laps|place|speed|pit mode
    //   C  trigger  driver  kind  since  why          (one per call of that frame)
    //   M  key|lon|lat|strength|near ...              (the mirror after that frame)
    // The same frames through this spotter must give the same.

    fn f32_bits(s: &str) -> f32 {
        f32::from_bits(u32::from_str_radix(s, 16).expect("hex bits of a float"))
    }

    fn f64_bits(s: &str) -> f64 {
        f64::from_bits(u64::from_str_radix(s, 16).expect("hex bits of a double"))
    }

    fn pit_mode(s: &str) -> PitMode {
        match s {
            "0" => PitMode::None,
            "1" => PitMode::DrivingIntoPits,
            "2" => PitMode::InPit,
            "3" => PitMode::DrivingOutOfPits,
            "4" => PitMode::InGarage,
            "5" => PitMode::DrivingOutOfGarage,
            other => panic!("pit mode {other}"),
        }
    }

    /// Replays a dump; returns (frames, calls, the largest difference in a mirror strength or size).
    fn replay_csharp_dump(text: &str) -> (usize, usize, f32) {
        let mut spotter = RaceSpotter::new();
        let mut field: Vec<(String, String)> = Vec::new();
        let mut session = SessionState::Race;
        let mut track_length = 0.0f32;
        let mut got: Vec<SpotterCall> = Vec::new();
        let (mut frames, mut calls, mut next_call, mut worst) = (0usize, 0usize, 0usize, 0.0f32);
        let mut now = 0.0f64;
        for line in text.lines() {
            let cols: Vec<&str> = line.split('\t').collect();
            match cols[0] {
                "H" => {
                    spotter.for_car(cols[1] == "kart");
                    session = if cols[2] == "Practice" { SessionState::Practice } else { SessionState::Race };
                    track_length = f32_bits(cols[3]);
                    field = cols[4..]
                        .iter()
                        .map(|c| {
                            let (name, class) = c.split_once('|').expect("name|class");
                            (name.to_string(), class.to_string())
                        })
                        .collect();
                }
                "F" => {
                    assert_eq!(next_call, got.len(), "at {now} s the C# made fewer calls: {:?}", &got[next_call..]);
                    now = f64_bits(cols[1]);
                    let participants: Vec<ParticipantData> = cols[11..]
                        .iter()
                        .zip(&field)
                        .map(|(c, (name, class))| {
                            let v: Vec<&str> = c.split('|').collect();
                            ParticipantData {
                                is_active: true,
                                name: name.clone(),
                                car_class: class.clone(),
                                world_position: [f32_bits(v[0]), 0.0, f32_bits(v[1])],
                                current_lap_distance: f32_bits(v[2]),
                                laps_completed: v[3].parse().unwrap(),
                                race_position: v[4].parse().unwrap(),
                                speed: f32_bits(v[5]),
                                pit_mode: pit_mode(v[6]),
                                race_state: RaceState::Racing,
                                ..Default::default()
                            }
                        })
                        .collect();
                    assert_eq!(participants.len(), field.len());
                    let t = TelemetryData {
                        game_state: GameState::IngamePlaying,
                        session_state: session,
                        race_state: RaceState::Racing,
                        player_name: "André de Jong".into(),
                        track_length,
                        lap_distance: f32_bits(cols[2]),
                        laps_completed: cols[3].parse().unwrap(),
                        position: cols[4].parse().unwrap(),
                        speed: f32_bits(cols[5]),
                        pit_mode: pit_mode(cols[6]),
                        car_class: "GT3".into(),
                        world_position: [f32_bits(cols[7]), 0.0, f32_bits(cols[8])],
                        world_velocity: [f32_bits(cols[9]), 0.0, f32_bits(cols[10])],
                        participants,
                        ..Default::default()
                    };
                    got = spotter.update(&t, now);
                    next_call = 0;
                    frames += 1;
                }
                "C" => {
                    let call = got.get(next_call).unwrap_or_else(|| panic!("at {now} s the C# also called: {line}"));
                    let said = format!(
                        "{}\t{}\t{:?}\t{:016x}\t{}",
                        call.trigger,
                        call.driver.as_deref().unwrap_or("-"),
                        call.kind,
                        call.since.to_bits(),
                        call.why
                    );
                    assert_eq!(said, cols[1..].join("\t"), "at {now} s");
                    next_call += 1;
                    calls += 1;
                }
                "M" => {
                    let theirs: Vec<&str> = cols[1..].iter().copied().filter(|c| !c.is_empty()).collect();
                    let keys: Vec<&str> = spotter.mirror().iter().map(|m| m.key.as_str()).collect();
                    assert_eq!(keys, theirs.iter().map(|c| c.split('|').next().unwrap()).collect::<Vec<_>>(), "at {now} s");
                    for (m, c) in spotter.mirror().iter().zip(&theirs) {
                        let v: Vec<&str> = c.split('|').collect();
                        assert_eq!((m.lon.to_bits(), m.lat.to_bits()), (f32_bits(v[1]).to_bits(), f32_bits(v[2]).to_bits()), "at {now} s");
                        worst = worst.max((m.strength - f32_bits(v[3])).abs()).max((m.near - f32_bits(v[4])).abs());
                    }
                }
                _ => {}
            }
        }
        assert_eq!(next_call, got.len());
        (frames, calls, worst)
    }

    #[test]
    fn the_same_frames_give_the_calls_and_the_mirror_of_the_csharp_spotter_sim() {
        // SpotterSim --laps 3 --cars 8 --multiclass 2 --stop-lap 1 --accident-lap 2 --pit-lap 2 --seed 1, its first
        // 33.5 s: the rolling start two by two, cars alongside on both sides, three wide, a car stopped on the track.
        let (frames, calls, worst) = replay_csharp_dump(include_str!("testdata/spotter_sim_seed1.tsv"));
        assert_eq!((frames, calls), (669, 15));
        // the glow's strength goes through pow and exp, which the two runtimes may round differently in the last digit
        assert!(worst < 1e-5, "{worst}");
    }

    #[test]
    fn whole_runs_of_the_csharp_spotter_sim_when_they_are_at_hand() {
        // Whole races are megabytes: not kept here. PITCREW_SPOTTER_SIM_DUMPS names dumps to replay (separated by ;).
        let Ok(paths) = std::env::var("PITCREW_SPOTTER_SIM_DUMPS") else { return };
        for path in paths.split(';').filter(|p| !p.is_empty()) {
            let text = std::fs::read_to_string(path).unwrap_or_else(|e| panic!("{path}: {e}"));
            let (frames, calls, worst) = replay_csharp_dump(&text);
            println!("{path}: {frames} frames, {calls} calls, mirror within {worst}");
            assert!(frames > 0 && worst < 1e-4, "{path}: {worst}");
        }
    }
}
