//! Port of the server side of `ReferenceLap.cs`: `ReferenceLapStore` with its index (`All`, `Find`) and the two
//! fetches from the server (`SyncAsync`, `SyncCarLimitsAsync`). Reading the laps themselves (`Load`, `LoadIdeal`,
//! `LoadCombined`, `LoadTrackVerdicts`) and `RivalLap` use no server and are not in this module.
//!
//! The reference lap per game, track, layout and car: the fastest tenth of all dry laps folded into one lap, made
//! each night by the archive. Read from [`ReferenceLapStore::default_folder`]: laps/index.json lists the laps, each
//! lap is its own JSON file. On the owner's game PC that folder is a junction to the archive; without the folder
//! there is nothing to find and the app goes on as before.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, SystemTime};

use serde_json::Value;

use pitcrew_core::coaching::ReferenceFiles;

use super::client::PitCrewApiClient;

/// One entry of the index: what the lap is made of, and where its points are.
#[derive(Debug, Clone, PartialEq)]
pub struct ReferenceLapInfo {
    pub game: String,
    pub track: String,
    pub variation: String,
    pub car: String,
    pub laps: i32,
    pub fast_laps: i32,
    pub drivers: i32,
    pub lap_time: f32,
    pub best_lap: f32,
    pub file: String,
    pub points: i32,
}

#[derive(Default)]
struct Kept {
    index_stamp: Option<SystemTime>,
    index: Option<Vec<ReferenceLapInfo>>,
    /// What was asked of the server and when (the key in lower case: the C# compares without regard to case), so a
    /// combination it has no lap for is not asked for again every session.
    asked: HashMap<String, SystemTime>,
}

pub struct ReferenceLapStore {
    folder: PathBuf,
    gate: Mutex<Kept>,
}

const ASK_AGAIN_AFTER: Duration = Duration::from_secs(2 * 3600);

fn same(a: &str, b: &str) -> bool {
    a.trim().to_lowercase() == b.trim().to_lowercase()
}

impl ReferenceLapStore {
    /// The reference cache in the current desktop's own data folder.
    pub fn default_folder() -> PathBuf {
        crate::logging::app_log::writable_profile_folder().join("Reference")
    }

    /// `None` (or a folder of blanks): the default folder.
    pub fn new(folder: Option<&Path>) -> Self {
        let folder = match folder {
            Some(folder) if !folder.as_os_str().to_string_lossy().trim().is_empty() => folder.to_path_buf(),
            _ => Self::default_folder(),
        };
        Self { folder, gate: Mutex::new(Kept::default()) }
    }

    pub fn folder(&self) -> &Path {
        &self.folder
    }

    pub fn index_path(&self) -> PathBuf {
        self.folder.join("laps").join("index.json")
    }

    pub fn available(&self) -> bool {
        self.index_path().is_file()
    }

    fn kept(&self) -> std::sync::MutexGuard<'_, Kept> {
        self.gate.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// Every reference lap the index lists; empty without an index. Re-read when the file changed (the night
    /// rewrites it).
    pub fn all(&self) -> Vec<ReferenceLapInfo> {
        let mut kept = self.kept();
        let path = self.index_path();
        if !path.is_file() {
            kept.index = None;
            return Vec::new();
        }
        let stamp = std::fs::metadata(&path).and_then(|m| m.modified()).ok();
        if let (Some(index), true) = (&kept.index, stamp == kept.index_stamp) {
            return index.clone();
        }
        let read = std::fs::read_to_string(&path).ok().and_then(|text| serde_json::from_str::<Value>(text.trim_start_matches('\u{feff}')).ok());
        match read {
            Some(root) => {
                kept.index = Some(Self::parse(&root));
                kept.index_stamp = stamp;
            }
            // Unreadable: nothing, and read again next time
            None => kept.index = Some(Vec::new()),
        }
        kept.index.clone().unwrap_or_default()
    }

    pub(crate) fn parse(root: &Value) -> Vec<ReferenceLapInfo> {
        let mut list = Vec::new();
        let Some(laps) = root.get("laps").and_then(Value::as_array) else { return list };
        for e in laps {
            let s = |key: &str| e.get(key).and_then(Value::as_str).unwrap_or("").to_string();
            let i = |key: &str| e.get(key).and_then(Value::as_i64).and_then(|n| i32::try_from(n).ok()).unwrap_or(0);
            let f = |key: &str| e.get(key).and_then(Value::as_f64).map_or(0.0, |n| n as f32);
            if s("track").is_empty() || s("car").is_empty() || s("file").is_empty() {
                continue;
            }
            list.push(ReferenceLapInfo {
                game: s("game"),
                track: s("track"),
                variation: s("variation"),
                car: s("car"),
                laps: i("laps"),
                fast_laps: i("fast_laps"),
                drivers: i("drivers"),
                lap_time: f("lap_time"),
                best_lap: f("best_lap"),
                file: s("file"),
                points: i("points"),
            });
        }
        list
    }

    /// The reference lap for this combination, or `None`. Names are compared without regard to case; a layout that
    /// is not in the index falls back to the only layout there is for this track and car.
    pub fn find(&self, game: &str, track: &str, variation: &str, car: &str) -> Option<ReferenceLapInfo> {
        Self::match_entry(&self.all(), game, track, variation, car)
    }

    pub(crate) fn match_entry(entries: &[ReferenceLapInfo], game: &str, track: &str, variation: &str, car: &str) -> Option<ReferenceLapInfo> {
        let combo: Vec<&ReferenceLapInfo> = entries.iter().filter(|e| same(&e.game, game) && same(&e.track, track) && same(&e.car, car)).collect();
        if combo.is_empty() {
            return None;
        }
        combo.iter().find(|e| same(&e.variation, variation)).or(if combo.len() == 1 { combo.first() } else { None }).map(|e| (*e).clone())
    }

    /// True when this was asked less than two hours ago; else it is noted as asked now.
    fn asked_lately(&self, key: &str, now: SystemTime) -> bool {
        let mut kept = self.kept();
        let key = key.to_lowercase();
        if let Some(at) = kept.asked.get(&key) {
            // (A clock set back: the C#'s difference is negative, which is less than two hours.)
            if now.duration_since(*at).map_or(true, |since| since < ASK_AGAIN_AFTER) {
                return true;
            }
        }
        kept.asked.insert(key, now);
        false
    }

    /// Fetches the night's reference lap and ideal lap for this car and track from the server into this folder
    /// (/api/reference/lap), when the player is logged in and what is here is missing or a day old. True when
    /// something new was stored. Never on the owner's own PC, where the folder is a link into the archive the night
    /// writes itself. A failure changes nothing: the coaches go on with what is here.
    pub fn sync(&self, api: &PitCrewApiClient, game: &str, track: &str, variation: &str, car: &str) -> bool {
        if !api.is_logged_in() || track.trim().is_empty() || car.trim().is_empty() || ReferenceFiles::is_linked(&self.folder) {
            return false;
        }
        let now = SystemTime::now();
        if self.find(game, track, variation, car).is_some_and(|known| ReferenceFiles::fresh(&self.folder, &known.file, now)) {
            return false;
        }
        if self.asked_lately(&format!("{game}|{track}|{variation}|{car}"), now) {
            return false;
        }
        let Some(answer) = api.get_reference_lap(game, track, variation, car) else { return false };
        ReferenceFiles::store(&self.folder, &answer)
    }

    /// Fetches what every car holds (car-limits.json) from the server into this folder when the copy here is
    /// missing or a day old. True when a new one was stored. Not on the owner's own PC (see [`Self::sync`]). Needs
    /// no login: it is a measurement over all drivers.
    pub fn sync_car_limits(&self, api: &PitCrewApiClient) -> bool {
        let now = SystemTime::now();
        if ReferenceFiles::is_linked(&self.folder) || !ReferenceFiles::car_limits_due(&self.folder, now) {
            return false;
        }
        if self.asked_lately("car-limits", now) {
            return false;
        }
        let Some(json) = api.get_car_limits_json() else { return false };
        ReferenceFiles::store_car_limits(&self.folder, &json)
    }

    /// Refresh the layouts once per freshness period, with the same retry interval as car limits.
    pub fn sync_track_limits(&self, api: &PitCrewApiClient) -> bool {
        let now = SystemTime::now();
        if ReferenceFiles::is_linked(&self.folder)
            || !ReferenceFiles::track_limits_due(&self.folder, now)
            || self.asked_lately("track-limits", now) {
            return false;
        }
        api.get_track_limits_json().is_some_and(|json| ReferenceFiles::store_track_limits(&self.folder, &json))
    }

}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn the_index_is_read_and_matched_without_regard_to_case() {
        let entries = ReferenceLapStore::parse(&json!({ "laps": [
            { "game": "AMS2", "track": "Spa", "variation": "GP", "car": "Porsche 963", "laps": 40, "fast_laps": 4, "drivers": 3,
              "lap_time": 121.5, "best_lap": 120.25, "file": "ams2/spa-gp-963.json", "points": 700 },
            { "game": "AMS2", "track": "Spa", "variation": "Historic", "car": "Porsche 963", "file": "ams2/spa-h-963.json" },
            { "game": "AMS2", "track": "Monza", "variation": "GP", "car": "Porsche 963", "file": "ams2/monza.json" },
            { "game": "AMS2", "track": "", "car": "x", "file": "y" },
            { "game": "AMS2", "track": "Imola", "car": "x" }
        ]}));
        assert_eq!(entries.len(), 3);
        assert_eq!(entries[0].lap_time, 121.5);
        assert_eq!((entries[0].laps, entries[0].fast_laps, entries[0].drivers, entries[0].points), (40, 4, 3, 700));
        let find = |track: &str, variation: &str| ReferenceLapStore::match_entry(&entries, "ams2", track, variation, " porsche 963 ").map(|e| e.file);
        assert_eq!(find("SPA", "gp").as_deref(), Some("ams2/spa-gp-963.json"));
        assert_eq!(find("Spa", "Other"), None, "two layouts: no guess");
        assert_eq!(find("Monza", "Other").as_deref(), Some("ams2/monza.json"), "the only layout");
        assert_eq!(find("Imola", "GP"), None);
        assert!(ReferenceLapStore::parse(&json!({ "laps": 3 })).is_empty());
        assert!(ReferenceLapStore::parse(&json!([])).is_empty());
    }
}
