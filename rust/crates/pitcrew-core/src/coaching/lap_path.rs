//! Port of `Coaching/LapPath.cs`.

/// The points of one lap as Jack draws and plays them: one run of distance from the line to the line, in metres.
pub struct LapPath;

impl LapPath {
    /// Samples of the previous or next lap go (the distance falls back past the line), and Assetto Corsa's 0..1
    /// positions (recorded before 28 September) become metres along the driven path. Playback reads the lap's length
    /// from its last point: a last sample just past the line made that length zero and the car stood still on Play.
    pub fn clean<T: Clone>(
        points: Vec<T>,
        dist: impl Fn(&T) -> f64,
        pos: impl Fn(&T) -> (f64, f64),
        with_dist: impl Fn(&T, f64) -> T,
    ) -> Vec<T> {
        if points.len() < 10 {
            return points;
        }
        let highest = |part: &[T]| part.iter().map(&dist).fold(f64::NEG_INFINITY, f64::max);
        let lowest = |part: &[T]| part.iter().map(&dist).fold(f64::INFINITY, f64::min);

        let max = highest(&points);
        // Cut wherever the distance falls back: past the line, and back to the garage. AMS2 does not count a lap after
        // a visit to the garage, so one lap number can hold the way in, the way out and whole laps (22 November
        // 2026); cut only at half a lap, as before, they stayed together and were drawn over each other as a filled
        // band.
        let back = if max <= 1.5 { 0.02 } else { 50.0 };
        // (start, count, span)
        let mut runs: Vec<(usize, usize, f64)> = Vec::new();
        let mut start = 0;
        for i in 1..=points.len() {
            if i < points.len() && dist(&points[i]) >= dist(&points[i - 1]) - back {
                continue;
            }
            let part = &points[start..i];
            runs.push((start, i - start, highest(part) - lowest(part)));
            start = i;
        }
        // The run that covers the lap; of runs as long, the quickest (the fewest samples at the game's steady rate):
        // the lap asked for is most often the best one, and a whole lap driven before or after it under the same
        // number is slower.
        let longest = runs.iter().map(|r| r.2).fold(f64::NEG_INFINITY, f64::max);
        let mut pick = None;
        for r in runs.iter().filter(|r| r.2 >= longest * 0.95) {
            if pick.map_or(true, |p: (usize, usize, f64)| r.1 < p.1) {
                pick = Some(*r);
            }
        }
        let Some(pick) = pick else {
            return points;
        };
        if pick.1 < 10 {
            return points;
        }
        let mut lap: Vec<T> = if pick.1 == points.len() { points } else { points[pick.0..pick.0 + pick.1].to_vec() };

        let (first, last) = (dist(&lap[0]), dist(&lap[lap.len() - 1]));
        if highest(&lap) <= 1.5 && last - first > 0.5 {
            let mut path = 0.0;
            for i in 1..lap.len() {
                let (ax, az) = pos(&lap[i - 1]);
                let (bx, bz) = pos(&lap[i]);
                path += ((bx - ax) * (bx - ax) + (bz - az) * (bz - az)).sqrt();
            }
            if path > 100.0 {
                let length = path / (last - first);
                lap = lap.iter().map(|p| with_dist(p, dist(p) * length)).collect();
            }
        }
        lap
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Debug, Clone, Copy, PartialEq)]
    struct P {
        d: f64,
        x: f64,
        z: f64,
    }

    fn clean(points: Vec<P>) -> Vec<P> {
        LapPath::clean(points, |p| p.d, |p| (p.x, p.z), |p, d| P { d, ..*p })
    }

    fn run(from: f64, to: f64, step: f64) -> Vec<P> {
        let mut points = Vec::new();
        let mut d = from;
        while d <= to && points.len() < 100_000 {
            points.push(P { d, x: d, z: 0.0 });
            d += step;
        }
        points
    }

    #[test]
    fn samples_of_the_lap_before_and_after_go() {
        // The end of the lap before, the lap, and the first samples of the next
        let mut points = run(4900.0, 5000.0, 10.0);
        points.extend(run(0.0, 5000.0, 10.0));
        points.extend(run(0.0, 30.0, 10.0));
        let lap = clean(points);
        assert_eq!(lap.len(), 501);
        assert_eq!((lap[0].d, lap[500].d), (0.0, 5000.0));
        // A lap in one piece comes back as it is, and so does one too short to say anything about
        let whole = run(0.0, 5000.0, 10.0);
        assert_eq!(clean(whole.clone()), whole);
        let short = run(0.0, 80.0, 10.0);
        assert_eq!(clean(short.clone()), short);
    }

    #[test]
    fn of_two_whole_laps_under_one_number_the_quicker_is_kept() {
        // AMS2 after a visit to the garage: the way out, a slow lap (more samples) and a quick one
        let mut points = run(3000.0, 5000.0, 10.0);
        points.extend(run(0.0, 5000.0, 8.0));
        points.extend(run(0.0, 5000.0, 10.0));
        let lap = clean(points);
        assert_eq!(lap.len(), 501, "the quick lap has the fewest samples");
        // A small step back inside a lap (a spin) is not a cut
        let mut spin = run(0.0, 2000.0, 10.0);
        spin.extend(run(1970.0, 5000.0, 10.0));
        assert_eq!(clean(spin.clone()).len(), spin.len());
    }

    #[test]
    fn positions_from_zero_to_one_become_metres_along_the_driven_path() {
        // Assetto Corsa before 28 September: the distance is the share of the lap; the car drove 4 km in a line
        let points: Vec<P> = (0..=400).map(|i| P { d: i as f64 / 400.0, x: i as f64 * 10.0, z: 0.0 }).collect();
        let lap = clean(points);
        assert_eq!(lap.len(), 401);
        assert!((lap[400].d - 4000.0).abs() < 1e-6 && (lap[200].d - 2000.0).abs() < 1e-6, "{}", lap[400].d);
        // Without positions (a path of nothing) the shares stay
        let still: Vec<P> = (0..=400).map(|i| P { d: i as f64 / 400.0, x: 0.0, z: 0.0 }).collect();
        assert_eq!(clean(still)[400].d, 1.0);
        // The same with the tail of the lap before in front: cut at a fall of more than 0.02
        let mut with_tail: Vec<P> = (0..20).map(|i| P { d: 0.95 + i as f64 * 0.0025, x: 0.0, z: 0.0 }).collect();
        with_tail.extend((0..=400).map(|i| P { d: i as f64 / 400.0, x: i as f64 * 10.0, z: 0.0 }));
        let lap = clean(with_tail);
        assert_eq!(lap.len(), 401);
        assert!((lap[400].d - 4000.0).abs() < 1e-6);
    }
}
