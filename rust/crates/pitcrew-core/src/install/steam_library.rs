//! Port of `Install/SteamLibrary.cs`.
//!
//! Where Steam has its games. Steam can have several libraries (a second disk), so looking in Program Files alone is
//! not enough.
//!
//! This was first only in Ams2Install; since the link for Assetto Corsa a second place needs the same, so it is here
//! once.

use super::read_text;
use regex::Regex;
use std::path::{Path, PathBuf};
use std::sync::OnceLock;

/// Possible installation folders of a game, in order of likelihood. Whether they exist is not checked here: the
/// caller knows what it recognises a real installation by.
///
/// `relative_game_dir`: the path under the library, e.g. `steamapps\common\assettocorsa`.
pub fn game_folders(relative_game_dir: &str) -> Vec<PathBuf> {
    game_folders_in(&install_paths(), relative_game_dir, cfg!(windows))
}

fn game_folders_in(install_paths: &[PathBuf], relative_game_dir: &str, windows: bool) -> Vec<PathBuf> {
    // Written the Windows way (steamapps\common\...); on Linux a backslash is just a character in a name.
    let relative_game_dir = if windows { relative_game_dir.to_owned() } else { relative_game_dir.replace('\\', "/") };

    let mut folders = Vec::new();
    for steam_path in install_paths {
        folders.push(steam_path.join(&relative_game_dir));

        let vdf = steam_path.join("steamapps").join("libraryfolders.vdf");
        let Some(content) = try_read_file(&vdf) else { continue };
        for library in parse_library_folder_paths(&content) {
            folders.push(Path::new(&library).join(&relative_game_dir));
        }
    }

    // A safety net when the registry gives nothing.
    if windows {
        folders.push(Path::new(r"C:\Program Files (x86)\Steam").join(&relative_game_dir));
        folders.push(Path::new(r"C:\Program Files\Steam").join(&relative_game_dir));
    }
    folders
}

/// Where Steam itself is: according to the registry on Windows, in one of its known places on Linux. Nothing on any
/// other system.
pub fn install_paths() -> Vec<PathBuf> {
    platform::install_paths()
}

/// Takes every `"path"  "C:\\..."` line out of a Steam libraryfolders.vdf. Deliberately a simple regex instead of a
/// full VDF parser - this is the only field we need.
pub fn parse_library_folder_paths(vdf_content: &str) -> Vec<String> {
    static PATH: OnceLock<Regex> = OnceLock::new();
    let path = PATH.get_or_init(|| Regex::new(r#""path"\s*"([^"]+)""#).expect("a valid pattern"));
    path.captures_iter(vdf_content).map(|found| found[1].replace("\\\\", "\\")).collect()
}

fn try_read_file(path: &Path) -> Option<String> {
    if !path.is_file() {
        return None;
    }
    read_text(path).ok()
}

#[cfg(windows)]
mod platform {
    use std::path::PathBuf;
    use windows_sys::Win32::Foundation::ERROR_SUCCESS;
    use windows_sys::Win32::System::Registry::{RegGetValueW, HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, RRF_RT_REG_SZ};

    /// No path in the registry is longer than this many bytes; a value that claims more is not read.
    const MAX_VALUE_BYTES: u32 = 64 * 1024;

    pub fn install_paths() -> Vec<PathBuf> {
        let mut paths = Vec::new();
        if let Some(user_path) = read_registry_string(HKEY_CURRENT_USER, r"Software\Valve\Steam", "SteamPath") {
            paths.push(PathBuf::from(user_path.replace('/', "\\")));
        }
        let machine_path = read_registry_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath")
            .or_else(|| read_registry_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\Valve\Steam", "InstallPath"));
        if let Some(machine_path) = machine_path {
            paths.push(PathBuf::from(machine_path.replace('/', "\\")));
        }
        paths
    }

    fn wide(text: &str) -> Vec<u16> {
        text.encode_utf16().chain(std::iter::once(0)).collect()
    }

    /// A string value from the registry; `None` when it is not there, is not text, or is empty.
    /// Best-effort detection of the environment: a missing key or no rights is not an error.
    fn read_registry_string(hive: HKEY, sub_key: &str, value_name: &str) -> Option<String> {
        let (sub_key, value_name) = (wide(sub_key), wide(value_name));
        let mut bytes: u32 = 0;
        // SAFETY: the two names are NUL-terminated UTF-16 strings that live through the call; with no data buffer the
        // call only writes the needed size (in bytes) to `bytes`.
        let status = unsafe {
            RegGetValueW(hive, sub_key.as_ptr(), value_name.as_ptr(), RRF_RT_REG_SZ, std::ptr::null_mut(), std::ptr::null_mut(), &mut bytes)
        };
        if status != ERROR_SUCCESS || bytes == 0 || bytes > MAX_VALUE_BYTES {
            return None;
        }
        let mut buffer = vec![0u16; (bytes as usize).div_ceil(2)];
        let mut written = (buffer.len() * 2) as u32;
        // SAFETY: as above; `buffer` is writable for `written` bytes, the size passed.
        let status = unsafe {
            RegGetValueW(
                hive,
                sub_key.as_ptr(),
                value_name.as_ptr(),
                RRF_RT_REG_SZ,
                std::ptr::null_mut(),
                buffer.as_mut_ptr().cast(),
                &mut written,
            )
        };
        if status != ERROR_SUCCESS {
            return None;
        }
        let length = buffer.iter().position(|&c| c == 0).unwrap_or(buffer.len());
        let value = String::from_utf16_lossy(&buffer[..length]);
        (!value.trim().is_empty()).then_some(value)
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn reads_a_string_every_windows_has_and_nothing_for_a_missing_key() {
            let root = read_registry_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "SystemRoot");
            assert!(root.is_some_and(|root| root.to_lowercase().ends_with("windows")));
            assert_eq!(read_registry_string(HKEY_CURRENT_USER, r"Software\PitCrewRustTest\NoSuchKey", "Nothing"), None);
            assert_eq!(read_registry_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "NoSuchValue"), None);
            // A number is not a string.
            assert_eq!(
                read_registry_string(HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentMajorVersionNumber"),
                None
            );
        }
    }
}

#[cfg(target_os = "linux")]
mod platform {
    use std::path::PathBuf;

    /// Linux has no registry: Steam is in one of a few known places. ~/.steam/steam and ~/.steam/root are links Steam
    /// makes itself (to ~/.local/share/Steam on most distributions); the Flatpak keeps everything in its own folder.
    /// Only the ones that are there.
    pub fn install_paths() -> Vec<PathBuf> {
        let Some(home) = crate::install::user_profile() else { return Vec::new() };
        [".steam/steam", ".steam/root", ".local/share/Steam", ".var/app/com.valvesoftware.Steam/.local/share/Steam"]
            .iter()
            .map(|relative| home.join(relative))
            .filter(|path| path.is_dir())
            .collect()
    }
}

#[cfg(not(any(windows, target_os = "linux")))]
mod platform {
    use std::path::PathBuf;

    /// No Steam with these games here.
    pub fn install_paths() -> Vec<PathBuf> {
        Vec::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;

    #[test]
    fn library_paths_come_out_of_the_vdf_with_single_backslashes() {
        let vdf = r#"
"libraryfolders"
{
	"0"
	{
		"path"		"C:\\Program Files (x86)\\Steam"
		"label"		""
	}
	"1"
	{
		"path"  "D:\\SteamLibrary"
	}
	"2" { "path""/mnt/games/Steam Library" }
	"path" ""
}"#;
        assert_eq!(parse_library_folder_paths(vdf), [r"C:\Program Files (x86)\Steam", r"D:\SteamLibrary", "/mnt/games/Steam Library"]);
        assert!(parse_library_folder_paths("no paths here").is_empty());
    }

    #[test]
    fn a_game_can_be_in_steams_own_folder_or_in_any_library() {
        let dir = TestDir::new("steam-library");
        let steam = dir.dir("Steam");
        let second = dir.dir("Second").to_string_lossy().replace('\\', "\\\\");
        dir.file("Steam/steamapps/libraryfolders.vdf", format!("\"path\"\t\"{second}\"").as_bytes());
        let without_vdf = dir.dir("Other");

        // The Windows way of writing the game's folder, on a Linux: the backslashes become folders.
        let folders = game_folders_in(&[steam.clone(), without_vdf.clone()], r"steamapps\common\Le Mans Ultimate", false);
        assert_eq!(
            folders,
            [
                steam.join("steamapps/common/Le Mans Ultimate"),
                dir.path().join("Second").join("steamapps/common/Le Mans Ultimate"),
                without_vdf.join("steamapps/common/Le Mans Ultimate"),
            ]
        );

        // On Windows the name stays as written, and Program Files is the safety net.
        let folders = game_folders_in(&[], r"steamapps\common\assettocorsa", true);
        assert_eq!(
            folders,
            [
                PathBuf::from(r"C:\Program Files (x86)\Steam").join(r"steamapps\common\assettocorsa"),
                PathBuf::from(r"C:\Program Files\Steam").join(r"steamapps\common\assettocorsa"),
            ]
        );
        assert!(game_folders_in(&[], "x", false).is_empty());
    }

    #[test]
    fn steams_own_folders_are_asked_without_failing() {
        // What is installed differs per computer: only that asking works, and that every game folder ends in the game.
        let paths = install_paths();
        let folders = game_folders(r"steamapps\common\Le Mans Ultimate");
        assert!(folders.len() >= paths.len());
        assert!(folders.iter().all(|folder| folder.ends_with("Le Mans Ultimate")));
    }
}
