//! The golden replay: the port against the C# `RaceCommentary`, line for line.
//!
//! `testdata/generator` (C#) ran the real `RaceCommentary` and `ParticipantTracker` over simulated races and wrote,
//! per scenario, a tape (everything that went in) and a golden file (everything that came out). Here each tape is
//! played through the port, with stand-ins that read the tape where the C# had the tracker, the lines and the air,
//! and what comes out is compared with the golden file. See `testdata/README.md`.

use std::cell::{Cell, RefCell};
use std::collections::{HashMap, VecDeque};
use std::rc::Rc;

use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::coaching::session_memory::SessionMemory;
use pitcrew_core::models::{
    FlagColour, GameState, ParticipantData, PitMode, RaceState, SessionState, TelemetryData,
};

use super::clock::{self, Ticks};
use super::stand_ins::*;
use super::text;
use super::{RaceCommentary, ServerEvent, TrackRecord, WatchIntro};

fn testdata(name: &str) -> String {
    let path = format!(
        "{}/src/commentary/testdata/{name}",
        env!("CARGO_MANIFEST_DIR")
    );
    std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("{path}: {e}"))
}

fn f32_of(hex: &str) -> f32 {
    f32::from_bits(u32::from_str_radix(hex, 16).expect("a float in hex"))
}

fn opt_f32(hex: &str) -> Option<f32> {
    (hex != "-").then(|| f32_of(hex))
}

fn f64_of(hex: &str) -> f64 {
    f64::from_bits(u64::from_str_radix(hex, 16).expect("a double in hex"))
}

fn hex(v: f32) -> String {
    format!("{:08x}", v.to_bits())
}

fn opt_hex(v: Option<f32>) -> String {
    v.map(hex).unwrap_or_else(|| "-".to_string())
}

fn opt_hex64(v: Option<f64>) -> String {
    v.map(|v| format!("{:016x}", v.to_bits()))
        .unwrap_or_else(|| "-".to_string())
}

fn int(s: &str) -> i32 {
    s.parse().expect("a whole number")
}

fn flag(s: &str) -> bool {
    s == "1"
}

/// What comes out, as the generator writes it: the kind, the time in ticks, the rest.
#[derive(Clone)]
struct Output {
    lines: Rc<RefCell<Vec<String>>>,
    time: Rc<Cell<f64>>,
}

impl Output {
    fn write(&self, kind: &str, rest: &str) {
        self.lines
            .borrow_mut()
            .push(format!("{kind}\t{}\t{rest}", clock::ticks(self.time.get())));
    }
}

// ═══════════════════════════════════════════════════════════════
// The lines and the words (ResponseManager, L, CornerCoachPhrases, in English)
// ═══════════════════════════════════════════════════════════════

struct TestBook {
    lines: HashMap<String, Vec<String>>,
    strings: HashMap<String, String>,
    random: RefCell<DotNetRandom>,
    recent_picks: RefCell<HashMap<String, VecDeque<usize>>>,
}

impl TestBook {
    fn new(seed: i32) -> Self {
        let mut lines = HashMap::new();
        for line in testdata("fred_lines.txt").lines() {
            let mut parts = line.split('\t');
            let trigger = parts.next().unwrap_or_default().to_string();
            lines.insert(trigger, parts.map(str::to_string).collect());
        }
        let mut strings = HashMap::new();
        for line in testdata("strings.txt").lines() {
            if let Some((key, value)) = line.split_once('\t') {
                strings.insert(key.to_string(), value.to_string());
            }
        }
        TestBook {
            lines,
            strings,
            random: RefCell::new(DotNetRandom::new(seed + 1000)),
            recent_picks: RefCell::new(HashMap::new()),
        }
    }

    /// `ResponseManager.PickFresh`: a random variant that was not among the last ones of this trigger.
    fn pick_fresh(&self, key: String, count: usize) -> usize {
        if count <= 1 {
            return 0;
        }
        let mut picks = self.recent_picks.borrow_mut();
        let recent = picks.entry(key).or_default();
        let allowed: Vec<usize> = (0..count).filter(|i| !recent.contains(i)).collect();
        let mut random = self.random.borrow_mut();
        let index = if !allowed.is_empty() {
            allowed[random.next_max(allowed.len() as i32) as usize]
        } else {
            random.next_max(count as i32) as usize
        };
        recent.push_back(index);
        let keep = (count - 1).min((count / 2).max(1));
        while recent.len() > keep {
            recent.pop_front();
        }
        index
    }

    /// `CornerCoachPhrases.Words`.
    fn words(&self, n: i32) -> String {
        if (2..=9).contains(&n) {
            self.text(&format!("speech.num.{n}"), &[])
        } else {
            n.to_string()
        }
    }
}

impl PhraseBook for TestBook {
    fn current_language(&self) -> String {
        "en".to_string()
    }

    fn random_response(&self, persona: &str, trigger: &str) -> String {
        match self.lines.get(trigger) {
            Some(list) if !list.is_empty() && persona == "Fred" => {
                list[self.pick_fresh(format!("en:{persona}:{trigger}"), list.len())].clone()
            }
            _ => String::new(),
        }
    }

    fn forget_last_choice(&self) {}

    fn text(&self, key: &str, args: &[PhraseValue]) -> String {
        let template = self.strings.get(key).map(String::as_str).unwrap_or(key);
        if args.is_empty() {
            return template.to_string();
        }
        text::format(template, args).unwrap_or_else(|| template.to_string())
    }

    fn agree(&self, text: &str) -> String {
        text.to_string()
    }

    /// `CornerCoachPhrases.SecondsText`.
    fn seconds_text(&self, seconds: f32) -> String {
        let s = seconds.abs();
        if s < 0.075 {
            return self.text("speech.half_tenth", &[]);
        }
        if s < 0.95 {
            let tenths = text::round_even(s * 10.0) as i32;
            return if tenths <= 1 {
                self.text("speech.one_tenth", &[])
            } else {
                self.text("speech.tenths", &[PhraseValue::Text(self.words(tenths))])
            };
        }
        self.text(
            "speech.seconds",
            &[PhraseValue::Text(text::fixed_f32(s, 1, 1))],
        )
    }

    /// `CornerCoachPhrases.LapTimeText`.
    fn lap_time_text(&self, seconds: f32) -> String {
        if seconds <= 0.0 {
            return String::new();
        }
        let min = (seconds / 60.0) as i32;
        let sec = seconds - (min * 60) as f32;
        if min > 0 {
            format!("{min}:{}", text::fixed_f32(sec, 1, 2))
        } else {
            text::fixed_f32(sec, 1, 1)
        }
    }
}

/// The numbers and the times as .NET makes them, against a sample the generator wrote.
#[test]
fn numbers_and_times_as_dotnet() {
    let book = TestBook::new(0);
    let mut checked = 0;
    for line in testdata("values.txt").lines() {
        let parts: Vec<&str> = line.split('\t').collect();
        match parts[0] {
            "sec" => assert_eq!(
                book.seconds_text(f32_of(parts[1])),
                parts[2],
                "seconds {}",
                f32_of(parts[1])
            ),
            "lap" => assert_eq!(
                book.lap_time_text(f32_of(parts[1])),
                parts[2],
                "lap time {}",
                f32_of(parts[1])
            ),
            "f0" => assert_eq!(
                text::fixed_f32(f32_of(parts[1]), 0, 1),
                parts[2],
                "whole {}",
                f32_of(parts[1])
            ),
            "d1" => assert_eq!(
                text::fixed(f64_of(parts[1]), 1),
                parts[2],
                "one decimal {}",
                f64_of(parts[1])
            ),
            "add" => {
                let ticks: Ticks = parts[2].parse().expect("ticks");
                assert_eq!(
                    clock::ticks(f64_of(parts[1])),
                    ticks,
                    "ticks of {}",
                    f64_of(parts[1])
                );
            }
            "round" => {
                let v = f32_of(parts[1]);
                assert_eq!(hex(text::round_even(v)), parts[2], "round {v}");
                assert_eq!(
                    hex(text::round_digits(v, 1)),
                    parts[3],
                    "round {v} to one decimal"
                );
                assert_eq!(
                    hex(text::round_digits(v, 2)),
                    parts[4],
                    "round {v} to two decimals"
                );
            }
            other => panic!("values.txt: {other}"),
        }
        checked += 1;
    }
    assert!(checked > 4000, "values.txt is short: {checked}");
}

// ═══════════════════════════════════════════════════════════════
// The air (the generator's GenAir)
// ═══════════════════════════════════════════════════════════════

struct TestAir {
    out: Output,
    /// 0: twelve seconds between two lines; 1: as with sound, free a second after the line has been said; 2: eight
    /// seconds between two lines.
    mode: i32,
    take: bool,
    last: Cell<f64>,
    last_end: Cell<f64>,
}

impl TestAir {
    fn now(&self) -> f64 {
        self.out.time.get()
    }
}

impl Air for TestAir {
    fn is_clear(&self) -> bool {
        if self.mode == 1 {
            self.now() - self.last_end.get() >= 1.0
        } else {
            self.now() - self.last.get() >= if self.mode == 2 { 8.0 } else { 12.0 }
        }
    }

    fn say(&self, text: &str, persona: &str, trigger: &str) -> bool {
        self.last.set(self.now());
        self.last_end
            .set(self.now() + text.encode_utf16().count() as f64 / 15.0);
        self.out
            .write("say", &format!("{persona}\t{trigger}\t{text}"));
        true
    }

    fn taken(&self, topic: &str, persona: &str) -> bool {
        let taken = self.take && topic.encode_utf16().map(i32::from).sum::<i32>() % 3 == 0;
        self.out.write(
            "taken",
            &format!("{topic}\t{persona}\t{}", i32::from(taken)),
        );
        taken
    }

    fn claim(&self, topic: &str, persona: &str) {
        self.out.write("claim", &format!("{topic}\t{persona}"));
    }

    fn interrupt(&self, persona: &str) {
        if self.last_end.get() <= self.now() {
            return;
        }
        self.last_end.set(self.now());
        self.last.set(self.now() - 12.0);
        self.out.write("cut", persona);
    }
}

// ═══════════════════════════════════════════════════════════════
// The tracker, from the tape: what `ParticipantTracker` knew at each moment
// ═══════════════════════════════════════════════════════════════

#[derive(Default)]
struct TapeDriver {
    name: String,
    position: i32,
    grid: i32,
    laps: i32,
    best: f32,
    pace: Option<f32>,
    in_pit: bool,
    stops: i32,
    led: i32,
    finished: bool,
    class: String,
    rank: i32,
    vehicle: String,
    active: bool,
    retired: bool,
    why: Option<String>,
    /// The crossing times per timing point, and those of the lap before (`Cross`, `PrevCross`).
    cross: Vec<f32>,
    prev: Vec<f32>,
    /// The timing point the car passed last (of `LastDist`), -1 when not known.
    segment: i32,
}

#[derive(Default)]
struct TapeState {
    drivers: Vec<TapeDriver>,
    player: String,
    /// `_field`: the order as it was when it was last asked for; dropped when the tape says the C# dropped it.
    cache: Option<Rc<[Driver]>>,
    has_field: bool,
    multiclass: bool,
    grid_known: bool,
    classes: Vec<String>,
    points: usize,
    session_start: Ticks,
}

struct TapeTracker {
    s: RefCell<TapeState>,
    time: Rc<Cell<f64>>,
}

impl TapeState {
    fn snapshot(&self, d: &TapeDriver) -> Driver {
        Driver {
            name: d.name.clone(),
            position: d.position,
            grid: d.grid,
            laps_completed: d.laps,
            best_lap: d.best,
            pace: d.pace,
            in_pit: d.in_pit,
            pit_stops: d.stops,
            laps_led: d.led,
            is_player: d.name == self.player,
            finished: d.finished,
            class: d.class.clone(),
            class_position: d.rank,
            vehicle_id: d.vehicle.clone(),
        }
    }

    fn find(&self, name: &str) -> Option<&TapeDriver> {
        self.drivers.iter().find(|d| d.name == name)
    }
}

impl FieldTracker for TapeTracker {
    fn field(&self) -> Rc<[Driver]> {
        let mut s = self.s.borrow_mut();
        if s.cache.is_none() {
            let mut field: Vec<Driver> = s
                .drivers
                .iter()
                .filter(|d| d.active && !d.retired && d.position > 0)
                .map(|d| s.snapshot(d))
                .collect();
            field.sort_by_key(|d| d.position);
            s.cache = Some(Rc::from(field));
        }
        s.cache.clone().unwrap_or_else(|| Rc::from(Vec::new()))
    }

    fn get(&self, name: &str) -> Option<Driver> {
        let s = self.s.borrow();
        s.find(name).map(|d| s.snapshot(d))
    }

    fn has_field(&self) -> bool {
        self.s.borrow().has_field
    }

    fn multiclass(&self) -> bool {
        self.s.borrow().multiclass
    }

    fn grid_known(&self) -> bool {
        self.s.borrow().grid_known
    }

    fn classes(&self) -> Vec<String> {
        self.s.borrow().classes.clone()
    }

    /// `ParticipantTracker.Gap`, on the crossing times of the tape.
    fn gap_between(&self, ahead: &str, behind: &str) -> Option<f32> {
        let s = self.s.borrow();
        let a = s.find(ahead)?;
        let b = s.find(behind)?;
        if s.points == 0 || b.segment < 0 {
            return None;
        }
        let k = b.segment as usize;
        let tb = b.cross[k];
        let seconds = clock::seconds(clock::ticks(self.time.get()) - s.session_start) as f32;
        if tb < 0.0 || seconds - tb > 30.0 {
            return None;
        }
        let ta = if a.cross[k] <= tb {
            a.cross[k]
        } else {
            a.prev[k]
        };
        if ta < 0.0 {
            return None;
        }
        let gap = tb - ta;
        (0.0..120.0).contains(&gap).then_some(gap)
    }

    fn why_lost_place(&self, name: &str) -> Option<String> {
        if name.is_empty() {
            return None;
        }
        self.s.borrow().find(name).and_then(|d| d.why.clone())
    }

    fn same_vehicle(&self, old_name: &str, new_name: &str) -> bool {
        if old_name.is_empty() || new_name.is_empty() {
            return false;
        }
        if old_name == new_name {
            return true;
        }
        let s = self.s.borrow();
        match (s.find(old_name), s.find(new_name)) {
            (Some(old), Some(current)) => !old.vehicle.is_empty() && old.vehicle == current.vehicle,
            _ => false,
        }
    }
}

// ═══════════════════════════════════════════════════════════════
// The fake AI (the generator's FakeAi)
// ═══════════════════════════════════════════════════════════════

struct TestAi {
    out: Output,
    asked: i32,
}

/// An answer that is there once the clock is past its time.
struct Later {
    due: f64,
    line: String,
    time: Rc<Cell<f64>>,
}

impl AiAnswer for Later {
    fn poll(&mut self) -> AiPoll {
        if self.time.get() >= self.due {
            AiPoll::Done(Some(self.line.clone()))
        } else {
            AiPoll::Pending
        }
    }
}

impl AiColour for TestAi {
    fn ask(
        &mut self,
        persona: &str,
        f: &RaceFacts,
        _cancel: &AiCancel,
    ) -> Result<Box<dyn AiAnswer>, String> {
        let cars: Vec<String> = f
            .cars
            .iter()
            .map(|c| {
                format!(
                    "{},{},{},{},{},{},{},{},{},{}",
                    c.position,
                    c.class_position,
                    c.name,
                    c.car_class.as_deref().unwrap_or("-"),
                    opt_hex(c.gap_ahead_s),
                    i32::from(c.in_pit),
                    c.pit_stops,
                    i32::from(c.is_player),
                    c.completed_laps,
                    opt_hex(c.recent_pace_seconds)
                )
            })
            .collect();
        self.out.write(
            "facts",
            &format!(
                "{persona}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}",
                f.track,
                f.leader_lap,
                f.total_laps,
                f.field_size,
                f.player,
                i32::from(f.replay),
                opt_hex64(f.elapsed_seconds),
                opt_hex64(f.remaining_seconds),
                opt_hex(f.rain_density),
                opt_hex(f.track_temperature),
                f.angle,
                cars.join(";")
            ),
        );
        for e in &f.recent_events {
            self.out.write("facts-event", e);
        }
        for e in &f.recent_commentary {
            self.out.write("facts-said", e);
        }
        for e in &f.background {
            self.out.write("facts-background", e);
        }

        self.asked += 1;
        let turn = self.asked % 5;
        // the closest gap in the facts (the first of equal ones)
        let mut close: Option<&RaceCar> = None;
        for c in f.cars.iter().filter(|c| c.gap_ahead_s.is_some()) {
            if close.is_none_or(|best| c.gap_ahead_s < best.gap_ahead_s) {
                close = Some(c);
            }
        }
        let line = match close {
            Some(c) => format!(
                "{} is {} s behind the car ahead in P{}.",
                c.name,
                text::fixed_f32(c.gap_ahead_s.unwrap_or(0.0), 1, 1),
                c.position
            ),
            None => format!("{} leads on lap {}.", f.cars[0].name, f.leader_lap),
        };
        match turn {
            4 => Err("no model".to_string()),
            0 => Ok(Box::new(AiPoll::Done(None))),
            1 => Ok(Box::new(AiPoll::Done(Some(line)))),
            _ => {
                let wait = if turn == 2 { 3.0 } else { 14.0 };
                Ok(Box::new(Later {
                    due: self.out.time.get() + wait,
                    line,
                    time: self.out.time.clone(),
                }))
            }
        }
    }
}

// ═══════════════════════════════════════════════════════════════
// The tape
// ═══════════════════════════════════════════════════════════════

/// The simulated track's corners (the generator's `SimTrack.CornerAt`).
fn corner_at(d: f32) -> String {
    const LENGTH: f32 = 4600.0;
    const CORNERS: [(f32, f32, &str); 7] = [
        (350.0, 60.0, "Turn 1"),
        (900.0, 70.0, "Turn 2"),
        (1500.0, 50.0, "Turn 3"),
        (2300.0, 90.0, "Turn 4"),
        (2900.0, 45.0, "the hairpin"),
        (3600.0, 70.0, "Turn 6"),
        (4200.0, 80.0, "Turn 7"),
    ];
    for (at, width, name) in CORNERS {
        let apart = (d - at).abs();
        if apart.min(LENGTH - apart) < width * 1.3 {
            return name.to_string();
        }
    }
    String::new()
}

fn game_state(n: i32) -> GameState {
    match n {
        1 => GameState::FrontEnd,
        2 => GameState::IngamePlaying,
        3 => GameState::IngamePaused,
        4 => GameState::IngameInMenuTimeTicking,
        5 => GameState::IngameRestarting,
        6 => GameState::IngameReplay,
        7 => GameState::FrontEndReplay,
        _ => GameState::Exited,
    }
}

fn session_state(n: i32) -> SessionState {
    match n {
        1 => SessionState::Practice,
        2 => SessionState::Test,
        3 => SessionState::Qualify,
        4 => SessionState::FormationLap,
        5 => SessionState::Race,
        6 => SessionState::TimeAttack,
        _ => SessionState::Invalid,
    }
}

fn race_state(n: i32) -> RaceState {
    match n {
        1 => RaceState::NotStarted,
        2 => RaceState::Racing,
        3 => RaceState::Finished,
        4 => RaceState::Disqualified,
        5 => RaceState::Retired,
        6 => RaceState::DNF,
        _ => RaceState::Invalid,
    }
}

fn pit_mode(n: i32) -> PitMode {
    match n {
        1 => PitMode::DrivingIntoPits,
        2 => PitMode::InPit,
        3 => PitMode::DrivingOutOfPits,
        4 => PitMode::InGarage,
        5 => PitMode::DrivingOutOfGarage,
        _ => PitMode::None,
    }
}

fn flag_colour(n: i32) -> FlagColour {
    match n {
        1 => FlagColour::Green,
        2 => FlagColour::Blue,
        3 => FlagColour::WhiteSlowCar,
        4 => FlagColour::WhiteFinalLap,
        5 => FlagColour::Red,
        6 => FlagColour::Yellow,
        7 => FlagColour::DoubleYellow,
        8 => FlagColour::BlackAndWhite,
        9 => FlagColour::BlackOrangeCircle,
        10 => FlagColour::Black,
        11 => FlagColour::Chequered,
        _ => FlagColour::None,
    }
}

fn set_telemetry(t: &mut TelemetryData, key: &str, v: &str) {
    match key {
        "gs" => t.game_state = game_state(int(v)),
        "ss" => t.session_state = session_state(int(v)),
        "rs" => t.race_state = race_state(int(v)),
        "voc" => t.viewing_other_car = flag(v),
        "tn" => t.track_name = v.to_string(),
        "tv" => t.track_variation = v.to_string(),
        "ttn" => t.translated_track_name = v.to_string(),
        "ttv" => t.translated_track_variation = v.to_string(),
        "cn" => t.car_name = v.to_string(),
        "cdn" => t.car_display_name = v.to_string(),
        "cc" => t.car_class = v.to_string(),
        "pos" => t.position = int(v),
        "np" => t.num_participants = int(v),
        "cl" => t.current_lap = int(v),
        "lc" => t.laps_completed = int(v),
        "li" => t.lap_invalidated = flag(v),
        "pn" => t.player_name = v.to_string(),
        "str" => t.session_time_remaining = f32_of(v),
        "sd" => t.session_duration = f32_of(v),
        "rpm" => t.rpm = f32_of(v),
        "cf" => t.car_flags = v.parse().expect("car flags"),
        "wx" => t.world_position[0] = f32_of(v),
        "wz" => t.world_position[2] = f32_of(v),
        "at" => t.ambient_temp = f32_of(v),
        "tt" => t.track_temp = f32_of(v),
        "lci" => t.last_collision_index = int(v),
        "pm" => t.pit_mode = pit_mode(int(v)),
        "hf" => t.highest_flag = flag_colour(int(v)),
        "rd" => t.rain_density = f32_of(v),
        "lie" => t.laps_in_event = v.parse().expect("laps in event"),
        "lf" => t.leader_finished = flag(v),
        other => panic!("telemetry key {other}"),
    }
}

fn set_participant(p: &mut ParticipantData, key: &str, v: &str) {
    match key {
        "a" => p.is_active = flag(v),
        "n" => p.name = v.to_string(),
        "c" => p.car_class = v.to_string(),
        "r" => p.race_position = int(v),
        "l" => p.laps_completed = int(v),
        other => panic!("participant key {other}"),
    }
}

fn set_driver(d: &mut TapeDriver, key: &str, v: &str) {
    match key {
        "po" => d.position = int(v),
        "gr" => d.grid = int(v),
        "la" => d.laps = int(v),
        "bl" => d.best = f32_of(v),
        "pa" => d.pace = opt_f32(v),
        "ip" => d.in_pit = flag(v),
        "st" => d.stops = int(v),
        "ll" => d.led = int(v),
        "fi" => d.finished = flag(v),
        "cl" => d.class = v.to_string(),
        "rk" => d.rank = int(v),
        "vi" => d.vehicle = v.to_string(),
        "ac" => d.active = flag(v),
        "re" => d.retired = flag(v),
        other => panic!("driver key {other}"),
    }
}

fn record(s: &str) -> Option<TrackRecord> {
    if s == "-" {
        return None;
    }
    let parts: Vec<&str> = s.split('|').collect();
    Some(TrackRecord {
        driver: parts[0].to_string(),
        car: parts[1].to_string(),
        lap_time: f32_of(parts[2]),
        own: flag(parts[3]),
    })
}

struct Player {
    out: Output,
    time: Rc<Cell<f64>>,
    dt: f64,
    tracker: Rc<TapeTracker>,
    air: Rc<TestAir>,
    commentary: RaceCommentary,
    telemetry: TelemetryData,
    queue: String,
    result: String,
}

impl Player {
    fn new(config: &[&str]) -> Player {
        let setting = |key: &str| -> &str {
            config
                .iter()
                .find_map(|part| {
                    part.split_once('=')
                        .filter(|(k, _)| *k == key)
                        .map(|(_, v)| v)
                })
                .unwrap_or_else(|| panic!("CFG without {key}"))
        };
        let seed = int(setting("seed"));
        let time = Rc::new(Cell::new(0.0));
        let out = Output {
            lines: Rc::new(RefCell::new(Vec::new())),
            time: time.clone(),
        };
        let air = Rc::new(TestAir {
            out: out.clone(),
            mode: int(setting("air")),
            take: flag(setting("take")),
            last: Cell::new(-999.0),
            last_end: Cell::new(-999.0),
        });
        let tracker = Rc::new(TapeTracker {
            s: RefCell::new(TapeState::default()),
            time: time.clone(),
        });
        let mut commentary =
            RaceCommentary::with_seed(Rc::new(TestBook::new(seed)), air.clone(), seed);
        let clock_time = time.clone();
        commentary.clock = Box::new(move || clock_time.get());
        if flag(setting("corners")) {
            commentary.corner_name = Some(Box::new(corner_at));
        }
        commentary.continuous = flag(setting("continuous"));
        commentary.replay_viewing = flag(setting("replay"));
        commentary.player_spoken_name = setting("spoken").to_string();
        commentary.attach(tracker.clone());
        if flag(setting("ai")) {
            let log = out.clone();
            commentary.ai_log = Some(Box::new(move |m| log.write("ai", m)));
            commentary.ai_colour = Some(Box::new(TestAi {
                out: out.clone(),
                asked: 0,
            }));
        }
        Player {
            out,
            time,
            dt: f64_of(setting("dt")),
            tracker,
            air,
            commentary,
            telemetry: TelemetryData::default(),
            queue: String::new(),
            result: "-".to_string(),
        }
    }

    fn dump_queue(&mut self) {
        let ticks = |seconds: f64| (seconds * 1e7).round() as i64;
        let parts: Vec<String> = self
            .commentary
            .pending_moments()
            .iter()
            .map(|m| {
                format!(
                    "{};{};{};{};{};{};{}",
                    m.key,
                    m.priority,
                    i32::from(m.routine),
                    ticks(m.created),
                    ticks(m.not_before),
                    ticks(m.expires),
                    m.topic.as_deref().unwrap_or("-")
                )
            })
            .collect();
        let queue = parts.join("|");
        if queue != self.queue {
            self.out.write("q", &queue);
            self.queue = queue;
        }
    }

    fn play(&mut self, p: &[&str]) {
        match p[0] {
            "+" => {
                for _ in 0..p.get(1).map(|n| int(n)).unwrap_or(1) {
                    self.time.set(self.time.get() + self.dt);
                }
            }
            // ── the tracker ──
            "TS" => {
                let mut s = self.tracker.s.borrow_mut();
                *s = TapeState {
                    points: p[1].parse().expect("points"),
                    session_start: clock::ticks(self.time.get()),
                    ..TapeState::default()
                };
            }
            "F" => self.tracker.s.borrow_mut().cache = None,
            "G" => {
                let mut s = self.tracker.s.borrow_mut();
                s.has_field = flag(p[1]);
                s.multiclass = flag(p[2]);
                s.grid_known = flag(p[3]);
            }
            "C" => {
                self.tracker.s.borrow_mut().classes = p[1..]
                    .iter()
                    .filter(|cls| !cls.is_empty())
                    .map(|cls| cls.to_string())
                    .collect()
            }
            "P" => {
                self.tracker.s.borrow_mut().player =
                    p.get(1).copied().unwrap_or_default().to_string()
            }
            "DC" => {
                let mut s = self.tracker.s.borrow_mut();
                let count: usize = p[1].parse().expect("drivers");
                s.drivers.resize_with(count, TapeDriver::default);
            }
            "DN" => {
                let mut s = self.tracker.s.borrow_mut();
                let points = s.points;
                s.drivers[int(p[1]) as usize] = TapeDriver {
                    name: p[2].to_string(),
                    cross: vec![-1.0; points],
                    prev: vec![-1.0; points],
                    segment: -1,
                    ..TapeDriver::default()
                };
            }
            "d" => {
                let mut s = self.tracker.s.borrow_mut();
                let d = &mut s.drivers[int(p[1]) as usize];
                for part in &p[2..] {
                    let (key, value) = part.split_once('=').expect("key=value");
                    set_driver(d, key, value);
                }
            }
            "w" => {
                let why = p.get(2).copied().unwrap_or_default();
                self.tracker.s.borrow_mut().drivers[int(p[1]) as usize].why =
                    (!why.is_empty()).then(|| why.to_string());
            }
            "x" | "y" => {
                let mut s = self.tracker.s.borrow_mut();
                let d = &mut s.drivers[int(p[1]) as usize];
                let k = int(p[2]) as usize;
                d.prev[k] = if p[0] == "y" {
                    f32_of(p[4])
                } else {
                    d.cross[k]
                };
                d.cross[k] = f32_of(p[3]);
                d.segment = k as i32;
            }
            "l" => self.tracker.s.borrow_mut().drivers[int(p[1]) as usize].segment = int(p[2]),
            "E" => self.event(&p[1..]),
            // ── the telemetry ──
            "T" => {
                for part in &p[1..] {
                    let (key, value) = part.split_once('=').expect("key=value");
                    set_telemetry(&mut self.telemetry, key, value);
                }
            }
            "N" => self.telemetry.participants.resize_with(
                p[1].parse().expect("participants"),
                ParticipantData::default,
            ),
            "p" => {
                let participant = &mut self.telemetry.participants[int(p[1]) as usize];
                for part in &p[2..] {
                    let (key, value) = part.split_once('=').expect("key=value");
                    set_participant(participant, key, value);
                }
            }
            // ── the calls ──
            "SS" => {
                self.telemetry.lap_distance = f32_of(p[4]);
                self.telemetry.speed = f32_of(p[5]);
                let watch = match int(p[3]) {
                    1 => WatchIntro::Replay,
                    2 => WatchIntro::Live,
                    _ => WatchIntro::None,
                };
                self.commentary
                    .start_session(&self.telemetry, p[1], flag(p[2]), watch);
                self.dump_queue();
            }
            "o" => {
                if p.len() > 2 {
                    self.telemetry.lap_distance = f32_of(p[1]);
                    self.telemetry.speed = f32_of(p[2]);
                }
                self.commentary.observe(&self.telemetry);
            }
            "PL" => self.commentary.on_player_lap(f32_of(p[1]), flag(p[2])),
            "SE" => self.commentary.post_server_event(ServerEvent {
                kind: p[1].to_string(),
                driver: p[2].to_string(),
                other: (p[3] != "-").then(|| p[3].to_string()),
            }),
            "SA" => self.commentary.server_feed_alive(f64_of(p[1])),
            "PI" => {
                let said = self.commentary.player_incident(p[1], f32_of(p[2]));
                self.out.write("ret", &format!("PI\t{}", i32::from(said)));
            }
            "PC" => {
                let said = self
                    .commentary
                    .player_contact(&self.telemetry, flag(p[1]), flag(p[2]));
                self.out.write("ret", &format!("PC\t{}", i32::from(said)));
            }
            "TR" => self
                .commentary
                .set_track_records(p[1], record(p[2]), record(p[3])),
            "PH" => self.commentary.set_player_history(Some(SessionMemory {
                session_id: 1,
                session_type: "Race".to_string(),
                finish_rank: Some(int(p[1])),
                class_name: (p[2] != "-").then(|| p[2].to_string()),
                ..SessionMemory::default()
            })),
            "SU" => {
                self.commentary.suspend();
                self.dump_queue();
            }
            "B" => {
                self.air.say("(Jack or Carlo talks)", p[1], "other");
            }
            ";" => {
                self.commentary.speak_next();
                self.dump_queue();
                let result = match self.commentary.player_result() {
                    Some(r) => format!(
                        "{}\t{}\t{}\t{}",
                        r.rank,
                        r.grid,
                        r.field
                            .map(|n| n.to_string())
                            .unwrap_or_else(|| "-".to_string()),
                        r.class.as_deref().unwrap_or("-")
                    ),
                    None => "-".to_string(),
                };
                if result != self.result {
                    self.out.write("pr", &result);
                    self.result = result;
                }
            }
            "END" => {
                let (leader, fastest, time) = (p[1], p[2], f32_of(p[3]));
                for (name, position) in [(leader, 3), ("", 4), (leader, 1), (leader, 0)] {
                    let line = self.commentary.status_line(name, position);
                    self.out.write("status", &line);
                }
                for (time, player) in [(time, false), (time, true), (0.0, false)] {
                    let line = self.commentary.fastest_line(fastest, time, player);
                    self.out.write("fastest", &line);
                }
                self.out.write(
                    "intro",
                    if self.commentary.watch_intro_said() {
                        "1"
                    } else {
                        "0"
                    },
                );
                for e in self.commentary.race_events() {
                    self.out.write("event", &e);
                }
            }
            other => panic!("tape op {other}"),
        }
    }

    /// An event of the tracker: the commentary hears it at this moment, with the tracker as the tape has it now.
    fn event(&mut self, p: &[&str]) {
        let c = &mut self.commentary;
        let driver = |p: &[&str]| DriverEvent {
            driver_name: p[1].to_string(),
            position: int(p[2]),
            is_player: flag(p[3]),
            class: p[4].to_string(),
        };
        match p[0] {
            "overtake" => c.on_overtake(&OvertakeEvent {
                class: p[1].to_string(),
                overtaker_name: p[2].to_string(),
                passed_name: p[3].to_string(),
                new_position: int(p[4]),
                lap_distance: f32_of(p[5]),
                pace_delta: opt_f32(p[6]),
            }),
            "battle" => c.on_battle(&BattleEvent {
                driver1_name: p[1].to_string(),
                driver2_name: p[2].to_string(),
                position: int(p[3]),
                class: p[4].to_string(),
                gap_seconds: f32_of(p[5]),
                lap_distance: f32_of(p[6]),
                laps: int(p[7]),
                pace_delta: opt_f32(p[8]),
                involves_player: flag(p[9]),
            }),
            "fastest" => c.on_fastest_lap(&FastestLapEvent {
                driver_name: p[1].to_string(),
                lap_time: f32_of(p[2]),
                previous_time: f32_of(p[3]),
                previous_driver: p[4].to_string(),
                is_player: flag(p[5]),
                class: p[6].to_string(),
            }),
            "retired" => c.on_driver_retired(&driver(p)),
            "pit" => c.on_driver_pitting(&driver(p)),
            "out" => c.on_driver_left_pits(&driver(p)),
            "incident" => c.on_incident(&IncidentEvent {
                driver_name: p[1].to_string(),
                position: int(p[2]),
                kind: p[3].to_string(),
                is_player: flag(p[4]),
                class: p[5].to_string(),
                other_name: p[6].to_string(),
                other_is_player: flag(p[7]),
                count: int(p[8]),
                lap_distance: f32_of(p[9]),
            }),
            "finish" => c.on_driver_finished(&FinishEvent {
                driver_name: p[1].to_string(),
                position: int(p[2]),
                is_player: flag(p[3]),
                grid_position: int(p[4]),
                laps_led: int(p[5]),
                gap_to_winner: opt_f32(p[6]),
                class: p[7].to_string(),
                class_winner: flag(p[8]),
            }),
            "lap" => c.on_leader_lap(int(p[1])),
            other => panic!("tape event {other}"),
        }
    }
}

/// Plays a tape through the port and compares what comes out with the golden file.
fn replay(name: &str) {
    let tape = testdata(&format!("{name}.tape"));
    let golden = testdata(&format!("{name}.golden"));
    let mut lines = tape.lines();
    let config: Vec<&str> = lines.next().expect("a tape").split('\t').collect();
    assert_eq!(config[0], "CFG", "{name}.tape starts with its settings");
    let mut player = Player::new(&config[1..]);
    let expected: Vec<&str> = golden.lines().collect();
    let mut compared = 0;
    for (number, line) in lines.enumerate() {
        let parts: Vec<&str> = line.split('\t').collect();
        player.play(&parts);
        // compare as it comes, so a difference is found at the tape line that made it
        let got = player.out.lines.borrow();
        while compared < got.len() {
            let want = expected
                .get(compared)
                .copied()
                .unwrap_or("<the golden file ends here>");
            if got[compared] != want {
                let from = compared.saturating_sub(6);
                panic!(
                    "{name}: line {} differs (tape line {}: {line})\n  C#:   {want}\n  Rust: {}\nbefore it:\n  {}",
                    compared + 1,
                    number + 2,
                    got[compared],
                    got[from..compared].join("\n  ")
                );
            }
            compared += 1;
        }
    }
    assert_eq!(
        compared,
        expected.len(),
        "{name}: the C# said more: {:?}",
        expected.get(compared)
    );
    assert!(compared > 10, "{name}: hardly anything compared");
}

macro_rules! golden {
    ($($test:ident => $name:literal,)*) => {
        $(
            #[test]
            fn $test() {
                replay($name);
            }
        )*
    };
}

golden! {
    a_dry_race => "dry",
    a_multiclass_race_with_a_player_pit_stop => "multiclass",
    crashes_flags_rain_and_the_server_feed => "flags",
    commentary_mode => "continuous",
    a_race_joined_on_screen => "join",
    the_ai_line_in_quiet_spells => "ai",
    a_timed_race => "timed",
    qualifying => "qualify",
    practice => "practice",
    a_race_without_a_field => "nofield",
    the_player_on_pole => "pole",
    a_long_timed_race_watched => "endurance",
}
