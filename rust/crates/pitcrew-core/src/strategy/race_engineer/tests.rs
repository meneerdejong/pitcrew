//! Carlo against the C#: `testdata/race_engineer_golden.txt` is a tape written by `testdata/RaceEngineerGolden.cs`.
//! Every line that starts with "> " is a command (a setting, a change to the sample, a number of ticks to run), every
//! other line is what the C# RaceEngineer gave out because of the command above it. The tape is played here through
//! the Rust RaceEngineer and the whole transcript is compared line for line.

use std::sync::{Arc, Mutex};

use super::*;
use crate::setup::setup_catalog;
use crate::setup::setup_model::SetupLimit;
use crate::strategy::engineer_sample::EngineerCar;
use crate::strategy::engineer_values::{round_trip, EngineerMessage, EngineerValue, FuelSourceKind};
use crate::strategy::race_plan::{RaceLength, WeatherForecast};
use crate::strategy::strategy_calculator::PlannedStop;

const GOLDEN: &str = include_str!("../testdata/race_engineer_golden.txt");

fn r(v: f32) -> String {
    round_trip(v)
}

fn fl(v: &str) -> f32 {
    v.parse().unwrap_or_else(|_| panic!("number: {v}"))
}

fn int(v: &str) -> i32 {
    v.parse().unwrap_or_else(|_| panic!("whole number: {v}"))
}

fn bo(v: &str) -> bool {
    v == "1"
}

fn text(v: &str) -> String {
    if v == "-" {
        String::new()
    } else {
        v.replace('_', " ")
    }
}

fn pairs(text: &str) -> Vec<(&str, &str)> {
    text.split(' ').filter(|p| !p.is_empty()).map(|p| p.split_once('=').unwrap_or_else(|| panic!("pair: {p}"))).collect()
}

fn four(target: &mut [f32; 4], v: &str) {
    let p: Vec<&str> = v.split(',').collect();
    for (w, slot) in target.iter_mut().enumerate() {
        *slot = fl(if p.len() == 1 { p[0] } else { p[w] });
    }
}

fn four_or_none(v: &str) -> Option<[f32; 4]> {
    if v == "-" {
        return None;
    }
    let mut a = [0.0; 4];
    four(&mut a, v);
    Some(a)
}

fn change(c: &SetupChange) -> String {
    let spots: Vec<String> = c.spots.iter().map(|x| r(*x)).collect();
    format!(
        "{} {} {} {} {} s{} {} {} [{}]",
        c.param,
        c.axle,
        c.direction,
        c.why,
        r(c.evidence),
        c.severity,
        c.current.as_deref().unwrap_or("-"),
        c.verified,
        spots.join(" ")
    )
}

fn result(result: Option<&StrategyResult>) -> String {
    let Some(x) = result else { return "-".to_owned() };
    let stops: Vec<String> = x
        .stops
        .iter()
        .map(|s: &PlannedStop| {
            format!(
                "{} ({}) {} {} {} {}",
                s.lap,
                s.reason,
                r(s.fuel_on_arrival),
                r(s.fuel_to_add),
                s.change_tyres,
                s.compound
            )
        })
        .collect();
    format!(
        "pre {} total {} togo {} lpl {} need {} start {} save {} margin {} short {} wearflag {} stops [{}]",
        x.pre_race,
        r(x.total_laps),
        r(x.laps_to_go),
        r(x.litres_per_lap),
        r(x.litres_to_finish),
        r(x.start_fuel),
        r(x.fuel_save_per_lap),
        r(x.margin_at_flag),
        r(x.litres_short_without_stop),
        r(x.tyre_wear_at_flag),
        stops.join("; ")
    )
}

fn lines(text: &str) -> String {
    text.replace("\r\n", " / ").replace('\n', " / ")
}

/// What Carlo gives out, with the time of the sample it came on.
#[derive(Default)]
struct Transcript {
    time: f32,
    lines: Vec<String>,
}

impl Transcript {
    fn out(&mut self, line: String) {
        self.lines.push(format!("@{} {}", r(self.time), line));
    }
}

#[derive(Clone)]
struct TapeOutput(Arc<Mutex<Transcript>>);

impl EngineerOutput for TapeOutput {
    fn say(&mut self, m: EngineerMessage) {
        self.0.lock().expect("transcript").out(format!("SAY p{} {} d{}: {}", m.priority, m.topic, r(m.max_delay), m));
    }

    fn advice_ready(&mut self, a: &SetupAdvice) {
        let changes: Vec<String> = a.changes.iter().map(change).collect();
        let not_adjustable: Vec<&str> = a.not_adjustable.iter().map(|x| x.name()).collect();
        let checks: Vec<String> = a.checks.iter().map(|c| format!("{} {} {} {}", c.area, r(c.a), r(c.b), r(c.c))).collect();
        self.0.lock().expect("transcript").out(format!(
            "ADVICE wet {} laps {} enough {} car '{}' changes [{}] notadj [{}] checks [{}]",
            a.wet,
            a.laps,
            a.enough,
            a.car_description,
            changes.join("; "),
            not_adjustable.join(","),
            checks.join("; ")
        ));
    }

    fn strategy_ready(&mut self, s: &StrategySnapshot) {
        self.0.lock().expect("transcript").out(format!(
            "STRAT live {} lpl {} src '{}' kind {:?} hist '{}' total {} now {} pitloss {} avg {} wear {} fuel {} lap {} \
             plan '{}' result {} | nl: {} | en: {}",
            s.live,
            r(s.litres_per_lap),
            s.fuel_source,
            s.fuel_source_kind,
            s.history_source,
            r(s.total_laps),
            s.now_lap,
            r(s.pit_loss),
            r(s.avg_lap_time),
            r(s.tyre_wear_per_lap),
            r(s.fuel_now),
            s.lap_in_progress,
            s.plan.describe(),
            result(s.result.as_ref()),
            lines(&s.summary),
            lines(&s.summary_english)
        ));
    }

    fn log(&mut self, text: &str) {
        self.0.lock().expect("transcript").out(format!("LOG {text}"));
    }
}

struct TapeCar {
    name: String,
    pos: i32,
    laps: i32,
    dist: f32,
    pit: bool,
    player: bool,
    class: String,
    step: f32,
}

/// The tape player of `RaceEngineerGolden.cs`: a tick is a quarter of a second; per tick the rates are added to the
/// sample, the car and the field wrap at the line, and the sample goes to `RaceEngineer::update`.
struct Tape {
    transcript: Arc<Mutex<Transcript>>,
    e: RaceEngineer<TapeOutput>,
    s: EngineerSample,
    tick: i32,
    lap_start: f32,
    skip_wrap: bool,
    rate_d: f32,
    rate_f: f32,
    rate_str: f32,
    rate_rain: f32,
    rate_tw: f32,
    cars: Vec<TapeCar>,
    phases: Vec<(i32, String)>,
    ticks: usize,
}

impl Tape {
    fn new() -> Self {
        let transcript = Arc::new(Mutex::new(Transcript::default()));
        let e = Self::fresh(&transcript);
        Self {
            transcript,
            e,
            s: EngineerSample::default(),
            tick: 0,
            lap_start: 0.0,
            skip_wrap: false,
            rate_d: 0.0,
            rate_f: 0.0,
            rate_str: 0.0,
            rate_rain: 0.0,
            rate_tw: 0.0,
            cars: Vec::new(),
            phases: Vec::new(),
            ticks: 0,
        }
    }

    /// A new engineer, with the measurement handler writing into the same transcript.
    fn fresh(transcript: &Arc<Mutex<Transcript>>) -> RaceEngineer<TapeOutput> {
        let mut e = RaceEngineer::new(TapeOutput(Arc::clone(transcript)));
        let measured = Arc::clone(transcript);
        e.measurement_updated = Some(Box::new(move |h: &EngineerHistory| {
            measured.lock().expect("transcript").out(format!(
                "MEASURED lpl {} fmult {} avg {} best {} wear {} tmult {} '{}'",
                r(h.litres_per_lap),
                r(h.fuel_multiplier),
                r(h.avg_lap_time),
                r(h.best_lap_time),
                r(h.tyre_wear_per_lap),
                r(h.tyre_multiplier),
                h.source
            ));
        }));
        e
    }

    fn out(&mut self, line: String) {
        self.transcript.lock().expect("transcript").out(line);
    }

    fn command(&mut self, command: &str) {
        self.transcript.lock().expect("transcript").lines.push(format!("> {command}"));
        let (verb, rest) = command.split_once(' ').unwrap_or((command, ""));
        match verb {
            "new" => {
                self.e = Self::fresh(&self.transcript);
                self.s = EngineerSample::default();
                self.tick = 0;
                self.lap_start = 0.0;
                self.skip_wrap = false;
                self.rate_d = 0.0;
                self.rate_f = 0.0;
                self.rate_str = 0.0;
                self.rate_rain = 0.0;
                self.rate_tw = 0.0;
                self.cars.clear();
                self.phases.clear();
                self.transcript.lock().expect("transcript").time = 0.0;
            }
            "limit" => self.e.tyre_wear_limit = fl(rest),
            "plan" => self.e.set_plan(&plan(rest)),
            "history" => self.e.set_history(if rest == "none" { None } else { Some(history(rest)) }),
            "car" => self.e.set_car(car(rest)),
            "start" => {
                let p: Vec<&str> = rest.split('|').collect();
                self.e.start_session(p[0], p[1], p[2], p[3], session(p[4]));
            }
            "set" => self.set(rest),
            "rate" => self.rate(rest),
            "cars" => self.set_cars(rest),
            "mod" => self.modify(rest),
            "phases" => self.phases.clear(),
            "phase" => {
                let (ticks, sets) = rest.split_once(' ').expect("phase");
                self.phases.push((int(ticks), sets.to_owned()));
            }
            "laps" => {
                let phases = self.phases.clone();
                for _ in 0..int(rest) {
                    for (ticks, sets) in &phases {
                        self.set(sets);
                        self.run(*ticks);
                    }
                }
            }
            "run" => self.run(int(rest)),
            "show" => self.show(),
            "advised" => {
                let p: Vec<&str> = rest.split(' ').collect();
                let advised = self.e.has_advised(
                    SetupParam::parse(p[0], false).expect("param"),
                    Axle::parse(p[1], false).expect("axle"),
                    Adjust::parse(p[2], false).expect("direction"),
                );
                self.out(format!("ADVISED {advised}"));
            }
            "rain" => {
                let l = rain_limits_for(if rest == "-" { None } else { Some(rest) });
                self.transcript.lock().expect("transcript").lines.push(format!(
                    "RAIN {} {} {} {} rising {}",
                    r(l.heavy),
                    r(l.front),
                    r(l.damp),
                    r(l.dry),
                    r(RAIN_RISING)
                ));
            }
            _ => panic!("unknown command: {command}"),
        }
    }

    fn set(&mut self, text: &str) {
        let s = &mut self.s;
        for (k, v) in pairs(text) {
            match k {
                "session" => s.session = session(v),
                "started" => s.race_started = bo(v),
                "incar" => s.in_car = bo(v),
                "laps" => s.laps_completed = int(v),
                "d" => s.lap_distance = fl(v),
                "len" => s.track_length = fl(v),
                "last" => s.last_lap_time = fl(v),
                "invalid" => s.lap_invalid = bo(v),
                "str" => s.session_time_remaining = fl(v),
                "event" => s.laps_in_event = int(v),
                "f" => s.fuel_litres = fl(v),
                "cap" => s.fuel_capacity = fl(v),
                "tw" => four(&mut s.tyre_wear, v),
                "compound" => s.compound = text_value(v),
                "pit" => {
                    s.pit = match v {
                        "None" => PitPhase::None,
                        "Entering" => PitPhase::Entering,
                        "InBox" => PitPhase::InBox,
                        "Exiting" => PitPhase::Exiting,
                        "Garage" => PitPhase::Garage,
                        _ => panic!("pit: {v}"),
                    }
                }
                "penalty" => s.penalty_pending = bo(v),
                "rain" => s.rain = fl(v),
                "v" => s.speed = fl(v),
                "thr" => s.throttle = fl(v),
                "brk" => s.brake = fl(v),
                "steer" => s.steering = fl(v),
                "yaw" => s.yaw_rate = fl(v),
                "latv" => s.lateral_velocity = fl(v),
                "lonv" => s.longitudinal_velocity = fl(v),
                "lat" => s.lateral_accel = fl(v),
                "lon" => s.longitudinal_accel = fl(v),
                "slip" => s.tyre_slip_angle = four_or_none(v),
                "load" => s.tyre_load = four_or_none(v),
                "camber" => s.tyre_camber = four_or_none(v),
                "rps" => four(&mut s.tyre_rps, v),
                "tt" => four(&mut s.tyre_temp, v),
                "ttl" => four(&mut s.tyre_temp_left, v),
                "ttc" => four(&mut s.tyre_temp_centre, v),
                "ttr" => four(&mut s.tyre_temp_right, v),
                "bt" => four(&mut s.brake_temp, v),
                "rh" => four(&mut s.ride_height, v),
                "water" => s.water_temp = fl(v),
                "tracktemp" => s.track_temp = fl(v),
                "rpm" => s.rpm = fl(v),
                "maxrpm" => s.max_rpm = fl(v),
                "gear" => s.gear = int(v),
                "gears" => s.num_gears = int(v),
                "bias" => s.brake_bias = fl(v),
                "wf" => s.wing_front = fl(v),
                "wr" => s.wing_rear = fl(v),
                "tc" => s.tc = int(v),
                "abs" => s.abs = int(v),
                "fcy" => s.full_course_yellow = bo(v),
                "pitsopen" => s.pits_open = bo(v),
                "pos" => s.position = int(v),
                "skipwrap" => self.skip_wrap = bo(v),
                _ => panic!("set: {k}"),
            }
        }
    }

    fn rate(&mut self, text: &str) {
        if text == "clear" {
            self.rate_d = 0.0;
            self.rate_f = 0.0;
            self.rate_str = 0.0;
            self.rate_rain = 0.0;
            self.rate_tw = 0.0;
            return;
        }
        for (k, v) in pairs(text) {
            match k {
                "d" => self.rate_d = fl(v),
                "f" => self.rate_f = fl(v),
                "str" => self.rate_str = fl(v),
                "rain" => self.rate_rain = fl(v),
                "tw" => self.rate_tw = fl(v),
                _ => panic!("rate: {k}"),
            }
        }
    }

    /// "name:position:laps:distance:pit:player:class:step;..."
    fn set_cars(&mut self, text: &str) {
        self.cars.clear();
        if text == "-" {
            return;
        }
        for c in text.split(';') {
            let p: Vec<&str> = c.split(':').collect();
            self.cars.push(TapeCar {
                name: p[0].to_owned(),
                pos: int(p[1]),
                laps: int(p[2]),
                dist: fl(p[3]),
                pit: bo(p[4]),
                player: bo(p[5]),
                class: p[6].to_owned(),
                step: fl(p[7]),
            });
        }
    }

    fn modify(&mut self, text: &str) {
        let (name, rest) = text.split_once(' ').expect("mod");
        let car = self.cars.iter_mut().find(|c| c.name == name).expect("car");
        for (k, v) in pairs(rest) {
            match k {
                "pos" => car.pos = int(v),
                "laps" => car.laps = int(v),
                "dist" => car.dist = fl(v),
                "pit" => car.pit = bo(v),
                "step" => car.step = fl(v),
                "class" => car.class = text_value(v),
                _ => panic!("mod: {k}"),
            }
        }
    }

    fn run(&mut self, ticks: i32) {
        for _ in 0..ticks {
            self.tick += 1;
            self.ticks += 1;
            let s = &mut self.s;
            s.time = self.tick as f32 * 0.25;
            s.lap_distance += self.rate_d;
            s.fuel_litres += self.rate_f;
            s.session_time_remaining += self.rate_str;
            s.rain += self.rate_rain;
            for w in 0..4 {
                s.tyre_wear[w] += self.rate_tw;
            }
            if s.track_length > 0.0 && s.lap_distance >= s.track_length {
                s.lap_distance -= s.track_length;
                if self.skip_wrap {
                    self.skip_wrap = false;
                } else {
                    s.laps_completed += 1;
                    s.last_lap_time = s.time - self.lap_start;
                }
                self.lap_start = s.time;
            }
            s.cars.clear();
            for c in &mut self.cars {
                if c.player {
                    c.laps = s.laps_completed;
                    c.dist = s.lap_distance;
                    c.pos = s.position;
                    c.pit = s.pit != PitPhase::None;
                } else {
                    c.dist += c.step;
                    if s.track_length > 0.0 && c.dist >= s.track_length {
                        c.dist -= s.track_length;
                        c.laps += 1;
                    }
                }
                s.cars.push(EngineerCar {
                    name: c.name.clone(),
                    position: c.pos,
                    laps_completed: c.laps,
                    lap_distance: c.dist,
                    in_pit: c.pit,
                    is_player: c.player,
                    car_class: c.class.clone(),
                });
            }
            self.transcript.lock().expect("transcript").time = s.time;
            self.e.update(&self.s);
        }
    }

    fn show(&mut self) {
        let e = &self.e;
        let next = e.race_plan_now().and_then(|x| x.next_stop());
        let w = e.work_for(next);
        let line = format!(
            "SHOW lpl {} src '{}' avg {} best {} wear {} limit {} plan '{}' now {} work {} last {} advice {} snapshot {} car {}",
            r(e.litres_per_lap()),
            e.fuel_source(),
            r(e.avg_lap_time()),
            r(e.best_lap_time()),
            r(e.tyre_wear_per_lap()),
            r(e.tyre_wear_limit),
            e.plan().describe(),
            result(e.race_plan_now()),
            EngineerValue::from(w),
            e.last_advised().map_or("-".to_owned(), change),
            e.latest_advice().map_or("-".to_owned(), |a| a.changes.len().to_string()),
            e.latest_snapshot().map_or("-".to_owned(), |s| lines(&s.summary_english)),
            e.car().map_or("-".to_owned(), |car| format!(
                "{} limits {} changed {}",
                car.source,
                car.limits.len(),
                car.limits_changed
            )),
        );
        self.out(line);
    }
}

fn text_value(v: &str) -> String {
    text(v)
}

fn session(v: &str) -> EngineerSession {
    match v {
        "Other" => EngineerSession::Other,
        "Practice" => EngineerSession::Practice,
        "Qualify" => EngineerSession::Qualify,
        "TimeTrial" => EngineerSession::TimeTrial,
        "Formation" => EngineerSession::Formation,
        "Race" => EngineerSession::Race,
        _ => panic!("session: {v}"),
    }
}

fn plan(text_in: &str) -> RacePlan {
    let mut plan = RacePlan::default();
    for (k, v) in pairs(text_in) {
        match k {
            "kind" => plan.length_kind = if v == "minutes" { RaceLength::Minutes } else { RaceLength::Laps },
            "laps" => plan.laps = int(v),
            "minutes" => plan.minutes = int(v),
            "extra" => plan.extra_lap = bo(v),
            "formation" => plan.formation_lap = bo(v),
            "fuel" => plan.fuel_multiplier = fl(v),
            "wear" => plan.tyre_wear_multiplier = fl(v),
            "refuel" => plan.refuelling_allowed = bo(v),
            "stops" => plan.mandatory_stops = int(v),
            "tyrechange" => plan.mandatory_tyre_change = bo(v),
            "weather" => {
                plan.weather = match v {
                    "Dry" => WeatherForecast::Dry,
                    "Wet" => WeatherForecast::Wet,
                    "RainExpected" => WeatherForecast::RainExpected,
                    "DryingExpected" => WeatherForecast::DryingExpected,
                    _ => panic!("weather: {v}"),
                }
            }
            "wlap" => plan.weather_change_lap = int(v),
            "reserve" => plan.reserve_laps = fl(v),
            "source" => plan.source = text(v),
            _ => panic!("plan: {k}"),
        }
    }
    plan
}

fn history(text_in: &str) -> EngineerHistory {
    let mut h = EngineerHistory::default();
    for (k, v) in pairs(text_in) {
        match k {
            "lpl" => h.litres_per_lap = fl(v),
            "fmult" => h.fuel_multiplier = fl(v),
            "avg" => h.avg_lap_time = fl(v),
            "best" => h.best_lap_time = fl(v),
            "wear" => h.tyre_wear_per_lap = fl(v),
            "tmult" => h.tyre_multiplier = fl(v),
            "source" => h.source = text(v),
            _ => panic!("history: {k}"),
        }
    }
    h
}

fn compound(v: &str) -> CompoundKind {
    match v {
        "Soft" => CompoundKind::Soft,
        "Medium" => CompoundKind::Medium,
        "Hard" => CompoundKind::Hard,
        "Inter" => CompoundKind::Inter,
        "Wet" => CompoundKind::Wet,
        _ => panic!("compound: {v}"),
    }
}

/// "game|car|class;compounds=Soft,Wet;limits=RideHeight:Front:AtMax,..."
fn car(text_in: &str) -> CarSetupProfile {
    let mut parts = text_in.split(';');
    let id: Vec<&str> = parts.next().expect("car").split('|').collect();
    let mut car = setup_catalog::for_class(id[0], id[1], id[2]);
    for part in parts {
        let (k, v) = part.split_once('=').expect("car part");
        match k {
            "compounds" => {
                for c in v.split(',') {
                    car.compounds.insert(compound(c));
                }
            }
            "limits" => {
                for l in v.split(',') {
                    let x: Vec<&str> = l.split(':').collect();
                    car.limits.insert(
                        (SetupParam::parse(x[0], false).expect("param"), Axle::parse(x[1], false).expect("axle")),
                        SetupLimit::parse(x[2], false).expect("limit"),
                    );
                }
            }
            _ => panic!("car: {k}"),
        }
    }
    car
}

#[test]
fn carlo_says_and_logs_what_the_csharp_does() {
    let mut tape = Tape::new();
    let mut scenario = String::new();
    let mut checked = 0usize;
    let mut expected: Vec<&str> = Vec::new();
    // The transcript of a scenario is compared when the next one begins, so a difference names its scenario.
    let compare = |tape: &Tape, scenario: &str, expected: &[&str]| {
        let transcript = tape.transcript.lock().expect("transcript");
        for (i, want) in expected.iter().enumerate() {
            let got = transcript.lines.get(i).map(String::as_str).unwrap_or("<nothing>");
            assert_eq!(got, *want, "scenario '{scenario}', line {} of its transcript", i + 1);
        }
        assert_eq!(
            transcript.lines.len(),
            expected.len(),
            "scenario '{scenario}' gave more than the C#: {:?}",
            transcript.lines.get(expected.len())
        );
    };
    for line in GOLDEN.lines() {
        if let Some(name) = line.strip_prefix("== ") {
            compare(&tape, &scenario, &expected);
            checked += expected.len();
            expected.clear();
            tape.transcript.lock().expect("transcript").lines.clear();
            scenario = name.to_owned();
            continue;
        }
        expected.push(line);
        if let Some(command) = line.strip_prefix("> ") {
            tape.command(command);
        }
    }
    compare(&tape, &scenario, &expected);
    checked += expected.len();
    assert!(checked > 1000 && tape.ticks > 50_000, "{checked} lines, {} ticks", tape.ticks);
}

#[test]
fn the_rain_limits_are_those_of_the_game() {
    assert_eq!(rain_limits_for(None), DEFAULT_RAIN);
    assert_eq!(rain_limits_for(Some("Automobilista 2")), AMS2_RAIN);
    assert_eq!(rain_limits_for(Some("ams2")), AMS2_RAIN);
    assert_eq!(rain_limits_for(Some("Le Mans Ultimate")), DEFAULT_RAIN);
    assert_eq!((RAIN_HEAVY, RAIN_FRONT, RAIN_DAMP, RAIN_DRY), (0.25, 0.12, 0.04, 0.02));
}

#[test]
fn a_fresh_engineer_knows_nothing() {
    let transcript = Arc::new(Mutex::new(Transcript::default()));
    let mut e = RaceEngineer::new(TapeOutput(Arc::clone(&transcript)));
    assert_eq!((e.litres_per_lap(), e.avg_lap_time(), e.tyre_wear_per_lap(), e.best_lap_time()), (0.0, 0.0, 0.0, 0.0));
    assert_eq!(e.fuel_source(), "nog niet gemeten");
    assert_eq!(e.tyre_wear_limit, 0.5);
    assert!(e.race_plan_now().is_none() && e.latest_snapshot().is_none() && e.car().is_none());
    let nothing = e.work_for(None);
    assert_eq!((nothing.fuel, nothing.tyres, nothing.compound), (0.0, false, CompoundKind::Unknown));
    e.set_plan(&RacePlan { fuel_multiplier: 0.0, ..Default::default() });
    assert_eq!(e.fuel_source(), "brandstofverbruik staat uit");
    let snapshot = e.latest_snapshot().expect("snapshot");
    assert_eq!(snapshot.fuel_source_kind, FuelSourceKind::Off);
    assert_eq!(snapshot.summary_english, format!("Race plan: not set{}Fuel use: not measured yet", super::publish::NEW_LINE));
    assert_eq!(transcript.lock().expect("transcript").lines.len(), 1);
    let _ = e.output_mut();
    let _ = e.car_mut();
    let _ = e.output();
}
