//! Whole sessions through both engines: the tapes of `testdata/replay` (the frames and every call, in order) were
//! played through the real C# engine with its clock replaced (`testdata/generator`, see `testdata/README.md`), and
//! what it raised is the transcript beside each tape. Here the same tape goes through this engine, on the same
//! virtual clock and with the same seed, and the transcript must come out line for line the same.

use std::cell::RefCell;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::Arc;

use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::coaching::talk_back::{TalkBack, TalkBackAsk, TalkBackRequest};
use pitcrew_core::drift::{DriftEvent, DriftProximity, DriftScorer};
use pitcrew_core::models::{SessionState, TelemetryData};
use pitcrew_core::rally::{RallyEvent, RallyFrame, RallyStageTracker};
use pitcrew_core::setup::SetupAdvice;

use super::stand_ins::CuePlayer;
use super::{CoachingEngine, EngineEvent, TextOnlySpeech};
use crate::phrases::localization_service::test_guard;
use crate::phrases::tests::responses_file;
use crate::phrases::{Background, CornerCoachPhrases, CueClip, CuePlayback, LocalizationService, ResponseManager};
use crate::race::codec::Decoder;
use crate::race::ParticipantTracker;

/// The virtual moment every session starts at (2026-11-20 10:00), as seconds since 1970: the C# `VirtualClock`'s
/// epoch. The tape's times are ticks (100 ns) after it.
const EPOCH_UNIX: f64 = 1_795_168_800.0;

fn testdata() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("src").join("engine").join("testdata").join("replay")
}

fn hex(v: f32) -> String {
    format!("{:08x}", v.to_bits())
}

fn flag(b: bool) -> &'static str {
    if b {
        "true"
    } else {
        "false"
    }
}

/// The cue player of a PC without a sound device: never ready (the C# `CuePlayer` whose output failed to open).
struct NoCues;

impl CuePlayback for NoCues {
    fn ensure_started(&self, _device_number: i32) {}
    fn set_volume(&self, _volume: f32) {}
    fn ready(&self) -> bool {
        false
    }
    fn play(&self, _clip: &CueClip) {}
    fn load(&self, _wav: &[u8]) -> Option<CueClip> {
        None
    }
}

impl CuePlayer for NoCues {
    fn stop_all(&self) {}
}

/// Work off the caller's thread, done at once; a delayed piece of work is dropped. With no speech nothing of the
/// engine's own reaches either (clips, the screenshot question); the corner voice's 15 s release of a held speech
/// queue does, and holding or releasing the queue of a silent speech service changes nothing.
fn inline_background() -> Background {
    Background { run: Arc::new(|work| work()), after: Arc::new(|_, _| {}) }
}

fn setup_advice_lines(a: &SetupAdvice, out: &mut Vec<String>) {
    out.push(format!(
        "setupadvice laps={} enough={} wet={} car={} changes={} checks={} notadjustable={}",
        a.laps,
        flag(a.enough),
        flag(a.wet),
        a.car_description,
        a.changes.len(),
        a.checks.len(),
        a.not_adjustable.len()
    ));
    for c in &a.changes {
        out.push(format!(
            "  change {:?} {:?} {:?} {:?} {} {} {} {} [{}]",
            c.param,
            c.axle,
            c.direction,
            c.why,
            hex(c.evidence),
            c.severity,
            c.current.as_deref().unwrap_or("~"),
            flag(c.verified),
            c.spots.iter().map(|s| hex(*s)).collect::<Vec<_>>().join(",")
        ));
    }
    for c in &a.checks {
        out.push(format!("  check {:?} {} {} {}", c.area, hex(c.a), hex(c.b), hex(c.c)));
    }
    for s in &a.not_adjustable {
        out.push(format!("  notadjustable {s:?}"));
    }
}

/// The events as the generator writes them (`Run.cs`), in order; the sync.log lines go to `logs` (the generator reads
/// them from the file after the call and writes them after everything else).
fn render(events: Vec<EngineEvent>, out: &mut Vec<String>, logs: &mut Vec<String>) {
    for event in events {
        match event {
            EngineEvent::CoachMessage { message, persona } => out.push(format!("say {persona}: {message}")),
            EngineEvent::Awareness(line) => out.push(format!("aware {line}")),
            EngineEvent::Spotter(line) => out.push(format!("spot {line}")),
            EngineEvent::PitSetupAdvice(list) => {
                out.push(format!("pitadvice {}", list.len()));
                for (trigger, message) in list {
                    out.push(format!("  {trigger}: {message}"));
                }
            }
            EngineEvent::CarloSetupAdvice(advice) => setup_advice_lines(&advice, out),
            EngineEvent::CarloStrategy(s) => out.push(format!(
                "strategy {} {} {} {:?} | {}",
                hex(s.litres_per_lap),
                hex(s.total_laps),
                s.now_lap,
                s.fuel_source_kind,
                s.summary_english.replace('\r', "").replace('\n', " / ")
            )),
            EngineEvent::CarloMeasurement(h) => out.push(format!(
                "measure {} {} {} {} {} {} {}",
                hex(h.litres_per_lap),
                hex(h.fuel_multiplier),
                hex(h.avg_lap_time),
                hex(h.best_lap_time),
                hex(h.tyre_wear_per_lap),
                hex(h.tyre_multiplier),
                h.source
            )),
            EngineEvent::CornerMapReady(map) => {
                out.push(format!("map {} provisional={} {}", map.turns.len(), flag(map.provisional), hex(map.track_length)));
                for turn in &map.turns {
                    out.push(format!(
                        "  turn {} {} {} {} {} {:?} {}",
                        turn.number,
                        hex(turn.start),
                        hex(turn.apex),
                        hex(turn.end),
                        flag(turn.left),
                        turn.kind,
                        turn.name.as_deref().unwrap_or("~")
                    ));
                }
            }
            EngineEvent::CoachFocus { turn, kind, rung } => out.push(format!("focus {turn} {kind:?} {rung:?}")),
            EngineEvent::Experiment(e) => out.push(format!("experiment {:?}", e.kind)),
            EngineEvent::ExperimentDone(_) => out.push("experiment done".to_string()),
            EngineEvent::SyncLog(line) => logs.push(format!("log {line}")),
        }
    }
}

/// Where a question goes: the generator's `TalkRoute`.
fn route(engine: &mut CoachingEngine, r: &TalkBackRequest) -> String {
    let everyone = ["Jack", "Carlo", "Fred"];
    let named = [r.coach.as_str()];
    let coaches: &[&str] = if r.everyone || r.coach.is_empty() { &everyone } else { &named };
    if r.for_carlo() {
        return engine.answer_question(r.ask);
    }
    match r.ask {
        TalkBackAsk::Quiet => engine.set_quiet(coaches, true),
        TalkBackAsk::TalkAgain => engine.set_quiet(coaches, false),
        TalkBackAsk::Corner | TalkBackAsk::Traffic | TalkBackAsk::NoTraffic => engine.tell_jack(r),
        TalkBackAsk::HowAmIDoing
        | TalkBackAsk::WhereLosing
        | TalkBackAsk::BrakePoint
        | TalkBackAsk::HowWasLap
        | TalkBackAsk::WhatToWorkOn
        | TalkBackAsk::TrackLimits
        | TalkBackAsk::Gear => engine.ask_jack(r),
        TalkBackAsk::RaceStatus | TalkBackAsk::Leader | TalkBackAsk::FastestLap => engine.ask_fred(r),
        TalkBackAsk::MuteThat => engine.mute_last(&r.coach),
        TalkBackAsk::Thanks
        | TalkBackAsk::RadioCheck
        | TalkBackAsk::Frustrated
        | TalkBackAsk::Tired
        | TalkBackAsk::Happy
        | TalkBackAsk::Sorry => engine.react(r, "Jack"),
        _ => String::new(),
    }
}

fn f32_of(h: &str) -> f32 {
    f32::from_bits(u32::from_str_radix(h, 16).expect("a float in hex"))
}

fn read_tape(name: &str) -> String {
    let bytes = std::fs::read(testdata().join(format!("{name}.tape.gz"))).expect("the tape");
    let mut text = String::new();
    flate2::read::GzDecoder::new(&bytes[..]).read_to_string(&mut text).expect("a gzipped tape");
    text
}

/// Plays a tape through the Rust engine in `lang`; returns the transcript.
fn replay(tape: &str, lang: &str, mut after_frame: impl FnMut(&mut CoachingEngine)) -> Vec<String> {
    LocalizationService::set_app_language(lang);
    let ticks = Arc::new(AtomicI64::new(0));
    let wall = {
        let ticks = ticks.clone();
        move || EPOCH_UNIX + ticks.load(Ordering::Relaxed) as f64 / 10_000_000.0
    };
    let responses = Arc::new(ResponseManager::new(DotNetRandom::new(1)));
    responses.load_built_in_file(&responses_file()).expect("coaching_responses.json");
    responses.set_language(lang);
    let mut engine = CoachingEngine::with(responses.clone(), Arc::new(TextOnlySpeech), Arc::new(wall.clone()), Some(1));
    let sandbox = std::env::temp_dir().join("pitcrew-engine-replay-sandbox-never-made");
    engine.reference_folder = Some(sandbox.join("Reference"));
    engine.carlo_overrides_path = sandbox.join("carlo_setup_overrides.json");
    engine.force_feedback_wheel = Some(false);
    engine.set_background(inline_background());
    engine.init_corner_coach_with(Arc::new(CornerCoachPhrases::new(responses.clone())), Arc::new(NoCues), inline_background());
    let tracker = Rc::new(ParticipantTracker::with_clock(Rc::new(wall)));
    engine.set_participant_tracker(tracker.clone());

    // The modes, as the generator runs them: the events of an update go to the engine once the update is done
    let mut drift = DriftScorer::new();
    let drift_events: Rc<RefCell<Vec<DriftEvent>>> = Rc::default();
    let sink = drift_events.clone();
    drift.set_event_handler(Some(Box::new(move |_, e| sink.borrow_mut().push(e.clone()))));
    let mut rally = RallyStageTracker::new();
    let rally_events: Rc<RefCell<Vec<RallyEvent>>> = Rc::default();
    let sink = rally_events.clone();
    rally.set_event_handler(Some(Box::new(move |_, e| sink.borrow_mut().push(e.clone()))));

    let mut game = String::new();
    let mut decoder = Decoder::default();
    let mut frame = Rc::new(TelemetryData::default());
    let mut out = Vec::new();
    let mut call = 0;
    for line in tape.lines() {
        let (tag, rest) = line.split_once(' ').unwrap_or((line, ""));
        match tag {
            "session" | "lang" => {}
            "game" => game = rest.to_string(),
            "T" => ticks.store(rest.parse().expect("ticks"), Ordering::Relaxed),
            "F" => frame = Rc::new(decoder.apply(rest).clone()),
            "M" => {
                let m: Vec<&str> = rest.split(' ').collect();
                engine.drift_mode = m[0] == "1";
                engine.destruction_mode = m[1] == "1";
                engine.rally_mode = m[2] == "1";
            }
            "C" => {
                call += 1;
                engine.pump();
                let (name, args) = rest.split_once(' ').unwrap_or((rest, ""));
                let a: Vec<&str> = args.split(' ').collect();
                // As the generator writes a call: its own lines and the engine's events in the order they came, the
                // sync.log lines after them
                let mut lines = Vec::new();
                let mut logs = Vec::new();
                match name {
                    "view" => {
                        engine.update_replay_viewing(&frame, &game);
                    }
                    "spot" => engine.update_spotter(&frame),
                    "start" => engine.on_session_start(&frame, &game),
                    "fieldstart" => tracker.start_session(frame.track_length, frame.session_state == SessionState::Race),
                    "field" => tracker.update(&frame, &mut engine.tracker_events()),
                    "analyze" => {
                        engine.analyze_telemetry(&frame);
                        after_frame(&mut engine);
                    }
                    "pump" => {}
                    "lap" => engine.on_lap_completed(f32_of(a[0]), f32_of(a[1]), a[2].parse().unwrap(), a[3] == "1"),
                    "setup" => {
                        let pressures: Vec<f32> = a[1].split(',').map(f32_of).collect();
                        engine.on_setup_received(f32_of(a[0]), &pressures, f32_of(a[2]), f32_of(a[3]), a[4].parse().unwrap(), a[5].parse().unwrap());
                    }
                    "frequency" => engine.set_session_frequency(a[0], a[1], a[2].parse().unwrap()),
                    "drift" => {
                        drift.update_telemetry(&frame, f32_of(a[0]), DriftProximity::NONE, None);
                        let events = std::mem::take(&mut *drift_events.borrow_mut());
                        for e in events {
                            engine.on_drift_event(&e, drift.stats().chains_banked);
                        }
                    }
                    "rally" => {
                        let t = &frame;
                        let (condition, condition_area) = RallyStageTracker::condition_of(t, None);
                        rally.update(RallyFrame {
                            dt: f32_of(a[0]),
                            speed_kmh: t.speed * 3.6,
                            stage_time: t.current_lap_time,
                            stage_distance: t.lap_distance,
                            stage_length: if t.track_length > 0.0 { t.track_length } else { f32::NAN },
                            game_finished: t.laps_completed >= 1,
                            finish_time: if t.last_lap_time > 0.0 { t.last_lap_time } else { f32::NAN },
                            collision_magnitude: t.last_collision_magnitude,
                            condition,
                            condition_area,
                            recoveries: 0,
                        });
                        let events = std::mem::take(&mut *rally_events.borrow_mut());
                        for e in events {
                            lines.push(format!("rallyevent {:?}", e.kind));
                            engine.on_rally_event(&e, &rally, "");
                            render(engine.take_events(), &mut lines, &mut logs);
                        }
                    }
                    "ask" => match TalkBack::understand(args, &responses.current_language()) {
                        None => lines.push("heard nothing to answer".to_string()),
                        Some(r) => {
                            lines.push(format!(
                                "heard {:?} coach={} everyone={}",
                                r.ask,
                                if r.coach.is_empty() { "~" } else { &r.coach },
                                flag(r.everyone)
                            ));
                            let answer = route(&mut engine, &r);
                            render(engine.take_events(), &mut lines, &mut logs);
                            lines.push(format!("answer {}", if answer.is_empty() { "~" } else { &answer }));
                        }
                    },
                    other => panic!("a call the tape knows nothing of: {other}"),
                }
                render(engine.take_events(), &mut lines, &mut logs);
                lines.extend(logs);
                if !lines.is_empty() {
                    let seconds = ticks.load(Ordering::Relaxed) as f64 / 10_000_000.0;
                    out.push(format!("@{call} {seconds:.4} {rest}"));
                    out.extend(lines);
                }
            }
            other => panic!("a tape line the test knows nothing of: {other}"),
        }
    }
    LocalizationService::set_app_language("en");
    out
}

/// The transcript against the C#'s: the first line that differs, with what came before it.
fn compare(name: &str, got: &[String]) {
    let golden = std::fs::read_to_string(testdata().join(format!("{name}.golden"))).expect("the golden transcript");
    let want: Vec<&str> = golden.lines().collect();
    for (i, w) in want.iter().enumerate() {
        let g = got.get(i).map(String::as_str);
        if g != Some(*w) {
            let from = i.saturating_sub(6);
            panic!(
                "{name}: line {} differs\n--- before ---\n{}\n--- C# ---\n{}\n--- Rust ---\n{}",
                i + 1,
                want[from..i].join("\n"),
                want[i..(i + 8).min(want.len())].join("\n"),
                got[i.min(got.len())..(i + 8).min(got.len())].join("\n")
            );
        }
    }
    assert_eq!(got.len(), want.len(), "{name}: the Rust engine said more after the end of the C# transcript: {:?}", &got[want.len().min(got.len())..]);
}

fn check(name: &str, tape: &str, lang: &str) {
    let _guard = test_guard();
    let got = replay(&read_tape(tape), lang, |_| {});
    if std::env::var_os("PITCREW_ENGINE_REPLAY_OUT").is_some() {
        let _ = std::fs::write(std::env::temp_dir().join(format!("{name}.rust.golden")), got.join("\n") + "\n");
    }
    compare(name, &got);
}

#[test]
fn practice_in_english_matches_the_csharp_engine() {
    check("practice_en", "practice", "en");
}

#[test]
fn practice_in_dutch_matches_the_csharp_engine() {
    check("practice_nl", "practice", "nl");
}

#[test]
fn race_with_a_field_matches_the_csharp_engine() {
    check("race_en", "race", "en");
}

#[test]
fn race_in_dutch_matches_the_csharp_engine() {
    check("race_nl", "race", "nl");
}

#[test]
fn qualifying_matches_the_csharp_engine() {
    check("qualify_en", "qualify", "en");
}

#[test]
fn restarted_practice_matches_the_csharp_engine() {
    check("restart_en", "restart", "en");
}

#[test]
fn talking_back_to_the_coaches_matches_the_csharp_engine() {
    check("talkback_en", "talkback", "en");
}

#[test]
fn drift_session_matches_the_csharp_engine() {
    check("drift_en", "drift", "en");
}

#[test]
fn race_with_flags_rain_and_damage_matches_the_csharp_engine() {
    check("incidents_en", "incidents", "en");
}

#[test]
fn rally_stage_matches_the_csharp_engine() {
    check("rally_en", "rally", "en");
}

#[test]
fn brake_trainer_follows_a_practice_session_and_restores_jacks_countdown() {
    use pitcrew_core::coaching::{BrakeBeeper, BrakeMeterPhase};

    let _guard = test_guard();
    let mut enabled = false;
    let mut approach = false;
    let mut pulse = false;
    let mut result = false;
    let mut final_beep = false;
    let transcript = replay(&read_tape("practice"), "en", |engine| {
        if !enabled {
            assert!(engine.brake_meter_now().is_none());
            assert!(engine.corner_countdown_enabled());
            engine.set_brake_trainer_enabled(true);
            assert!(engine.corner_countdown_enabled(), "keep the user's preference");
            assert!(!engine.corner_coach().unwrap().options.countdown_enabled);
            engine.set_brake_trainer_sound(false);
            assert!(engine.corner_coach().unwrap().options.countdown_enabled);
            engine.set_corner_countdown_enabled(false);
            engine.set_brake_trainer_enabled(false);
            assert!(!engine.corner_coach().unwrap().options.countdown_enabled);
            engine.set_corner_countdown_enabled(true);
            engine.set_brake_trainer_sound(true);
            engine.set_brake_trainer_enabled(true);
            enabled = true;
        }
        let beeps = engine.take_brake_beeps();
        final_beep |= beeps.iter().any(|b| b.count == BrakeBeeper::COUNTS);
        if let Some(meter) = engine.brake_meter_now() {
            match meter.phase {
                BrakeMeterPhase::Approach => approach = true,
                BrakeMeterPhase::Braking => pulse |= engine.brake_beep_interval().is_some(),
                BrakeMeterPhase::Result => result |= (0.0..=1.0).contains(&meter.score),
            }
        }
    });
    assert!(approach && pulse && result && final_beep, "approach={approach}, pulse={pulse}, result={result}, final beep={final_beep}");
    assert!(transcript.iter().any(|line| line.contains("brake zone T")), "Jack reviewed the braking");
}
