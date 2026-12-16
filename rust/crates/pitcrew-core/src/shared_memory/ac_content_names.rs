//! Port of `SharedMemory/AcContentNames.cs`.
//!
//! The names Assetto Corsa itself shows for a car and a track: "name" in content\cars\<id>\ui\ui_car.json and in
//! content\tracks\<id>\ui\[<layout>\]ui_track.json. Shared memory only gives the folder names, and Fred said those
//! ("tatuusfa1", "doningtonpark2018"). Read once per id; `None` when the game folder or the file is missing (a car of
//! a server that is not installed, a replay on another PC): the C# `Coaching.SpokenNames` then makes the id readable.

use crate::install::{read_text, steam_library};
use regex::Regex;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, MutexGuard, OnceLock};

#[derive(Default)]
struct State {
    /// By the key in upper case: the C# dictionary compares without case.
    cache: HashMap<String, Option<String>>,
    game_folder: Option<PathBuf>,
    searched: bool,
}

fn state() -> MutexGuard<'static, State> {
    static STATE: OnceLock<Mutex<State>> = OnceLock::new();
    STATE.get_or_init(Mutex::default).lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// The Assetto Corsa folder (with acs.exe), found through Steam on first use.
pub fn game_folder() -> Option<PathBuf> {
    let mut state = state();
    if !state.searched {
        state.searched = true;
        state.game_folder =
            steam_library::game_folders(r"steamapps\common\assettocorsa").into_iter().find(|dir| dir.join("acs.exe").is_file());
    }
    state.game_folder.clone()
}

/// Tests set their own folder; the names read so far are forgotten.
pub fn set_game_folder(folder: Option<PathBuf>) {
    let mut state = state();
    state.game_folder = folder;
    state.searched = true;
    state.cache.clear();
}

/// The name the game shows for the car `id`.
pub fn car(id: &str) -> Option<String> {
    if id.trim().is_empty() {
        return None;
    }
    read(&format!("car|{id}"), &["content", "cars", id, "ui", "ui_car.json"])
}

/// The name the game shows for the track `id`: that of the layout when it has its own, else the track's.
pub fn track(id: &str, layout: &str) -> Option<String> {
    if id.trim().is_empty() {
        return None;
    }
    if !layout.trim().is_empty() {
        if let Some(named) = read(&format!("track|{id}|{layout}"), &["content", "tracks", id, "ui", layout, "ui_track.json"]) {
            return Some(named);
        }
    }
    read(&format!("track|{id}"), &["content", "tracks", id, "ui", "ui_track.json"])
}

fn read(key: &str, parts: &[&str]) -> Option<String> {
    let game = game_folder()?;
    let key = key.to_uppercase();
    if let Some(known) = state().cache.get(&key) {
        return known.clone();
    }
    // A folder name that is no path: the id is said
    let name = if parts.iter().any(|part| part.contains('\0')) {
        None
    } else {
        name_in(&parts.iter().fold(game, |path, part| path.join(part)))
    };
    state().cache.insert(key, name.clone());
    name
}

/// "name" of one ui_car.json or ui_track.json; `None` when the file is missing, unreadable or has none.
pub fn name_in(path: &Path) -> Option<String> {
    if !path.is_file() {
        return None;
    }
    // A file that cannot be read: the id is said
    let text = read_text(path).ok()?;
    name_in_text(&text)
}

fn name_in_text(text: &str) -> Option<String> {
    static NAME_FIELD: OnceLock<Regex> = OnceLock::new();
    // The C# parses with trailing commas allowed and comments skipped.
    let parsed = serde_json::from_str::<serde_json::Value>(text)
        .or_else(|_| serde_json::from_str::<serde_json::Value>(&without_comments_and_trailing_commas(text)));
    let name = match parsed {
        Ok(root) => root.as_object().and_then(|object| object.get("name")).and_then(|value| value.as_str()).map(str::to_owned),
        Err(_) => {
            // Kunos' own files are not valid JSON either (a tab inside the description of tatuusfa1): the name alone
            let name_field = NAME_FIELD
                .get_or_init(|| Regex::new(r#""name"\s*:\s*"((?:[^"\\\r\n]|\\.)*)""#).expect("a valid pattern"));
            name_field.captures(text).map(|found| found[1].replace("\\\"", "\""))
        }
    };
    name.map(|name| name.trim().to_owned()).filter(|name| !name.is_empty())
}

/// JSON with its `//` and `/* */` comments taken out and the commas before a `}` or `]` dropped: what
/// System.Text.Json reads with `AllowTrailingCommas` and `CommentHandling.Skip`. Strings are left as they are.
fn without_comments_and_trailing_commas(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut chars = text.chars().peekable();
    let mut in_string = false;
    while let Some(c) = chars.next() {
        if in_string {
            out.push(c);
            match c {
                '\\' => out.extend(chars.next()),
                '"' => in_string = false,
                _ => {}
            }
            continue;
        }
        match c {
            '"' => {
                in_string = true;
                out.push(c);
            }
            '/' if chars.peek() == Some(&'/') => {
                // To the end of the line; the line end itself stays.
                while chars.peek().is_some_and(|&next| next != '\n' && next != '\r') {
                    chars.next();
                }
            }
            '/' if chars.peek() == Some(&'*') => {
                chars.next();
                let mut previous = '\0';
                for next in chars.by_ref() {
                    if previous == '*' && next == '/' {
                        break;
                    }
                    previous = next;
                }
                out.push(' ');
            }
            '}' | ']' => {
                let kept = out.trim_end().len();
                if out[..kept].ends_with(',') {
                    out.truncate(kept - 1);
                }
                out.push(c);
            }
            _ => out.push(c),
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;

    #[test]
    fn the_name_field_of_a_ui_file() {
        assert_eq!(name_in_text(r#"{"name": " Tatuus FA01 ", "brand": "Tatuus"}"#).as_deref(), Some("Tatuus FA01"));
        assert_eq!(name_in_text(r#"{"name": "", "brand": "Tatuus"}"#), None);
        assert_eq!(name_in_text(r#"{"name": 5}"#), None);
        assert_eq!(name_in_text(r#"["name"]"#), None);
        assert_eq!(name_in_text(r#"{"brand": "Tatuus"}"#), None);
        // Escapes are those of JSON.
        assert_eq!(name_in_text(r#"{"name": "Nürburgring \"GP\""}"#).as_deref(), Some("Nürburgring \"GP\""));
    }

    #[test]
    fn trailing_commas_and_comments_are_read_as_the_csharp_reads_them() {
        let text = "{\n  // the car\n  \"name\": \"Lotus /* 49 */ // x\", /* brand */\n  \"tags\": [\"a\", \"b\",],\n}";
        assert_eq!(name_in_text(text).as_deref(), Some("Lotus /* 49 */ // x"));
    }

    #[test]
    fn a_file_that_is_no_json_still_gives_its_name() {
        // A tab inside a string, as in Kunos' own ui_car.json of tatuusfa1.
        let text = "{\n\t\"name\": \"Tatuus \\\"FA01\\\"\",\n\t\"description\": \"fast\tand light\"\n}";
        assert!(serde_json::from_str::<serde_json::Value>(text).is_err());
        assert_eq!(name_in_text(text).as_deref(), Some("Tatuus \"FA01\""));
        assert_eq!(name_in_text("not json at all"), None);
    }

    #[test]
    fn names_come_from_the_game_folder_once_per_id() {
        let dir = TestDir::new("ac-content-names");
        dir.file("content/cars/pitcrew_test_car/ui/ui_car.json", br#"{"name": "Test Car GT3"}"#);
        dir.file("content/tracks/pitcrew_test_track/ui/ui_track.json", br#"{"name": "Test Ring"}"#);
        dir.file("content/tracks/pitcrew_test_track/ui/short/ui_track.json", br#"{"name": "Test Ring Short"}"#);
        // The only test that sets the folder; the readers' tests use ids no game has.
        set_game_folder(Some(dir.path().to_path_buf()));

        assert_eq!(car("pitcrew_test_car").as_deref(), Some("Test Car GT3"));
        assert_eq!(car("PITCREW_TEST_CAR").as_deref(), Some("Test Car GT3"));
        assert_eq!(car("pitcrew_no_such_car"), None);
        assert_eq!(car("  "), None);
        assert_eq!(car("bad\0id"), None);
        assert_eq!(track("pitcrew_test_track", "short").as_deref(), Some("Test Ring Short"));
        assert_eq!(track("pitcrew_test_track", "").as_deref(), Some("Test Ring"));
        // A layout without its own file: the track's name.
        assert_eq!(track("pitcrew_test_track", "long").as_deref(), Some("Test Ring"));
        assert_eq!(track("", "short"), None);

        // Read once: a changed file is not seen until the folder is set again.
        dir.file("content/cars/pitcrew_test_car/ui/ui_car.json", br#"{"name": "Renamed"}"#);
        assert_eq!(car("pitcrew_test_car").as_deref(), Some("Test Car GT3"));
        set_game_folder(Some(dir.path().to_path_buf()));
        assert_eq!(car("pitcrew_test_car").as_deref(), Some("Renamed"));

        // Without a game folder nothing is known.
        set_game_folder(None);
        assert_eq!(car("pitcrew_test_car"), None);
        assert_eq!(name_in(&dir.path().join("content/cars/pitcrew_test_car/ui/ui_car.json")).as_deref(), Some("Renamed"));
        assert_eq!(name_in(&dir.path().join("absent.json")), None);
    }
}
