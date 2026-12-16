//! Port of `Coaching/CoachReplay.cs`.

use super::combined_lap::{CombinedLap, GridLap};
use super::corner_diagnosis::by_value;
use super::corner_run::{CornerMeasure, CornerRun, Slot};
use super::session_trace::{CoachSample, SessionTrace, TraceWindow};
use super::track_corner_map::TrackCornerMap;

/// Putting a recorded session (rows from the local database) through the session trace again: to know the best pass
/// per corner from earlier sessions, and to build a corner map for a track we already know.
pub struct CoachReplay;

impl CoachReplay {
    pub fn replay<'a>(samples: impl IntoIterator<Item = &'a CoachSample>, track_length: f32) -> SessionTrace {
        let mut trace = SessionTrace::new(track_length);
        for s in samples {
            trace.add(s);
        }
        trace
    }

    /// The fastest lap without pits or the invalid flag, as a window from line to line.
    pub fn fastest_clean_lap(trace: &SessionTrace) -> Option<(TraceWindow, f32)> {
        let l = trace.track_length();
        let mut best: Option<(TraceWindow, f32)> = None;
        for lap in 0..=trace.lap_index() {
            let Some(w) = trace.try_get_window(lap as f32 * l, (lap + 1) as f32 * l) else {
                continue;
            };
            if !TrackCornerMap::is_clean_reference_lap(&w, w.count()) {
                continue;
            }
            let t = w.time[w.count() - 1] - w.time[0];
            if t < 10.0 {
                continue;
            }
            if best.as_ref().map_or(true, |b| t < b.1) {
                best = Some((w, t));
            }
        }
        best
    }

    /// All passes of all corners in the trace. Laps with a piece of pit lane in them (out-lap, in-lap) do not count.
    pub fn measure_all(trace: &SessionTrace, map: &TrackCornerMap, source: &str) -> Vec<CornerRun> {
        let mut runs = Vec::new();
        let l = trace.track_length();
        for lap in 0..=trace.lap_index() {
            // A lap with pit lane in it (out- or in-lap) does not count.
            let pit_lap = trace.any_flag(lap as f32 * l, (lap + 1) as f32 * l, SessionTrace::FLAG_IN_PIT);

            for turn in &map.turns {
                let Some(run) = CornerMeasure::measure(trace, map, turn, lap, source) else {
                    continue;
                };
                runs.push(if pit_lap { invalidate(&run) } else { run });
            }
        }
        runs
    }

    /// Every lap of the trace that is whole, on the ten-metre grid: the laps of an earlier session for the driver's
    /// own best corners as one lap ([`CombinedLap`]). At most [`CombinedLap::MAX_LAPS`], the quickest.
    pub fn grid_laps(trace: &SessionTrace, source: &str) -> Vec<GridLap> {
        let mut laps: Vec<GridLap> = (0..=trace.lap_index()).filter_map(|lap| GridLap::from_trace(trace, lap, source)).collect();
        laps.sort_by(|a, b| by_value(&a.time, &b.time));
        laps.truncate(CombinedLap::MAX_LAPS);
        laps
    }

    /// Keep only the fastest few passes per corner (with trace); the rest can go. More than one, for the coach only
    /// trusts a best once it has been reached again.
    pub fn top_per_turn(runs: impl IntoIterator<Item = CornerRun>, count: usize) -> Vec<CornerRun> {
        // Per corner, in the order the corners first appear
        let mut groups: Vec<(i32, Vec<CornerRun>)> = Vec::new();
        for r in runs.into_iter().filter(|r| r.valid()) {
            match groups.iter_mut().find(|g| g.0 == r.turn_number) {
                Some(g) => g.1.push(r),
                None => groups.push((r.turn_number, vec![r])),
            }
        }
        let mut top = Vec::new();
        for (_, mut group) in groups {
            group.sort_by(|a, b| by_value(&a.tech_time(), &b.tech_time()));
            group.truncate(count);
            top.append(&mut group);
        }
        top
    }
}

/// The run as one that does not count because of the pits: what the C# copies over, the rest as a new run has it.
fn invalidate(r: &CornerRun) -> CornerRun {
    CornerRun {
        turn_number: r.turn_number,
        lap: r.lap,
        source: r.source.clone(),
        valid: Slot::new(false),
        invalid_reason: Slot::new(Some("pit".to_string())),
        segment_time: r.segment_time,
        corner_time: r.corner_time,
        straight_length: r.straight_length,
        exit_time: r.exit_time,
        brake_point: r.brake_point,
        peak_brake: r.peak_brake,
        brake_release: r.brake_release,
        lift_point: r.lift_point,
        min_throttle: r.min_throttle,
        turn_in: r.turn_in,
        apex_point: r.apex_point,
        min_speed: r.min_speed,
        throttle_on: r.throttle_on,
        full_throttle: r.full_throttle,
        throttle_lifted: r.throttle_lifted,
        entry_speed: r.entry_speed,
        exit_speed: r.exit_speed,
        apex_gear: r.apex_gear,
        window: Slot::new(None),
        ..CornerRun::default()
    }
}

#[cfg(test)]
pub(crate) mod testing {
    //! The made-up lap of the C# `tools/limit-test`: 3 km with a slow, a medium and a fast corner.
    use super::*;
    use crate::coaching::track_corner_map::TrackTurn;

    pub fn map() -> TrackCornerMap {
        let turn = |number, segment_start: f32, start: f32, apex: f32, end: f32, left, angle_deg| TrackTurn {
            number,
            segment_start,
            start,
            apex,
            end,
            left,
            angle_deg,
            braked: true,
            ..Default::default()
        };
        TrackCornerMap {
            track_length: 3000.0,
            turns: vec![
                turn(1, 300.0, 400.0, 440.0, 480.0, true, 90.0),
                turn(2, 1200.0, 1280.0, 1320.0, 1360.0, false, 80.0),
                turn(3, 2100.0, 2160.0, 2200.0, 2240.0, true, 60.0),
            ],
            ..Default::default()
        }
    }

    /// One lap as samples every metre: full throttle at 60 m/s, braking into each corner, the cornering force held
    /// around the apex. careful: the medium corner braked 50 m early and taken 4 m/s slower (a lap that loses time
    /// there, so Jack has work).
    pub fn lap(slow: f32, medium: f32, fast: f32, decel_scale: f32, careful: bool) -> Vec<CoachSample> {
        // (brake, apex, end, v, lat)
        let corners: [(f32, f32, f32, f32, f32); 3] = [
            (300.0, 440.0, 480.0, 20.0, slow),
            if careful { (1150.0, 1320.0, 1360.0, 32.0, medium * 0.85) } else { (1200.0, 1320.0, 1360.0, 36.0, medium) },
            (2100.0, 2200.0, 2240.0, 52.0, fast),
        ];
        let mut samples = Vec::with_capacity(3000);
        let mut time = 0.0f32;
        for step in 0..3000 {
            let d = step as f32;
            let (mut speed, mut lat, mut lon, mut brake, mut throttle, mut steer) = (60.0f32, 0.0f32, 0.0f32, 0.0f32, 1.0f32, 0.0f32);
            for &(c_brake, c_apex, c_end, c_v, c_lat) in &corners {
                let turn_in = c_apex - 50.0;
                if d >= c_brake && d < c_apex {
                    let share = (d - c_brake) / (c_apex - c_brake);
                    speed = (60.0 * 60.0 + (c_v * c_v - 60.0 * 60.0) * share).sqrt();
                    let decel = (60.0 * 60.0 - c_v * c_v) / (2.0 * (c_apex - c_brake));
                    let turning = d >= turn_in;
                    lon = if turning { decel * (c_apex - d) / 50.0 } else { decel * decel_scale };
                    brake = if turning { 0.06f32.max(0.9 * (c_apex - d) / 50.0) } else { 0.9 };
                    throttle = 0.0;
                    lat = if turning { c_lat * 1.0f32.min((d - turn_in) / 20.0) } else { 0.0 };
                } else if d >= c_apex && d < c_end + 60.0 {
                    let share = (d - c_apex) / (c_end + 60.0 - c_apex);
                    speed = c_v + (60.0 - c_v) * share * 0.5;
                    lat = if d < c_end { c_lat * (1.0 - 0.6 * (d - c_apex) / (c_end - c_apex)) } else { 0.0 };
                    lon = -5.0;
                    throttle = if d < c_apex + 6.0 { 0.3 } else { 1.0 };
                } else if d >= c_end + 60.0 && d < c_end + 260.0 {
                    speed = 60.0f32.min(c_v + (60.0 - c_v) * 0.5 + (d - c_end - 60.0) * 0.1);
                }
                if lat > 0.0 {
                    steer = (if c_v < 30.0 { 0.4 } else { 0.2 }) * lat / c_lat * (if c_brake == 1200.0 { -1.0 } else { 1.0 });
                }
            }
            let gear = if speed < 30.0 {
                2
            } else if speed < 45.0 {
                3
            } else {
                4
            };
            samples.push(CoachSample {
                lat_accel: lat,
                lon_accel: lon,
                ..CoachSample::new(d, time, speed, throttle, brake, steer, gear, 0.0, 0.0, false, false)
            });
            time += 1.0 / speed;
        }
        samples
    }
}

#[cfg(test)]
mod tests {
    use super::testing::{lap, map};
    use super::*;

    fn session(laps: usize, pit_lap: Option<usize>) -> Vec<CoachSample> {
        let mut all = Vec::new();
        for n in 0..laps {
            let careful = n % 2 == 1;
            for mut s in lap(16.9, 17.3, 16.0, 1.0, careful) {
                if pit_lap == Some(n) && s.lap_distance < 100.0 {
                    s.in_pit = true;
                }
                // a line to drive: a circle, so the lap is a round
                let angle = s.lap_distance / 3000.0 * std::f32::consts::TAU;
                s.x = 477.0 * angle.cos();
                s.z = 477.0 * angle.sin();
                all.push(s);
            }
        }
        all
    }

    #[test]
    fn a_recorded_session_gives_its_passes_and_its_laps() {
        let samples = session(5, Some(0));
        let trace = CoachReplay::replay(&samples, 3000.0);
        assert_eq!(trace.lap_index(), 4);
        let map = map();

        let runs = CoachReplay::measure_all(&trace, &map, "history:7");
        // The first corner of the first lap has no approach in the trace, the last lap's last stretch no end
        assert!(runs.len() >= 12, "{}", runs.len());
        assert!(runs.iter().all(|r| r.source == "history:7"));
        let pit: Vec<&CornerRun> = runs.iter().filter(|r| r.lap == 0).collect();
        assert!(!pit.is_empty() && pit.iter().all(|r| !r.valid() && r.reason_is("pit") && r.window().is_none()));
        assert!(pit.iter().all(|r| r.peak_lat.is_nan() && r.entry_time == 0.0), "only the C#'s own fields are copied");
        assert!(runs.iter().filter(|r| r.lap == 2).all(|r| r.valid() && r.window().is_some()));

        let top = CoachReplay::top_per_turn(runs, 2);
        assert_eq!(top.iter().map(|r| r.turn_number).collect::<Vec<_>>(), [1, 1, 2, 2, 3, 3]);
        assert!(top.iter().all(|r| r.valid()));
        assert!(top[2].tech_time() <= top[3].tech_time());
        // The medium corner is quicker on the laps that are not driven carefully (the even ones)
        assert_eq!(top[2].lap % 2, 0);

        let grid = CoachReplay::grid_laps(&trace, "history:7");
        assert_eq!(grid.len(), 4, "the last lap is not whole in the trace");
        assert!(grid.windows(2).all(|w| w[0].time <= w[1].time), "the quickest first");
        assert!(!grid.iter().find(|g| g.lap == 0).unwrap().valid, "a lap through the pits is no valid lap");
        assert!(grid.iter().all(|g| g.source == "history:7"));
    }

    #[test]
    fn the_fastest_clean_lap_is_a_window_from_line_to_line() {
        let samples = session(4, Some(0));
        let trace = CoachReplay::replay(&samples, 3000.0);
        let (w, time) = CoachReplay::fastest_clean_lap(&trace).expect("laps 1 and 2 are whole and clean");
        assert_eq!(w.start_u, 6000.0, "lap 2: the lap that is not careful");
        assert_eq!(w.count(), 1501);
        assert!((time - (w.time[1500] - w.time[0])).abs() < 1e-4 && time > 50.0 && time < 70.0, "{time}");
        assert!(CoachReplay::fastest_clean_lap(&SessionTrace::new(3000.0)).is_none());
    }
}
