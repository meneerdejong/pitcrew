//! The golden tour: `testdata/tour_script.txt` through the port, against a loopback server and a copy of the
//! database the C# store wrote. Every request that arrives and everything the port gives back must be, line for line,
//! what the C# AI layer gave on the same tour (`testdata/golden_tour.txt`, written by `testdata/GoldenGenerator.cs`).
//!
//! Nothing leaves this PC: the service's requests go through its gateway to the loopback server, and the "Codex" is a
//! runner that starts nothing. The session analysis and the setup advice (not ported yet) are the C#'s own, as the
//! generator wrote them to `testdata/analysis.jsonl`.

use std::collections::{HashMap, VecDeque};
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::Duration;

use pitcrew_core::coaching::{CornerFinding, FindingKind};
use pitcrew_core::strategy::{CompoundKind, PlannedStop, StopReason, StrategyResult, StrategySnapshot};
use regex::Regex;

use super::calm_moments::{AskError, CalmMoments, CornerLoss, LapFacts, RaceCar, RaceFacts, StrategyFacts};
use super::chat_service::{AiChatService, CoachVoiceConfig, Entries};
use super::chat_tools::ChatFault;
use super::coach_tools::CoachTools;
use super::codex_cli::{CodexCli, McpLaunch, ProcessError, ProcessResult, ProcessRunner, Request};
use super::host::*;
use super::http::GATEWAY_ORIGIN_HEADER;
use super::json::{Encoder, Node, Obj};
use super::model_catalog::AiModelCatalog;
use super::number_guard::NumberGuard;
use super::spoken_line_check::SpokenLineCheck;
use super::text::{fixed_f64, status_name};
use super::tool::{AiToolCall, AiToolReply, ToolJson, ToolSet};
use super::usage::AiUsage;
use crate::api::host::Cancel;
use crate::api::wire;
use crate::storage::LocalTelemetryStore;

// ── The recording server ────────────────────────────────────────────────────────────────────

struct Shared {
    requests: Mutex<Vec<String>>,
    script: Mutex<VecDeque<(u16, String)>>,
    stop: AtomicBool,
    url: Mutex<String>,
}

struct Server {
    url: String,
    shared: Arc<Shared>,
    thread: Option<JoinHandle<()>>,
}

impl Server {
    fn start() -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").expect("a loopback port");
        let url = format!("http://127.0.0.1:{}", listener.local_addr().expect("the port").port());
        listener.set_nonblocking(true).expect("non-blocking");
        let shared = Arc::new(Shared { requests: Mutex::new(Vec::new()), script: Mutex::new(VecDeque::new()), stop: AtomicBool::new(false), url: Mutex::new(url.clone()) });
        let for_thread = shared.clone();
        let thread = std::thread::spawn(move || {
            while !for_thread.stop.load(Ordering::SeqCst) {
                match listener.accept() {
                    Ok((stream, _)) => {
                        let _ = serve(stream, &for_thread);
                    }
                    Err(_) => std::thread::sleep(Duration::from_millis(2)),
                }
            }
        });
        Server { url, shared, thread: Some(thread) }
    }

    fn push(&self, status: u16, body: &str) {
        self.shared.script.lock().unwrap().push_back((status, body.to_string()));
    }

    fn clear_script(&self) {
        self.shared.script.lock().unwrap().clear();
    }

    fn take(&self) -> Vec<String> {
        std::mem::take(&mut *self.shared.requests.lock().unwrap())
    }
}

impl Drop for Server {
    fn drop(&mut self) {
        self.shared.stop.store(true, Ordering::SeqCst);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

/// One request and its answer; the connection is closed after it. The request is noted as the generator's server
/// notes it.
fn serve(stream: TcpStream, shared: &Shared) -> std::io::Result<()> {
    stream.set_nonblocking(false)?;
    stream.set_read_timeout(Some(Duration::from_secs(5)))?;
    stream.set_write_timeout(Some(Duration::from_secs(5)))?;
    let mut reader = BufReader::new(stream.try_clone()?);
    let mut first = String::new();
    reader.read_line(&mut first)?;
    let mut parts = first.split_whitespace();
    let (Some(method), Some(target)) = (parts.next(), parts.next()) else { return Ok(()) };
    let mut headers: HashMap<String, String> = HashMap::new();
    for _ in 0..200 {
        let mut line = String::new();
        reader.read_line(&mut line)?;
        let line = line.trim_end();
        if line.is_empty() {
            break;
        }
        if let Some((name, value)) = line.split_once(':') {
            headers.insert(name.trim().to_lowercase(), value.trim().to_string());
        }
    }
    let length = headers.get("content-length").and_then(|v| v.parse::<usize>().ok()).unwrap_or(0).min(16 * 1024 * 1024);
    let mut body = vec![0u8; length];
    reader.read_exact(&mut body)?;
    let h = |name: &str| headers.get(&name.to_lowercase()).map_or("-", String::as_str).to_string();
    let mut origin = h(GATEWAY_ORIGIN_HEADER);
    if origin == *shared.url.lock().unwrap() {
        origin = "<self>".to_string();
    }
    shared.requests.lock().unwrap().push(format!(
        "{method} {target} | origin={origin} | auth={} | key={} | ver={} | goog={} | ref={} | title={} | ct={} | {}",
        h("Authorization"),
        h("x-api-key"),
        h("anthropic-version"),
        h("x-goog-api-key"),
        h("HTTP-Referer"),
        h("X-OpenRouter-Title"),
        h("Content-Type"),
        String::from_utf8_lossy(&body)
    ));
    let (status, answer) = shared.script.lock().unwrap().pop_front().unwrap_or((200, "{}".to_string()));
    let head = format!("HTTP/1.1 {status} Status\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", answer.len());
    let mut stream = stream;
    stream.write_all(head.as_bytes())?;
    stream.write_all(answer.as_bytes())?;
    stream.flush()
}

// ── The tour's own host, runner, live session and analysis ──────────────────────────────────

#[derive(Default)]
struct TourHost {
    log: Mutex<Vec<String>>,
}

impl AiHost for TourHost {
    fn sync_log(&self, line: &str) {
        self.log.lock().unwrap().push(line.to_string());
    }
}

/// The "Codex" of the tour: starts nothing, notes what it was to be started with, and plays the next outcome.
#[derive(Default)]
struct FakeCodex {
    queue: Mutex<VecDeque<Vec<String>>>,
    seen: Mutex<Vec<(Vec<String>, String)>>,
}

impl ProcessRunner for FakeCodex {
    fn run(&self, _file: &str, args: &[String], stdin: &str, _dir: Option<&str>, _limit: Duration, _cancel: Cancel) -> Result<ProcessResult, ProcessError> {
        self.seen.lock().unwrap().push((args.to_vec(), stdin.to_string()));
        let o = self.queue.lock().unwrap().pop_front().unwrap_or_else(|| vec!["0".into(), "-".into(), String::new(), String::new(), "-".into()]);
        let after = |flag: &str| args.iter().position(|a| a == flag).and_then(|i| args.get(i + 1)).cloned().unwrap_or_default();
        if o[1] != "-" {
            std::fs::write(after("-o"), &o[1]).unwrap();
        }
        if o[4] != "-" {
            std::fs::write(Path::new(&after("-C")).parent().unwrap().join("calls.jsonl"), &o[4]).unwrap();
        }
        Ok(ProcessResult { exit: if o[0] == "TIMEOUT" { None } else { o[0].parse().ok() }, stdout: o[2].clone(), stderr: o[3].clone() })
    }
}

fn snapshot(pre_race: bool) -> StrategySnapshot {
    let result = StrategyResult {
        pre_race,
        total_laps: 30.0,
        laps_to_go: 21.5,
        litres_per_lap: 2.45,
        litres_to_finish: 55.25,
        start_fuel: 0.0,
        stops: vec![
            PlannedStop { lap: 14, fuel_on_arrival: 3.25, fuel_to_add: 26.5, change_tyres: true, compound: CompoundKind::Medium, reason: StopReason::Fuel | StopReason::Tyres },
            PlannedStop { lap: 22, fuel_on_arrival: 5.0, fuel_to_add: 0.0, change_tyres: false, compound: CompoundKind::Unknown, reason: StopReason::Mandatory },
        ],
        fuel_save_per_lap: 0.125,
        margin_at_flag: -1.25,
        litres_short_without_stop: 3.5,
        tyre_wear_at_flag: f32::NAN,
    };
    StrategySnapshot {
        result: Some(result),
        litres_per_lap: 2.45,
        fuel_source: "measured over 6 laps".to_string(),
        total_laps: 30.0,
        now_lap: 9,
        pit_loss: 31.4,
        fuel_now: 29.75,
        ..StrategySnapshot::default()
    }
}

/// A running session for the live tools: session 5 of the database, Carlo's plan, a field of two classes, three lines.
struct FakeLive {
    now: f64,
}

impl CoachLive for FakeLive {
    fn session_id(&self) -> i32 {
        5
    }

    fn strategy(&self) -> Option<StrategySnapshot> {
        Some(snapshot(false))
    }

    fn field(&self) -> Vec<FieldCar> {
        let car = |name: &str, position, grid, laps_completed, best_lap, in_pit, pit_stops, is_player, class: &str, class_position| FieldCar {
            name: name.to_string(),
            position,
            class_position,
            class: class.to_string(),
            best_lap,
            laps_completed,
            in_pit,
            pit_stops,
            is_player,
            grid,
        };
        vec![
            car("Bo Li", 1, 2, 9, 88.456, false, 0, false, "GT3", 1),
            car("Cy", 2, 1, 9, 88.9, true, 1, false, "GT3", 2),
            car("Ann", 3, 4, 9, 89.0625, false, 1, true, "GT3", 3),
            car("Di", 4, 3, 8, 0.0, false, 0, false, "GT4", 1),
            car("Ed", 5, 5, 8, 95.5, false, 2, false, "", 0),
        ]
    }

    fn gap_between(&self, ahead: &str, behind: &str) -> Option<f32> {
        match (ahead, behind) {
            ("Cy", "Ann") => Some(1.25),
            ("Bo Li", "Ann") => Some(4.449),
            ("Ann", "Di") => Some(12.04),
            _ => None,
        }
    }

    fn recent_lines(&self) -> Vec<CoachLine> {
        vec![
            CoachLine { at: self.now - 90.5, coach: "Jack".to_string(), text: "Brake a little later into turn two.".to_string() },
            CoachLine { at: self.now - 30.4, coach: "Carlo".to_string(), text: "Box at the end of lap 14.".to_string() },
            CoachLine { at: self.now + 5.0, coach: "Fred".to_string(), text: "Ann is closing on Cy — what a lap!".to_string() },
        ]
    }
}

/// The C#'s own analysis and setup advice of the sessions of the tour (`testdata/analysis.jsonl`).
struct Fixture {
    clock: f64,
    sessions: HashMap<i32, Result<(SessionAnalysis, SetupAdvice), String>>,
}

fn floats(node: Option<&Node>) -> Vec<f32> {
    node.and_then(Node::as_array).map_or(Vec::new(), |items| items.iter().map(|n| n.raw_number().and_then(|t| t.parse::<f32>().ok()).unwrap_or(f32::NAN)).collect())
}

fn four_of(values: &[f32], from: usize) -> [f32; 4] {
    [values[from], values[from + 1], values[from + 2], values[from + 3]]
}

fn text_of(node: &Node, name: &str) -> String {
    node.get(name).and_then(Node::as_str).unwrap_or("").to_string()
}

impl Fixture {
    fn load(path: &Path) -> Fixture {
        let mut fixture = Fixture { clock: 0.0, sessions: HashMap::new() };
        let text = std::fs::read_to_string(path).expect("analysis.jsonl");
        for line in text.lines().filter(|l| !l.trim().is_empty()) {
            let node = Node::parse(line).expect("a line of JSON");
            if let Some(clock) = node.get("clock_unix").and_then(Node::as_f64) {
                fixture.clock = clock;
                continue;
            }
            let session = node.get("session").and_then(Node::as_i32).expect("a session");
            if let Some(error) = node.get("error").and_then(Node::as_str) {
                fixture.sessions.insert(session, Err(error.to_string()));
                continue;
            }
            let nums = floats(node.get("nums"));
            let ints: Vec<i32> = node.get("ints").and_then(Node::as_array).map_or(Vec::new(), |items| items.iter().filter_map(Node::as_i32).collect());
            let analysis = SessionAnalysis {
                has_data: node.get("has_data").and_then(Node::as_bool).unwrap_or(false),
                track: text_of(&node, "track"),
                car: text_of(&node, "car"),
                session_type: text_of(&node, "session_type"),
                game_name: text_of(&node, "game_name"),
                started_at: text_of(&node, "started_at"),
                setup_wing_front: nums[0],
                setup_wing_rear: nums[1],
                ambient_temp: nums[2],
                track_temp: nums[3],
                rain_density: nums[4],
                track_length: nums[5],
                duration_minutes: nums[6],
                best_lap_time: nums[7],
                avg_lap_time: nums[8],
                lap_time_std: nums[9],
                lap_time_trend_seconds: nums[10],
                setup_anti_lock: ints[0],
                setup_traction_control: ints[1],
                lap_count: ints[2],
                consistency_laps: ints[3],
                consistency_rating: text_of(&node, "consistency_rating"),
                safety_metrics: node.node("safety").map(|s| SafetyMetrics {
                    surface_known: s.get("known").and_then(Node::as_bool).unwrap_or(false),
                    off_track_events: s.get("offs").and_then(Node::as_i32).unwrap_or(0),
                    crash_count: s.get("crashes").and_then(Node::as_i32).unwrap_or(0),
                }),
                fuel_analysis: node.node("fuel").map(|f| {
                    let v = floats(Some(f));
                    FuelAnalysis { fuel_start: v[0], fuel_end: v[1], fuel_per_lap: v[2], fuel_used_total: v[3] }
                }),
                tyre_degradation: node.node("tyres").map(|t| TyreDegradation {
                    temp_trend: text_of(t, "trend"),
                    total_wear: four_of(&floats(t.get("total")), 0),
                    per_lap_data: t
                        .get("laps")
                        .and_then(Node::as_array)
                        .map_or(Vec::new(), |laps| {
                            laps.iter()
                                .map(|l| {
                                    let v = floats(l.get("v"));
                                    TyreLap { lap: l.get("lap").and_then(Node::as_i32).unwrap_or(0), avg_temp: four_of(&v, 0), wear: four_of(&v, 4) }
                                })
                                .collect()
                        }),
                }),
                tyre_surface_analysis: node.node("surface").and_then(Node::as_array).map(|wheels| {
                    wheels
                        .iter()
                        .map(|w| {
                            let v = floats(w.get("v"));
                            WheelSurface { wheel: text_of(w, "wheel"), diagnosis: text_of(w, "diagnosis"), inner_temp: v[0], center_temp: v[1], outer_temp: v[2], pressure: v[3] }
                        })
                        .collect()
                }),
                brake_temperatures: node.node("brakes").map(|b| {
                    let v = floats(Some(b));
                    BrakeTemperatures { avg: four_of(&v, 0), max: four_of(&v, 4) }
                }),
                ride_height_analysis: node.node("ride").map(|r| {
                    let v = floats(Some(r));
                    RideHeight { avg_fl_mm: v[0], min_mm: four_of(&v, 1), bottoming_pct: v[5], rake_mm: v[6] }
                }),
            };
            let advice = node.node("advice").map_or(SetupAdvice::default(), |a| SetupAdvice {
                is_wet: a.get("wet").and_then(Node::as_bool).unwrap_or(false),
                narrative: text_of(a, "narrative"),
                priority_recommendations: a.get("recs").and_then(Node::as_array).map_or(Vec::new(), |recs| {
                    recs.iter()
                        .map(|r| SetupRecommendation {
                            severity: text_of(r, "severity"),
                            text: text_of(r, "text"),
                            detail: text_of(r, "detail"),
                            adjustments: r.node("adjustments").and_then(Node::as_array).map(|list| {
                                list.iter().map(|j| SetupAdjustment { setting: text_of(j, "setting"), direction: text_of(j, "direction"), label: text_of(j, "label") }).collect()
                            }),
                        })
                        .collect()
                }),
            });
            fixture.sessions.insert(session, Ok((analysis, advice)));
        }
        fixture
    }
}

impl SessionAnalyzer for Fixture {
    fn analyze_session(&self, session_id: i32) -> Result<SessionAnalysis, String> {
        match self.sessions.get(&session_id) {
            Some(Ok((analysis, _))) => Ok(analysis.clone()),
            Some(Err(message)) => Err(message.clone()),
            // A session there is none of: the C# analyzer gives an analysis without data
            None => Ok(SessionAnalysis::default()),
        }
    }
}

impl SetupAdvisor for Fixture {
    fn diagnose(&self, session_id: i32, _analysis: &SessionAnalysis) -> SetupAdvice {
        self.sessions.get(&session_id).and_then(|s| s.as_ref().ok()).map_or(SetupAdvice::default(), |s| s.1.clone())
    }
}

// ── The texts of the tour ───────────────────────────────────────────────────────────────────

fn esc(s: &str) -> String {
    s.replace('\\', "\\\\").replace('\r', "\\r").replace('\n', "\\n").replace('\t', "\\t")
}

fn unesc(s: &str) -> String {
    let mut out = String::new();
    let mut chars = s.chars();
    while let Some(c) = chars.next() {
        if c != '\\' {
            out.push(c);
            continue;
        }
        match chars.next() {
            Some('n') => out.push('\n'),
            Some('r') => out.push('\r'),
            Some('t') => out.push('\t'),
            Some(other) => out.push(other),
            None => out.push('\\'),
        }
    }
    out
}

/// A bool as C# writes it.
fn b(value: bool) -> &'static str {
    if value {
        "True"
    } else {
        "False"
    }
}

fn lap_facts() -> LapFacts {
    LapFacts {
        lap: 7,
        lap_time: 91.234,
        valid: false,
        best_lap: 89.0,
        previous_lap: 59.5,
        offs: true,
        corners: vec![
            CornerLoss { corner: 5, name: Some("Old Hairpin".to_string()), lost_s: 0.42, differs: vec!["apex_slow 8.6 km/h (best 120.9)".to_string(), "brake_early 12 m".to_string()] },
            CornerLoss { corner: 2, name: None, lost_s: 0.125, differs: Vec::new() },
        ],
        focus_corner: Some(3),
    }
}

fn plain_lap(lap: i32, lap_time: f32, best_lap: f32) -> LapFacts {
    LapFacts { lap, lap_time, valid: true, best_lap, previous_lap: 0.0, offs: false, corners: Vec::new(), focus_corner: None }
}

fn strategy(call: &str) -> StrategyFacts {
    StrategyFacts {
        lap: 4,
        call: call.to_string(),
        race_started: true,
        fuel_now: 30.0,
        litres_per_lap: 2.5,
        laps_to_go: 20.0,
        litres_to_finish: 52.0,
        margin_at_flag: Some(2.0),
        save_per_lap: 0.15,
        stops: vec!["in at the end of lap 14, add 25.0 l, for fuel".to_string()],
        pit_loss: 31.4,
        short_without_stop: 2.75,
    }
}

fn native_calm(o: &mut dyn FnMut(String)) {
    let lap = lap_facts();
    o(format!("= {}", esc(&CalmMoments::question(&lap))));
    o(format!("= {}", esc(&CalmMoments::question(&plain_lap(2, 49.32, 0.0)))));
    o(format!(
        "= worth {} {} {}",
        b(CalmMoments::worth_saying(&lap)),
        b(CalmMoments::worth_saying(&plain_lap(2, 89.25, 89.0))),
        b(CalmMoments::worth_saying(&plain_lap(2, 89.3, 89.0)))
    ));
    for call in ["Box at the end of lap 14.", "Box at the end of lap 13, save 0.15 a lap."] {
        o(format!("= {}", esc(&CalmMoments::carlo_question(&strategy(call)))));
        o(format!("= explains {}", b(CalmMoments::explains(&strategy(call)))));
    }
    let before = StrategyFacts {
        lap: 0,
        call: "Fuel for 21 laps.".to_string(),
        race_started: false,
        fuel_now: 0.0,
        litres_per_lap: 2.45,
        laps_to_go: 0.0,
        litres_to_finish: 0.0,
        margin_at_flag: None,
        save_per_lap: 0.0,
        stops: Vec::new(),
        pit_loss: 0.0,
        short_without_stop: 0.0,
    };
    o(format!("= {}", esc(&CalmMoments::carlo_question(&before))));
    for pre in [false, true] {
        o(format!("= {}", esc(&CalmMoments::carlo_question(&CalmMoments::facts(&snapshot(pre), 8, "Box, box.")))));
    }
    let bare = StrategySnapshot { litres_per_lap: 2.0, fuel_now: 10.0, ..StrategySnapshot::default() };
    o(format!("= {}", esc(&CalmMoments::carlo_question(&CalmMoments::facts(&bare, 3, "Push.")))));

    let car = |position, class_position, name: &str, car_class: Option<&str>, gap_ahead_s, in_pit, pit_stops, is_player| RaceCar {
        position,
        class_position,
        name: name.to_string(),
        car_class: car_class.map(str::to_string),
        gap_ahead_s,
        in_pit,
        pit_stops,
        is_player,
        completed_laps: 0,
        recent_pace_seconds: None,
    };
    let numbered = |word: &str, count: i32| (1..=count).map(|i| format!("{word} {i}")).collect::<Vec<_>>();
    let race = RaceFacts {
        track: "Donington Park".to_string(),
        leader_lap: 12,
        total_laps: 30,
        field_size: 24,
        player: "Ann".to_string(),
        cars: vec![
            RaceCar { completed_laps: 11, recent_pace_seconds: Some(88.456), ..car(1, 1, "Bo Li", Some("GT3"), None, false, 0, false) },
            car(2, 0, "Ann", Some("GT3"), Some(1.25), false, 1, true),
            car(3, 1, "Cy", Some("GT4"), Some(12.04), true, 2, false),
            car(4, 0, "Di", None, Some(0.3), false, 0, false),
        ],
        replay: true,
        elapsed_seconds: Some(1234.5),
        remaining_seconds: Some(600.4),
        rain_density: Some(0.125),
        track_temperature: Some(31.5),
        recent_events: numbered("event", 14),
        recent_commentary: numbered("said", 8),
        background: numbered("background", 6),
        angle: "the gap at the front".to_string(),
    };
    o(format!("= {}", esc(&CalmMoments::colour_question(&race, "Fred"))));
    let small = RaceFacts { track: "Spa".to_string(), leader_lap: 3, total_laps: 0, field_size: 2, player: "Ann".to_string(), ..RaceFacts::default() };
    o(format!("= {}", esc(&CalmMoments::colour_question(&small, "Ed"))));
    for (kind, value, reference, score) in [
        (FindingKind::ApexSlow, 8.64, 120.94, 2.0),
        (FindingKind::BrakeEarly, 12.0, 0.0, 2.0),
        (FindingKind::BrakeWhileTurning, 30.26, 5.0, 2.0),
        (FindingKind::BrakeTooSoft, 12.5, 80.05, 1.0),
        (FindingKind::LiftTooMuch, 0.04, -0.04, 1.0),
        (FindingKind::Gear, 1.0, 3.0, 1.0),
        (FindingKind::GripUnusedEntry, 7.25, 0.0, 1.0),
        (FindingKind::ExitSlow, 4.449, 151.25, 1.0),
    ] {
        o(format!("= {}", CalmMoments::describe(&CornerFinding::new(kind, value, reference, score))));
    }

    // The engine with a fake AI and a clock of its own
    let now = Arc::new(Mutex::new(1_000_000.0f64));
    let clock_now = now.clone();
    let calm = CalmMoments::inline(
        Arc::new(|r, _| {
            if r.coach == "Jack" {
                Ok(Some("  Brake later into five.  ".to_string()))
            } else if r.strategy.as_ref().is_some_and(|s| s.call.contains("14")) {
                Ok(Some(String::new()))
            } else {
                Err(AskError::Failed("no model".to_string()))
            }
        }),
        Some(Arc::new(move || *clock_now.lock().unwrap())),
    );
    let logged = Arc::new(Mutex::new(Vec::<String>::new()));
    let seen = logged.clone();
    calm.on_log(Some(Box::new(move |l| seen.lock().unwrap().push(format!("  calm {l}")))));
    let flush = |o: &mut dyn FnMut(String)| {
        for l in logged.lock().unwrap().drain(..) {
            o(l);
        }
    };
    let take_text = |line: Option<super::calm_moments::Line>| line.map_or("null".to_string(), |l| l.text);
    let with_lap = |n: i32| LapFacts { lap: n, ..lap_facts() };
    calm.on_lap(&lap);
    flush(&mut *o);
    o(format!("= take {}", take_text(calm.take(|_, _| false))));
    calm.on_lap(&with_lap(8));
    calm.on_strategy_call(&strategy("Box at the end of lap 14."));
    calm.on_strategy_call(&strategy("Box at the end of lap 13."));
    *now.lock().unwrap() += 12.34;
    let said = calm.take(|coach, seconds| coach == "Jack" && (seconds - (1.0 + 4.0 / 2.7)).abs() < 1e-9);
    flush(&mut *o);
    o(format!(
        "= take {} {} spoken={} jack={} carlo={}",
        said.as_ref().map_or("", |l| l.coach.as_str()),
        said.as_ref().map_or("", |l| l.text.as_str()),
        calm.spoken(),
        calm.spoken_by("Jack"),
        calm.spoken_by("Carlo")
    ));
    calm.on_lap(&with_lap(10));
    calm.on_strategy_call(&StrategyFacts { lap: 8, ..strategy("Save 0.15 a lap.") });
    *now.lock().unwrap() += 10.0;
    let line = calm.take(|_, _| true);
    flush(&mut *o);
    o(format!("= take {}", take_text(line)));
    *now.lock().unwrap() += 31.0;
    let line = calm.take(|_, _| true);
    flush(&mut *o);
    o(format!("= take {}", take_text(line)));
    calm.on_lap(&with_lap(12));
    *now.lock().unwrap() += 26.0;
    let line = calm.take(|_, _| true);
    flush(&mut *o);
    o(format!("= take {}", take_text(line)));
    calm.on_lap(&with_lap(3));
    flush(&mut *o);
    o(format!("= spoken={}", calm.spoken()));
    calm.reset();
}

fn native(what: &str, o: &mut dyn FnMut(String), tools: &CoachTools) {
    let bracketed = |args: Vec<String>| args.iter().map(|a| format!("[{a}]")).collect::<Vec<_>>().join(" ");
    match what {
        "calm" => native_calm(o),
        "codexargs" => {
            let with = Request {
                instructions: "You are Jack.".to_string(),
                prompt: "How was lap 7?".to_string(),
                model: Some("gpt-6-sol".to_string()),
                tools: Some(McpLaunch { db_path: r"C:\Users\it's me\telemetry.db".to_string(), session_id: 286, persona: "Jack".to_string(), lang: "nl".to_string() }),
                time_limit: Duration::from_secs(180),
            };
            let server = (r"C:\App\PitCrew.Mcp.exe".to_string(), vec!["first arg".to_string()]);
            o(format!("= {}", bracketed(CodexCli::exec_arguments(&with, r"C:\t\work", r"C:\t\answer.txt", r"C:\t\instructions.md", r"C:\t\calls.jsonl", Some(&server)))));
            o(format!("= {}", bracketed(CodexCli::exec_arguments(&Request { model: None, tools: None, ..with.clone() }, "w", "a", "i", "l", Some(&server)))));
            o(format!("= {}", bracketed(CodexCli::exec_arguments(&Request { model: Some(String::new()), ..with }, "w", "a", "i", "l", None))));
        }
        "tooldefs" => {
            for t in tools.all() {
                o(format!("  {} | {} | {} | {}", t.name, b(t.has_parameters()), t.description, t.parameters.to_json(Encoder::Default)));
            }
            o(format!("= {}", CoachTools::PLAN_INSTRUCTION));
            o(format!("= {}", AiChatService::TOOL_RULE));
            o(format!("= {}", AiChatService::NUMBER_CHECK));
            o(format!("= {}", AiChatService::OWN_VOICE));
            o(format!("= {}", ToolJson::error("no tool 'x' é \"q\" <b>")));
            let object = Obj::new()
                .put("a_b", 1.5)
                .opt("none", Node::Null)
                .put("list", Node::Array(vec![Node::from(1.0), Node::Null]))
                .put("t", format!("é{}{}😀<&'+", char::from_u32(0xA0).unwrap(), char::from_u32(0x2028).unwrap()))
                .done();
            o(format!("= {} {} {}", ToolJson::serialize(&Node::Null), ToolJson::serialize(&Node::from("as it is")), ToolJson::serialize(&object)));
        }
        "statusnames" => {
            let names: Vec<String> = (100u16..600).filter(|i| status_name(*i) != i.to_string()).map(|i| format!("{i}={}", status_name(i))).collect();
            o(format!("= {}", names.join(" ")));
        }
        "planned" => {
            let call = |name: &str, result: &str, failed: bool| AiToolCall { name: name.to_string(), arguments: "{}".to_string(), result: result.to_string(), milliseconds: 1, failed };
            let points = CoachTools::planned_focus(&[
                call("lap_list", r#"{"planned":{"session_id":1,"corner":9,"aspect":"line"}}"#, false),
                call("plan_next_session", r#"{"planned":{"session_id":1,"corner":2,"aspect":"minimum_speed","why":"Most time there"}}"#, false),
                call("plan_next_session", r#"{"planned":{"session_id":1,"corner":2,"aspect":"line"}}"#, false),
                call("plan_next_session", r#"{"planned":{"session_id":1,"corner":3,"aspect":"nonsense"}}"#, false),
                call("plan_next_session", r#"{"error":"no corner 8"}"#, true),
                call("plan_next_session", r#"{"note":"nothing planned"}"#, false),
                call("plan_next_session", "not json", false),
                call("plan_next_session", r#"{"planned":{"session_id":1,"corner":1,"aspect":"line","why":null}}"#, false),
                call("plan_next_session", r#"{"planned":{"session_id":1,"corner":3,"aspect":"brake_point"}}"#, false),
                call("plan_next_session", r#"{"planned":{"session_id":1,"corner":4,"aspect":"consistency"}}"#, false),
            ]);
            let texts: Vec<String> = points.iter().map(|p| format!("{}/{}/{}/{}", p.session_id, p.corner, p.aspect, p.why.as_deref().unwrap_or("null"))).collect();
            o(format!("= {}", texts.join(" ")));
        }
        _ => {}
    }
}

fn pairs(entries: &Entries<String>) -> String {
    entries.iter().map(|(k, v)| format!("{k}={v}")).collect::<Vec<_>>().join(",")
}

fn state_line(ai: &AiChatService) -> String {
    let float = |v: f32| wire::to_json(&v).unwrap();
    let voices = match ai.loaded_coach_voices() {
        None => "none".to_string(),
        Some(voices) => format!("[{}]", voices.iter().map(|(k, v)| format!("{k}:{}:{}:{}", v.model_file, float(v.speed), float(v.pitch))).collect::<Vec<_>>().join(",")),
    };
    format!(
        "state provider={} model={} key={} configured={} ollama={}|{} tts={} calm={} talk={} eleven={}|{} custom={}|{}|{}|{}|{} voices={voices}",
        ai.provider(),
        ai.model(),
        b(ai.has_api_key()),
        b(ai.is_configured()),
        ai.ollama_url(),
        ai.ollama_model(),
        ai.tts_provider(),
        b(ai.calm_lines()),
        b(ai.talk_back_ai()),
        ai.eleven_labs_api_key(),
        pairs(&ai.eleven_labs_voices()),
        ai.custom_tts_api_url(),
        ai.custom_tts_api_key(),
        ai.custom_tts_model(),
        ai.custom_tts_preset(),
        pairs(&ai.custom_tts_voices())
    )
}

fn reply_lines(o: &mut dyn FnMut(String), r: &AiToolReply) {
    o(format!("= {}", esc(&r.text)));
    let plan: Vec<String> =
        CoachTools::planned_focus(&r.calls).iter().map(|p| format!("{}/{}/{}/{}", p.session_id, p.corner, p.aspect, p.why.as_deref().unwrap_or(""))).collect();
    o(format!("  rounds={} failed={} unbacked=[{}] plan=[{}]", r.rounds, b(r.failed), r.unbacked.join(","), plan.join(",")));
    for c in &r.calls {
        o(format!("  call {}({}) failed={} -> {}", c.name, esc(&c.arguments), b(c.failed), esc(&c.result)));
    }
}

struct Tour {
    server: Server,
    host: Arc<TourHost>,
    codex: Arc<FakeCodex>,
    store: Arc<LocalTelemetryStore>,
    fixture: Arc<Fixture>,
    db_path: String,
    fake_path: String,
    scratch: PathBuf,
    lines: Vec<String>,
}

impl Tour {
    fn service(&self) -> AiChatService {
        let ai = AiChatService::with(self.host.clone(), self.codex.clone());
        ai.set_gateway(Some(&self.server.url));
        ai
    }

    fn tools(&self, live: bool) -> CoachTools {
        let clock = self.fixture.clock;
        let live: Option<Arc<dyn CoachLive>> = if live { Some(Arc::new(FakeLive { now: clock })) } else { None };
        CoachTools::new(self.store.clone(), live, self.fixture.clone(), self.fixture.clone(), self.host.clone(), Some(Arc::new(move || clock)))
    }

    /// `N` of the generator: "-" is no value, SELF the server.
    fn n(&self, field: &str) -> Option<String> {
        match field {
            "-" => None,
            "SELF" => Some(self.server.url.clone()),
            other => Some(other.to_string()),
        }
    }

    fn out(&mut self, text: String) {
        self.lines.push(text.replace(&self.server.url, "<self>"));
    }

    fn take_side(&mut self) {
        for request in self.server.take() {
            self.out(format!("> {request}"));
        }
        let ms = Regex::new(r"\) [0-9]+ ms,").unwrap();
        let seconds = Regex::new(r", [0-9]+\.[0-9] s, ").unwrap();
        let logged: Vec<String> = std::mem::take(&mut *self.host.log.lock().unwrap());
        for l in logged {
            let masked = seconds.replace_all(&ms.replace_all(&l, ") <ms> ms,"), ", <s> s, ").into_owned();
            self.out(format!("log {masked}"));
        }
        let seen: Vec<(Vec<String>, String)> = std::mem::take(&mut *self.codex.seen.lock().unwrap());
        for (args, stdin) in seen {
            let run = args.iter().position(|a| a == "-C").and_then(|c| Path::new(&args[c + 1]).parent().map(|p| p.to_string_lossy().into_owned())).unwrap_or_default();
            let mask = |s: &str| {
                let mut s = s.to_string();
                if !run.is_empty() {
                    s = s.replace(&run, "<RUN>");
                }
                s.replace(&self.fake_path, "<FAKE>").replace(&self.db_path, "<DB>")
            };
            let text = args.iter().map(|a| format!("[{}]", esc(&mask(a)))).collect::<Vec<_>>().join(" ");
            self.out(format!("codex args={text} stdin={}", esc(&stdin)));
        }
    }
}

/// The script through the port: the lines the generator wrote for the C#.
fn run_tour(testdata: &Path) -> Vec<String> {
    let scratch = std::env::temp_dir().join(format!("pitcrew-ai-tour-{}", std::process::id()));
    std::fs::create_dir_all(&scratch).unwrap();
    // Outside Windows a saved key is sealed with a key file of this user's: the tour's goes in its own folder
    #[cfg(not(windows))]
    std::env::set_var("XDG_DATA_HOME", &scratch);
    let db = scratch.join("telemetry.db");
    std::fs::copy(testdata.join("telemetry.db"), &db).unwrap();
    let fake = scratch.join("fake-codex.exe");
    std::fs::write(&fake, b"not a program").unwrap();
    let db_path = db.to_string_lossy().into_owned();
    let mut tour = Tour {
        server: Server::start(),
        host: Arc::new(TourHost::default()),
        codex: Arc::new(FakeCodex::default()),
        store: Arc::new(LocalTelemetryStore::open_for_reading(&db_path).unwrap()),
        fixture: Arc::new(Fixture::load(&testdata.join("analysis.jsonl"))),
        db_path,
        fake_path: fake.to_string_lossy().into_owned(),
        scratch: scratch.clone(),
        lines: Vec::new(),
    };
    let mut ai = tour.service();
    let mut tools = tour.tools(false);
    let mut guard_sources: Vec<String> = Vec::new();
    let script = std::fs::read_to_string(testdata.join("tour_script.txt")).unwrap();

    // At most 2000 commands: the script has some 700
    for raw in script.lines().take(2000) {
        if raw.is_empty() || raw.starts_with('#') {
            if raw.starts_with("##") {
                tour.out(raw.to_string());
            }
            continue;
        }
        let f: Vec<String> = raw.split('\t').map(unesc).collect();
        tour.out(format!("$ {raw}"));
        let mut made: Vec<String> = Vec::new();
        let mut o = |text: String| made.push(text);
        match f[0].as_str() {
            "new" => ai = tour.service(),
            "configure" => ai.configure(&f[1], tour.n(&f[2]).as_deref(), tour.n(&f[3]).as_deref(), tour.n(&f[4]).as_deref(), tour.n(&f[5]).as_deref()),
            "push" => tour.server.push(f[1].parse().unwrap(), &f[2]),
            "chat" => o(format!("= {}", esc(&ai.chat(&f[1], &f[2], tour.n(&f[3]).as_deref(), tour.n(&f[4]).as_deref())))),
            "image" => {
                let bytes: Vec<u8> = (0..f[3].len() / 2).map(|i| u8::from_str_radix(&f[3][i * 2..i * 2 + 2], 16).unwrap()).collect();
                o(format!("= {}", esc(&ai.chat_with_image(&f[1], &f[2], &bytes, tour.n(&f[4]).as_deref()))));
            }
            "analyze" => o(format!("= {}", esc(&ai.analyze_data(&f[1], &f[2], tour.n(&f[3]).as_deref())))),
            "warmup" => ai.warm_up_ollama(),
            "models" => match ai.fetch_models(tour.n(&f[1]).as_deref(), tour.n(&f[2]).as_deref(), tour.n(&f[3]).as_deref(), None) {
                Ok(models) => o(format!("= {}", models.join(","))),
                Err(e) => o(format!("! {} {}", e.status.map_or(String::new(), |s| s.to_string()), esc(&e.message))),
            },
            "custom" => ai.set_custom_prompt(&f[1], &f[2]),
            "apibase" => ai.set_api_base_url(&tour.n(&f[1]).unwrap()),
            "prompt" => o(format!("= {}", esc(&ai.get_prompt(&f[1], tour.n(&f[2]).as_deref())))),
            "default" => o(format!("= {}", esc(&if f[2] == "NONE" { ai.get_default_prompt(&f[1]) } else { ai.get_default_prompt_in(&f[1], &f[2]) }))),
            "history" => {
                for persona in ["Jack", "Carlo", "Fred"] {
                    for m in ai.history(persona) {
                        o(format!("  {persona} {}: {}", m.role, esc(&m.content)));
                    }
                }
            }
            "usage" => o(format!("= requests={} in={} out={}", ai.usage().requests(), ai.usage().tokens_in(), ai.usage().tokens_out())),
            "state" => o(state_line(&ai)),
            "load" => {
                let path = tour.scratch.join("settings.json");
                std::fs::write(&path, &f[1]).unwrap();
                o(format!("= {}", b(ai.load_settings(&path.to_string_lossy()))));
                o(state_line(&ai));
            }
            "save" => {
                let path = tour.scratch.join("saved.json").to_string_lossy().into_owned();
                let voices: Option<Entries<CoachVoiceConfig>> = (f[1] != "-").then(|| {
                    f[1].split(',')
                        .map(|v| {
                            let v: Vec<&str> = v.split(':').collect();
                            (v[0].to_string(), CoachVoiceConfig { model_file: v[1].to_string(), speed: v[2].parse().unwrap(), pitch: v[3].parse().unwrap() })
                        })
                        .collect()
                });
                ai.save_settings(&path, voices.as_ref()).unwrap();
                let protected = Regex::new("\"(apiKey|elevenLabsApiKey|customTtsApiKey)\":\"[^\"]+\"").unwrap();
                o(format!("= {}", protected.replace_all(&std::fs::read_to_string(&path).unwrap(), "\"$1\":\"<protected>\"")));
                let again = tour.service();
                o(format!("= reload {} key={} eleven={} custom={}", b(again.load_settings(&path)), b(again.has_api_key()), again.eleven_labs_api_key(), again.custom_tts_api_key()));
            }
            "set" => match f[1].as_str() {
                "tts" => ai.set_tts_provider(&f[2]),
                "calm" => ai.set_calm_lines(f[2] == "1"),
                "talk" => ai.set_talk_back_ai(f[2] == "1"),
                "eleven" => {
                    ai.set_eleven_labs_api_key(&f[2]);
                    ai.set_eleven_labs_voices(vec![("Jack".to_string(), "v-jack".to_string()), ("Fred".to_string(), "v-fred".to_string())]);
                }
                "customtts" => {
                    ai.set_custom_tts_api_url(&f[2]);
                    ai.set_custom_tts_api_key("tts-key-made-up");
                    ai.set_custom_tts_model("tts-1");
                    ai.set_custom_tts_preset("openai");
                    ai.set_custom_tts_voices(vec![("Carlo".to_string(), "alloy".to_string())]);
                }
                _ => {}
            },
            "reset" => ai.reset_profile_settings(),
            "live" => tools = tour.tools(f[1] == "1"),
            "session" => tools.set_session_id(f[1].parse().unwrap()),
            "run" => match tools.run(&f[1], &f[2], f[3] == "1") {
                Ok(json) => o(format!("= {}", esc(&json))),
                Err(message) => o(format!("! {message}")),
            },
            "for" => {
                let set = tools.tools_for(&f[1], f[2].parse().unwrap());
                o(format!("= {}", set.tools.iter().map(|t| t.name.as_str()).collect::<Vec<_>>().join(",")));
                match set.launch.as_ref().map(|launch| launch()) {
                    Some(Ok(l)) => o(format!(
                        "  launch db={} session={} persona={} lang={}",
                        if l.db_path == tour.db_path { "<DB>" } else { l.db_path.as_str() },
                        l.session_id,
                        l.persona,
                        l.lang
                    )),
                    Some(Err(message)) => o(format!("  launch ! {message}")),
                    None => {}
                }
            }
            "latest" => o(format!("= {}", tools.latest_session_on(&f[1]).unwrap())),
            "tools" => {
                let set = match f[9].as_str() {
                    "NONE" => ToolSet::none(),
                    "ALL" => ToolSet::of(tools.all().to_vec()),
                    persona => tools.tools_for(persona, f[2].parse().unwrap()),
                };
                let cancelled = AtomicBool::new(f[10] == "1");
                match ai.chat_with_tools(&f[1], &f[3], &set, f[4].parse().unwrap(), tour.n(&f[5]).as_deref(), tour.n(&f[6]).as_deref(), f[7] == "1", Some(&cancelled), f[8] == "1") {
                    Ok(r) => reply_lines(&mut o, &r),
                    Err(ChatFault::Cancelled) => o("! cancelled".to_string()),
                    Err(ChatFault::Thrown(message)) => o(format!("! threw {message}")),
                }
            }
            "codexpath" => ai.set_codex_path(if f[1] == "FAKE" { Some(tour.fake_path.clone()) } else { tour.n(&f[1]) }.as_deref()),
            "mcppath" => ai.set_mcp_server_path(if f[1] == "FAKE" { Some(tour.fake_path.clone()) } else { tour.n(&f[1]) }.as_deref()),
            "codexlimit" => ai.set_codex_time_limit(Duration::from_secs(f[1].parse().unwrap())),
            "codexplay" => tour.codex.queue.lock().unwrap().push_back(f[1..].to_vec()),
            "sources" => guard_sources = f[1..].to_vec(),
            "guard" => {
                let guard = NumberGuard::new(&guard_sources);
                o(format!("= unbacked=[{}] kept={}", guard.unbacked(&f[1]).join("|"), esc(&guard.keep_backed(&f[1]))));
            }
            "inlang" => o(format!("= {}", b(SpokenLineCheck::in_language(&f[1], Some(&f[2]))))),
            "wrong" => {
                let known: Vec<i32> = f[2].split(',').filter(|k| !k.is_empty()).map(|k| k.parse().unwrap()).collect();
                o(format!("= {}", SpokenLineCheck::wrong_corners(&f[1], &known, &f[3]).iter().map(i32::to_string).collect::<Vec<_>>().join(",")));
            }
            "refuse" => {
                let lap = lap_facts();
                o(format!("= {}", SpokenLineCheck::refuse(&f[1], &f[2], &f[3], (f[4] == "LAP").then_some(&lap)).unwrap_or_else(|| "null".to_string())));
            }
            "usageread" => {
                let (i, out) = AiUsage::read(tour.n(&f[1]).as_deref());
                o(format!("= {i} {out}"));
            }
            "parse" => {
                let text = match f[1].as_str() {
                    "openai" => AiModelCatalog::parse_openai(&f[2]).map(|m| m.join(",")),
                    "gemini" => AiModelCatalog::parse_gemini(&f[2]).map(|m| m.join(",")),
                    "openrouter" => AiModelCatalog::parse_openrouter(&f[2]).map(|m| m.join(",")),
                    "ollama" => AiModelCatalog::parse_ollama(&f[2]).map(|m| m.join(",")),
                    _ => AiModelCatalog::parse_anthropic(&f[2]).map(|(ids, more, last)| format!("{} more={} last={}", ids.join(","), b(more), last.as_deref().unwrap_or("null"))),
                };
                o(format!("= {}", text.unwrap_or_else(|e| format!("threw {e}"))));
            }
            "catalog" => {
                for p in ["openai", "anthropic", "gemini", "openrouter", "ollama", "codex", "other"] {
                    o(format!(
                        "  {p}: default={} suggested={} needsKey={} id={}",
                        AiModelCatalog::default_model(p),
                        AiModelCatalog::suggested_models(p).join(","),
                        b(AiModelCatalog::list_needs_api_key(p)),
                        AiModelCatalog::normalize_model_id(p, Some(" Models/x-1 "))
                    ));
                }
            }
            "toml" => o(format!("= {}", esc(&CodexCli::toml(&f[1])))),
            "ownvoice" => o(format!("= {}", esc(&AiChatService::with_own_voice(&f[1])))),
            "langinst" => o(format!("= {}", AiChatService::language_instruction(&f[1]))),
            "replay" => o(format!("= {}", esc(&AiChatService::replay_context(&f[1], &f[2])))),
            "speak" => o(format!("= {}", fixed_f64(CalmMoments::speak_seconds(&f[1]), 3, 1))),
            "native" => native(&f[1], &mut o, &tools),
            _ => o("! unknown command".to_string()),
        }
        for text in made {
            tour.out(text);
        }
        tour.take_side();
        tour.server.clear_script();
    }
    let _ = std::fs::remove_dir_all(&scratch);
    tour.lines
}

#[test]
fn the_tour_is_what_the_csharp_made_of_it() {
    let testdata = Path::new(env!("CARGO_MANIFEST_DIR")).join("src").join("ai").join("testdata");
    let golden = std::fs::read_to_string(testdata.join("golden_tour.txt")).unwrap();
    let made = run_tour(&testdata);
    if let Ok(path) = std::env::var("PITCREW_AI_TOUR_OUT") {
        std::fs::write(path, made.join("\n")).unwrap();
    }
    // The golden tour was made on Windows, where the C#'s own line ends are CR LF and a path has backslashes; on
    // another system both tours are compared without those
    let same_everywhere = |line: &str| -> String {
        if cfg!(windows) {
            line.to_string()
        } else {
            line.replace(r"\\r\\n", r"\\n").replace(r"\r\n", r"\n").replace("<RUN>/", r"<RUN>\\")
        }
    };
    let expected: Vec<String> = golden.lines().map(same_everywhere).collect();
    let made: Vec<String> = made.iter().map(|l| same_everywhere(l)).collect();
    let mut differences = Vec::new();
    for (i, (want, got)) in expected.iter().zip(made.iter()).enumerate() {
        if want != got {
            differences.push(format!("line {}:\n  C#:   {want}\n  Rust: {got}", i + 1));
            if differences.len() == 8 {
                break;
            }
        }
    }
    assert!(differences.is_empty(), "{} lines differ, the first:\n{}", differences.len(), differences.join("\n"));
    assert_eq!(made.len(), expected.len(), "the tours are not of the same length");
}
