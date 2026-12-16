//! Port of `Championship/Ams2Install.cs`.
//!
//! Finds the local AMS2 install folder (Steam), so custom AI files can be written straight to the right
//! `UserData\CustomAIDrivers` folder: without the user having to browse to a folder that is not in Documents.
//!
//! Deliberately NO "start a race right away": that exists in no AMS2 tool without injecting a DLL into the game
//! process and hooking the binary (reverse engineering, almost certainly against Reiza's EULA and Steam's terms, and
//! it breaks at every game update).
//!
//! Where Steam's libraries are is the install module's work (`SteamLibrary.GameFolders`). The C# class is static and
//! keeps one answer for the program: that is [`find_install_dir`], [`custom_ai_drivers_dir`] and [`reset_cache`]
//! here. [`Ams2Install`] is the same search with its own memory and the candidate folders passed in, which is what
//! the tests drive.

use super::dotnet::ignore_case_key;
use crate::install::steam_library;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

pub const EXE_NAME: &str = "AMS2.exe";

/// The game's folder inside a Steam library, part by part (`steamapps\common\Automobilista 2`).
pub const RELATIVE_GAME_DIR: [&str; 3] = ["steamapps", "common", "Automobilista 2"];

/// The same as the C# writes it, for `SteamLibrary.GameFolders`.
const RELATIVE_GAME_PATH: &str = r"steamapps\common\Automobilista 2";

/// The one search of the program (the C# class's static fields).
static INSTALL: Mutex<Ams2Install> = Mutex::new(Ams2Install { cached_install_dir: None, searched: false });

fn shared() -> std::sync::MutexGuard<'static, Ams2Install> {
    INSTALL.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// The C# `Ams2Install.FindInstallDir()`: the game's folder in one of Steam's libraries. The answer is kept for the
/// rest of the session; [`reset_cache`] to search again (after installing the game, for example).
pub fn find_install_dir() -> Option<PathBuf> {
    shared().find_steam_install_dir().map(Path::to_path_buf)
}

/// The C# `Ams2Install.ResetCache()`.
pub fn reset_cache() {
    shared().reset_cache();
}

/// The C# `Ams2Install.CustomAiDriversDir()`: the folder where AMS2 expects custom AI files, or `None` when the
/// install could not be found.
pub fn custom_ai_drivers_dir() -> Option<PathBuf> {
    find_install_dir().as_deref().map(custom_ai_drivers_dir_in)
}

/// The search with its answer kept for the rest of the session; [`reset_cache`](Self::reset_cache) to search again
/// (after installing the game, for example).
#[derive(Debug, Default)]
pub struct Ams2Install {
    cached_install_dir: Option<PathBuf>,
    searched: bool,
}

impl Ams2Install {
    pub fn new() -> Self {
        Self::default()
    }

    /// The first of the candidate folders that holds the game. The candidates are only asked for when there is no
    /// answer yet.
    pub fn find_install_dir<I: IntoIterator<Item = PathBuf>>(&mut self, candidates: impl FnOnce() -> I) -> Option<&Path> {
        if !self.searched {
            let mut seen: Vec<String> = Vec::new();
            self.cached_install_dir = candidates()
                .into_iter()
                .filter(|dir| {
                    // Each folder once, whatever the case it is written in
                    let key = ignore_case_key(&dir.to_string_lossy());
                    if seen.contains(&key) {
                        false
                    } else {
                        seen.push(key);
                        true
                    }
                })
                .find(|dir| is_game_install_dir(dir));
            self.searched = true;
        }
        self.cached_install_dir.as_deref()
    }

    /// [`find_install_dir`](Self::find_install_dir) over Steam's libraries (`SteamLibrary.GameFolders`).
    pub fn find_steam_install_dir(&mut self) -> Option<&Path> {
        self.find_install_dir(|| steam_library::game_folders(RELATIVE_GAME_PATH))
    }

    pub fn reset_cache(&mut self) {
        self.searched = false;
        self.cached_install_dir = None;
    }

    /// The folder where AMS2 expects custom AI files, or `None` when the install could not be found.
    pub fn custom_ai_drivers_dir<I: IntoIterator<Item = PathBuf>>(&mut self, candidates: impl FnOnce() -> I) -> Option<PathBuf> {
        self.find_install_dir(candidates).map(custom_ai_drivers_dir_in)
    }
}

/// `UserData\CustomAIDrivers` in a game folder.
pub fn custom_ai_drivers_dir_in(install_dir: &Path) -> PathBuf {
    install_dir.join("UserData").join("CustomAIDrivers")
}

pub(crate) fn is_game_install_dir(dir: &Path) -> bool {
    dir.is_dir() && dir.join(EXE_NAME).is_file()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_first_folder_with_the_game_is_kept() {
        let root = std::env::temp_dir().join(format!("pitcrew_rust_ams2_{}", std::process::id()));
        let empty = root.join("a").join(RELATIVE_GAME_DIR.iter().collect::<PathBuf>());
        let game = root.join("b").join(RELATIVE_GAME_DIR.iter().collect::<PathBuf>());
        std::fs::create_dir_all(&empty).unwrap();
        std::fs::create_dir_all(&game).unwrap();
        std::fs::write(game.join(EXE_NAME), b"").unwrap();
        assert!(is_game_install_dir(&game) && !is_game_install_dir(&empty) && !is_game_install_dir(&root.join("nothing")));

        let mut install = Ams2Install::new();
        let mut asked = 0;
        let found = install.find_install_dir(|| {
            asked += 1;
            vec![empty.clone(), empty.clone(), game.clone()]
        });
        assert_eq!(found, Some(game.as_path()));
        // Kept: nobody is asked again
        assert_eq!(install.find_install_dir(|| -> Vec<PathBuf> { panic!("searched again") }), Some(game.as_path()));
        assert_eq!(install.custom_ai_drivers_dir(Vec::new), Some(game.join("UserData").join("CustomAIDrivers")));
        assert_eq!(asked, 1);

        install.reset_cache();
        assert_eq!(install.find_install_dir(|| vec![empty.clone()]), None);
        assert_eq!(install.custom_ai_drivers_dir(|| vec![game.clone()]), None, "not found is kept too");
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn the_programs_own_search_looks_in_steams_libraries() {
        assert_eq!(RELATIVE_GAME_PATH.split('\\').collect::<Vec<_>>(), RELATIVE_GAME_DIR);
        // Whether the game is on this computer is not the test's to know: the answer is a real install or none, the
        // AI folder goes with it, and it is kept.
        let found = find_install_dir();
        assert!(found.as_deref().map_or(true, is_game_install_dir));
        assert_eq!(custom_ai_drivers_dir(), found.as_deref().map(custom_ai_drivers_dir_in));
        assert_eq!(find_install_dir(), found);
        reset_cache();
        assert_eq!(Ams2Install::new().find_steam_install_dir().map(Path::to_path_buf), found);
    }
}
