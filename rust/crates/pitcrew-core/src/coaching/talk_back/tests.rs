//! What the C# gave (testdata/TalkBackGoldenGenerator.cs, .NET 10) against what the Rust gives, line for line, and the
//! cases the port had to write differently from the C# (the look-arounds, the letters outside ASCII).

use super::re::{r, sentences};
use super::*;
use crate::coaching::car_power::ShiftPlanKind;
use crate::coaching::track_corner_map::{TrackCornerMap, TrackTurn, TurnKind};
use crate::setup::setup_model::{Adjust, Axle, SetupParam, Symptom};
use crate::strategy::RacePlan;

const GOLDEN: &str = include_str!("../testdata/talkback_golden.txt");

/// The lines of one section ("== name") of the golden file.
fn section(name: &str) -> Vec<&'static str> {
    let head = format!("== {name}");
    let lines: Vec<&str> = GOLDEN.split('\n').skip_while(|l| *l != head).skip(1).take_while(|l| !l.starts_with("== ")).collect();
    let lines: Vec<&str> = lines.into_iter().filter(|l| !l.is_empty()).collect();
    assert!(!lines.is_empty(), "no section '{name}' in the golden file");
    lines
}

/// A field as the generator writes it: a backslash doubled, what a text file does not show as \uXXXX.
fn esc(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for c in s.chars() {
        let u = c as u32;
        if c == '\\' {
            out.push_str("\\\\");
        } else if u < 0x20 || (0x7F..=0x9F).contains(&u) || u == 0x2028 || u == 0x2029 {
            out.push_str(&format!("\\u{u:04X}"));
        } else {
            out.push(c);
        }
    }
    out
}

fn unesc(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut chars = s.chars();
    while let Some(c) = chars.next() {
        if c != '\\' {
            out.push(c);
            continue;
        }
        match chars.next() {
            Some('u') => {
                let hex: String = chars.by_ref().take(4).collect();
                out.push(char::from_u32(u32::from_str_radix(&hex, 16).expect("a code")).expect("a character"));
            }
            Some(other) => out.push(other),
            None => {}
        }
    }
    out
}

fn bool_name(b: bool) -> &'static str {
    if b {
        "True"
    } else {
        "False"
    }
}

fn message(m: &TalkMessage) -> String {
    format!("p{} {} {}: {}", m.priority, m.topic, m.max_delay, m)
}

fn race_text(r: &RaceFacts) -> String {
    let parts = [
        r.laps.map(|v| format!("laps={v}")),
        r.minutes.map(|v| format!("minutes={v}")),
        r.mandatory_stops.map(|v| format!("stops={v}")),
        r.tyre_change.map(|v| format!("tyres={}", bool_name(v))),
        r.refuelling.map(|v| format!("refuel={}", bool_name(v))),
        r.weather.map(|v| format!("weather={v:?}")),
        r.weather_lap.map(|v| format!("wlap={v}")),
        r.fuel_multiplier.map(|v| format!("fuel={v}")),
        r.tyre_wear_multiplier.map(|v| format!("wear={v}")),
    ];
    parts.into_iter().flatten().collect::<Vec<_>>().join(";")
}

fn describe(r: &Option<TalkBackRequest>) -> String {
    let Some(r) = r else {
        return "note".to_string();
    };
    let mut s = r.ask.name().to_string();
    if !r.coach.is_empty() {
        s.push_str(&format!(" to {}", r.coach));
    }
    if r.everyone {
        s.push_str(" everyone");
    }
    if let Some(f) = &r.setup {
        let params: Vec<&str> = f.params.iter().map(|p| p.name()).collect();
        s.push_str(&format!(" setup={}:{}:{}", f.kind.name(), params.join("+"), f.axle));
    }
    if let Some(c) = &r.corner {
        s.push_str(&format!(" corner={}", c.kind.name()));
        if let Some(n) = c.number {
            s.push_str(&format!(":{n}"));
        }
        if !c.words.is_empty() {
            s.push_str(&format!(" words=[{}]", c.words));
        }
    }
    if let Some(race) = &r.race {
        let mut plan = RacePlan::default();
        race.apply_to(&mut plan);
        s.push_str(&format!(" race={} confirm=[{}] plan=[{}]", race_text(race), message(&race.confirmation()), plan.describe()));
    }
    s
}

/// Fails with the first lines that differ, and how many do.
fn compare(name: &str, ours: &[String], theirs: &[&str]) {
    assert_eq!(ours.len(), theirs.len(), "{name}: the number of lines");
    let wrong: Vec<String> = ours
        .iter()
        .zip(theirs)
        .filter(|(a, b)| a.as_str() != **b)
        .take(25)
        .map(|(a, b)| format!("  rust: {a}\n  c#:   {b}"))
        .collect();
    let count = ours.iter().zip(theirs).filter(|(a, b)| a.as_str() != **b).count();
    assert!(wrong.is_empty(), "{name}: {count} of {} lines differ\n{}", ours.len(), wrong.join("\n"));
}

#[test]
fn languages_and_asks_as_the_csharp() {
    let lines = section("languages");
    assert_eq!(TalkBack::languages().join(","), lines[0]);
    let ours: Vec<String> = lines[1..]
        .iter()
        .map(|l| {
            let code = l.split('\t').next().unwrap_or("");
            format!("{code}\t{}", TalkBack::understands(&unesc(code)))
        })
        .collect();
    compare("languages", &ours, &lines[1..]);

    let asks = section("asks");
    let ours: Vec<String> = ALL_ASKS
        .iter()
        .map(|ask| {
            let nobody = TalkBackRequest::new(*ask, "", false, "");
            let fred = TalkBackRequest::new(*ask, "Fred", false, "");
            format!("{}\t{}\t{}\t{}\t{}", ask.name(), TalkBack::is_reaction(*ask), TalkBack::for_jack(*ask), nobody.for_carlo(), fred.for_carlo())
        })
        .collect();
    compare("asks", &ours, &asks);
}

const ALL_ASKS: [TalkBackAsk; 45] = [
    TalkBackAsk::Fuel,
    TalkBackAsk::LapsLeft,
    TalkBackAsk::NextStop,
    TalkBackAsk::Gap,
    TalkBackAsk::GapAhead,
    TalkBackAsk::GapBehind,
    TalkBackAsk::Position,
    TalkBackAsk::Repeat,
    TalkBackAsk::Quiet,
    TalkBackAsk::TalkAgain,
    TalkBackAsk::SetupFact,
    TalkBackAsk::Corner,
    TalkBackAsk::Traffic,
    TalkBackAsk::NoTraffic,
    TalkBackAsk::RaceInfo,
    TalkBackAsk::Gear,
    TalkBackAsk::Tyres,
    TalkBackAsk::TyrePressures,
    TalkBackAsk::CarLimits,
    TalkBackAsk::ShiftPoints,
    TalkBackAsk::Brakes,
    TalkBackAsk::Weather,
    TalkBackAsk::Damage,
    TalkBackAsk::LastLap,
    TalkBackAsk::BestLap,
    TalkBackAsk::Pace,
    TalkBackAsk::Leader,
    TalkBackAsk::SetupAdvice,
    TalkBackAsk::PushOrSave,
    TalkBackAsk::FastestLap,
    TalkBackAsk::TyreChoice,
    TalkBackAsk::HowAmIDoing,
    TalkBackAsk::WhereLosing,
    TalkBackAsk::BrakePoint,
    TalkBackAsk::HowWasLap,
    TalkBackAsk::WhatToWorkOn,
    TalkBackAsk::TrackLimits,
    TalkBackAsk::RaceStatus,
    TalkBackAsk::MuteThat,
    TalkBackAsk::Thanks,
    TalkBackAsk::RadioCheck,
    TalkBackAsk::Frustrated,
    TalkBackAsk::Tired,
    TalkBackAsk::Happy,
    TalkBackAsk::Sorry,
];

#[test]
fn normalize_as_the_csharp() {
    let lines = section("normalize");
    let ours: Vec<String> = lines
        .iter()
        .map(|l| {
            let input = l.split('\t').next().unwrap_or("");
            format!("{input}\t{}", esc(&TalkBack::normalize(&unesc(input))))
        })
        .collect();
    compare("normalize", &ours, &lines);
}

fn fnv(s: &str) -> String {
    let mut h: u64 = 14695981039346656037;
    for unit in s.encode_utf16() {
        h = (h ^ u64::from(unit & 0xFF)).wrapping_mul(1099511628211);
        h = (h ^ u64::from(unit >> 8)).wrapping_mul(1099511628211);
    }
    format!("{h:016X}")
}

/// Every character of Unicode: alone after a Latin letter, after a Cyrillic one, and between two marks on a Cyrillic
/// letter. (U+FFFE is left out: .NET's `Normalize` throws on it.)
#[test]
fn normalize_every_character_as_the_csharp() {
    let lines = section("normalize blocks");
    let mut ours = Vec::with_capacity(lines.len());
    let mut block: u32 = 0;
    while block < 0x110000 {
        let size = if block < 0x10000 { 0x100 } else { 0x1000 };
        let mut probe = String::new();
        for cp in block..block + size {
            if cp == 0xFFFE {
                continue;
            }
            let Some(c) = char::from_u32(cp) else {
                continue;
            };
            probe.push('a');
            probe.push(c);
            probe.push('и');
            probe.push(c);
            probe.push_str(" и\u{301}");
            probe.push(c);
            probe.push_str("\u{323} ");
        }
        ours.push(format!("{block:X}\t{}", fnv(&TalkBack::normalize(&probe))));
        block += size;
    }
    compare("normalize blocks", &ours, &lines);
}

#[test]
fn without_repeats_and_first_sentences_as_the_csharp() {
    let lines = section("without repeats");
    let ours: Vec<String> = lines
        .iter()
        .map(|l| {
            let input = l.split('\t').next().unwrap_or("");
            format!("{input}\t{}", esc(&TalkBack::without_repeats(&unesc(input))))
        })
        .collect();
    compare("without repeats", &ours, &lines);

    let lines = section("first sentences");
    let ours: Vec<String> = lines
        .iter()
        .map(|l| {
            let f: Vec<&str> = l.split('\t').collect();
            format!("{}\t{}\t{}", f[0], f[1], esc(&TalkBack::first_sentences(&unesc(f[1]), f[0].parse().expect("a count"))))
        })
        .collect();
    compare("first sentences", &ours, &lines);
}

#[test]
fn wake_phrases_as_the_csharp() {
    let lines = section("without phrase");
    let ours: Vec<String> = lines
        .iter()
        .map(|l| {
            let f: Vec<&str> = l.split('\t').collect();
            format!("{}\t{}\t{}", f[0], f[1], esc(&TalkBack::without_phrase(&unesc(f[1]), &unesc(f[0]))))
        })
        .collect();
    compare("without phrase", &ours, &lines);

    let lines = section("without wake phrase");
    let ours: Vec<String> = lines
        .iter()
        .map(|l| {
            let f: Vec<&str> = l.split('\t').collect();
            format!("{}\t{}\t{}", f[0], f[1], esc(&TalkBack::without_wake_phrase(&unesc(f[1]), f[0], "nl")))
        })
        .collect();
    compare("without wake phrase", &ours, &lines);
}

/// A situation as the generator writes it: "Field=value;Field=value" on the C# `TalkBackFacts`.
fn facts(spec: &str) -> TalkBackFacts {
    let mut f = TalkBackFacts::default();
    let number = |v: &str| -> f32 {
        if v == "NaN" {
            f32::NAN
        } else {
            v.parse().expect("a number")
        }
    };
    let whole = |v: &str| -> i32 { v.parse().expect("a whole number") };
    let truth = |v: &str| v.eq_ignore_ascii_case("true");
    let compound = |v: &str| match v {
        "Soft" => CompoundKind::Soft,
        "Medium" => CompoundKind::Medium,
        "Hard" => CompoundKind::Hard,
        "Inter" => CompoundKind::Inter,
        "Wet" => CompoundKind::Wet,
        _ => CompoundKind::Unknown,
    };
    for part in spec.split(';').filter(|p| !p.is_empty()) {
        let (field, value) = part.split_once('=').expect("field=value");
        let v: Vec<&str> = value.split('/').collect();
        match field {
            "InCar" => f.in_car = truth(value),
            "Race" => f.race = truth(value),
            "FuelLitres" => f.fuel_litres = number(value),
            "LitresPerLap" => f.litres_per_lap = number(value),
            "LapsToGo" => f.laps_to_go = number(value),
            "TimeLeft" => f.time_left = number(value),
            "LapInProgress" => f.lap_in_progress = whole(value),
            "PlanKnown" => f.plan_known = truth(value),
            "NextStop" => f.next_stop = Some(PlannedStop { lap: whole(v[0]), fuel_to_add: number(v[1]), ..PlannedStop::default() }),
            "NextStopWork" => {
                f.next_stop_work = StopWork { fuel: number(v[0]), tyres: truth(v[1]), compound: compound(v[2]), litres_per_lap: number(v[3]) }
            }
            "Position" => f.position = whole(value),
            "Cars" => f.cars = whole(value),
            "GapAhead" => f.gap_ahead = number(value),
            "GapBehind" => f.gap_behind = number(value),
            "NameAhead" => f.name_ahead = value.to_string(),
            "NameBehind" => f.name_behind = value.to_string(),
            "TyreFront" => f.tyre_front = number(value),
            "TyreRear" => f.tyre_rear = number(value),
            "TyresCold" => f.tyres_cold = number(value),
            "TyresHot" => f.tyres_hot = number(value),
            "TyreWorkLow" => f.tyre_work_low = number(value),
            "TyreWorkHigh" => f.tyre_work_high = number(value),
            "PressureWorkFrontLow" => f.pressure_work_front_low = number(value),
            "PressureWorkFrontHigh" => f.pressure_work_front_high = number(value),
            "PressureWorkRearLow" => f.pressure_work_rear_low = number(value),
            "PressureWorkRearHigh" => f.pressure_work_rear_high = number(value),
            "CarGripSlow" => f.car_grip_slow = number(value),
            "CarGripFast" => f.car_grip_fast = number(value),
            "CarBrakeSlow" => f.car_brake_slow = number(value),
            "CarBrakeFast" => f.car_brake_fast = number(value),
            "CarDownforce" => f.car_downforce = if value == "null" { None } else { Some(truth(value)) },
            "CarTrackLap" => f.car_track_lap = number(value),
            "CarTrackQuick" => f.car_track_quick = number(value),
            "Shift" => {
                let kind = match v[0] {
                    "Limiter" => ShiftPlanKind::Limiter,
                    "One" => ShiftPlanKind::One,
                    "FromGear" => ShiftPlanKind::FromGear,
                    "Spread" => ShiftPlanKind::Spread,
                    _ => ShiftPlanKind::Unknown,
                };
                f.shift = ShiftPlan::new(kind, whole(v[1]), whole(v[2]), whole(v[3]));
            }
            "TyreWear" => f.tyre_wear = number(value),
            "PressureFront" => f.pressure_front = number(value),
            "PressureRear" => f.pressure_rear = number(value),
            "BrakeFront" => f.brake_front = number(value),
            "BrakeRear" => f.brake_rear = number(value),
            "BrakeCold" => f.brake_cold = number(value),
            "BrakeHot" => f.brake_hot = number(value),
            "Rain" => f.rain = number(value),
            "RainTrend" => f.rain_trend = whole(value),
            // RaceEngineer.Ams2Rain: Heavy 0.40, Front 0.25, Damp 0.25, Dry RainDry
            "RainLimits" => {
                f.rain_limits = if value == "ams2" { RainLimits { heavy: 0.40, front: 0.25, damp: 0.25, dry: 0.02 } } else { RainLimits::DEFAULT }
            }
            "TrackTemp" => f.track_temp = number(value),
            "AirTemp" => f.air_temp = number(value),
            "ForecastRainLap" => f.forecast_rain_lap = whole(value),
            "DamageAero" => f.damage_aero = number(value),
            "DamageEngine" => f.damage_engine = number(value),
            "DamageSuspension" => f.damage_suspension = number(value),
            "DamageBrakes" => f.damage_brakes = number(value),
            "LastLap" => f.last_lap = number(value),
            "BestLap" => f.best_lap = number(value),
            "RecentAverage" => f.recent_average = number(value),
            "AheadLastLap" => f.ahead_last_lap = number(value),
            "Leader" => f.leader = value.to_string(),
            "SetupChange" => {
                f.setup_change = Some(SetupChange {
                    param: SetupParam::parse(v[0], false).expect("a setting"),
                    axle: Axle::parse(v[1], false).expect("an axle"),
                    direction: Adjust::parse(v[2], false).expect("a direction"),
                    why: Symptom::parse(v[3], false).expect("a symptom"),
                    evidence: 0.8,
                    severity: 2,
                    current: None,
                    verified: false,
                    spots: Vec::new(),
                })
            }
            "SetupAdviceReady" => f.setup_advice_ready = truth(value),
            "Compound" => f.compound = compound(value),
            "FastestTime" => f.fastest_time = number(value),
            "FastestName" => f.fastest_name = value.to_string(),
            "FastestFullName" => f.fastest_full_name = value.to_string(),
            "FastestIsYou" => f.fastest_is_you = truth(value),
            other => panic!("a field the test does not know: {other}"),
        }
    }
    f
}

#[test]
fn carlo_answers_as_the_csharp() {
    let lines = section("carlo answers");
    let mut ours = Vec::with_capacity(lines.len());
    let mut now = TalkBackFacts::default();
    for line in &lines {
        let (head, rest) = line.split_once('\t').unwrap_or((line, ""));
        if head == "facts" {
            now = facts(rest);
            ours.push(line.to_string());
            continue;
        }
        let ask = *ALL_ASKS.iter().find(|a| a.name() == head).expect("an ask");
        ours.push(format!("{head}\t{}", message(&TalkBack::carlo_answer(ask, &now))));
    }
    compare("carlo answers", &ours, &lines);
}

#[test]
fn turn_for_as_the_csharp() {
    let lines = section("turn for");
    let mut ours = Vec::with_capacity(lines.len());
    let mut map = TrackCornerMap::default();
    for line in &lines {
        let f: Vec<&str> = line.split('\t').collect();
        if f[0] == "map" {
            map = TrackCornerMap::default();
            for part in f.get(1).unwrap_or(&"").split(';').filter(|p| !p.is_empty()) {
                let v: Vec<&str> = part.split('/').collect();
                map.turns.push(TrackTurn {
                    number: v[0].parse().expect("a number"),
                    official: v[1].parse().ok(),
                    kind: match v[2] {
                        "Hairpin" => TurnKind::Hairpin,
                        "Slow" => TurnKind::Slow,
                        "Medium" => TurnKind::Medium,
                        _ => TurnKind::Fast,
                    },
                    name: if v[3].is_empty() { None } else { Some(v[3].to_string()) },
                    ..TrackTurn::default()
                });
            }
            ours.push(line.to_string());
            continue;
        }
        let kind = match f[0] {
            "Another" => CornerAskKind::Another,
            "Turn" => CornerAskKind::Turn,
            "First" => CornerAskKind::First,
            "Last" => CornerAskKind::Last,
            "Hairpin" => CornerAskKind::Hairpin,
            _ => CornerAskKind::Named,
        };
        let ask = CornerAsk { kind, number: f[1].parse().ok(), words: unesc(f[2]) };
        let found = TalkBack::turn_for(&ask, &map).map_or("-".to_string(), |t| t.number.to_string());
        ours.push(format!("{}\t{}\t{}\t{found}", f[0], f[1], f[2]));
    }
    compare("turn for", &ours, &lines);
}

/// Every sentence of the golden file: what it asks, what was kept as heard, the coach spoken to and the coach the AI
/// would answer as.
#[test]
fn understand_as_the_csharp() {
    let lines = section("understand");
    assert!(lines.len() > 20_000, "the golden file holds {} sentences", lines.len());
    let ours: Vec<String> = lines
        .iter()
        .map(|l| {
            let f: Vec<&str> = l.split('\t').collect();
            let (lang, text) = (f[0], unesc(f[1]));
            let (result, heard) = match TalkBack::understand_checked(&text, lang) {
                Err(Thrown) => ("throws".to_string(), String::new()),
                Ok(r) => {
                    let heard = r.as_ref().filter(|r| r.heard != text.trim()).map_or(String::new(), |r| r.heard.clone());
                    (describe(&r), heard)
                }
            };
            let spoken = TalkBack::coach_spoken_to(&text, lang).unwrap_or("-");
            let ai = TalkBack::ai_question(&text, lang).map_or("-".to_string(), |coach| format!("={coach}"));
            format!("{lang}\t{}\t{}\t{}\t{spoken}\t{ai}", f[1], esc(&result), esc(&heard))
        })
        .collect();
    compare("understand", &ours, &lines);
}

// ── What the Rust writes differently from the C# ──

#[test]
fn a_stop_is_no_question_as_the_first_word() {
    // (?<=.)\bstops?\b
    for (lang, first, later) in [
        ("en", "stop", "when do we stop"),
        ("en", "stops", "how many stops"),
        ("nl", "stop", "wanneer is de stop"),
        ("de", "stopp", "wann ist der stopp"),
        ("pl", "stop", "kiedy jest stop"),
        ("ru", "стоп", "когда стоп"),
    ] {
        let w = words(lang).expect("a language");
        let stop = &w.questions.iter().find(|q| q.0 == TalkBackAsk::NextStop).expect("the stop question").1;
        assert!(!stop.is_match(first), "{lang}: {first}");
        assert!(stop.is_match(later), "{lang}: {later}");
        assert!(!stop.is_match(&format!("{first} now")), "{lang}: {first} now");
        assert!(!stop.is_match(&format!("non{first}")), "{lang}: glued");
    }
}

#[test]
fn japanese_fuel_is_no_note() {
    // (?<!燃)料はあと(どれくらい|どのくらい)
    let note = &words("ja").expect("japanese").note;
    assert!(note.is_match("料はあとどれくらい"));
    assert!(note.is_match("材料はあとどのくらい"));
    assert!(!note.is_match("燃料はあとどれくらい"));
    assert!(note.is_match("燃料はあとどれくらい 料はあとどれくらい"));
    assert!(!note.is_match("料はあと"));
}

#[test]
fn a_gear_is_not_the_gearbox() {
    // \bgears?\b(?! ?(ratio|box|ing))
    let gear = Re::not_followed(r"\bgears?\b", r" ?(ratio|box|ing)");
    assert!(gear.is_match("what about the gear"));
    assert!(gear.is_match("gears"));
    assert!(!gear.is_match("gear ratio"));
    assert!(!gear.is_match("the gear box"));
    assert!(!gear.is_match("gearbox"));
    assert!(!gear.is_match("gearing"));
    assert!(!gear.is_match("gear ing"));
    assert!(!gear.is_match("gears ratio"));
    assert!(gear.is_match("gear rat"));
    assert!(gear.is_match("gear ratio and which gear"));
    assert!(gear.is_match("gear  ratio"));
    assert!(TalkBack::understand("What about the gear?", "en").is_some_and(|r| r.ask == TalkBackAsk::Gear));
    assert!(TalkBack::understand("Which gear box?", "en").is_none_or(|r| r.ask != TalkBackAsk::Gear));
}

#[test]
fn a_japanese_tyre_change_that_is_not_mandatory() {
    // タイヤ交換.*(?:義務|必須)(?!ではない|じゃない|ではありません)|タイヤ.*交換しなければ
    let facts = |text: &str| TalkBack::understand(text, "ja").and_then(|r| r.race).and_then(|r| r.tyre_change);
    assert_eq!(facts("レースはタイヤ交換が義務"), Some(true));
    assert_eq!(facts("レースはタイヤ交換が必須です"), Some(true));
    assert_eq!(facts("レースはタイヤ交換は義務ではない"), None);
    assert_eq!(facts("レースはタイヤ交換は必須じゃない"), None);
    assert_eq!(facts("レースはタイヤ交換は義務ではありません"), None);
    // Not mandatory the first time it is said, mandatory the second
    assert_eq!(facts("タイヤ交換は義務ではない いや義務"), Some(true));
    assert_eq!(facts("レースはタイヤを交換しなければならない"), Some(true));
    assert_eq!(facts("レースは義務のタイヤ交換"), None);
}

#[test]
fn sentences_end_at_a_full_stop_and_white_space() {
    assert_eq!(sentences("One. Two!  Three?\tFour。 Five"), vec!["One.", "Two!", "Three?", "Four。", "Five"]);
    assert_eq!(sentences("1.5 laps.No space"), vec!["1.5 laps.No space"]);
    assert_eq!(sentences("a . b"), vec!["a .", "b"]);
    assert_eq!(sentences("a. "), vec!["a."]);
    assert!(sentences("").is_empty());
}

#[test]
fn letters_outside_ascii() {
    // ß stays, in a pattern and in what was said
    assert_eq!(TalkBack::normalize("Das WEIß ich"), "das weiß ich");
    assert_eq!(TalkBack::understand("Das weiß ich schon", "de").map(|r| r.ask), Some(TalkBackAsk::MuteThat));
    assert_eq!(TalkBack::understand("Das weiss ich", "de").map(|r| r.ask), Some(TalkBackAsk::MuteThat));
    // The Turkish capital İ is no "i" to .NET's invariant lower case, and ı is no "i" either
    assert_eq!(TalkBack::normalize("QUIET"), "quiet");
    assert_ne!(TalkBack::normalize("QUİET"), "quiet");
    assert_ne!(TalkBack::normalize("quıet"), "quiet");
    // Cyrillic keeps й and ё, written whole or in two
    assert_eq!(TalkBack::normalize("ЕЩЁ РАЗ"), "ещё раз");
    assert_eq!(TalkBack::normalize("ещ\u{435}\u{308} раз"), "ещё раз");
    assert_eq!(TalkBack::understand("Карло, ещё раз", "ru").map(|r| (r.ask, r.coach)), Some((TalkBackAsk::Repeat, "Carlo".to_string())));
    // Korean in its letters is the syllable again
    assert_eq!(TalkBack::normalize("\u{110C}\u{1162}\u{11A8}"), "잭");
    assert_eq!(TalkBack::understand("책, 조용", "ko").map(|r| (r.ask, r.coach)), Some((TalkBackAsk::Quiet, "Jack".to_string())));
    // Kana with the voicing mark apart
    assert_eq!(TalkBack::normalize("シ\u{3099}ャック"), "ジャック");
    assert_eq!(TalkBack::understand("ジャック、静かにして", "ja").map(|r| (r.ask, r.coach)), Some((TalkBackAsk::Quiet, "Jack".to_string())));
    // A Latin accent goes
    assert_eq!(TalkBack::normalize("Répète, s'il te plaît."), "repete sil te plait");
}

#[test]
fn digits_that_are_no_digits_to_int_parse() {
    // `\d` takes them, `int.Parse` throws on them: no request here
    assert!(TalkBack::understand_checked("ターン５を練習したい", "ja").is_err());
    assert_eq!(TalkBack::understand("ターン５を練習したい", "ja"), None);
    assert!(TalkBack::understand("ターン5を練習したい", "ja").is_some());
}

#[test]
fn every_pattern_is_one_the_regex_crate_takes() {
    for lang in TalkBack::languages() {
        // In the tests `r` compiles a pattern as its table is made, and a language's tables are made whole: a sentence
        // that reaches every table goes through every pattern of the language
        for text in ["x", "x y z", "turn 5", "camber max", "the race is 20 laps", "gear", "1.5 x fuel", "x?"] {
            let _ = TalkBack::understand(text, lang);
            let _ = TalkBack::understand(&format!("jack {text}"), lang);
        }
    }
    // One made here like the tables': a pattern the crate refuses fails at once
    assert!(r(r"\bfine\b").is_match("fine"));
}
