//! Port of `Coaching/IdealLap.cs`.

use serde_json::Value;

use super::field_lap::{number, speed_between, wrap};

/// What this car can do on this track: the lap its measured limits allow on the line of the quick laps (the archive's
/// night, Server/tools/archive/ideal_lap.py, 11 November 2026). The night drives a point mass along the reference
/// lap's line with the cornering grip, braking and acceleration measured for the car over every driver's telemetry,
/// and never slower than the quick laps themselves went. So it is one step past the reference lap: not what the quick
/// drivers do, but what the car holds where they drive.
///
/// Read from %LOCALAPPDATA%\PitCrew\Reference\ideal\, beside the reference laps and under the same file names. Coaches
/// use it only when the night calls it 'good' ([`good`](Self::good)): not when the car is measured thinly, and not
/// when a lap was driven that the model can not explain (a banked oval).
#[derive(Debug, Clone, PartialEq)]
pub struct IdealLap {
    /// Metres along the lap, rising.
    dist: Vec<f32>,
    /// m/s.
    speed: Vec<f32>,
    /// The lap the car's limits allow, in seconds on the game's own clock.
    pub lap_time: f32,
    /// The quick laps it is laid beside (the reference lap), same clock.
    pub quick_lap_time: f32,
    /// How much more than its measured limit the car showed on this track (1 or a little more).
    pub level: f32,
    /// "good", "thin" (the car is measured thinly) or "refuted" (someone drove faster than the model can explain).
    pub trust: String,
    pub track_length: f32,
    pub corners: Vec<IdealCorner>,
}

/// One corner of the ideal lap: where its slowest point lies (m along the lap) and the stretch that belongs to it, the
/// speed the car can hold and the speed the quick laps carry (km/h), and the time the quick laps leave to the car
/// there (s), split in the way in and the way out.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct IdealCorner {
    pub dist: f32,
    pub from: f32,
    pub to: f32,
    pub car_kph: f32,
    pub fast_kph: f32,
    pub gain: f32,
    pub gain_in: f32,
    pub gain_out: f32,
}

impl IdealLap {
    pub fn good(&self) -> bool {
        self.trust == "good"
    }

    pub fn points(&self) -> usize {
        self.dist.len()
    }

    /// The night's file for one car and track, or `None` when it is not one (another version, too few points, no lap
    /// time). The night times both laps along the line; the quick laps' own clock sets the scale, so the times read
    /// as lap times of the game.
    pub fn parse(root: &Value) -> Option<IdealLap> {
        if !root.is_object() || number(root, "version") != 1.0 {
            return None;
        }
        let points = root.get("points")?.as_array()?;
        let (ideal, driven, clock) = (number(root, "ideal_lap"), number(root, "driven_lap"), number(root, "reference_lap"));
        if !(ideal > 0.0) || !(driven > 0.0) || ideal > driven * 1.0005 {
            return None;
        }
        let mut dist: Vec<f32> = Vec::new();
        let mut speed: Vec<f32> = Vec::new();
        for p in points {
            let (d, s) = (number(p, "dist"), number(p, "speed"));
            if d.is_nan() || !(s > 0.0) || s > 600.0 || dist.last().is_some_and(|&last| d <= last) {
                continue;
            }
            dist.push(d);
            speed.push(s / 3.6);
        }
        if dist.len() < 50 {
            return None;
        }
        let mut corners = Vec::new();
        if let Some(list) = root.get("corners").and_then(Value::as_array) {
            for c in list {
                let (at, car, fast) = (number(c, "dist"), number(c, "car"), number(c, "fast"));
                if at.is_nan() || !(car > 0.0) || !(fast > 0.0) {
                    continue;
                }
                let or_zero = |v: f32| if v.is_nan() { 0.0 } else { v };
                corners.push(IdealCorner {
                    dist: at,
                    from: number(c, "from"),
                    to: number(c, "to"),
                    car_kph: car,
                    fast_kph: fast,
                    gain: or_zero(number(c, "gain")),
                    gain_in: or_zero(number(c, "gain_in")),
                    gain_out: or_zero(number(c, "gain_out")),
                });
            }
        }
        let mut scale = if clock > 0.0 { clock / driven } else { 1.0 };
        if scale < 0.95 || scale > 1.05 {
            scale = 1.0; // two clocks that far apart are not the same lap
        }
        let level = number(root, "level");
        let trust = root.get("trust").and_then(Value::as_str).unwrap_or("").to_string();
        let length = number(root, "track_length");
        let n = dist.len();
        Some(IdealLap {
            lap_time: ideal * scale,
            quick_lap_time: driven * scale,
            level: if level.is_nan() { 1.0 } else { level },
            trust,
            track_length: if length > 0.0 { length } else { dist[n - 1] + (dist[n - 1] - dist[0]) / (n - 1) as f32 / 2.0 },
            corners,
            dist,
            speed,
        })
    }

    /// The speed the car can carry at a place on the lap (m/s), between the night's points.
    pub fn speed_at(&self, lap_distance: f32) -> f32 {
        speed_between(&self.dist, &self.speed, wrap(self.track_length, lap_distance))
    }

    /// The slowest the car has to go between two places on the lap (m/s): its speed through a corner that lies there.
    /// `to` before `from` means across the start line.
    pub fn slowest_between(&self, from: f32, to: f32) -> f32 {
        let from = wrap(self.track_length, from);
        let to = wrap(self.track_length, to);
        let mut slowest = self.speed_at(from).min(self.speed_at(to));
        for i in 0..self.dist.len() {
            let d = self.dist[i];
            let inside = if from <= to { d >= from && d <= to } else { d >= from || d <= to };
            if inside && self.speed[i] < slowest {
                slowest = self.speed[i];
            }
        }
        slowest
    }
}

#[cfg(test)]
mod tests {
    //! tools/limit-test: a made-up lap of 3 km, 60 points, 200 km/h with one corner at 90 km/h around 1500 m.
    use super::*;
    use serde_json::json;

    struct Night {
        trust: &'static str,
        ideal: f64,
        driven: f64,
        clock: f64,
        version: i32,
        points: usize,
    }

    impl Default for Night {
        fn default() -> Self {
            Self { trust: "good", ideal: 60.0, driven: 62.0, clock: 62.31, version: 1, points: 60 }
        }
    }

    fn read(night: Night) -> Option<IdealLap> {
        let points: Vec<Value> = (0..night.points)
            .map(|i| {
                let d = 25.0 + 50.0 * i as f32;
                let off = (d - 1525.0).abs();
                let speed = if off <= 25.0 { 90.0 } else if off <= 125.0 { 140.0 } else { 200.0 };
                json!({"dist": d, "speed": speed})
            })
            .collect();
        IdealLap::parse(&json!({
            "version": night.version, "trust": night.trust, "ideal_lap": night.ideal, "driven_lap": night.driven,
            "reference_lap": night.clock, "level": 1.04, "track_length": 3000.0,
            "corners": [
                {"dist": 1525.0, "from": 1205.0, "to": 1995.0, "car": 90.0, "fast": 84.0, "gain": 0.42, "gain_in": 0.12, "gain_out": 0.30},
                {"dist": 2000.0, "car": 0, "fast": 80}
            ],
            "points": points,
        }))
    }

    fn near(v: f32, target: f32, tol: f32) -> bool {
        !v.is_nan() && (v - target).abs() <= tol
    }

    #[test]
    fn the_nights_ideal_lap_reads_on_the_games_own_clock() {
        let ideal = read(Night::default()).expect("the night's ideal lap");
        assert!(ideal.good() && ideal.points() == 60);
        // The night times both laps along the line (60.0 and 62.0); the quick laps' own clock (62.31) sets the scale
        assert!(near(ideal.quick_lap_time, 62.31, 0.01) && near(ideal.lap_time, 60.0 * 62.31 / 62.0, 0.01));
        assert!(near(ideal.level, 1.04, 1e-6) && ideal.track_length == 3000.0);
        // The speed at a point is the night's, in m/s; between two points it lies between them
        assert!(near(ideal.speed_at(1525.0), 25.0, 0.01) && near(ideal.speed_at(525.0), 200.0 / 3.6, 0.01));
        let between = ideal.speed_at(1550.0);
        assert!(between > 25.0 && between < 140.0 / 3.6, "{between}");
        // The slowest between two places is the corner that lies there
        assert!(near(ideal.slowest_between(1300.0, 1800.0), 25.0, 0.01));
        assert!(near(ideal.slowest_between(200.0, 900.0), 200.0 / 3.6, 0.01));
        // A stretch across the start line is read round the lap
        assert!(near(ideal.slowest_between(2800.0, 300.0), 200.0 / 3.6, 0.01));
        assert!(near(ideal.slowest_between(2800.0, 1600.0), 25.0, 0.01));
        // A place past the end of the lap is the same place a lap earlier
        assert!(near(ideal.speed_at(3000.0 + 1525.0), 25.0, 0.01));
        // A corner without a speed is left out, the other keeps its two halves
        assert_eq!(
            ideal.corners,
            vec![IdealCorner { dist: 1525.0, from: 1205.0, to: 1995.0, car_kph: 90.0, fast_kph: 84.0, gain: 0.42, gain_in: 0.12, gain_out: 0.30 }]
        );
    }

    #[test]
    fn what_the_night_does_not_trust_or_did_not_write() {
        assert!(!read(Night { trust: "thin", ..Default::default() }).unwrap().good());
        assert!(!read(Night { trust: "refuted", ..Default::default() }).unwrap().good());
        // Another version, too few points or an ideal slower than the quick laps is no ideal lap
        assert!(read(Night { version: 2, ..Default::default() }).is_none());
        assert!(read(Night { points: 40, ..Default::default() }).is_none());
        assert!(read(Night { ideal: 63.0, ..Default::default() }).is_none());
        assert!(IdealLap::parse(&json!({"version": 1})).is_none());
        // Two clocks too far apart are not used to scale
        assert!(near(read(Night { clock: 80.0, ..Default::default() }).unwrap().quick_lap_time, 62.0, 0.01));
    }
}
