//! Port of `ForceFeedback/FfbGameBinding.cs`.
//!
//! Which device a game steers with. PitCrew's force feedback passes on what the game sends to the vJoy device, and
//! hides the real wheel from the game while it runs. A game whose steering is still bound to the wheel itself then
//! gets no wheel at all and PitCrew gets no force: "FFB not working in LMU" (11 November 2026: Le Mans Ultimate was
//! bound to the Simagic again, as it had been put back after the proof of 6 November, and nothing in the app said
//! so). Read from the game's own settings file, never written.

use crate::install::{read_text, steam_library};
use regex::Regex;
use serde_json::Value;
use std::path::PathBuf;
use std::sync::OnceLock;

pub const LE_MANS_ULTIMATE: &str = "Le Mans Ultimate";

/// The device Le Mans Ultimate's steering is bound to ("SIMAGIC Alpha Series Wheelbase", "vJoy Device"), or `None`
/// when it cannot be told (the game not found, no binding, a file that does not read).
///
/// `game_folders`: where the game may be; `None` asks Steam.
pub fn lmu_steering_device(game_folders: Option<&[PathBuf]>) -> Option<String> {
    let found;
    let game_folders = match game_folders {
        Some(folders) => folders,
        None => {
            found = steam_library::game_folders(r"steamapps\common\Le Mans Ultimate");
            &found
        }
    };
    for folder in game_folders {
        let path = folder.join("UserData").join("player").join("direct input.json");
        if !path.is_file() {
            continue;
        }
        // The first installation that has the file decides, also when the file does not read.
        let document: Value = serde_json::from_str(&read_text(&path).ok()?).ok()?;
        let input = document.as_object()?.get("Input")?.as_object()?;
        return ["Steer Left", "Steer Right"]
            .iter()
            .filter_map(|key| input.get(*key)?.as_object()?.get("device")?.as_str())
            .find(|name| !name.is_empty())
            .map(device_name);
    }
    None
}

/// The name as a person knows it: "SIMAGIC Alpha Series Wheelbase-B3D2C25BF6D2212" without the game's own id.
pub fn device_name(bound: &str) -> String {
    static GAME_ID: OnceLock<Regex> = OnceLock::new();
    let game_id = GAME_ID.get_or_init(|| Regex::new("-[0-9A-Fa-f]{8,}$").expect("a valid pattern"));
    game_id.replace(bound.trim(), "").trim().to_owned()
}

pub fn is_vjoy(device: &str) -> bool {
    device.to_ascii_lowercase().contains("vjoy")
}

/// The wheel this game steers with when that is known and is not vJoy: then the force feedback must not start. `None`
/// when the game steers with vJoy, or when PitCrew cannot tell (other games: their bindings are not read yet).
pub fn wheel_in_the_way(game: Option<&str>, game_folders: Option<&[PathBuf]>) -> Option<String> {
    if game != Some(LE_MANS_ULTIMATE) {
        return None;
    }
    lmu_steering_device(game_folders).filter(|wheel| !is_vjoy(wheel))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;

    const SETTINGS: &str = "UserData/player/direct input.json";

    fn bound_to(tag: &str, json: &str) -> (TestDir, Vec<PathBuf>) {
        let dir = TestDir::new(tag);
        dir.file(&format!("game/{SETTINGS}"), json.as_bytes());
        let folders = vec![dir.path().join("not-installed-here"), dir.path().join("game")];
        (dir, folders)
    }

    #[test]
    fn the_device_name_loses_the_games_own_id() {
        assert_eq!(device_name("SIMAGIC Alpha Series Wheelbase-B3D2C25BF6D2212"), "SIMAGIC Alpha Series Wheelbase");
        assert_eq!(device_name("  vJoy Device-0123abcd  "), "vJoy Device");
        // Fewer than eight hex digits, or other letters, are part of the name.
        assert_eq!(device_name("T-150"), "T-150");
        assert_eq!(device_name("Wheel-ABCDEFG1"), "Wheel-ABCDEFG1");
        assert_eq!(device_name("Fanatec DD-1"), "Fanatec DD-1");
        assert!(is_vjoy("vJoy Device") && is_vjoy("VJOY") && !is_vjoy("SIMAGIC Alpha"));
    }

    #[test]
    fn the_steering_of_lmu_is_read_from_its_settings() {
        let (_dir, folders) = bound_to(
            "ffb-binding-wheel",
            r#"{ "Input": { "Steer Left": { "device": "SIMAGIC Alpha Series Wheelbase-B3D2C25BF6D2212", "id": 0 },
                            "Steer Right": { "device": "vJoy Device-1234567890" } } }"#,
        );
        assert_eq!(lmu_steering_device(Some(&folders)).as_deref(), Some("SIMAGIC Alpha Series Wheelbase"));
        assert_eq!(wheel_in_the_way(Some(LE_MANS_ULTIMATE), Some(&folders)).as_deref(), Some("SIMAGIC Alpha Series Wheelbase"));
        // Only Le Mans Ultimate's bindings are read.
        assert_eq!(wheel_in_the_way(Some("Automobilista 2"), Some(&folders)), None);
        assert_eq!(wheel_in_the_way(None, Some(&folders)), None);
    }

    #[test]
    fn steering_with_vjoy_is_not_in_the_way() {
        // A byte order mark, as an editor on Windows leaves it; "Steer Left" without a device: the right side counts.
        let (_dir, folders) = bound_to(
            "ffb-binding-vjoy",
            "\u{feff}{ \"Input\": { \"Steer Left\": { \"device\": \"\" }, \"Steer Right\": { \"device\": \"vJoy Device-00000001AB\" } } }",
        );
        assert_eq!(lmu_steering_device(Some(&folders)).as_deref(), Some("vJoy Device"));
        assert_eq!(wheel_in_the_way(Some(LE_MANS_ULTIMATE), Some(&folders)), None);
    }

    #[test]
    fn what_cannot_be_told_is_none() {
        for (tag, json) in [
            ("ffb-binding-broken", "{ \"Input\": "),
            ("ffb-binding-array", "[1, 2]"),
            ("ffb-binding-no-input", r#"{ "Other": {} }"#),
            ("ffb-binding-input-text", r#"{ "Input": "wheel" }"#),
            ("ffb-binding-no-steer", r#"{ "Input": { "Throttle": { "device": "Pedals" } } }"#),
            ("ffb-binding-number", r#"{ "Input": { "Steer Left": { "device": 3 }, "Steer Right": "wheel" } }"#),
        ] {
            let (_dir, folders) = bound_to(tag, json);
            assert_eq!(lmu_steering_device(Some(&folders)), None, "{json}");
        }
        // No installation at all.
        assert_eq!(lmu_steering_device(Some(&[])), None);

        // The first installation with the file decides: a second one is not looked at.
        let dir = TestDir::new("ffb-binding-two");
        dir.file(&format!("first/{SETTINGS}"), b"not json");
        dir.file(&format!("second/{SETTINGS}"), br#"{ "Input": { "Steer Left": { "device": "Wheel" } } }"#);
        assert_eq!(lmu_steering_device(Some(&[dir.path().join("first"), dir.path().join("second")])), None);
        assert_eq!(lmu_steering_device(Some(&[dir.path().join("second"), dir.path().join("first")])).as_deref(), Some("Wheel"));
    }
}
