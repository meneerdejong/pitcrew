//! Plays a tape of a C# `ParticipantTracker` against the Rust one.
//!
//! A tape (the commentary generator's format, `commentary/testdata/README.md`) holds, between its other lines, what
//! the C# tracker knew after each update and at each event, as changes against the time before: the generator's
//! `Rec.Snap` and its `E` lines. [`TrackerSide`] makes the same lines from the Rust tracker; [`run_tape`] gives the
//! Rust tracker the calls of the frames file at the places they were made and compares the lines as they come.

use std::rc::Rc;

use pitcrew_core::models::TelemetryData;

use super::participant_tracker::{
    BattleEvent, DriverEvent, FastestLapEvent, FinishEvent, IncidentEvent, OvertakeEvent, ParticipantTracker,
    TrackerEvents,
};
use super::testdata_frames::{Call, FrameReader};

pub fn f32_of(hex: &str) -> f32 {
    f32::from_bits(u32::from_str_radix(hex, 16).expect("a float in hex"))
}

pub fn f64_of(hex: &str) -> f64 {
    f64::from_bits(u64::from_str_radix(hex, 16).expect("a double in hex"))
}

pub fn hex(v: f32) -> String {
    format!("{:08x}", v.to_bits())
}

pub fn opt_hex(v: Option<f32>) -> String {
    v.map(hex).unwrap_or_else(|| "-".to_string())
}

pub fn int(s: &str) -> i32 {
    s.parse().expect("a whole number")
}

pub fn flag(s: &str) -> bool {
    s == "1"
}

fn bit(b: bool) -> &'static str {
    if b {
        "1"
    } else {
        "0"
    }
}

/// `float.Equals`.
fn same(a: f32, b: f32) -> bool {
    a == b || a.is_nan() && b.is_nan()
}

#[derive(Default)]
struct Shadow {
    name: String,
    values: Vec<(&'static str, String)>,
    why: String,
    cross: Vec<f32>,
    prev: Vec<f32>,
    segment: i32,
}

/// The Rust tracker with the generator's recorder around it: the lines it makes are the tape's tracker lines.
pub struct TrackerSide {
    pub tracker: Rc<ParticipantTracker>,
    points: usize,
    shadows: Vec<Shadow>,
    flags: String,
    classes: String,
    player: String,
    /// The lines made and not compared yet.
    pub lines: Vec<String>,
    pub events: usize,
}

impl TrackerSide {
    pub fn new(tracker: Rc<ParticipantTracker>) -> TrackerSide {
        TrackerSide {
            tracker,
            points: 0,
            shadows: Vec::new(),
            flags: String::new(),
            classes: String::new(),
            player: String::new(),
            lines: Vec::new(),
            events: 0,
        }
    }

    /// `Rec.StartTracker`.
    pub fn start(&mut self, track_length: f32, is_race: bool) {
        self.tracker.start_session(track_length, is_race);
        self.points = self.tracker.points();
        self.shadows.clear();
        self.flags.clear();
        self.classes.clear();
        self.player.clear();
        self.lines.push(format!("TS\t{}", self.points));
    }

    /// `Rec.TrackerUpdate`: the update, the events to `listener` as they happen, then what the tracker knows.
    pub fn update(&mut self, frame: &TelemetryData, listener: &mut dyn TrackerEvents) {
        let tracker = self.tracker.clone();
        tracker.update(
            frame,
            &mut Heard {
                side: self,
                listener,
            },
        );
        self.snap();
    }

    /// `Rec.Snap`: what the tracker knows now, as far as it changed.
    pub fn snap(&mut self) {
        let tracker = self.tracker.clone();
        if !tracker.field_is_cached() {
            self.lines.push("F".to_string());
        }
        let flags = format!(
            "{}\t{}\t{}",
            bit(tracker.has_field()),
            bit(tracker.multiclass()),
            bit(tracker.grid_known())
        );
        if flags != self.flags {
            self.lines.push(format!("G\t{flags}"));
            self.flags = flags;
        }
        let classes = tracker.classes().join("\t");
        if classes != self.classes {
            self.lines.push(format!("C\t{classes}"));
            self.classes = classes;
        }
        let player = tracker.player_name();
        if player != self.player {
            self.lines.push(format!("P\t{player}"));
            self.player = player;
        }

        let spacing = tracker.spacing();
        let drivers = tracker.drivers_inside();
        if drivers.len() != self.shadows.len() {
            self.lines.push(format!("DC\t{}", drivers.len()));
            self.shadows.resize_with(drivers.len(), Shadow::default);
        }
        for (i, d) in drivers.iter().enumerate() {
            let points = self.points;
            let s = &mut self.shadows[i];
            let v = &d.snapshot;
            if v.name != s.name {
                *s = Shadow {
                    name: v.name.clone(),
                    cross: vec![-1.0; points],
                    prev: vec![-1.0; points],
                    segment: -1,
                    ..Shadow::default()
                };
                self.lines.push(format!("DN\t{i}\t{}", v.name));
            }
            let now: [(&'static str, String); 14] = [
                ("po", v.position.to_string()),
                ("gr", v.grid.to_string()),
                ("la", v.laps_completed.to_string()),
                ("bl", hex(v.best_lap)),
                ("pa", opt_hex(v.pace)),
                ("ip", bit(v.in_pit).to_string()),
                ("st", v.pit_stops.to_string()),
                ("ll", v.laps_led.to_string()),
                ("fi", bit(v.finished).to_string()),
                ("cl", v.class.clone()),
                ("rk", v.class_position.to_string()),
                ("vi", v.vehicle_id.clone()),
                ("ac", bit(d.active).to_string()),
                ("re", bit(d.retired).to_string()),
            ];
            let mut changed = Vec::new();
            for (key, value) in now {
                match s.values.iter_mut().find(|(k, _)| *k == key) {
                    Some((_, old)) if *old == value => {}
                    Some((_, old)) => {
                        changed.push(format!("{key}={value}"));
                        *old = value;
                    }
                    None => {
                        changed.push(format!("{key}={value}"));
                        s.values.push((key, value));
                    }
                }
            }
            if !changed.is_empty() {
                self.lines.push(format!("d\t{i}\t{}", changed.join("\t")));
            }
            let why = d.why.clone().unwrap_or_default();
            if why != s.why {
                self.lines.push(format!("w\t{i}\t{why}"));
                s.why = why;
            }

            for k in 0..d.cross.len().min(s.cross.len()) {
                if same(d.cross[k], s.cross[k]) && same(d.prev_cross[k], s.prev[k]) {
                    continue;
                }
                if same(d.prev_cross[k], s.cross[k]) {
                    self.lines.push(format!("x\t{i}\t{k}\t{}", hex(d.cross[k])));
                } else {
                    self.lines.push(format!(
                        "y\t{i}\t{k}\t{}\t{}",
                        hex(d.cross[k]),
                        hex(d.prev_cross[k])
                    ));
                }
                s.cross[k] = d.cross[k];
                s.prev[k] = d.prev_cross[k];
                s.segment = k as i32;
            }
            let segment = if d.last_dist.is_nan() {
                -1
            } else {
                (d.last_dist / spacing) as i32 % points as i32
            };
            if segment != s.segment {
                self.lines.push(format!("l\t{i}\t{segment}"));
                s.segment = segment;
            }
        }
    }

    fn event(&mut self, line: String) {
        self.snap();
        self.lines.push(line);
        self.events += 1;
    }
}

/// The generator's subscriptions (`Rec.Subscribe`), made before the commentary's: at each event first what the
/// tracker knows at that moment, then the event, then whoever listens after.
struct Heard<'a> {
    side: &'a mut TrackerSide,
    listener: &'a mut dyn TrackerEvents,
}

fn driver_line(kind: &str, e: &DriverEvent) -> String {
    format!(
        "E\t{kind}\t{}\t{}\t{}\t{}",
        e.driver_name,
        e.position,
        bit(e.is_player),
        e.class
    )
}

impl TrackerEvents for Heard<'_> {
    fn on_overtake(&mut self, e: &OvertakeEvent) {
        self.side.event(format!(
            "E\tovertake\t{}\t{}\t{}\t{}\t{}\t{}",
            e.class,
            e.overtaker_name,
            e.passed_name,
            e.new_position,
            hex(e.lap_distance),
            opt_hex(e.pace_delta)
        ));
        self.listener.on_overtake(e);
    }

    fn on_battle(&mut self, e: &BattleEvent) {
        self.side.event(format!(
            "E\tbattle\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}",
            e.driver1_name,
            e.driver2_name,
            e.position,
            e.class,
            hex(e.gap_seconds),
            hex(e.lap_distance),
            e.laps,
            opt_hex(e.pace_delta),
            bit(e.involves_player)
        ));
        self.listener.on_battle(e);
    }

    fn on_fastest_lap(&mut self, e: &FastestLapEvent) {
        self.side.event(format!(
            "E\tfastest\t{}\t{}\t{}\t{}\t{}\t{}",
            e.driver_name,
            hex(e.lap_time),
            hex(e.previous_time),
            e.previous_driver,
            bit(e.is_player),
            e.class
        ));
        self.listener.on_fastest_lap(e);
    }

    fn on_driver_retired(&mut self, e: &DriverEvent) {
        self.side.event(driver_line("retired", e));
        self.listener.on_driver_retired(e);
    }

    fn on_driver_pitting(&mut self, e: &DriverEvent) {
        self.side.event(driver_line("pit", e));
        self.listener.on_driver_pitting(e);
    }

    fn on_driver_left_pits(&mut self, e: &DriverEvent) {
        self.side.event(driver_line("out", e));
        self.listener.on_driver_left_pits(e);
    }

    fn on_incident(&mut self, e: &IncidentEvent) {
        self.side.event(format!(
            "E\tincident\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}",
            e.driver_name,
            e.position,
            e.kind,
            bit(e.is_player),
            e.class,
            e.other_name,
            bit(e.other_is_player),
            e.count,
            hex(e.lap_distance)
        ));
        self.listener.on_incident(e);
    }

    fn on_driver_finished(&mut self, e: &FinishEvent) {
        self.side.event(format!(
            "E\tfinish\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}",
            e.driver_name,
            e.position,
            bit(e.is_player),
            e.grid_position,
            e.laps_led,
            opt_hex(e.gap_to_winner),
            e.class,
            bit(e.class_winner)
        ));
        self.listener.on_driver_finished(e);
    }

    fn on_leader_lap(&mut self, lap: i32) {
        self.side.event(format!("E\tlap\t{lap}"));
        self.listener.on_leader_lap(lap);
    }
}

/// Whoever plays the lines of a tape that are not the tracker's.
pub trait TapeOps {
    fn side(&mut self) -> &mut TrackerSide;
    /// The tracker's `Update` with this frame ([`TrackerSide::update`], with whoever listens to the events).
    fn update(&mut self, frame: &TelemetryData);
    /// A line that is not the tracker's.
    fn play(&mut self, parts: &[&str]);
    /// After each line: compare what came out so far. `line` is the tape's line number (1-based).
    fn check(&mut self, _line: usize, _text: &str) {}
}

fn tracker_line(op: &str) -> bool {
    matches!(
        op,
        "TS" | "F" | "G" | "C" | "P" | "DC" | "DN" | "d" | "w" | "x" | "y" | "l" | "E"
    )
}

/// What a run compared.
pub struct TapeCount {
    pub tracker_lines: usize,
    pub updates: usize,
}

/// Plays `tape` (its first line, the settings, is the caller's) with the calls of the frames file.
pub fn run_tape(name: &str, tape: &str, frames_path: &str, ops: &mut dyn TapeOps) -> TapeCount {
    let lines: Vec<&str> = tape.lines().collect();
    let mut frames = FrameReader::open(frames_path);
    let mut count = TapeCount {
        tracker_lines: 0,
        updates: 0,
    };
    let mut i = 1;
    loop {
        while let Some(position) = frames.next_position() {
            if position != i {
                assert!(
                    position > i,
                    "{name}: a call of the tracker belongs before tape line {} and the tape is at line {}",
                    position + 1,
                    i + 1
                );
                break;
            }
            match frames.next() {
                Call::Start {
                    track_length,
                    is_race,
                } => ops.side().start(track_length, is_race),
                Call::Update => {
                    ops.update(&frames.frame);
                    count.updates += 1;
                }
            }
            let made = std::mem::take(&mut ops.side().lines);
            for (n, line) in made.iter().enumerate() {
                let want = lines.get(i).copied().unwrap_or("<the tape ends here>");
                if line != want {
                    let from = n.saturating_sub(8);
                    panic!(
                        "{name}: the tracker differs at tape line {} (update {})\n  C#:   {want}\n  Rust: {line}\nbefore it, from this call:\n  {}\nafter it, from Rust:\n  {}",
                        i + 1,
                        frames.updates,
                        made[from..n].join("\n  "),
                        made[n + 1..(n + 6).min(made.len())].join("\n  ")
                    );
                }
                i += 1;
                count.tracker_lines += 1;
            }
        }
        let Some(line) = lines.get(i) else { break };
        let parts: Vec<&str> = line.split('\t').collect();
        assert!(
            !tracker_line(parts[0]),
            "{name}: tape line {}: the C# tracker changed and the Rust one did not (update {}): {line}",
            i + 1,
            frames.updates
        );
        ops.play(&parts);
        ops.check(i + 1, line);
        i += 1;
    }
    assert!(
        frames.next_position().is_none(),
        "{name}: calls of the tracker left after the tape"
    );
    count
}
