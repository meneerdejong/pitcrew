//! Port of `Timing/DeltaTimer.cs`: how far ahead or behind the running lap is on a reference lap, at the same place
//! on the track. All arithmetic is `f32`, as in the C#, so both give the same numbers on the same frames.

use std::sync::Arc;

/// What the delta compares the running lap with.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum DeltaMode {
    /// The fastest valid lap of this session (what AMS2 and ACC show by default).
    #[default]
    SessionBest = 0,
    /// A lap of another PitCrew driver, chosen in the settings.
    OtherPlayer = 1,
    /// Your fastest valid lap ever on this track with this car, or this session's if faster.
    PersonalBest = 2,
    /// The lap before this one, valid or not.
    LastLap = 3,
    /// Your best stretch of each twentieth of the track this session, put together: the lap you could drive.
    Optimal = 4,
}

/// One lap as time against distance: when the car was where. The distances only grow through the lap (the game's lap
/// distance can jump back at the line before or after the lap count changes, and in Assetto Corsa where the track's
/// spline begins, which is not always the timing line). A finished lap ends at the line, at its lap time.
#[derive(Debug, Clone, Default)]
pub struct LapTrace {
    d: Vec<f32>,
    t: Vec<f32>,
    lap_time: f32,
    has_gap: bool,
    irregular: bool,
    flying_start: bool,
}

impl LapTrace {
    pub fn lap_time(&self) -> f32 {
        self.lap_time
    }
    /// Points more than [`DeltaTimer::MAX_POINT_GAP`] apart: frames were missing while the car moved.
    pub fn has_gap(&self) -> bool {
        self.has_gap
    }
    /// Not a lap to compare with: the distance leapt forward faster than a car can go, or went back (reversing after
    /// a spin; AMS2's pit lane, where the lap distance jumps to the line and back to the pit box).
    pub fn irregular(&self) -> bool {
        self.irregular
    }
    /// The lap began at speed: the car covered the first [`DeltaTimer::FLYING_CHECK_DISTANCE`] metres after its start
    /// at [`DeltaTimer::FLYING_MIN_SPEED`] or more. A standing start is not.
    pub fn flying_start(&self) -> bool {
        self.flying_start
    }
    pub fn count(&self) -> usize {
        self.d.len()
    }
    pub fn start_distance(&self) -> f32 {
        self.d.first().copied().unwrap_or(0.0)
    }
    pub fn end_distance(&self) -> f32 {
        self.d.last().copied().unwrap_or(0.0)
    }
    pub fn finished(&self) -> bool {
        self.lap_time > 0.0
    }

    fn add(&mut self, distance: f32, time: f32) {
        if let (Some(&last_d), Some(&last_t)) = (self.d.last(), self.t.last()) {
            if distance - last_d > DeltaTimer::MAX_POINT_GAP {
                // Frames missing while the car drove on is harmless, the line between the points is right. Covered
                // faster than any car can: a jump (AMS2's pit lane leaps to the line), not a lap.
                self.has_gap = true;
                if (distance - last_d) / (time - last_t).max(0.001) > DeltaTimer::MAX_SPEED {
                    self.irregular = true;
                }
            }
        }
        self.d.push(distance);
        self.t.push(time);
    }

    /// Where the lap time was zero: the first point, moved back by the time it took to get there at the speed of the
    /// first points. The lap's line, one track length further on, is where it ends.
    fn origin(&self) -> f32 {
        let (d0, t0) = (self.d[0], self.t[0]);
        if t0 <= 0.0 {
            return d0;
        }
        for i in 1..self.d.len() {
            if self.t[i] - t0 > 0.05 {
                return d0 - (self.d[i] - d0) / (self.t[i] - t0) * t0;
            }
        }
        d0
    }

    /// The line, at the lap time: one track length after the lap's start. Without a track length (or when that is
    /// behind the last point), where the car's last speed would have taken it.
    fn finish(&mut self, lap_time: f32, track_length: f32) {
        self.lap_time = lap_time;
        let n = self.d.len();
        if n == 0 {
            return;
        }
        let origin = self.origin();
        self.flying_start = self.time_at(origin + DeltaTimer::FLYING_CHECK_DISTANCE)
            <= DeltaTimer::FLYING_CHECK_DISTANCE / DeltaTimer::FLYING_MIN_SPEED;
        let last_t = self.t[n - 1];
        if lap_time <= last_t {
            self.t[n - 1] = lap_time;
            return;
        }
        let mut end = if track_length > 0.0 { self.origin() + track_length } else { f32::NAN };
        if end.is_nan() || end <= self.d[n - 1] {
            let mut speed = 0.0f32;
            let mut i = n as isize - 2;
            while i >= 0 && speed <= 0.0 {
                let i_ = i as usize;
                if self.t[n - 1] - self.t[i_] > 0.05 {
                    speed = (self.d[n - 1] - self.d[i_]) / (self.t[n - 1] - self.t[i_]);
                }
                i -= 1;
            }
            end = self.d[n - 1] + speed.max(0.0) * (lap_time - last_t);
        }
        if end > self.d[n - 1] + 0.01 {
            self.add(end, lap_time);
        } else {
            self.t[n - 1] = lap_time;
        }
    }

    /// A finished trace made of given points (the optimal lap).
    fn finish_at(&mut self, lap_time: f32) {
        self.lap_time = lap_time;
        self.flying_start = true;
    }

    /// The time at a distance, between the two points around it. Before the first point: the first point's time
    /// scaled down from the start; after the last: the lap time.
    pub fn time_at(&self, distance: f32) -> f32 {
        let n = self.d.len();
        if n == 0 {
            return 0.0;
        }
        let (d, t) = (&self.d, &self.t);
        if distance <= d[0] {
            return if d[0] > 0.0 && distance > 0.0 { t[0] * distance / d[0] } else { t[0] };
        }
        if distance >= d[n - 1] {
            return t[n - 1];
        }
        let (mut lo, mut hi) = (0usize, n - 1);
        while hi - lo > 1 {
            let mid = (lo + hi) / 2;
            if d[mid] <= distance {
                lo = mid;
            } else {
                hi = mid;
            }
        }
        let span = d[hi] - d[lo];
        if span <= 0.0 {
            t[lo]
        } else {
            t[lo] + (distance - d[lo]) / span * (t[hi] - t[lo])
        }
    }

    /// A lap from recorded frames (lap distance, lap time) in the order they were driven, the way [`DeltaTimer`]
    /// builds one live: for a saved personal best or another driver's lap from the server. `None` when there is not
    /// enough of it.
    pub fn from_frames(
        frames: impl IntoIterator<Item = (f32, f32)>,
        track_length: f32,
        lap_time: f32,
    ) -> Option<LapTrace> {
        let mut timer = DeltaTimer::new();
        timer.reset(track_length, false);
        for (d, t) in frames {
            timer.frame(d, t);
        }
        let mut lap = timer.ended.take().unwrap_or(timer.current);
        if lap_time <= 0.0 || lap.count() < 10 {
            return None;
        }
        lap.finish(lap_time, track_length);
        Some(lap)
    }
}

/// The delta timer.
///
/// Per live frame of the player: [`frame`](Self::frame); when the game counts a lap:
/// [`lap_completed`](Self::lap_completed) (before that tick's frame); at a new session, track or car:
/// [`reset`](Self::reset). The caller reports a lap with the same verdict the saved lap times get
/// (`recording::LapTracker`), and every reference is kept apart.
#[derive(Debug, Clone)]
pub struct DeltaTimer {
    track_length: f32,
    current: LapTrace,
    /// The timer restarted before the lap count went up (LMU does that a few ticks early).
    ended: Option<LapTrace>,
    offset: f32,
    prev_raw: f32,
    prev_time: f32,
    last_sample_d: f32,
    now_d: f32,
    now_t: f32,
    /// The running lap began from standstill (the grid, the pit box, the first lap of a session): no delta on it.
    standing_lap: bool,
    best_segments: Option<Vec<f32>>,
    optimal: Option<Arc<LapTrace>>,

    session_best: Option<Arc<LapTrace>>,
    last_lap: Option<Arc<LapTrace>>,
    /// Set by the caller from the saved laps; a faster valid lap of this session replaces it.
    pub personal_best: Option<Arc<LapTrace>>,
    /// Another driver's lap, when its frames could be fetched.
    pub other_player: Option<Arc<LapTrace>>,
    /// Another driver's lap time, when only that is known: the delta then follows your own best lap, scaled to it.
    pub other_player_lap_time: f32,
}

impl Default for DeltaTimer {
    fn default() -> Self {
        Self::new()
    }
}

impl DeltaTimer {
    /// A point of the running lap every this many metres.
    pub const SAMPLE_SPACING: f32 = 5.0;
    /// The optimal lap is made of this many stretches (at least [`Self::MIN_SEGMENT_LENGTH`] each). Not 100 m ones:
    /// the best of fifteen laps for each of Spa's seventy 100 m stretches added up to 5.3 s under the best lap,
    /// lap-to-lap scatter more than speed.
    pub const SEGMENT_COUNT: usize = 20;
    pub const MIN_SEGMENT_LENGTH: f32 = 100.0;
    /// Two points of a lap further apart than this: frames were missing while the car moved.
    pub const MAX_POINT_GAP: f32 = 60.0;
    /// No car covers a stretch faster than this (m/s, 430 km/h): a quicker one comes from missing frames.
    pub const MAX_SPEED: f32 = 120.0;
    /// The distance going back more than this within a lap makes it irregular.
    pub const BACKWARDS_TOLERANCE: f32 = 10.0;
    /// A lap is a flying lap when it covers its first this many metres at [`Self::FLYING_MIN_SPEED`] (m/s) or more.
    pub const FLYING_CHECK_DISTANCE: f32 = 50.0;
    pub const FLYING_MIN_SPEED: f32 = 15.0;

    pub fn new() -> Self {
        Self {
            track_length: 0.0,
            current: LapTrace::default(),
            ended: None,
            offset: 0.0,
            prev_raw: f32::NAN,
            prev_time: -1.0,
            last_sample_d: f32::NEG_INFINITY,
            now_d: f32::NAN,
            now_t: -1.0,
            standing_lap: true,
            best_segments: None,
            optimal: None,
            session_best: None,
            last_lap: None,
            personal_best: None,
            other_player: None,
            other_player_lap_time: 0.0,
        }
    }

    pub fn session_best(&self) -> Option<&Arc<LapTrace>> {
        self.session_best.as_ref()
    }
    pub fn last_lap(&self) -> Option<&Arc<LapTrace>> {
        self.last_lap.as_ref()
    }
    pub fn optimal(&self) -> Option<&Arc<LapTrace>> {
        self.optimal.as_ref()
    }

    /// A new session, track or car: the running lap and this session's references start over, the personal best too
    /// unless `keep_personal_best` (the same track and car: qualifying into the race). Personal best and the other
    /// driver are the caller's to set again.
    pub fn reset(&mut self, track_length: f32, keep_personal_best: bool) {
        if !keep_personal_best {
            self.personal_best = None;
        }
        self.other_player = None;
        self.other_player_lap_time = 0.0;
        self.track_length = track_length;
        self.current = LapTrace::default();
        self.ended = None;
        self.reset_distance();
        self.prev_time = -1.0;
        self.now_d = f32::NAN;
        self.now_t = -1.0;
        self.standing_lap = true;
        self.session_best = None;
        self.last_lap = None;
        self.best_segments = None;
        self.optimal = None;
    }

    /// The game gave no track length when the session started and does now: use it, keeping what was driven.
    pub fn set_track_length(&mut self, track_length: f32) {
        if self.track_length <= 0.0 && track_length > 0.0 {
            self.track_length = track_length;
        }
    }

    fn reset_distance(&mut self) {
        self.offset = 0.0;
        self.prev_raw = f32::NAN;
        self.last_sample_d = f32::NEG_INFINITY;
    }

    /// A live frame of the player's running lap. A lap time below zero is a timer that is not running (pit lane,
    /// garage, the grid in AMS2): nothing to compare. The distance is made one that only grows through the lap: at
    /// the start of a lap a distance still near the track length counts as just before the line, and a jump back of
    /// more than half the track (the line, or a spline that starts elsewhere) adds a track length.
    pub fn frame(&mut self, lap_distance: f32, lap_time: f32) {
        if lap_time < 0.0 {
            self.now_t = -1.0;
            self.prev_time = -1.0;
            return;
        }

        // The timer started again. Before the lap count went up (LMU, a few ticks early): what ran so far is the lap
        // that is ending. Just after it (AMS2): only a stray point or two of the old lap's clock, dropped.
        if self.prev_time >= 0.0 && lap_time < self.prev_time - 1.0 {
            let was = std::mem::take(&mut self.current);
            if was.count() >= 10 {
                self.ended = Some(was);
            }
            self.reset_distance();
            self.standing_lap = false; // straight on from the lap before: a flying lap
        }
        // The timer starts after it stood still (out of the pits, off the grid): a fresh lap, from standstill.
        else if self.prev_time < 0.0 && self.current.count() > 0 && lap_time < 5.0 {
            self.current = LapTrace::default();
            self.reset_distance();
            self.standing_lap = true;
        }

        let half = self.track_length * 0.5;
        if self.prev_raw.is_nan() {
            self.offset =
                if self.track_length > 0.0 && lap_distance > half && lap_time < 10.0 { -self.track_length } else { 0.0 };
        } else if self.track_length > 0.0 {
            if self.prev_raw - lap_distance > half {
                self.offset += self.track_length;
            } else if lap_distance - self.prev_raw > half {
                self.offset -= self.track_length;
            }
        }
        self.prev_raw = lap_distance;

        let d = lap_distance + self.offset;
        if !self.now_d.is_nan() && self.current.count() > 0 && d < self.now_d - Self::BACKWARDS_TOLERANCE {
            self.current.irregular = true;
        }
        self.now_d = d;
        self.now_t = lap_time;
        self.prev_time = lap_time;
        if d >= self.last_sample_d + Self::SAMPLE_SPACING {
            self.current.add(d, lap_time);
            self.last_sample_d = d;
        }
    }

    /// The game counted a lap. `complete`: the lap was driven live and in full (the caller's checks for a saved lap);
    /// `valid`: the game did not invalidate it. Only a complete lap can be compared with; only a valid one can be a
    /// best or part of the optimal lap. Call it before that tick's [`frame`](Self::frame).
    pub fn lap_completed(&mut self, lap_time: f32, valid: bool, complete: bool) {
        let mut lap = if self.ended.is_some() && self.current.count() < 20 {
            // The timer already runs the next lap (a few ticks of it).
            self.ended.take().unwrap()
        } else {
            // An older early end never got its count (back to the pits): forgotten.
            self.ended = None;
            let lap = std::mem::take(&mut self.current);
            self.reset_distance();
            self.standing_lap = false; // the next lap starts at speed across the line
            lap
        };
        if !complete || lap_time <= 0.0 || lap.count() < 10 {
            return;
        }
        if self.track_length > 0.0 && lap.end_distance() - lap.start_distance() < self.track_length * 0.9 {
            return;
        }
        lap.finish(lap_time, self.track_length);
        if lap.irregular {
            return;
        }
        // A standing start or out-lap is no reference at all.
        if !lap.flying_start {
            return;
        }
        let lap = Arc::new(lap);
        self.last_lap = Some(lap.clone());
        if !valid {
            return;
        }
        if self.session_best.as_ref().map_or(true, |b| lap_time < b.lap_time) {
            self.session_best = Some(lap.clone());
        }
        if self.personal_best.as_ref().map_or(true, |b| lap_time < b.lap_time) {
            self.personal_best = Some(lap.clone());
        }
        self.add_to_optimal(&lap);
    }

    /// How far ahead (negative) or behind (positive) the running lap is, in seconds; `None` without a reference or a
    /// running timer.
    pub fn delta(&self, mode: DeltaMode) -> Option<f32> {
        if self.now_t < 0.0 || self.now_d.is_nan() || self.standing_lap {
            return None;
        }
        if mode == DeltaMode::OtherPlayer && self.other_player.is_none() {
            // Only the other driver's lap time: your own best lap, slowed down or sped up to it.
            if self.other_player_lap_time <= 0.0 {
                return None;
            }
            if let Some(own) = self.session_best.as_ref().or(self.personal_best.as_ref()) {
                return Some(self.now_t - own.time_at(self.now_d) * self.other_player_lap_time / own.lap_time);
            }
            if self.track_length <= 0.0 || self.now_d <= 0.0 {
                return None;
            }
            return Some(self.now_t - self.other_player_lap_time * (self.now_d / self.track_length).clamp(0.0, 1.0));
        }
        let reference = self.reference(self.effective(mode))?;
        if reference.count() < 10 {
            return None;
        }
        Some(self.now_t - reference.time_at(self.now_d))
    }

    /// The mode the delta is really shown in: the chosen one, or the personal best while the chosen one has no lap
    /// yet. The HUD shows this mode's tag. The rival is never replaced: a rival delta that silently became your own
    /// would mislead.
    pub fn effective(&self, mode: DeltaMode) -> DeltaMode {
        if mode == DeltaMode::OtherPlayer {
            return mode;
        }
        match self.reference(mode) {
            Some(own) if own.count() >= 10 => mode,
            _ if self.personal_best.is_some() => DeltaMode::PersonalBest,
            _ => mode,
        }
    }

    pub fn reference(&self, mode: DeltaMode) -> Option<&Arc<LapTrace>> {
        match mode {
            DeltaMode::SessionBest => self.session_best.as_ref(),
            DeltaMode::OtherPlayer => self.other_player.as_ref(),
            DeltaMode::PersonalBest => self.personal_best.as_ref(),
            DeltaMode::LastLap => self.last_lap.as_ref(),
            DeltaMode::Optimal => self.optimal.as_ref(),
        }
    }

    /// Every stretch of a valid lap against the best of that stretch so far; the optimal lap is the best stretches
    /// one after the other. The stretches are counted from the line of each lap (its end minus the track length), so
    /// laps line up. Inside a stretch the optimal lap follows the session best's speed, scaled to the best time.
    fn add_to_optimal(&mut self, lap: &LapTrace) {
        if self.track_length < Self::MIN_SEGMENT_LENGTH * 2.0 {
            return;
        }
        let segment_length = Self::MIN_SEGMENT_LENGTH.max(self.track_length / Self::SEGMENT_COUNT as f32);
        let origin = lap.end_distance() - self.track_length;
        if lap.start_distance() > origin + segment_length {
            return; // the lap does not reach back to the line
        }
        let segments = (self.track_length / segment_length).ceil() as usize;
        if self.best_segments.as_ref().map_or(true, |b| b.len() != segments) {
            self.best_segments = Some(vec![f32::MAX; segments]);
        }
        let best = self.best_segments.as_mut().unwrap();
        for (k, best_k) in best.iter_mut().enumerate() {
            let a = origin + k as f32 * segment_length;
            let b = origin + ((k + 1) as f32 * segment_length).min(self.track_length);
            let time = lap.time_at(b) - lap.time_at(a);
            if time >= (b - a) / Self::MAX_SPEED && time < *best_k {
                *best_k = time;
            }
        }
        self.optimal = self.shape_optimal(segment_length).map(Arc::new);
    }

    fn shape_optimal(&self, segment_length: f32) -> Option<LapTrace> {
        let shape = self.session_best.as_ref()?;
        let best = self.best_segments.as_ref()?;
        if best.iter().any(|&t| t == f32::MAX) {
            return None;
        }
        let track_length = self.track_length;
        let origin = shape.end_distance() - track_length;
        let segments = best.len();
        let mut start = vec![0.0f32; segments];
        let mut scale = vec![0.0f32; segments];
        let mut sum = 0.0f32;
        for k in 0..segments {
            let a = origin + k as f32 * segment_length;
            let b = origin + ((k + 1) as f32 * segment_length).min(track_length);
            let own = shape.time_at(b) - shape.time_at(a);
            start[k] = sum;
            scale[k] = if own > 0.0 { best[k] / own } else { 1.0 };
            sum += best[k];
        }

        let mut optimal = LapTrace::default();
        let mut d = origin;
        while d < origin + track_length {
            let k = (((d - origin) / segment_length) as i32).clamp(0, segments as i32 - 1) as usize;
            let a = origin + k as f32 * segment_length;
            optimal.add(d, start[k] + (shape.time_at(d) - shape.time_at(a)) * scale[k]);
            d += Self::SAMPLE_SPACING;
        }
        optimal.add(origin + track_length, sum);
        optimal.finish_at(sum);
        Some(optimal)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const TRACK: f32 = 4000.0;

    /// Drives one lap at a constant speed, 50 frames a second, the way AMS2 reports it: the clock and the distance
    /// restart on the tick the lap count goes up. Returns the lap time.
    fn drive_lap(timer: &mut DeltaTimer, speed: f32, valid: bool, check: &mut dyn FnMut(&DeltaTimer, f32, f32)) -> f32 {
        let lap_time = TRACK / speed;
        let mut t = 0.0f32;
        while t < lap_time {
            timer.frame(speed * t, t);
            check(timer, speed * t, t);
            t += 0.02;
        }
        timer.lap_completed(lap_time, valid, true);
        lap_time
    }

    fn close(a: f32, b: f32, tolerance: f32) -> bool {
        (a - b).abs() <= tolerance
    }

    #[test]
    fn delta_against_session_best_is_the_lap_time_difference_at_the_line() {
        let mut timer = DeltaTimer::new();
        timer.reset(TRACK, false);
        // The first lap of a session shows no delta, whatever there is to compare with.
        let fast = drive_lap(&mut timer, 50.0, true, &mut |timer, _, _| {
            assert_eq!(timer.delta(DeltaMode::SessionBest), None);
        });
        assert!(close(timer.session_best().unwrap().lap_time(), fast, 1e-4));

        // A slower lap: the delta grows evenly to the difference of the lap times.
        let mut last = None;
        let slow = drive_lap(&mut timer, 40.0, true, &mut |timer, d, t| {
            let delta = timer.delta(DeltaMode::SessionBest).expect("a reference and a running lap");
            assert!(close(delta, t - d / 50.0, 0.02), "delta {delta} at {d} m");
            last = Some(delta);
        });
        assert!(close(last.unwrap(), slow - fast, 0.05));
        assert!(close(timer.session_best().unwrap().lap_time(), fast, 1e-4), "the slower lap is not the best");
        assert!(close(timer.last_lap().unwrap().lap_time(), slow, 1e-4));
    }

    #[test]
    fn an_invalid_lap_is_the_last_lap_but_never_a_best() {
        let mut timer = DeltaTimer::new();
        timer.reset(TRACK, false);
        let mut none = |_: &DeltaTimer, _: f32, _: f32| {};
        drive_lap(&mut timer, 50.0, true, &mut none);
        drive_lap(&mut timer, 50.0, true, &mut none);
        let cut = drive_lap(&mut timer, 60.0, false, &mut none);
        assert!(close(timer.last_lap().unwrap().lap_time(), cut, 1e-4));
        assert!(close(timer.session_best().unwrap().lap_time(), TRACK / 50.0, 1e-4));
        assert!(close(timer.personal_best.as_ref().unwrap().lap_time(), TRACK / 50.0, 1e-4));
    }

    #[test]
    fn the_optimal_lap_of_one_lap_is_that_lap() {
        let mut timer = DeltaTimer::new();
        timer.reset(TRACK, false);
        let mut none = |_: &DeltaTimer, _: f32, _: f32| {};
        drive_lap(&mut timer, 50.0, true, &mut none);
        let lap = drive_lap(&mut timer, 50.0, true, &mut none);
        let optimal = timer.optimal().expect("every stretch has a time after one full lap");
        assert!(close(optimal.lap_time(), lap, 0.01), "optimal {} against {lap}", optimal.lap_time());
        assert!(close(optimal.end_distance() - optimal.start_distance(), TRACK, 0.5));
    }

    #[test]
    fn a_stopped_timer_gives_no_delta_and_the_personal_best_stands_in() {
        let mut timer = DeltaTimer::new();
        timer.reset(TRACK, false);
        let frames = (0..=4000).map(|i| (i as f32, i as f32 / 50.0));
        timer.personal_best = LapTrace::from_frames(frames, TRACK, 80.0).map(Arc::new);
        assert!(timer.personal_best.is_some());
        assert_eq!(timer.effective(DeltaMode::SessionBest), DeltaMode::PersonalBest);
        assert_eq!(timer.effective(DeltaMode::OtherPlayer), DeltaMode::OtherPlayer);
        timer.frame(100.0, -1.0);
        assert_eq!(timer.delta(DeltaMode::SessionBest), None);
    }

    #[test]
    fn time_at_interpolates_between_points() {
        let trace = LapTrace::from_frames((0..=1000).map(|i| (i as f32 * 4.0, i as f32 * 0.1)), TRACK, 100.0).unwrap();
        assert!(trace.finished() && !trace.has_gap() && !trace.irregular());
        assert!(close(trace.time_at(2000.0), 50.0, 0.01));
        assert!(close(trace.time_at(1.0e9), 100.0, 1e-4));
    }
}
