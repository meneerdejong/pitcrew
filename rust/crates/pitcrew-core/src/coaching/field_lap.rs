//! Port of `Coaching/FieldLap.cs`.

use serde_json::Value;

/// The fastest corners of every driver with this car on this track, joined into one lap by the archive's night
/// (Server/tools/archive/combined_lap.py, 12 November 2026): the same lap as `CombinedLap`, made of all drivers' laps
/// instead of the player's own. Read from %LOCALAPPDATA%\PitCrew\Reference\combined\, beside the reference laps and
/// under the same file names; other players get it from the server with the reference lap (ReferenceFiles.Store).
///
/// It holds no names: drivers are numbers. Coaches use it only when the night calls it 'good' ([`good`](Self::good)):
/// not when a piece has a single pass ('thin'), and not when a quicker lap is known than the pieces add up to
/// ('behind': a lap without telemetry in the archive).
#[derive(Debug, Clone, PartialEq)]
pub struct FieldLap {
    /// Metres along the lap, rising.
    dist: Vec<f32>,
    /// m/s.
    speed: Vec<f32>,
    /// From seconds along the points to seconds on the game's clock.
    scale: f32,
    /// The combined lap (s, the game's clock).
    pub lap_time: f32,
    /// The best single lap among the laps it is made of.
    pub best_lap_time: f32,
    /// How many drivers' laps it was chosen from, and how many of them it is made of.
    pub drivers: i32,
    pub drivers_used: i32,
    pub laps: i32,
    /// "good", "thin" or "behind" (see the type).
    pub trust: String,
    pub track_length: f32,
    /// The pieces the night cut the lap in (its own borders, on the same ten-metre grid as `GridLap`).
    pub pieces: Vec<FieldPiece>,
}

/// One piece of the night's combined lap: from where to where (m along the lap, on the ten-metre grid; `to` before
/// `from` is across the line), the seconds it takes in the combined lap (its pass and what its joins add), and the
/// driver it came from as a number.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct FieldPiece {
    pub from: f32,
    pub to: f32,
    pub time: f32,
    pub driver: i32,
}

/// A number of an object as a float, NaN when it is missing, no number or not finite (the `F` of the C# readers).
pub(crate) fn number(e: &Value, key: &str) -> f32 {
    match e.as_object().and_then(|o| o.get(key)).and_then(Value::as_f64) {
        Some(v) if (v as f32).is_finite() => v as f32,
        _ => f32::NAN,
    }
}

/// A count out of a number: 0 when it is missing.
fn count(f: f32) -> i32 {
    if f.is_nan() {
        0
    } else {
        f as i32
    }
}

impl FieldLap {
    pub fn gain(&self) -> f32 {
        (self.best_lap_time - self.lap_time).max(0.0)
    }

    pub fn good(&self) -> bool {
        self.trust == "good"
    }

    pub fn points(&self) -> usize {
        self.dist.len()
    }

    /// The night's file for one car and track, or `None` when it is not one.
    pub fn parse(root: &Value) -> Option<FieldLap> {
        if !root.is_object() || number(root, "version") != 1.0 {
            return None;
        }
        let points = root.get("points")?.as_array()?;
        let (combined, best) = (number(root, "combined_lap"), number(root, "best_lap"));
        if !(combined > 0.0) || !(best > 0.0) || combined > best * 1.0005 {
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
        let n = dist.len();
        let mut length = number(root, "track_length");
        // The night's last point lies on the line itself when the track is a whole number of ten metres long
        if !(length >= dist[n - 1]) {
            length = dist[n - 1] + (dist[n - 1] - dist[0]) / (n - 1) as f32;
        }
        // The pieces are timed on the laps' own clocks; along the points the same lap takes a little longer or shorter
        // (a speed is not a clock). The lap time sets the scale, so a stretch of it reads in the game's seconds.
        let mut along = 0.0f64;
        for i in 0..n - 1 {
            along += (dist[i + 1] - dist[i]) as f64 / (0.5 * (speed[i] + speed[i + 1]) as f64).max(1.0);
        }
        along += (length - dist[n - 1] + dist[0]) as f64 / (0.5 * (speed[n - 1] + speed[0]) as f64).max(1.0);
        let scale = if along > 0.0 { (combined as f64 / along) as f32 } else { 1.0 };
        if scale < 0.9 || scale > 1.1 {
            return None; // the points are not this lap
        }
        let trust = root.get("trust").and_then(Value::as_str).unwrap_or("").to_string();
        let mut pieces = Vec::new();
        if let Some(list) = root.get("pieces").and_then(Value::as_array) {
            for p in list {
                let (from, to, time, join) = (number(p, "from"), number(p, "to"), number(p, "time"), number(p, "join"));
                if from.is_nan() || to.is_nan() || !(time > 0.0) || from < 0.0 || to < 0.0 || pieces.len() >= 200 {
                    continue;
                }
                pieces.push(FieldPiece { from, to, time: time + if join > 0.0 { join } else { 0.0 }, driver: count(number(p, "driver")) });
            }
        }
        Some(FieldLap {
            dist,
            speed,
            scale,
            lap_time: combined,
            best_lap_time: best,
            drivers: count(number(root, "drivers")),
            drivers_used: count(number(root, "drivers_used")),
            laps: count(number(root, "laps")),
            trust,
            track_length: length,
            pieces,
        })
    }

    /// The speed at a place on the lap (m/s), between the night's points.
    pub fn speed_at(&self, lap_distance: f32) -> f32 {
        speed_between(&self.dist, &self.speed, wrap(self.track_length, lap_distance))
    }

    /// The seconds the combined lap takes from one place to another (m along the lap), on the game's clock. `to` at or
    /// before `from` means across the start line. Walked in steps of five metres at most.
    pub fn time_between(&self, from: f32, to: f32) -> f32 {
        let from = wrap(self.track_length, from);
        let to = wrap(self.track_length, to);
        let mut span = to - from;
        if span <= 0.0 {
            span += self.track_length;
        }
        let steps = ((span / 5.0).ceil() as i32).clamp(1, 20000);
        let step = span / steps as f32;
        let mut seconds = 0.0f64;
        let mut before = self.speed_at(from);
        for i in 1..=steps {
            let now = self.speed_at(from + i as f32 * step);
            seconds += step as f64 / (0.5 * (before + now) as f64).max(1.0);
            before = now;
        }
        seconds as f32 * self.scale
    }
}

/// A place on a lap of this length: 0 up to the length. As it is without a length.
pub(crate) fn wrap(track_length: f32, lap_distance: f32) -> f32 {
    if track_length <= 0.0 || lap_distance.is_nan() {
        return lap_distance;
    }
    let d = lap_distance % track_length;
    if d < 0.0 {
        d + track_length
    } else {
        d
    }
}

/// The speed at `d` in a list of points (rising distances): straight between two points, the first or the last
/// outside them.
pub(crate) fn speed_between(dist: &[f32], speed: &[f32], d: f32) -> f32 {
    let n = dist.len();
    if d <= dist[0] {
        return speed[0];
    }
    if d >= dist[n - 1] {
        return speed[n - 1];
    }
    // The first point at or past d (Array.BinarySearch)
    let hi = dist.partition_point(|&x| x < d);
    if hi >= n {
        // No order to be found (d is NaN): the C# search ends past the last point it compares with
        return speed[n - 1];
    }
    if dist[hi] == d {
        return speed[hi];
    }
    let share = (d - dist[hi - 1]) / (dist[hi] - dist[hi - 1]);
    speed[hi - 1] + (speed[hi] - speed[hi - 1]) * share
}

#[cfg(test)]
mod tests {
    //! tools/combined-lap-test: the night's file, as the app reads it.
    use super::*;
    use serde_json::json;

    const SIZE: usize = 201;

    fn file(combined: f64, best: f64, trust: &str, points: usize) -> Value {
        json!({
            "version": 1, "game": "Sim", "track": "Spa", "variation": "GP", "car": "GT3", "track_length": 2000.0, "trust": trust,
            "combined_lap": combined, "best_lap": best, "gain": best - combined, "drivers": 3, "drivers_used": 2, "laps": 40, "bin_m": 10,
            "pieces": [
                {"from": 370, "to": 970, "time": 12.0, "join": 0.01, "driver": 1},
                {"from": 970, "to": 1570, "time": 13.0, "join": 0.0, "driver": 2},
                {"from": 1570, "to": 370, "time": 15.0, "join": 0.0, "driver": 1}
            ],
            "points": (0..points).map(|e| json!({"dist": e * 10, "speed": 180.0})).collect::<Vec<_>>(),
        })
    }

    #[test]
    fn the_nights_file_reads_lap_best_lap_drivers_and_pieces() {
        let field = FieldLap::parse(&file(40.01, 40.8, "good", SIZE)).expect("the night's file");
        assert!(field.good());
        assert_eq!((field.drivers, field.drivers_used, field.laps, field.points()), (3, 2, 40, SIZE));
        assert!((field.lap_time - 40.01).abs() < 1e-3 && (field.gain() - 0.79).abs() < 1e-3);
        assert_eq!(field.pieces.len(), 3);
        assert!((field.pieces[0].time - 12.01).abs() < 1e-4);
        assert_eq!((field.pieces[2].from, field.pieces[2].to, field.pieces[2].driver), (1570.0, 370.0, 1));
        assert_eq!(field.track_length, 2000.0);
        // A stretch of it reads in the game's seconds (the whole lap is the lap time)
        assert!((field.time_between(0.0, 0.0) - 40.01).abs() < 0.01);
        assert!((field.time_between(500.0, 1500.0) - 20.005).abs() < 0.01);
        assert!((field.time_between(1500.0, 500.0) - 20.005).abs() < 0.01);
        assert!((field.speed_at(725.0) - 50.0).abs() < 1e-3);
        assert!((field.speed_at(-275.0) - 50.0).abs() < 1e-3 && (field.speed_at(2725.0) - 50.0).abs() < 1e-3);
    }

    #[test]
    fn thin_and_behind_are_read_and_not_good() {
        let thin = FieldLap::parse(&file(40.01, 40.8, "thin", SIZE)).unwrap();
        assert!(!thin.good() && thin.trust == "thin");
        assert!(!FieldLap::parse(&file(40.01, 40.8, "behind", SIZE)).unwrap().good());
    }

    #[test]
    fn what_is_not_the_nights_lap_is_no_file() {
        assert!(FieldLap::parse(&file(41.0, 40.8, "good", SIZE)).is_none(), "slower than its best lap");
        assert!(FieldLap::parse(&file(40.01, 40.8, "good", 20)).is_none(), "too few points");
        let mut other = file(40.01, 40.8, "good", SIZE);
        other["version"] = json!(2);
        assert!(FieldLap::parse(&other).is_none(), "another version");
        assert!(FieldLap::parse(&file(80.0, 81.0, "good", SIZE)).is_none(), "points that are not this lap");
        assert!(FieldLap::parse(&json!([1, 2])).is_none());
        let mut no_points = file(40.01, 40.8, "good", SIZE);
        no_points["points"] = json!("none");
        assert!(FieldLap::parse(&no_points).is_none());
    }

    #[test]
    fn points_and_pieces_that_make_no_sense_are_left_out() {
        let mut odd = file(40.01, 40.8, "good", SIZE);
        let points = odd["points"].as_array_mut().unwrap();
        points.insert(5, json!({"dist": 20, "speed": 500.0})); // falls back
        points.insert(9, json!({"dist": 75, "speed": 0.0})); // no speed
        points.insert(12, json!({"dist": 95, "speed": 900.0})); // no car goes that fast
        points.insert(15, json!({"speed": 180.0})); // no place
        points.insert(18, json!("point"));
        odd["pieces"].as_array_mut().unwrap().extend([
            json!({"from": -10, "to": 300, "time": 5.0}),
            json!({"from": 10, "to": 300, "time": 0}),
            json!({"from": 10, "time": 5.0}),
            json!({"from": 10, "to": 300, "time": 5.0, "join": -1.0}),
        ]);
        let field = FieldLap::parse(&odd).unwrap();
        assert_eq!(field.points(), SIZE);
        assert_eq!(field.pieces.len(), 4);
        assert_eq!((field.pieces[3].time, field.pieces[3].driver), (5.0, 0), "a join below nothing adds nothing");
        // Without a track length the lap ends one point's distance past the last point
        let mut open = file(40.01, 40.8, "good", SIZE);
        open.as_object_mut().unwrap().remove("track_length");
        assert_eq!(FieldLap::parse(&open).unwrap().track_length, 2010.0);
    }
}
