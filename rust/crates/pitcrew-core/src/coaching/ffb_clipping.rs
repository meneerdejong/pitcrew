//! Port of `Coaching/FfbClipping.cs`.

use crate::models::{PitMode, TelemetryData};

/// One lap's clipping: its share of the driving time, the seconds, and the lap distance where it clipped most.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct FfbClippingReport {
    pub share: f64,
    pub seconds: f64,
    pub worst_at: f32,
}

/// How much of a lap the steering wheel clips, and where most (28 October 2026). RaceRoom gives the force feedback it
/// sends as a share of the wheel's full force before it is clamped (`TelemetryData::steering_force_output`, the
/// in-game FFB graph since 21 October): beyond 1 the wheel sends its maximum whatever the front tyres do, so the
/// driver cannot feel them start to slide. A lap that clipped a lot gives a [`FfbClippingReport`] for Jack, who
/// suggests turning the force feedback down.
///
/// Pure logic, one frame at a time. A moment at full force in a long fast corner is normal; it takes a share of the
/// lap and a few seconds in all before it is worth a word.
#[derive(Debug, Clone)]
pub struct FfbClipping {
    lap: i32,
    last_now: f64,
    driving: f64,
    clipping: f64,
    /// Seconds of clipping per piece of the lap, in the order the pieces were first clipped in.
    pieces: Vec<(i32, f64)>,
}

impl Default for FfbClipping {
    fn default() -> Self {
        Self::new()
    }
}

impl FfbClipping {
    /// The wheel's full scale.
    pub const CLIP_LEVEL: f32 = 1.0;
    /// Slower than this (m/s, 50 km/h) is not counted: parking and the pit lane say nothing about the setting.
    pub const MIN_SPEED: f32 = 14.0;
    /// A lap clipping this share of its driving time, and at least [`Self::MIN_CLIP_SECONDS`], is reported.
    pub const SHARE_TO_REPORT: f64 = 0.05;
    pub const MIN_CLIP_SECONDS: f64 = 1.5;
    /// A lap needs this much counted driving to be judged (an out-lap from the pits has less).
    pub const MIN_LAP_SECONDS: f64 = 20.0;
    /// Where it clips, in pieces of the lap this long (m).
    pub const BUCKET: f32 = 50.0;

    pub fn new() -> Self {
        Self { lap: -1, last_now: f64::NAN, driving: 0.0, clipping: 0.0, pieces: Vec::new() }
    }

    pub fn reset(&mut self) {
        self.lap = -1;
        self.last_now = f64::NAN;
        self.start_lap();
    }

    /// One frame (`now` in seconds on any clock that runs with the game); at the start of a new lap the report of the
    /// lap before when it clipped enough, otherwise `None`.
    pub fn update(&mut self, t: &TelemetryData, now: f64) -> Option<FfbClippingReport> {
        let mut done = None;
        if t.laps_completed != self.lap {
            if self.lap >= 0 && t.laps_completed == self.lap + 1 {
                done = self.finish();
            }
            self.lap = t.laps_completed;
            self.start_lap();
        }
        // A pause or a stutter is no driving time
        let dt = if self.last_now.is_nan() { 0.0 } else { (now - self.last_now).clamp(0.0, 0.25) };
        self.last_now = now;
        if !t.steering_force_output.is_finite() || t.pit_mode != PitMode::None || t.speed < Self::MIN_SPEED {
            return done;
        }

        self.driving += dt;
        if t.steering_force_output.abs() > Self::CLIP_LEVEL {
            self.clipping += dt;
            let piece = (t.lap_distance.max(0.0) / Self::BUCKET) as i32;
            match self.pieces.iter_mut().find(|p| p.0 == piece) {
                Some(p) => p.1 += dt,
                None => self.pieces.push((piece, dt)),
            }
        }
        done
    }

    fn finish(&self) -> Option<FfbClippingReport> {
        if self.driving < Self::MIN_LAP_SECONDS
            || self.clipping < Self::MIN_CLIP_SECONDS
            || self.clipping / self.driving < Self::SHARE_TO_REPORT
        {
            return None;
        }
        // The piece with the most seconds, the first of them when two have as many
        let mut worst = self.pieces[0];
        for p in &self.pieces[1..] {
            if p.1 > worst.1 {
                worst = *p;
            }
        }
        Some(FfbClippingReport {
            share: self.clipping / self.driving,
            seconds: self.clipping,
            worst_at: worst.0 as f32 * Self::BUCKET + Self::BUCKET / 2.0,
        })
    }

    fn start_lap(&mut self) {
        self.driving = 0.0;
        self.clipping = 0.0;
        self.pieces.clear();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Drives a lap of 60 s at 50 m/s, 20 frames a second; the wheel clips where `clips` says so (metres, frame).
    fn lap(clip: &mut FfbClipping, number: i32, start: f64, clips: impl Fn(f32, i32) -> bool) -> Option<FfbClippingReport> {
        let mut report = None;
        for i in 0..1200 {
            let d = i as f32 * 2.5;
            let t = TelemetryData {
                laps_completed: number,
                speed: 50.0,
                lap_distance: d,
                steering_force_output: if clips(d, i) { -1.2 } else { 0.6 },
                ..Default::default()
            };
            let r = clip.update(&t, start + i as f64 * 0.05);
            assert!(r.is_none() || i == 0, "a report only comes on the first frame of the next lap");
            report = report.or(r);
        }
        report
    }

    #[test]
    fn a_lap_that_clips_a_lot_is_reported_at_the_start_of_the_next() {
        let mut clip = FfbClipping::new();
        // A second in one piece of 50 m, 0.9 s in another, and half the frames of six more: 4.9 s of the 60
        let clips = |d: f32, i: i32| {
            (1000.0..1050.0).contains(&d) || (2000.0..2045.0).contains(&d) || ((2500.0..2800.0).contains(&d) && i % 2 == 0)
        };
        assert!(lap(&mut clip, 3, 0.0, clips).is_none());
        let report = lap(&mut clip, 4, 60.0, |_, _| false).expect("the lap clipped 8% of the time");
        assert!((report.seconds - 4.9).abs() < 1e-6, "{}", report.seconds);
        assert!((report.share - 4.9 / 59.95).abs() < 1e-6, "{}", report.share);
        assert_eq!(report.worst_at, 1025.0, "the piece it clipped longest in");
        // The lap after it did not clip: nothing
        assert!(lap(&mut clip, 5, 120.0, |_, _| false).is_none());
    }

    #[test]
    fn a_moment_at_full_force_is_not_worth_a_word() {
        let mut clip = FfbClipping::new();
        // 50 m: one second of sixty
        lap(&mut clip, 0, 0.0, |d, _| (2000.0..2050.0).contains(&d));
        assert!(lap(&mut clip, 1, 60.0, |_, _| false).is_none());
        // 100 m: two seconds, but only 3% of the lap
        lap(&mut clip, 2, 120.0, |d, _| (2000.0..2100.0).contains(&d));
        assert!(lap(&mut clip, 3, 180.0, |_, _| false).is_none());
    }

    #[test]
    fn slow_driving_the_pits_a_game_without_the_number_and_a_jump_in_laps_do_not_count() {
        let mut clip = FfbClipping::new();
        for i in 0..1200 {
            let mut t = TelemetryData { laps_completed: 0, speed: 50.0, steering_force_output: 1.5, ..Default::default() };
            match i % 3 {
                0 => t.speed = 10.0,
                1 => t.pit_mode = PitMode::DrivingIntoPits,
                _ => t.steering_force_output = f32::NAN,
            }
            assert!(clip.update(&t, i as f64 * 0.05).is_none());
        }
        let next = TelemetryData { laps_completed: 1, speed: 50.0, ..Default::default() };
        assert!(clip.update(&next, 60.0).is_none(), "nothing was counted");

        // A whole clipping lap, then the lap counter jumps by two (a restart): not the lap before
        let mut clip = FfbClipping::new();
        lap(&mut clip, 0, 0.0, |_, _| true);
        let jumped = TelemetryData { laps_completed: 2, speed: 50.0, steering_force_output: 0.5, ..Default::default() };
        assert!(clip.update(&jumped, 60.0).is_none());

        // A pause counts for a quarter of a second at most
        let mut clip = FfbClipping::new();
        let t = TelemetryData { laps_completed: 0, speed: 50.0, lap_distance: 120.0, steering_force_output: 1.5, ..Default::default() };
        clip.update(&t, 0.0);
        for i in 1..=100 {
            clip.update(&t, i as f64 * 100.0);
        }
        let report = clip.update(&TelemetryData { laps_completed: 1, speed: 50.0, ..Default::default() }, 20000.0).unwrap();
        assert!((report.seconds - 25.0).abs() < 1e-9 && report.share == 1.0 && report.worst_at == 125.0);
    }
}
