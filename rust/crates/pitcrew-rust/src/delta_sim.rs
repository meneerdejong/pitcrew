//! Replays recorded sessions through the delta timer and checks it at every finish line: there the delta must be the
//! difference between the lap time and the reference lap's time. The Rust side of the C# `tools/delta-sim`: the same
//! replay, the same lines for the new timer, so the two outputs can be compared.
//!
//! The sessions come from a text export of the local database (`tools/export_sessions.py`), tab-separated:
//!
//! ```text
//! S <id> <track length> <game> <track> <car>
//! L <lap number> <lap time> <valid 0/1> <unix seconds>      the saved lap times, in the order they were saved
//! F <lap> <lap distance> <lap time> <unix seconds>          the frames, in the order they were recorded
//! ```
//!
//! Sessions are replayed in the order of the file, as one run of the app: every session starts over and keeps the
//! personal best of the sessions before it on the same track with the same car.

use pitcrew_core::timing::{DeltaMode, DeltaTimer, LapTrace};
use std::collections::HashMap;
use std::fs::File;
use std::io::{BufRead, BufReader};
use std::sync::Arc;
use std::time::Instant;

struct LapRow {
    number: i32,
    time: f32,
    valid: bool,
    at: f64,
}

struct FrameRow {
    lap: i32,
    distance: f32,
    time: f32,
    at: f64,
}

#[derive(Default)]
struct Session {
    id: i64,
    length: f32,
    game: String,
    track: String,
    car: String,
    laps: Vec<LapRow>,
    frames: Vec<FrameRow>,
}

const MODES: [DeltaMode; 4] = [DeltaMode::SessionBest, DeltaMode::PersonalBest, DeltaMode::LastLap, DeltaMode::Optimal];

fn short(mode: DeltaMode) -> &'static str {
    match mode {
        DeltaMode::SessionBest => "SB",
        DeltaMode::PersonalBest => "PB",
        DeltaMode::LastLap => "LAST",
        DeltaMode::Optimal => "OPT",
        DeltaMode::OtherPlayer => "?",
    }
}

fn index(mode: DeltaMode) -> usize {
    MODES.iter().position(|m| *m == mode).unwrap_or(0)
}

pub fn run(args: &[String]) -> Result<(), String> {
    let per_lap = args.iter().any(|a| a == "--laps");
    let path = args.iter().find(|a| !a.starts_with("--")).ok_or("which export file?")?;
    let sessions = read(path)?;

    let started = Instant::now();
    let mut personal_best: HashMap<String, Arc<LapTrace>> = HashMap::new();
    let mut errors: [Vec<f32>; 4] = Default::default();
    let mut laps = 0usize;
    let mut frames = 0usize;

    for s in &sessions {
        println!(
            "== session {}: {} / {} / {}, {:.0} m, {} frames, {} laps",
            s.id,
            s.game,
            s.track,
            s.car,
            s.length,
            s.frames.len(),
            s.laps.len()
        );
        frames += s.frames.len();

        let key = format!("{}|{}|{}", s.game, s.track, s.car);
        let mut timer = DeltaTimer::new();
        timer.reset(s.length, false);
        timer.personal_best = personal_best.get(&key).cloned();

        let mut prev_lap = s.frames.first().map_or(0, |f| f.lap);
        let mut last_delta: [Option<f32>; 4] = [None; 4];
        let mut last_mode = MODES;

        for f in &s.frames {
            if f.lap != prev_lap {
                // The game counted lap prev_lap: its time and verdict from the saved lap times. A recording can hold
                // restarts (the lap count back to 0), so the saved lap is the one written when the frames show the
                // lap change.
                let near = s
                    .laps
                    .iter()
                    .filter(|l| l.number == prev_lap + 1 && (l.at - f.at).abs() < 5.0)
                    .min_by(|a, b| (a.at - f.at).abs().total_cmp(&(b.at - f.at).abs()));
                match near {
                    Some(lap) if f.lap == prev_lap + 1 => {
                        laps += 1;
                        let mut line = Vec::new();
                        for (i, m) in MODES.iter().enumerate() {
                            let effective = last_mode[i];
                            let (Some(reference), Some(shown)) = (timer.reference(effective), last_delta[i]) else {
                                continue;
                            };
                            let expected = lap.time - reference.lap_time();
                            errors[i].push((shown - expected).abs());
                            let via = if effective != *m { format!(" as {}", short(effective)) } else { String::new() };
                            line.push(format!("{}{via} {} (should be {})", short(*m), signed(shown), signed(expected)));
                        }
                        if per_lap {
                            println!(
                                "  lap {:2} {:8.3}{}: {}",
                                prev_lap + 1,
                                lap.time,
                                if lap.valid { "" } else { " INVALID" },
                                line.join(" | ")
                            );
                        }
                        timer.lap_completed(lap.time, lap.valid, true);
                    }
                    _ => timer.lap_completed(0.0, false, false),
                }
                prev_lap = f.lap;
            }
            timer.frame(f.distance, f.time);
            for (i, m) in MODES.iter().enumerate() {
                last_delta[i] = timer.delta(*m);
                last_mode[i] = timer.effective(*m);
            }
        }

        if let Some(best) = timer.session_best() {
            if personal_best.get(&key).map_or(true, |pb| best.lap_time() < pb.lap_time()) {
                personal_best.insert(key, best.clone());
            }
        }
        let time = |lap: Option<&Arc<LapTrace>>| lap.map_or(String::new(), |l| format!("{:.3}", l.lap_time()));
        println!(
            "   session best {}, optimal {}, personal best {}",
            time(timer.session_best()),
            time(timer.optimal()),
            time(timer.personal_best.as_ref())
        );
    }

    println!();
    println!("{laps} laps. At the finish line, |shown delta - (lap time - reference time)|:");
    for m in MODES {
        let e = &errors[index(m)];
        if e.is_empty() {
            continue;
        }
        let mean = (e.iter().map(|x| *x as f64).sum::<f64>() / e.len() as f64) as f32;
        let max = e.iter().copied().fold(f32::MIN, f32::max);
        println!(
            "  new {:<4} {:3} laps: mean {:.3} s, max {:.3} s, over 0.05 s: {}",
            short(m),
            e.len(),
            mean,
            max,
            e.iter().filter(|x| **x > 0.05).count()
        );
    }
    let seconds = started.elapsed().as_secs_f64();
    eprintln!("replayed {frames} frames in {:.1} ms ({:.0} ns a frame)", seconds * 1e3, seconds * 1e9 / frames.max(1) as f64);
    Ok(())
}

/// A delta the way the C# prints it: sign always shown, three decimals.
fn signed(value: f32) -> String {
    format!("{value:+.3}")
}

fn read(path: &str) -> Result<Vec<Session>, String> {
    let file = File::open(path).map_err(|e| format!("{path}: {e}"))?;
    let mut sessions: Vec<Session> = Vec::new();
    for (n, line) in BufReader::new(file).lines().enumerate() {
        let line = line.map_err(|e| format!("{path}: {e}"))?;
        let line = line.trim_end_matches(['\r', '\n']);
        if line.is_empty() {
            continue;
        }
        let bad = || format!("{path}:{}: cannot read '{line}'", n + 1);
        let field: Vec<&str> = line.split('\t').collect();
        let number = |i: usize| field.get(i).and_then(|v| v.parse::<f64>().ok()).ok_or_else(bad);
        match field[0] {
            "S" => sessions.push(Session {
                id: number(1)? as i64,
                length: number(2)? as f32,
                game: field.get(3).ok_or_else(bad)?.to_string(),
                track: field.get(4).ok_or_else(bad)?.to_string(),
                car: field.get(5).ok_or_else(bad)?.to_string(),
                ..Default::default()
            }),
            "L" => sessions.last_mut().ok_or_else(bad)?.laps.push(LapRow {
                number: number(1)? as i32,
                time: number(2)? as f32,
                valid: number(3)? != 0.0,
                at: number(4)?,
            }),
            "F" => sessions.last_mut().ok_or_else(bad)?.frames.push(FrameRow {
                lap: number(1)? as i32,
                distance: number(2)? as f32,
                time: number(3)? as f32,
                at: number(4)?,
            }),
            _ => return Err(bad()),
        }
    }
    Ok(sessions)
}
