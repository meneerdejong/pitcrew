//! Port of the part of `ReferenceLap.cs` that needs no server: reading the laps the night made (`Load`, `LoadIdeal`,
//! `LoadCombined`, `LoadTrackVerdicts`) and `RivalLap`. The index and the two fetches from the server are in
//! `api::reference_lap`; the methods here are on that same [`ReferenceLapStore`], with its [`ReferenceLapInfo`].
//!
//! The C# keeps the JSON document of a lap open as long as its points are used; here [`ReferenceLap`] owns the
//! points.

use super::text::max;
use crate::api::{ReferenceLapInfo, ReferenceLapStore};
use crate::storage::dotnet::debug_line;
use pitcrew_core::championship::dotnet::eq_ignore_case;
use pitcrew_core::coaching::{CoachSample, FieldLap, IdealLap, ReferenceFiles, TrackVerdicts};
use serde_json::Value;
use std::path::{Path, PathBuf};

/// A reference lap with its points.
#[derive(Debug, Clone, PartialEq)]
pub struct ReferenceLap {
    pub info: ReferenceLapInfo,
    pub points: Vec<Value>,
}

/// `Path.Combine(folder, kind, file.Replace('/', Path.DirectorySeparatorChar))`.
fn file_under(folder: &Path, kind: &str, file: &str) -> PathBuf {
    let mut path = folder.join(kind);
    for part in file.split('/') {
        path.push(part);
    }
    path
}

/// `JsonDocument.Parse(File.ReadAllText(path))`, with what went wrong as a text.
fn read_json(path: &Path) -> Result<Value, String> {
    let bytes = std::fs::read(path).map_err(|e| e.to_string())?;
    let text = String::from_utf8_lossy(&bytes);
    serde_json::from_str(text.trim_start_matches('\u{feff}')).map_err(|e| e.to_string())
}

impl ReferenceLapStore {
    /// The lap's points, read from its file; `None` when the file is missing or broken.
    pub fn load(&self, info: &ReferenceLapInfo) -> Option<ReferenceLap> {
        let path = file_under(self.folder(), "laps", &info.file);
        match read_json(&path) {
            Ok(root) => match root.get("points") {
                Some(Value::Array(points)) => Some(ReferenceLap { info: info.clone(), points: points.clone() }),
                _ => None,
            },
            Err(e) => {
                debug_line(&format!("[ReferenceLap] {}: {e}", path.display()));
                None
            }
        }
    }

    /// The lap the car's measured limits allow on this reference lap's line ([`IdealLap`]): the night writes it under
    /// `ideal/` with the same file name as the reference lap. `None` when it is not there or does not read.
    pub fn load_ideal(&self, info: &ReferenceLapInfo) -> Option<IdealLap> {
        let path = file_under(self.folder(), "ideal", &info.file);
        if !path.is_file() {
            return None;
        }
        match read_json(&path) {
            Ok(root) => IdealLap::parse(&root),
            Err(e) => {
                debug_line(&format!("[IdealLap] {}: {e}", path.display()));
                None
            }
        }
    }

    /// The lap made of every driver's fastest corners with this car on this track ([`FieldLap`]): the night writes
    /// it under `combined/` with the same file name as the reference lap. `None` when it is not there or does not
    /// read.
    pub fn load_combined(&self, info: &ReferenceLapInfo) -> Option<FieldLap> {
        let path = file_under(self.folder(), "combined", &info.file);
        if !path.is_file() {
            return None;
        }
        match read_json(&path) {
            Ok(root) => FieldLap::parse(&root),
            Err(e) => {
                debug_line(&format!("[FieldLap] {}: {e}", path.display()));
                None
            }
        }
    }

    /// Where this game takes the lap on this track and layout ([`TrackVerdicts`]): the night writes it under
    /// `track-limits/`, one file per game, track and layout (no car), listed in `track-limits/index.json` by the
    /// names the game gives. `None` when the night has none for this layout or it does not read. Names are compared
    /// without regard to case; a layout that is not listed falls back to the only layout there is for this track.
    /// The server does not hand these out yet: they are only on a PC whose folder holds the night's own files.
    pub fn load_track_verdicts(&self, game: &str, track: &str, variation: &str) -> Option<TrackVerdicts> {
        let index = self.folder().join("track-limits").join("index.json");
        let read = || -> Result<Option<TrackVerdicts>, String> {
            if track.trim().is_empty() || !index.is_file() {
                return Ok(None);
            }
            let Some(file) = match_layout(&read_json(&index)?, game, track, variation) else { return Ok(None) };
            if !ReferenceFiles::safe_relative(&file) {
                return Ok(None);
            }
            let path = file_under(self.folder(), "track-limits", &file);
            if !path.is_file() {
                return Ok(None);
            }
            Ok(TrackVerdicts::parse(&read_json(&path)?))
        };
        match read() {
            Ok(verdicts) => verdicts,
            Err(e) => {
                debug_line(&format!("[TrackVerdicts] {}: {e}", index.display()));
                None
            }
        }
    }
}

/// The file of a layout in `track-limits/index.json`, or `None` (see [`ReferenceLapStore::load_track_verdicts`]).
pub(crate) fn match_layout(root: &Value, game: &str, track: &str, variation: &str) -> Option<String> {
    let layouts = root.as_object()?.get("layouts")?.as_array()?;
    let same = |a: &str, b: &str| eq_ignore_case(a.trim(), b.trim());
    let mut of_track: Vec<(&str, &str)> = Vec::new();
    for e in layouts {
        if !e.is_object() {
            continue;
        }
        let s = |key: &str| e.get(key).and_then(Value::as_str).unwrap_or("");
        if same(s("game"), game) && same(s("track"), track) && !s("file").is_empty() {
            of_track.push((s("variation"), s("file")));
        }
    }
    if let Some((_, file)) = of_track.iter().find(|(layout, _)| same(layout, variation)) {
        return Some(file.to_string());
    }
    if of_track.len() == 1 {
        Some(of_track[0].1.to_string())
    } else {
        None
    }
}

/// A lap of points (the server's fastest-lap route, or a reference lap from the archive) as the samples Jack's
/// corner coach measures: lap distance, time, speed and inputs in the order driven.
pub struct RivalLap;

struct RawPoint {
    d: f32,
    t: f32,
    v: f32,
    thr: f32,
    brk: f32,
    str: f32,
    gear: i32,
    x: f32,
    z: f32,
}

impl RivalLap {
    /// The points as samples for the corner coach, in the order driven. `None` when they do not cover the lap (90%
    /// of the track length). Keys: dist (m), speed (km/h), t, b, s (inputs), g (gear), x, z (position), lt (lap
    /// time, optional). A point that is no object counts as one without a place and is left out (the C# throws
    /// there).
    pub fn samples(points: &[Value], lap_time: f32, track_length: f32) -> Option<Vec<CoachSample>> {
        fn f(p: &Value, key: &str) -> f32 {
            match p.get(key) {
                Some(Value::Number(n)) => n.as_f64().map_or(f32::NAN, |v| v as f32),
                _ => f32::NAN,
            }
        }
        let or_zero = |v: f32| if v.is_nan() { 0.0 } else { v };
        let mut raw: Vec<RawPoint> = Vec::new();
        for p in points {
            let (d, x, z) = (f(p, "dist"), f(p, "x"), f(p, "z"));
            if d.is_nan() || x.is_nan() || z.is_nan() {
                continue;
            }
            if raw.last().is_some_and(|last| d <= last.d) {
                continue; // a point that does not move forward
            }
            let g = f(p, "g");
            raw.push(RawPoint {
                d,
                t: f(p, "lt"),
                v: max(0.0, f(p, "speed")) / 3.6,
                thr: f(p, "t"),
                brk: f(p, "b"),
                str: f(p, "s"),
                gear: if g.is_nan() { 0 } else { g as i32 },
                x,
                z,
            });
        }
        let (first, last) = (raw.first()?, raw.last()?);
        if raw.len() < 50 || track_length <= 0.0 || last.d - first.d < track_length * 0.9 || lap_time <= 0.0 {
            return None;
        }

        // Lap time per point: the server's when it sends one, otherwise distance over the mean speed of each step,
        // scaled so the lap ends at its lap time.
        let mut times = vec![0f32; raw.len()];
        // (A lap time that runs backwards, the previous lap's clock on the first point, is no use: then from the
        // speed.)
        if raw.iter().all(|r| !r.t.is_nan()) && raw.windows(2).all(|pair| pair[1].t >= pair[0].t) {
            for (time, r) in times.iter_mut().zip(&raw) {
                *time = r.t;
            }
        } else {
            times[0] = raw[0].d / max(raw[0].v, 5.0);
            for i in 1..raw.len() {
                times[i] = times[i - 1] + (raw[i].d - raw[i - 1].d) / max((raw[i].v + raw[i - 1].v) / 2.0, 1.0);
            }
            let end = times[raw.len() - 1] + max(0.0, track_length - last.d) / max(last.v, 5.0);
            let scale = if end > 0.0 { lap_time / end } else { 1.0 };
            for time in &mut times {
                *time *= scale;
            }
        }

        Some(
            raw.iter()
                .zip(&times)
                .map(|(r, time)| {
                    CoachSample::new(r.d, *time, r.v, or_zero(r.thr), or_zero(r.brk), or_zero(r.str), r.gear, r.x, r.z, false, false)
                })
                .collect(),
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn a_layout_is_found_by_name_or_as_the_only_one() {
        let index = json!({ "layouts": [
            { "game": "AMS2", "track": "Spa", "variation": "GP", "file": "ams2/spa-gp.json" },
            { "game": "AMS2", "track": "Spa", "variation": "Historic", "file": "ams2/spa-h.json" },
            { "game": "AMS2", "track": "Monza", "variation": "GP", "file": "ams2/monza.json" },
            { "game": "AMS2", "track": "Imola", "variation": "GP" },
            7
        ]});
        assert_eq!(match_layout(&index, "ams2", " SPA ", "historic").as_deref(), Some("ams2/spa-h.json"));
        assert_eq!(match_layout(&index, "AMS2", "Spa", "Other"), None, "two layouts: no guess");
        assert_eq!(match_layout(&index, "AMS2", "Monza", "Other").as_deref(), Some("ams2/monza.json"));
        assert_eq!(match_layout(&index, "AMS2", "Imola", "GP"), None);
        assert_eq!(match_layout(&json!([]), "AMS2", "Spa", "GP"), None);
        assert_eq!(match_layout(&json!({ "layouts": {} }), "AMS2", "Spa", "GP"), None);
    }

    #[test]
    fn points_without_a_clock_get_their_time_from_the_speed() {
        // 60 points of 100 m at 180 km/h (50 m/s) on a track of 6 km: two seconds a point, scaled to the lap time
        let points: Vec<Value> =
            (0..60).map(|i| json!({ "dist": i as f32 * 100.0, "speed": 180.0, "x": i, "z": 0, "t": 1.0, "g": 4.0 })).collect();
        let lap = RivalLap::samples(&points, 120.0, 6000.0).unwrap();
        assert_eq!(lap.len(), 60);
        assert_eq!((lap[0].lap_time, lap[0].speed, lap[0].gear, lap[0].throttle, lap[0].brake), (0.0, 50.0, 4, 1.0, 0.0));
        assert!((lap[59].lap_time - 118.0).abs() < 1e-3);
        assert!(RivalLap::samples(&points, 120.0, 0.0).is_none());
        assert!(RivalLap::samples(&points, 0.0, 6000.0).is_none());
        assert!(RivalLap::samples(&points[..49], 120.0, 4000.0).is_none());
        assert!(RivalLap::samples(&points, 120.0, 7000.0).is_none(), "under 90 % of the track");
        // With the server's clock on every point, that clock counts
        let timed: Vec<Value> = (0..60).map(|i| json!({ "dist": i * 100, "speed": 180.0, "x": i, "z": 0, "lt": i as f32 * 2.5 })).collect();
        assert_eq!(RivalLap::samples(&timed, 120.0, 6000.0).unwrap()[10].lap_time, 25.0);
    }
}
