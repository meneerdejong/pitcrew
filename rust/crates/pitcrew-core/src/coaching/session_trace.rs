//! Port of `Coaching/SessionTrace.cs`.

use super::shared::{trace_flags, TraceView, TRACE_STEP};

/// One moment of measurement as the corner coach needs it. From the live telemetry or from a row of the local
/// database - the same fields, so a recorded session goes through the coach exactly as a live one does.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct CoachSample {
    pub lap_distance: f32,
    pub lap_time: f32,
    /// m/s.
    pub speed: f32,
    /// 0..1.
    pub throttle: f32,
    /// 0..1.
    pub brake: f32,
    /// -1..1.
    pub steering: f32,
    pub gear: i32,
    pub x: f32,
    pub z: f32,
    pub lap_invalidated: bool,
    pub in_pit: bool,
    /// Another car within about a second: its line and pace, not yours.
    pub traffic: bool,
    /// Two wheels on grass or gravel (TrackSurface).
    pub off_track: bool,
    /// All four wheels beyond the edge of the track.
    pub wide: bool,
    /// A yellow flag: the driver has to slow down.
    pub yellow: bool,
    /// A car close in front: no countdown to a brake point you cannot use.
    pub traffic_ahead: bool,
    /// m/s², across the car (the sign does not matter here); NaN: not given.
    pub lat_accel: f32,
    /// m/s², along the car, positive braking (AMS2's local z); NaN: not given.
    pub lon_accel: f32,
    /// m/s², up through the car's roof, without gravity (0 on a flat straight in every game that gives it; measured
    /// on the archive, 10 November 2026): positive in a compression and on a banking, where the tyres carry more than
    /// the car's weight and hold more; negative over a crest. NaN: not given.
    pub vert_accel: f32,
}

impl Default for CoachSample {
    fn default() -> Self {
        Self {
            lap_distance: 0.0,
            lap_time: 0.0,
            speed: 0.0,
            throttle: 0.0,
            brake: 0.0,
            steering: 0.0,
            gear: 0,
            x: 0.0,
            z: 0.0,
            lap_invalidated: false,
            in_pit: false,
            traffic: false,
            off_track: false,
            wide: false,
            yellow: false,
            traffic_ahead: false,
            lat_accel: f32::NAN,
            lon_accel: f32::NAN,
            vert_accel: f32::NAN,
        }
    }
}

impl CoachSample {
    /// The fields without a default in the C# record, in its order; the rest as the C# defaults them.
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        lap_distance: f32,
        lap_time: f32,
        speed: f32,
        throttle: f32,
        brake: f32,
        steering: f32,
        gear: i32,
        x: f32,
        z: f32,
        lap_invalidated: bool,
        in_pit: bool,
    ) -> Self {
        Self {
            lap_distance,
            lap_time,
            speed,
            throttle,
            brake,
            steering,
            gear,
            x,
            z,
            lap_invalidated,
            in_pit,
            ..Self::default()
        }
    }
}

#[derive(Debug, Clone, Copy)]
struct Point {
    time: f32,
    speed: f32,
    throttle: f32,
    brake: f32,
    steering: f32,
    gear: i32,
    x: f32,
    z: f32,
    flags: u8,
    lat_accel: f32,
    lon_accel: f32,
    vert_accel: f32,
}

impl Point {
    /// `default(Point)`: everything zero (the trace's "last point" before one is recorded).
    const ZERO: Point = Point {
        time: 0.0,
        speed: 0.0,
        throttle: 0.0,
        brake: 0.0,
        steering: 0.0,
        gear: 0,
        x: 0.0,
        z: 0.0,
        flags: 0,
        lat_accel: 0.0,
        lon_accel: 0.0,
        vert_accel: 0.0,
    };

    fn lerp(a: &Point, b: &Point, f: f32) -> Point {
        Point {
            time: a.time + (b.time - a.time) * f,
            speed: a.speed + (b.speed - a.speed) * f,
            throttle: a.throttle + (b.throttle - a.throttle) * f,
            brake: a.brake + (b.brake - a.brake) * f,
            steering: a.steering + (b.steering - a.steering) * f,
            gear: if f < 0.5 { a.gear } else { b.gear },
            x: a.x + (b.x - a.x) * f,
            z: a.z + (b.z - a.z) * f,
            flags: if f < 0.5 { a.flags } else { b.flags },
            lat_accel: a.lat_accel + (b.lat_accel - a.lat_accel) * f,
            lon_accel: a.lon_accel + (b.lon_accel - a.lon_accel) * f,
            vert_accel: a.vert_accel + (b.vert_accel - a.vert_accel) * f,
        }
    }
}

#[derive(Debug, Clone)]
struct Block {
    start_k: i32,
    points: Vec<Point>,
}

impl Block {
    fn count(&self) -> i32 {
        self.points.len() as i32
    }

    fn flags_at(&self, k: i32) -> u8 {
        self.points[(k - self.start_k) as usize].flags
    }

    fn slice(&self, k0: i32, k1: i32) -> TraceWindow {
        let n = (k1 - k0 + 1) as usize;
        let mut w = TraceWindow::new(k0 as f32 * SessionTrace::STEP, n);
        for i in 0..n {
            let p = &self.points[(k0 - self.start_k) as usize + i];
            w.time[i] = p.time;
            w.speed[i] = p.speed;
            w.throttle[i] = p.throttle;
            w.brake[i] = p.brake;
            w.steering[i] = p.steering;
            w.gear[i] = p.gear;
            w.x[i] = p.x;
            w.z[i] = p.z;
            w.flags[i] = p.flags;
            w.lat_accel[i] = p.lat_accel;
            w.lon_accel[i] = p.lon_accel;
            w.vert_accel[i] = p.vert_accel;
        }
        w
    }
}

/// The whole session as one continuous trace over the distance, not per lap.
///
/// Why continuous: a corner does not keep to the start/finish line. The brake point for turn 1 often lies before the
/// line, so in the lap before. Here the distance counts on ("unrolled" distance u = lap × track length + distance in
/// the lap), so every corner is one piece of trace with the right time to it.
///
/// The trace lies on a fixed grid of [`Self::STEP`] metres: then two passes of the same corner can be compared point
/// for point, whatever the rate at which the game gave the telemetry.
///
/// The time comes from the game's lap time, not from the pc's clock: a pause in the game then does not count. Where
/// the lap time jumps to zero at the line, the bit is bridged with distance divided by speed.
///
/// A jump in the distance (back to the pits, a teleport) or a gap of seconds in the data breaks the trace in blocks.
/// A corner only counts when it lies wholly inside one block.
#[derive(Debug, Clone)]
pub struct SessionTrace {
    track_length: f32,
    blocks: Vec<Block>,
    has_previous: bool,
    prev_distance: f32,
    prev_lap_time: f32,
    lap_index: i32,
    session_time: f32,

    // The last point recorded: the grid is filled in between this point and the next.
    has_recorded: bool,
    last_u: f32,
    last: Point,
}

impl SessionTrace {
    pub const STEP: f32 = TRACE_STEP;

    /// Further than this per moment of measurement no car can go; it is a jump.
    const MAX_JUMP_METERS: f32 = 80.0;

    /// Longer than this without data and the trace can no longer be trusted.
    const MAX_GAP_SECONDS: f32 = 5.0;

    pub const FLAG_INVALIDATED: u8 = trace_flags::INVALIDATED;
    pub const FLAG_IN_PIT: u8 = trace_flags::IN_PIT;
    pub const FLAG_TRAFFIC: u8 = trace_flags::TRAFFIC;
    pub const FLAG_OFF_TRACK: u8 = trace_flags::OFF_TRACK;
    pub const FLAG_WIDE: u8 = trace_flags::WIDE;
    pub const FLAG_YELLOW: u8 = trace_flags::YELLOW;
    /// A car close in front (`CoachSample::traffic_ahead`): its tow or its braking may have made the run.
    pub const FLAG_TOW: u8 = trace_flags::TOW;

    pub fn new(track_length: f32) -> Self {
        Self {
            track_length,
            blocks: Vec::new(),
            has_previous: false,
            prev_distance: 0.0,
            prev_lap_time: 0.0,
            lap_index: 0,
            session_time: 0.0,
            has_recorded: false,
            last_u: 0.0,
            last: Point::ZERO,
        }
    }

    pub fn track_length(&self) -> f32 {
        self.track_length
    }

    /// Unrolled distance of the last point recorded, or NaN.
    pub fn latest_u(&self) -> f32 {
        if self.has_recorded {
            self.last_u
        } else {
            f32::NAN
        }
    }

    /// Session time (s) of the last moment of measurement.
    pub fn latest_time(&self) -> f32 {
        self.session_time
    }

    /// Which lap the trace is on now (0 = the first one we saw).
    pub fn lap_index(&self) -> i32 {
        self.lap_index
    }

    pub fn add(&mut self, s: &CoachSample) {
        if self.track_length < 100.0 {
            return;
        }
        // A negative lap time is no time: RaceRoom gives -1 for the rest of a lap once it is invalid (track limits).
        // Those samples are still the driving, so they stay in the trace with the time bridged as below; dropping
        // them broke the trace at every invalid lap, and no lap was whole for the corner map (Imola, 28 October: 7 of
        // 11 laps invalid).
        if s.lap_distance < -10.0 || s.lap_distance > self.track_length + 10.0 {
            return;
        }
        // `Math.Clamp`: a NaN stays a NaN
        let distance = if s.lap_distance < 0.0 {
            0.0
        } else if s.lap_distance > self.track_length {
            self.track_length
        } else {
            s.lap_distance
        };

        if !self.has_previous {
            self.has_previous = true;
            self.prev_distance = distance;
            self.prev_lap_time = s.lap_time;
            self.record(distance, s, true);
            return;
        }

        // Lap counter: the distance jumps from nearly-round to nearly-zero.
        let mut delta = distance - self.prev_distance;
        if delta < -self.track_length / 2.0 {
            self.lap_index += 1;
            delta += self.track_length;
        } else if delta > self.track_length / 2.0 {
            self.lap_index -= 1;
            delta -= self.track_length;
        }

        // Time: simply the difference in lap time, except where that jumped to zero or is not known.
        let mut dt = s.lap_time - self.prev_lap_time;
        if dt < -1.0 || s.lap_time < 0.0 || self.prev_lap_time < 0.0 {
            let speed = 1.0f32.max((s.speed + self.last.speed) / 2.0);
            dt = 0.0f32.max(delta) / speed;
        }

        let jump = delta.abs() > Self::MAX_JUMP_METERS || dt > Self::MAX_GAP_SECONDS;

        // After a jump (a teleport to the pits and out again) the unrolled distance may not go back in time: then an
        // old block would be taken for a new piece of track. Count a lap more until we are past it.
        if jump && self.has_recorded {
            // (bounded: every step adds a track length of at least 100 m)
            let mut guard = 0;
            while self.lap_index as f32 * self.track_length + distance <= self.last_u + 1.0 && guard < 1_000_000 {
                self.lap_index += 1;
                guard += 1;
            }
        }

        self.prev_distance = distance;
        self.prev_lap_time = s.lap_time;

        if dt > 0.0 && !jump {
            self.session_time += dt;
        }

        self.record(distance, s, jump);
    }

    fn record(&mut self, distance: f32, s: &CoachSample, new_block: bool) {
        let u = self.lap_index as f32 * self.track_length + distance;
        let flag = |on: bool, bit: u8| if on { bit } else { 0 };
        let p = Point {
            time: self.session_time,
            speed: s.speed,
            throttle: s.throttle,
            brake: s.brake,
            steering: s.steering,
            gear: s.gear,
            x: s.x,
            z: s.z,
            flags: flag(s.lap_invalidated, Self::FLAG_INVALIDATED)
                | flag(s.in_pit, Self::FLAG_IN_PIT)
                | flag(s.traffic, Self::FLAG_TRAFFIC)
                | flag(s.off_track, Self::FLAG_OFF_TRACK)
                | flag(s.wide, Self::FLAG_WIDE)
                | flag(s.yellow, Self::FLAG_YELLOW)
                | flag(s.traffic_ahead, Self::FLAG_TOW),
            lat_accel: s.lat_accel,
            lon_accel: s.lon_accel,
            vert_accel: s.vert_accel,
        };

        if new_block || !self.has_recorded || self.blocks.is_empty() {
            let mut block = Block { start_k: (u / Self::STEP).ceil() as i32, points: Vec::new() };
            if block.start_k as f32 * Self::STEP - u < 0.001 {
                block.points.push(p);
            }
            self.blocks.push(block);
            self.has_recorded = true;
            self.last_u = u;
            self.last = p;
            return;
        }

        // Standing still or backwards (a spin): do not record until we are further again.
        if u <= self.last_u + 0.05 {
            return;
        }

        let (last_u, last) = (self.last_u, self.last);
        let current = self.blocks.last_mut().expect("a block was just checked to exist");
        let k_from = current.start_k + current.count();
        let k_to = (u / Self::STEP).floor() as i32;
        for k in k_from..=k_to {
            let gu = k as f32 * Self::STEP;
            let f = (gu - last_u) / (u - last_u);
            current.points.push(Point::lerp(&last, &p, f.clamp(0.0, 1.0)));
        }

        self.last_u = u;
        self.last = p;
    }

    /// The piece of trace from u0 to u1, when it lies wholly in one block.
    pub fn try_get_window(&self, u0: f32, u1: f32) -> Option<TraceWindow> {
        if u1 <= u0 || u0.is_nan() || u1.is_nan() {
            return None;
        }
        let k0 = (u0 / Self::STEP).floor() as i32;
        let k1 = (u1 / Self::STEP).ceil() as i32;
        self.blocks.iter().find(|b| k0 >= b.start_k && k1 < b.start_k + b.count()).map(|b| b.slice(k0, k1))
    }

    /// Does the flag occur anywhere between u0 and u1, in whichever block? Also where the trace is interrupted (back
    /// to the pits and out again).
    pub fn any_flag(&self, u0: f32, u1: f32, flag: u8) -> bool {
        let k0 = (u0 / Self::STEP).floor() as i32;
        let k1 = (u1 / Self::STEP).ceil() as i32;
        for b in &self.blocks {
            let from = k0.max(b.start_k);
            let to = k1.min(b.start_k + b.count() - 1);
            for k in from..=to {
                if b.flags_at(k) & flag != 0 {
                    return true;
                }
            }
        }
        false
    }

    /// Throw old pieces away; runs we want to keep have their own copy.
    pub fn trim_before(&mut self, u: f32) {
        let k = (u / Self::STEP).floor() as i32;
        if self.blocks.is_empty() {
            return;
        }
        let current = self.blocks.len() - 1;
        let mut index = 0;
        self.blocks.retain(|b| {
            let keep = index == current || b.start_k + b.count() > k;
            index += 1;
            keep
        });
    }
}

/// A piece of trace on the fixed grid, from unrolled distance [`start_u`](Self::start_u). A copy of its own: it stays
/// valid when the session trace is shortened later.
#[derive(Debug, Clone, PartialEq)]
pub struct TraceWindow {
    pub start_u: f32,
    pub time: Vec<f32>,
    pub speed: Vec<f32>,
    pub throttle: Vec<f32>,
    pub brake: Vec<f32>,
    pub steering: Vec<f32>,
    pub gear: Vec<i32>,
    pub x: Vec<f32>,
    pub z: Vec<f32>,
    pub flags: Vec<u8>,
    /// m/s² across the car (either sign) and along it (positive braking); NaN where the game gave none.
    pub lat_accel: Vec<f32>,
    pub lon_accel: Vec<f32>,
    /// m/s² up through the car without gravity (`CoachSample::vert_accel`); NaN where the game gave none.
    pub vert_accel: Vec<f32>,
}

impl TraceWindow {
    pub fn new(start_u: f32, count: usize) -> Self {
        Self {
            start_u,
            time: vec![0.0; count],
            speed: vec![0.0; count],
            throttle: vec![0.0; count],
            brake: vec![0.0; count],
            steering: vec![0.0; count],
            gear: vec![0; count],
            x: vec![0.0; count],
            z: vec![0.0; count],
            flags: vec![0; count],
            lat_accel: vec![f32::NAN; count],
            lon_accel: vec![f32::NAN; count],
            vert_accel: vec![f32::NAN; count],
        }
    }

    pub fn count(&self) -> usize {
        self.speed.len()
    }

    pub fn end_u(&self) -> f32 {
        self.start_u + (self.count() as f32 - 1.0) * SessionTrace::STEP
    }

    pub fn u_at(&self, i: usize) -> f32 {
        TraceView::u_at(self, i)
    }

    /// The grid index at distance u, kept inside the window.
    pub fn index_at(&self, u: f32) -> usize {
        TraceView::index_at(self, u)
    }

    pub fn contains(&self, u: f32) -> bool {
        u >= self.start_u - 0.01 && u <= self.end_u() + 0.01
    }

    /// The time at distance u, straight between the grid points.
    pub fn time_at(&self, u: f32) -> f32 {
        TraceView::time_at(self, u)
    }

    pub fn has_positions(&self) -> bool {
        TraceView::has_positions(self)
    }
}

impl TraceView for TraceWindow {
    fn start_u(&self) -> f32 {
        self.start_u
    }
    fn time(&self) -> &[f32] {
        &self.time
    }
    fn speed(&self) -> &[f32] {
        &self.speed
    }
    fn throttle(&self) -> &[f32] {
        &self.throttle
    }
    fn brake(&self) -> &[f32] {
        &self.brake
    }
    fn x(&self) -> &[f32] {
        &self.x
    }
    fn z(&self) -> &[f32] {
        &self.z
    }
    fn flags(&self) -> &[u8] {
        &self.flags
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A sample every `step` metres at a steady 50 m/s, the lap time running with the distance.
    fn drive(trace: &mut SessionTrace, from: f32, to: f32, step: f32, length: f32) {
        let mut d = from;
        let mut guard = 0;
        while d < to && guard < 100_000 {
            let lap_distance = d.rem_euclid(length);
            trace.add(&CoachSample::new(lap_distance, lap_distance / 50.0, 50.0, 1.0, 0.0, 0.0, 4, d, 0.0, false, false));
            d += step;
            guard += 1;
        }
    }

    #[test]
    fn the_trace_lies_on_a_two_metre_grid_and_counts_the_laps_on() {
        let mut trace = SessionTrace::new(1000.0);
        assert!(trace.latest_u().is_nan());
        drive(&mut trace, 0.0, 2500.0, 3.0, 1000.0);
        assert_eq!(trace.lap_index(), 2);
        assert_eq!(trace.latest_u(), 2499.0);
        // The time is the lap time, bridged over the line: 2499 m at 50 m/s
        assert!((trace.latest_time() - 2499.0 / 50.0).abs() < 0.05, "{}", trace.latest_time());

        let w = trace.try_get_window(900.0, 1100.0).expect("the stretch over the line is one piece");
        assert_eq!((w.start_u, w.count()), (900.0, 101));
        assert_eq!(w.end_u(), 1100.0);
        assert_eq!(w.u_at(50), 1000.0);
        assert!((w.time_at(1000.0) - 20.0).abs() < 0.05);
        assert!((w.speed[30] - 50.0).abs() < 1e-4);
        assert_eq!(w.gear[30], 4);
        assert!(w.has_positions());
        // Between the samples the grid is straight between them: x is the unrolled distance here
        assert!((w.x[1] - 902.0).abs() < 0.01, "{}", w.x[1]);
        assert!(w.lat_accel[0].is_nan());
        assert!(w.contains(1100.0) && !w.contains(1100.1));

        // Not there (yet), or the wrong way round
        assert!(trace.try_get_window(2400.0, 2600.0).is_none());
        assert!(trace.try_get_window(500.0, 500.0).is_none());
    }

    #[test]
    fn a_short_track_or_a_distance_off_the_lap_is_not_recorded() {
        let mut short = SessionTrace::new(90.0);
        short.add(&CoachSample::new(10.0, 1.0, 30.0, 1.0, 0.0, 0.0, 3, 0.0, 0.0, false, false));
        assert!(short.latest_u().is_nan());

        let mut trace = SessionTrace::new(1000.0);
        trace.add(&CoachSample::new(-20.0, 1.0, 30.0, 1.0, 0.0, 0.0, 3, 0.0, 0.0, false, false));
        trace.add(&CoachSample::new(1020.0, 1.0, 30.0, 1.0, 0.0, 0.0, 3, 0.0, 0.0, false, false));
        assert!(trace.latest_u().is_nan());
        trace.add(&CoachSample::new(1005.0, 1.0, 30.0, 1.0, 0.0, 0.0, 3, 0.0, 0.0, false, false));
        assert_eq!(trace.latest_u(), 1000.0);
    }

    #[test]
    fn a_jump_breaks_the_trace_and_never_goes_back_in_distance() {
        let mut trace = SessionTrace::new(1000.0);
        drive(&mut trace, 0.0, 600.0, 2.0, 1000.0);
        let before = trace.latest_time();
        // Back to the pits: 400 m back in one sample
        trace.add(&CoachSample::new(200.0, 80.0, 0.0, 0.0, 0.0, 0.0, 0, 0.0, 0.0, false, true));
        assert_eq!(trace.lap_index(), 1, "a lap is counted on so the distance does not go back");
        assert_eq!(trace.latest_u(), 1200.0);
        assert_eq!(trace.latest_time(), before, "the jump takes no time");
        assert!(trace.try_get_window(500.0, 1250.0).is_none(), "no window across the break");
        assert!(trace.try_get_window(100.0, 500.0).is_some());
        assert!(trace.any_flag(1100.0, 1300.0, SessionTrace::FLAG_IN_PIT));
        assert!(!trace.any_flag(0.0, 598.0, SessionTrace::FLAG_IN_PIT));
    }

    #[test]
    fn a_negative_lap_time_stays_in_the_trace_with_the_time_bridged() {
        let mut trace = SessionTrace::new(1000.0);
        for i in 0..100 {
            // RaceRoom: -1 for the rest of an invalid lap
            trace.add(&CoachSample::new(i as f32 * 4.0, -1.0, 40.0, 1.0, 0.0, 0.0, 3, 0.0, 0.0, true, false));
        }
        assert_eq!(trace.latest_u(), 396.0);
        assert!((trace.latest_time() - 396.0 / 40.0).abs() < 0.3, "{}", trace.latest_time());
        let w = trace.try_get_window(0.0, 390.0).expect("one block");
        assert!(w.flags.iter().all(|f| f & SessionTrace::FLAG_INVALIDATED != 0));
    }

    #[test]
    fn standing_still_adds_nothing_and_old_blocks_are_trimmed() {
        let mut trace = SessionTrace::new(1000.0);
        drive(&mut trace, 0.0, 100.0, 2.0, 1000.0);
        let u = trace.latest_u();
        for _ in 0..10 {
            trace.add(&CoachSample::new(98.0, 1.96, 0.0, 0.0, 1.0, 0.0, 1, 0.0, 0.0, false, false));
        }
        assert_eq!(trace.latest_u(), u);

        let mut two = SessionTrace::new(1000.0);
        drive(&mut two, 0.0, 300.0, 2.0, 1000.0);
        two.add(&CoachSample::new(700.0, 30.0, 50.0, 1.0, 0.0, 0.0, 4, 0.0, 0.0, false, false));
        drive(&mut two, 702.0, 900.0, 2.0, 1000.0);
        assert!(two.try_get_window(10.0, 200.0).is_some());
        two.trim_before(600.0);
        assert!(two.try_get_window(10.0, 200.0).is_none(), "the old block is gone");
        assert!(two.try_get_window(710.0, 800.0).is_some(), "the current block always stays");
        two.trim_before(5000.0);
        assert!(two.try_get_window(710.0, 800.0).is_some());
    }

    #[test]
    fn a_sample_carries_the_csharp_defaults() {
        let s = CoachSample::new(1.0, 2.0, 3.0, 0.4, 0.5, 0.6, 2, 7.0, 8.0, false, true);
        assert!(s.in_pit && !s.traffic && !s.off_track && !s.wide && !s.yellow && !s.traffic_ahead);
        assert!(s.lat_accel.is_nan() && s.lon_accel.is_nan() && s.vert_accel.is_nan());
        let mut trace = SessionTrace::new(1000.0);
        trace.add(&CoachSample { traffic_ahead: true, yellow: true, ..s });
        trace.add(&CoachSample { lap_distance: 9.0, lap_time: 2.2, traffic_ahead: true, yellow: true, ..s });
        let w = trace.try_get_window(2.0, 6.0).unwrap();
        assert_eq!(w.flags[0], SessionTrace::FLAG_IN_PIT | SessionTrace::FLAG_YELLOW | SessionTrace::FLAG_TOW);
    }
}
