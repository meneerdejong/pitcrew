//! Port of `Coaching/ReferenceFiles.cs`.

use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

use serde_json::{Map, Value};

/// The player's own Reference folder (%LOCALAPPDATA%\PitCrew\Reference) as a place to keep what the server hands out
/// of the night's work (12 November 2026): per car and track the reference lap and the lap the car's limits allow,
/// and what every car holds. The night makes these on the owner's game PC, where that folder is a link into the
/// archive itself; every other player gets them from the server (/api/reference/lap, /api/reference/car-limits) and
/// they are put here, in the same layout the night uses, so the coaches read them the same way on every PC:
///
/// ```text
///     laps\index.json                               the list of reference laps
///     laps\<game>\<track>\<layout>\<car>.json        a reference lap
///     ideal\<game>\<track>\<layout>\<car>.json       the lap the car's limits allow on it
///     combined\<game>\<track>\<layout>\<car>.json    the lap made of every driver's fastest corners
///     car-limits.json                               what every car holds
/// ```
///
/// The track limits use `track-limits/index.json` and one data file per layout.
///
/// A folder that is a link is never written: there the night is the writer. A file name comes from the server and is
/// checked before anything is written: a relative .json path of plain names, inside the folder.
///
/// The times here are the system's clock (`SystemTime`): they are held against the times files were written at.
/// The server's answer is a `serde_json::Value`; what is kept of it is written out again from that, so the text of a
/// kept file can differ from the server's in the order of its members and the spelling of a number, not in what it
/// says.
pub struct ReferenceFiles;

// The same on every system: what Windows does not allow in a file name is refused on Linux too (the night writes on
// Windows)
const NOT_IN_A_NAME: [char; 9] = ['<', '>', ':', '"', '|', '?', '*', '\\', '/'];

impl ReferenceFiles {
    /// A file this fresh is not asked for again: the night makes new ones once a day.
    pub const FRESH_FOR: Duration = Duration::from_secs(20 * 3600);

    pub const MAX_LAP_BYTES: usize = 2 * 1024 * 1024;
    pub const MAX_LIMITS_BYTES: usize = 8 * 1024 * 1024;

    /// The folder is a link to somewhere else (a junction to the archive): the night writes there, the app only
    /// reads.
    pub fn is_linked(folder: &Path) -> bool {
        match fs::symlink_metadata(folder) {
            Ok(info) => is_reparse_point(&info),
            Err(e) if e.kind() == io::ErrorKind::NotFound => false,
            Err(_) => true, // not sure: do not write
        }
    }

    /// "Game/Track/Layout/Car.json" as the night names a lap: relative, plain names, a .json.
    pub fn safe_relative(file: &str) -> bool {
        if file.trim().is_empty() || file.encode_utf16().count() > 400 || !file.to_lowercase().ends_with(".json") {
            return false;
        }
        let normal = file.replace('\\', "/");
        let parts: Vec<&str> = normal.split('/').collect();
        if parts.is_empty() || parts.len() > 6 {
            return false;
        }
        let last = parts.len() - 1;
        for part in &parts {
            if part.is_empty()
                || *part == "."
                || *part == ".."
                || part.trim() != *part
                || part.ends_with('.') && *part != parts[last]
                || part.contains(NOT_IN_A_NAME)
                || part.chars().any(char::is_control)
            {
                return false;
            }
        }
        true
    }

    /// The reference lap under this name is here and was written less than [`Self::FRESH_FOR`] ago.
    pub fn fresh(folder: &Path, file: &str, now: SystemTime) -> bool {
        if !Self::safe_relative(file) {
            return false;
        }
        let path = join(&folder.join("laps"), file);
        written_at(&path).is_some_and(|at| age(now, at) < Self::FRESH_FOR)
    }

    /// Keeps the server's answer of /api/reference/lap: the lap, the ideal lap and the lap of the fastest corners when
    /// there is one (an old one goes when there is none any more), and the lap's line in the index. False when the
    /// answer holds no lap that can be kept, or the folder is not the app's to write.
    pub fn store(folder: &Path, answer: &Value) -> bool {
        if Self::is_linked(folder) {
            return false;
        }
        let (Some(entry), Some(lap)) =
            (answer.get("entry").filter(|v| v.is_object()), answer.get("lap").filter(|v| v.is_object()))
        else {
            return false;
        };
        if lap.get("points").and_then(Value::as_array).map_or(true, |points| points.len() < 50) {
            return false;
        }
        let text = |key: &str| entry.get(key).and_then(Value::as_str).unwrap_or("").to_string();
        let file = text("file").replace('\\', "/");
        if !Self::safe_relative(&file) || text("track").is_empty() || text("car").is_empty() {
            return false;
        }
        let lap_path = join(&folder.join("laps"), &file);
        let ideal_path = join(&folder.join("ideal"), &file);
        let combined_path = join(&folder.join("combined"), &file);
        if !inside(folder, &lap_path) || !inside(folder, &ideal_path) || !inside(folder, &combined_path) {
            return false;
        }
        let lap_text = lap.to_string();
        if lap_text.len() > Self::MAX_LAP_BYTES {
            return false;
        }
        let written = (|| -> io::Result<()> {
            write_whole(&lap_path, &lap_text)?;
            // The laps that belong to it, each under the same name: kept when the server sent one, and an old one
            // goes when it sent none (the night no longer has it)
            for (key, path) in [("ideal", &ideal_path), ("combined", &combined_path)] {
                let extra =
                    answer.get(key).filter(|v| v.is_object()).map(Value::to_string).filter(|t| t.len() <= Self::MAX_LAP_BYTES);
                match extra {
                    Some(text) => write_whole(path, &text)?,
                    None if path.is_file() => fs::remove_file(path)?,
                    None => {}
                }
            }
            merge_index(&folder.join("laps").join("index.json"), entry, &file)
        })();
        written.is_ok()
    }

    /// Keeps the server's car-limits.json when it is one (an object with cars in it). False otherwise.
    pub fn store_car_limits(folder: &Path, json: &str) -> bool {
        let length = json.encode_utf16().count();
        if Self::is_linked(folder) || length < 20 || length > Self::MAX_LIMITS_BYTES {
            return false;
        }
        let Ok(doc) = serde_json::from_str::<Value>(json) else {
            return false;
        };
        if !doc.is_object() || doc.get("cars").and_then(Value::as_array).map_or(true, |cars| cars.is_empty()) {
            return false;
        }
        write_whole(&folder.join("car-limits.json"), json).is_ok()
    }

    pub fn track_limits_due(folder: &Path, now: SystemTime) -> bool {
        written_at(&folder.join("track-limits").join("index.json"))
            .map_or(true, |at| age(now, at) >= Self::FRESH_FOR)
    }

    /// Keep each layout's verdicts before publishing the list the coach reads.
    pub fn store_track_limits(folder: &Path, json: &str) -> bool {
        if Self::is_linked(folder) || !(20..=Self::MAX_LIMITS_BYTES).contains(&json.len()) {
            return false;
        }
        let Ok(document) = serde_json::from_str::<Value>(json) else { return false };
        let Some(layouts) = document.get("layouts").and_then(Value::as_array) else { return false };
        let root = folder.join("track-limits");
        if Self::is_linked(&root) { return false; }
        let mut index = Vec::new();
        for row in layouts {
            let field = |key| row.get(key).and_then(Value::as_str).unwrap_or("");
            let file = field("file").replace('\\', "/");
            let Some(data) = row.get("data").filter(|d| d.is_object()) else { continue };
            if field("track").is_empty() || !Self::safe_relative(&file) || file.eq_ignore_ascii_case("index.json") { continue; }
            let path = root.join(&file);
            if path.ancestors().take_while(|p| *p != root).any(Self::is_linked) { continue; }
            let text = data.to_string();
            if text.len() > Self::MAX_LAP_BYTES { continue; }
            if write_whole(&path, &text).is_err() { return false; }
            index.push(serde_json::json!({"game":field("game"),"track":field("track"),
                       "variation":field("variation"),"file":file}));
        }
        !index.is_empty() && write_whole(&root.join("index.json"),
            &serde_json::json!({"version":1,"layouts":index}).to_string()).is_ok()
    }

    /// car-limits.json is missing or older than [`Self::FRESH_FOR`].
    pub fn car_limits_due(folder: &Path, now: SystemTime) -> bool {
        written_at(&folder.join("car-limits.json")).map_or(true, |at| age(now, at) >= Self::FRESH_FOR)
    }
}

#[cfg(windows)]
fn is_reparse_point(info: &fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
    info.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

#[cfg(not(windows))]
fn is_reparse_point(info: &fs::Metadata) -> bool {
    info.file_type().is_symlink()
}

/// A relative name of the night ("Game/Track/Layout/Car.json") under a folder.
fn join(folder: &Path, file: &str) -> PathBuf {
    file.split('/').fold(folder.to_path_buf(), |path, part| path.join(part))
}

/// When a file was last written, `None` when it is not there.
fn written_at(path: &Path) -> Option<SystemTime> {
    fs::metadata(path).ok().filter(|m| m.is_file()).and_then(|m| m.modified().ok())
}

/// How long ago `at` was, nothing when it lies ahead of `now`.
fn age(now: SystemTime, at: SystemTime) -> Duration {
    now.duration_since(at).unwrap_or(Duration::ZERO)
}

fn inside(folder: &Path, path: &Path) -> bool {
    let (Ok(root), Ok(full)) = (std::path::absolute(folder), std::path::absolute(path)) else {
        return false;
    };
    let mut root = root.to_string_lossy().trim_end_matches(std::path::MAIN_SEPARATOR).to_uppercase();
    root.push(std::path::MAIN_SEPARATOR);
    full.to_string_lossy().to_uppercase().starts_with(&root)
}

/// First all of it beside the file, then in its place: a reader never sees half a file.
fn write_whole(path: &Path, text: &str) -> io::Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let mut temp = path.as_os_str().to_owned();
    temp.push(".tmp");
    let temp = PathBuf::from(temp);
    fs::write(&temp, text)?;
    fs::rename(&temp, path)
}

/// The lap's line in laps\index.json: put in the place of the line for the same game, track, layout and car, or
/// added.
fn merge_index(index_path: &Path, entry: &Value, file: &str) -> io::Result<()> {
    let mut laps: Vec<Value> = Vec::new();
    if index_path.is_file() {
        // An index that does not read is started again
        if let Ok(Value::Object(mut old)) = serde_json::from_str::<Value>(fs::read_to_string(index_path)?.trim_start_matches('\u{feff}')) {
            if let Some(Value::Array(known)) = old.remove("laps") {
                laps = known;
            }
        }
    }
    let of = |node: &Value, key: &str| node.get(key).and_then(Value::as_str).unwrap_or("").trim().to_uppercase();
    laps.retain(|line| !["game", "track", "variation", "car"].iter().all(|key| of(line, key) == of(entry, key)));
    let mut line = entry.clone();
    if let Some(members) = line.as_object_mut() {
        members.insert("file".to_string(), Value::String(file.to_string()));
    }
    laps.push(line);
    let mut index = Map::new();
    index.insert("laps".to_string(), Value::Array(laps));
    write_whole(index_path, &Value::Object(index).to_string())
}

#[cfg(test)]
mod tests {
    //! tools/reference-sync-test, as far as it is about ReferenceFiles: what is kept and where.
    use super::*;
    use crate::coaching::field_lap::FieldLap;
    use crate::coaching::ideal_lap::IdealLap;
    use serde_json::json;
    use std::sync::atomic::{AtomicU32, Ordering};

    /// A folder of its own for one test, gone when the test is done.
    struct Scratch(PathBuf);

    impl Scratch {
        fn new() -> Scratch {
            static NEXT: AtomicU32 = AtomicU32::new(0);
            let root = std::env::temp_dir().join(format!(
                "pitcrew-rust-reference-{}-{}",
                std::process::id(),
                NEXT.fetch_add(1, Ordering::SeqCst)
            ));
            let _ = fs::remove_dir_all(&root);
            fs::create_dir_all(&root).unwrap();
            Scratch(root)
        }
    }

    impl Drop for Scratch {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    struct Answer {
        car: &'static str,
        ideal: bool,
        points: usize,
        file: Option<&'static str>,
        ideal_lap: f64,
        combined: bool,
    }

    fn answer(car: &'static str) -> Answer {
        Answer { car, ideal: true, points: 60, file: None, ideal_lap: 135.8, combined: true }
    }

    impl Answer {
        fn json(&self) -> Value {
            let car = self.car;
            let file = self.file.map_or(format!("Sim/Spa/GP/{car}.json"), str::to_string);
            let points = |speed: f64| (0..self.points).map(|i| json!({"dist": 50 + 100 * i, "speed": speed})).collect::<Vec<_>>();
            let mut answer = json!({
                "success": true,
                "entry": {"game": "Sim", "track": "Spa", "variation": "GP", "car": car, "laps": 40, "fast_laps": 4, "drivers": 3,
                          "lap_time": 139.7, "best_lap": 139.1, "points": self.points, "file": file},
                "lap": {"game": "Sim", "track": "Spa", "variation": "GP", "car": car, "lap_time": 139.7, "track_length": 6000.0, "bin_m": 100,
                        "points": points(150.0)},
                "ideal": null,
                "combined": null,
            });
            if self.ideal {
                answer["ideal"] = json!({"version": 1, "trust": "good", "ideal_lap": self.ideal_lap, "driven_lap": 139.3, "reference_lap": 139.7,
                    "level": 1.02, "track_length": 6000.0, "corners": [], "points": points(160.0)});
            }
            if self.combined {
                // The lap of every driver's fastest corners (combined_lap.py): 6000 m at 156.07 km/h is 138.4 s
                answer["combined"] = json!({"version": 1, "trust": "good", "combined_lap": 138.4, "best_lap": 139.1, "gain": 0.7, "drivers": 3,
                    "drivers_used": 2, "laps": 40, "track_length": 6000.0,
                    "pieces": [{"from": 380, "to": 2980, "time": 60.2, "join": 0.0, "driver": 1}, {"from": 2980, "to": 380, "time": 78.2, "join": 0.0, "driver": 2}],
                    "points": points(156.07)});
            }
            answer
        }
    }

    fn read(path: &Path) -> Option<Value> {
        serde_json::from_str(&fs::read_to_string(path).ok()?).ok()
    }

    fn index(folder: &Path) -> Vec<Value> {
        read(&folder.join("laps").join("index.json")).and_then(|v| v["laps"].as_array().cloned()).unwrap_or_default()
    }

    fn files_under(folder: &Path) -> usize {
        let Ok(entries) = fs::read_dir(folder) else { return 0 };
        entries.flatten().map(|e| if e.path().is_dir() { files_under(&e.path()) } else { 1 }).sum()
    }

    #[test]
    fn file_names_from_the_server_are_checked() {
        for good in ["Sim/Spa/GP/GT3.json", "Automobilista_2/Spa/Spa_2022/Porsche_911_GT3_R.json", "A\\B\\C\\D.json", "x.json", "X.JSON"] {
            assert!(ReferenceFiles::safe_relative(good), "{good}");
        }
        let long = format!("{}.json", "a".repeat(500));
        for bad in [
            "../x.json", "Sim/../../x.json", "/etc/x.json", "C:/x.json", "C:\\x.json", "Sim/Spa/GP/GT3.txt", "Sim//GT3.json",
            "Sim/Spa/GP/.json/..", "", " ", "Sim/./GT3.json", "Sim/Spa /GT3.json", "a/b/c/d/e/f/g.json", "Sim/Spa/GP/G?T3.json",
            "Sim/Spa./GT3.json", "Sim/Spa/G\tT3.json", long.as_str(),
        ] {
            assert!(!ReferenceFiles::safe_relative(bad), "{bad}");
        }
    }

    #[test]
    fn an_answer_with_a_lap_is_kept_in_the_nights_layout() {
        let scratch = Scratch::new();
        let folder = scratch.0.join("Reference");
        assert!(ReferenceFiles::store(&folder, &answer("GT3").json()));
        // The lap, as the server sent it
        let lap = read(&folder.join("laps").join("Sim").join("Spa").join("GP").join("GT3.json")).expect("the lap");
        assert_eq!(lap, answer("GT3").json()["lap"]);
        assert!(!folder.join("laps").join("Sim").join("Spa").join("GP").join("GT3.json.tmp").exists());
        // Its line in the index
        let lines = index(&folder);
        assert_eq!(lines.len(), 1);
        assert_eq!((lines[0]["file"].as_str(), lines[0]["drivers"].as_i64(), lines[0]["laps"].as_i64()), (Some("Sim/Spa/GP/GT3.json"), Some(3), Some(40)));
        // The lap the car's limits allow, on the game's own clock, and the lap of every driver's fastest corners
        let ideal_path = folder.join("ideal").join("Sim").join("Spa").join("GP").join("GT3.json");
        let combined_path = folder.join("combined").join("Sim").join("Spa").join("GP").join("GT3.json");
        let ideal = IdealLap::parse(&read(&ideal_path).unwrap()).expect("the ideal lap");
        assert!(ideal.good() && ideal.points() == 60 && (ideal.lap_time - 135.8 * 139.7 / 139.3).abs() < 0.01);
        let field = FieldLap::parse(&read(&combined_path).unwrap()).expect("the combined lap");
        assert!(field.good() && (field.drivers, field.drivers_used, field.points()) == (3, 2, 60));
        assert!((field.lap_time - 138.4).abs() < 0.01 && field.pieces.len() == 2 && (field.time_between(0.0, 0.0) - 138.4).abs() < 0.05);
        // A lap just kept is fresh, a day later it is not
        let now = SystemTime::now();
        assert!(ReferenceFiles::fresh(&folder, "Sim/Spa/GP/GT3.json", now));
        assert!(!ReferenceFiles::fresh(&folder, "Sim/Spa/GP/GT3.json", now + Duration::from_secs(21 * 3600)));
        assert!(!ReferenceFiles::fresh(&folder, "Sim/Spa/GP/Cup.json", now) && !ReferenceFiles::fresh(&folder, "../GT3.json", now));

        // Another car is added to the index; the same car again replaces its own line
        assert!(ReferenceFiles::store(&folder, &answer("Cup").json()) && index(&folder).len() == 2);
        assert!(ReferenceFiles::store(&folder, &Answer { ideal_lap: 135.1, ..answer("GT3") }.json()));
        let lines = index(&folder);
        assert_eq!(lines.iter().map(|l| l["car"].as_str().unwrap()).collect::<Vec<_>>(), ["Cup", "GT3"]);
        let newer = IdealLap::parse(&read(&ideal_path).unwrap()).unwrap();
        assert!((newer.lap_time - 135.1 * 139.7 / 139.3).abs() < 0.01);
        // A night that has no ideal lap any more takes the old one away; the lap of the fastest corners stays
        assert!(ReferenceFiles::store(&folder, &Answer { ideal: false, ..answer("GT3") }.json()));
        assert!(!ideal_path.exists() && combined_path.exists() && index(&folder).len() == 2);
        assert!(ReferenceFiles::store(&folder, &Answer { combined: false, ..answer("GT3") }.json()));
        assert!(!combined_path.exists() && index(&folder).len() == 2);

        // What is refused writes nothing
        let before = files_under(&scratch.0);
        assert!(!ReferenceFiles::store(&folder, &Answer { points: 20, ..answer("Kart") }.json()), "a lap of too few points");
        for name in ["../../outside.json", "C:/outside.json", "Sim/Spa/GP/GT3.exe", ""] {
            assert!(!ReferenceFiles::store(&folder, &Answer { file: Some(name), ..answer("Evil") }.json()), "{name}");
        }
        assert!(!ReferenceFiles::store(&folder, &json!({"success": true, "no_data": true})));
        assert!(!ReferenceFiles::store(&folder, &json!([])));
        let mut nameless = answer("GT3").json();
        nameless["entry"]["car"] = json!("");
        assert!(!ReferenceFiles::store(&folder, &nameless));
        assert_eq!(files_under(&scratch.0), before);
        assert!(!scratch.0.join("outside.json").exists());

        // An index that does not read is started again
        fs::write(folder.join("laps").join("index.json"), "not json at all").unwrap();
        assert!(ReferenceFiles::store(&folder, &answer("GT3").json()));
        assert_eq!(index(&folder).len(), 1);
    }

    #[test]
    fn what_every_car_holds_is_kept_when_it_is_a_set() {
        let scratch = Scratch::new();
        let folder = scratch.0.join("Reference");
        let limits = "{\"version\":1,\"generated\":\"2099-01-01T00:00:00Z\",\"cars\":[{\"game\":\"Sim\",\"car\":\"GT3\",\"sessions\":20,\"drivers\":6,\"confidence\":\"high\"}]}";
        let now = SystemTime::now();
        assert!(ReferenceFiles::car_limits_due(&scratch.0.join("empty"), now), "due when there are none");
        assert!(ReferenceFiles::store_car_limits(&folder, limits));
        assert!(!ReferenceFiles::car_limits_due(&folder, now));
        assert!(ReferenceFiles::car_limits_due(&folder, now + Duration::from_secs(21 * 3600)));
        // What is no car-limits file is not kept, and what was there stays as it was written
        assert!(!ReferenceFiles::store_car_limits(&folder, "{\"cars\":[]}"));
        assert!(!ReferenceFiles::store_car_limits(&folder, "{\"cars\":[{\"game\":\"Sim\"},"));
        assert!(!ReferenceFiles::store_car_limits(&folder, "[1,2,3,4,5,6,7,8,9,10]"));
        assert!(!ReferenceFiles::store_car_limits(&folder, "{\"cars\":[1]}"), "too short to be one");
        assert_eq!(fs::read_to_string(folder.join("car-limits.json")).unwrap(), limits);
    }

    #[test]
    fn a_folder_that_is_a_link_is_never_written() {
        let scratch = Scratch::new();
        let (target, link, plain) = (scratch.0.join("archive-reference"), scratch.0.join("LinkedReference"), scratch.0.join("Reference"));
        fs::create_dir_all(&target).unwrap();
        fs::create_dir_all(&plain).unwrap();
        assert!(!ReferenceFiles::is_linked(&plain) && !ReferenceFiles::is_linked(&scratch.0.join("not there")));

        #[cfg(windows)]
        let linked = {
            // A junction needs no privilege, as on the owner's PC
            std::os::windows::fs::symlink_dir(&target, &link).is_ok()
                || std::process::Command::new("cmd.exe")
                    .args(["/c", "mklink", "/J"])
                    .arg(&link)
                    .arg(&target)
                    .output()
                    .is_ok_and(|_| link.exists())
        };
        #[cfg(not(windows))]
        let linked = std::os::unix::fs::symlink(&target, &link).is_ok();
        if !linked {
            eprintln!("a linked folder could not be made here; the check of it is left out");
            return;
        }
        assert!(ReferenceFiles::is_linked(&link));
        assert!(!ReferenceFiles::store(&link, &answer("GT3").json()));
        assert!(!ReferenceFiles::store_car_limits(&link, "{\"version\":1,\"cars\":[{\"game\":\"Sim\",\"car\":\"GT3\"}]}"));
        assert_eq!(fs::read_dir(&target).unwrap().count(), 0);
        // The link goes before the folder is cleared, so nothing is followed into the target
        let _ = fs::remove_dir(&link);
    }
}
