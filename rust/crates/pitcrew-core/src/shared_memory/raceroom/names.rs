//! Port of `SharedMemory/RaceRoom/RaceRoomNames.cs`.

use std::collections::HashMap;
use std::path::{Path, PathBuf};

/// Car and class names for RaceRoom's numbers. The API gives a car only as model and class ids, and a session is only
/// recorded with a car name: on 26 October 2026 RaceRoom was recognised but no session ever started, so no coach said
/// a word. The game ships the names itself in GameData\General\r3e-data.json (360 cars, 104 classes), next to
/// RRRE64.exe.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct RaceRoomNames {
    cars: HashMap<i32, String>,
    classes: HashMap<i32, String>,
}

impl RaceRoomNames {
    pub fn new(cars: HashMap<i32, String>, classes: HashMap<i32, String>) -> Self {
        Self { cars, classes }
    }

    /// No names: cars and classes go by their number.
    pub fn none() -> Self {
        Self::default()
    }

    pub fn car_count(&self) -> usize {
        self.cars.len()
    }

    pub fn is_unique_car_name(&self, name: &str) -> bool {
        self.cars.values().filter(|car| equals_ignore_case(car, name)).count() == 1
    }

    /// The car's name, or "RaceRoom car 1234" when the file does not have it; "" for no car (-1 in the menus).
    pub fn car(&self, model_id: i32) -> String {
        if model_id < 0 {
            return String::new();
        }
        self.cars.get(&model_id).cloned().unwrap_or_else(|| format!("RaceRoom car {model_id}"))
    }

    pub fn class(&self, class_id: i32) -> String {
        if class_id < 0 {
            return String::new();
        }
        self.classes.get(&class_id).cloned().unwrap_or_else(|| format!("R3E-{class_id}"))
    }

    /// The names from the game's own data file, or [`none`](Self::none) when it cannot be found or read. `log` hears
    /// where they came from, or why not.
    pub fn load(log: impl FnMut(String)) -> Self {
        Self::load_from(candidates(), log)
    }

    /// [`load`](Self::load) over these files, the first that can be read.
    pub(crate) fn load_from(candidates: impl IntoIterator<Item = PathBuf>, mut log: impl FnMut(String)) -> Self {
        for path in candidates {
            if !path.is_file() {
                continue;
            }
            match read(&path) {
                Ok(names) => {
                    log(format!("{} cars, {} classes from {}", names.cars.len(), names.classes.len(), path.display()));
                    return names;
                }
                Err(message) => log(format!("{}: {message}", path.display())),
            }
        }
        log("r3e-data.json not found, cars go by their number".to_owned());
        Self::none()
    }

    /// "cars"/"classes": an object of id -> { "Name": ... }.
    pub(crate) fn names(root: &serde_json::Value, section: &str) -> HashMap<i32, String> {
        let mut result = HashMap::new();
        let Some(items) = root.get(section).and_then(serde_json::Value::as_object) else { return result };
        for (key, item) in items {
            let (Ok(id), Some(text)) = (key.trim().parse::<i32>(), item.get("Name").and_then(serde_json::Value::as_str)) else {
                continue;
            };
            if item.is_object() && !text.is_empty() {
                result.insert(id, text.trim().to_owned());
            }
        }
        result
    }
}

/// The C# `StringComparison.OrdinalIgnoreCase`: character by character, each as its upper case when that is one
/// character.
fn equals_ignore_case(a: &str, b: &str) -> bool {
    fn upper(c: char) -> char {
        let mut mapped = c.to_uppercase();
        match (mapped.next(), mapped.next()) {
            (Some(single), None) => single,
            _ => c,
        }
    }
    a.chars().map(upper).eq(b.chars().map(upper))
}

fn read(path: &Path) -> Result<RaceRoomNames, String> {
    let bytes = std::fs::read(path).map_err(|error| error.to_string())?;
    let json = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&bytes);
    let root: serde_json::Value = serde_json::from_slice(json).map_err(|error| error.to_string())?;
    Ok(RaceRoomNames::new(RaceRoomNames::names(&root, "cars"), RaceRoomNames::names(&root, "classes")))
}

/// Where r3e-data.json can be, in the order to try.
fn candidates() -> Vec<PathBuf> {
    let mut paths = Vec::new();
    // Next to the running game first: a Steam library on another drive
    for process in super::PROCESS_NAMES {
        if let Some(dir) = platform::running_exe(process).as_deref().and_then(Path::parent) {
            paths.push(dir.join("GameData").join("General").join("r3e-data.json"));
            paths.push(dir.join("..").join("GameData").join("General").join("r3e-data.json"));
        }
    }
    if let Some(programs) = platform::program_files_x86() {
        paths.push(
            programs
                .join("Steam")
                .join("steamapps")
                .join("common")
                .join("raceroom racing experience")
                .join("Game")
                .join("GameData")
                .join("General")
                .join("r3e-data.json"),
        );
    }
    paths
}

#[cfg(windows)]
mod platform {
    use std::path::PathBuf;
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::Threading::{OpenProcess, QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION};

    /// More processes than any PC runs: the walk stops here whatever Windows answers.
    const MAX_PROCESSES: usize = 65_536;
    /// The longest path Windows gives, in UTF-16 units.
    const MAX_PATH_UNITS: usize = 32_768;

    /// The exe of the first running process with this name (without .exe, any case): the C#
    /// `Process.GetProcessesByName(name).FirstOrDefault()?.MainModule?.FileName`. `None` when it is not running or
    /// may not be asked.
    pub fn running_exe(process_name: &str) -> Option<PathBuf> {
        let pid = process_id(process_name)?;
        // SAFETY: asks for a handle with the least rights that give the image name; no pointers are passed.
        let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
        if handle.is_null() {
            return None;
        }
        let mut buffer = vec![0u16; MAX_PATH_UNITS];
        let mut length = buffer.len() as u32;
        // SAFETY: `handle` is the valid process handle from above; `buffer` is writable for `length` UTF-16 units
        // and `length` is a writable u32 that receives how many were written.
        let ok = unsafe { QueryFullProcessImageNameW(handle, 0, buffer.as_mut_ptr(), &mut length) } != 0;
        // SAFETY: closes the handle opened above, once.
        unsafe { CloseHandle(handle) };
        if !ok || length as usize > buffer.len() {
            return None;
        }
        Some(PathBuf::from(String::from_utf16_lossy(&buffer[..length as usize])))
    }

    fn process_id(process_name: &str) -> Option<u32> {
        let wanted = format!("{process_name}.exe");
        // SAFETY: asks Windows for a snapshot of the process list; no pointers are passed.
        let snapshot = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
        if snapshot == INVALID_HANDLE_VALUE {
            return None;
        }
        // SAFETY: an all-zero PROCESSENTRY32W is a valid value of this plain C struct.
        let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
        entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
        let mut found = None;
        // SAFETY: `snapshot` is the valid handle from above and `entry` is writable with its size filled in.
        let mut more = unsafe { Process32FirstW(snapshot, &mut entry) } != 0;
        let mut seen = 0;
        while more && seen < MAX_PROCESSES {
            let len = entry.szExeFile.iter().position(|&c| c == 0).unwrap_or(entry.szExeFile.len());
            let file = String::from_utf16_lossy(&entry.szExeFile[..len]);
            if file.eq_ignore_ascii_case(&wanted) || file.eq_ignore_ascii_case(process_name) {
                found = Some(entry.th32ProcessID);
                break;
            }
            seen += 1;
            // SAFETY: as for Process32FirstW.
            more = unsafe { Process32NextW(snapshot, &mut entry) } != 0;
        }
        // SAFETY: closes the snapshot handle made above, once.
        unsafe { CloseHandle(snapshot) };
        found
    }

    /// The C# `SpecialFolder.ProgramFilesX86`.
    pub fn program_files_x86() -> Option<PathBuf> {
        std::env::var_os("ProgramFiles(x86)").filter(|folder| !folder.is_empty()).map(PathBuf::from)
    }
}

#[cfg(not(windows))]
mod platform {
    use std::path::PathBuf;

    // TODO(port): under Proton the game's process is "RRRE64.exe" inside Wine, which the C# never finds by name
    // either, and there is no "Program Files (x86)": on Linux the names are not found and cars go by their number,
    // as in the C#. The file is in the Steam library (crate::install::steam_library) under
    // steamapps/common/raceroom racing experience/Game/GameData/General.
    pub fn running_exe(_process_name: &str) -> Option<PathBuf> {
        None
    }

    pub fn program_files_x86() -> Option<PathBuf> {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;

    #[test]
    fn a_number_without_a_name_still_names_the_car() {
        let names = RaceRoomNames::new(
            HashMap::from([(252, "Aquila CR1 Sports GT".to_owned()), (7, "aquila cr1 sports gt".to_owned()), (9, "Saleen S7R".to_owned())]),
            HashMap::from([(255, "GTR 3".to_owned())]),
        );
        assert_eq!(names.car(252), "Aquila CR1 Sports GT");
        assert_eq!(names.car(1234), "RaceRoom car 1234");
        assert_eq!(names.car(-1), "");
        assert_eq!(names.class(255), "GTR 3");
        assert_eq!(names.class(100), "R3E-100");
        assert_eq!(names.class(-1), "");
        assert_eq!(names.car_count(), 3);
        assert!(names.is_unique_car_name("SALEEN s7r"));
        assert!(!names.is_unique_car_name("Aquila CR1 Sports GT"));
        assert!(!names.is_unique_car_name("No such car"));
        assert_eq!(RaceRoomNames::none().car(5), "RaceRoom car 5");
    }

    #[test]
    fn sections_are_objects_of_id_to_name() {
        let root: serde_json::Value = serde_json::from_str(
            r#"{ "cars": { "252": { "Name": " Aquila CR1 Sports GT ", "Class": 255 }, "x": { "Name": "no id" },
                           "3": { "Name": "" }, "4": { "Name": 5 }, "5": "text", "6": { "name": "wrong case" }, " 8 ": { "Name": "Eight" } },
                 "classes": [1, 2] }"#,
        )
        .unwrap();
        let cars = RaceRoomNames::names(&root, "cars");
        assert_eq!(cars, HashMap::from([(252, "Aquila CR1 Sports GT".to_owned()), (8, "Eight".to_owned())]));
        assert!(RaceRoomNames::names(&root, "classes").is_empty());
        assert!(RaceRoomNames::names(&root, "absent").is_empty());
    }

    #[test]
    fn the_first_readable_file_gives_the_names() {
        let dir = TestDir::new("r3e-names");
        let broken = dir.file("broken/r3e-data.json", b"{ not json");
        let good = dir.file(
            "good/r3e-data.json",
            b"\xEF\xBB\xBF{ \"cars\": { \"1\": { \"Name\": \"One\" } }, \"classes\": { \"2\": { \"Name\": \"Two\" }, \"3\": { \"Name\": \"Three\" } } }",
        );
        let mut notes = Vec::new();
        let names = RaceRoomNames::load_from(
            [dir.path().join("absent.json"), dir.path().to_path_buf(), broken.clone(), good.clone()],
            |note| notes.push(note),
        );
        assert_eq!((names.car(1).as_str(), names.class(3).as_str()), ("One", "Three"));
        assert_eq!(notes.len(), 2);
        assert!(notes[0].starts_with(&format!("{}: ", broken.display())), "{}", notes[0]);
        assert_eq!(notes[1], format!("1 cars, 2 classes from {}", good.display()));

        let mut notes = Vec::new();
        let names = RaceRoomNames::load_from([dir.path().join("absent.json")], |note| notes.push(note));
        assert_eq!(names, RaceRoomNames::none());
        assert_eq!(notes, ["r3e-data.json not found, cars go by their number"]);
    }

    #[cfg(windows)]
    #[test]
    fn the_running_test_has_an_exe_and_a_made_up_game_has_none() {
        let own = std::env::current_exe().unwrap();
        let name = own.file_stem().unwrap().to_string_lossy().into_owned();
        let found = platform::running_exe(&name).expect("the test's own process");
        assert_eq!(found.file_name(), own.file_name());
        assert!(platform::running_exe("PitCrewRust no such game").is_none());
    }
}
