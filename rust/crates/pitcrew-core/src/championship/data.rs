//! Where the catalogues that ship next to the program are read from (`Data\ams2_tracks.psv` and
//! `Data\ams2_liveries.psv`), and the files that are built in (`ai_rosters.json`, `career_ladder.json`).
//!
//! The C# reads the catalogues from `AppContext.BaseDirectory\Data`, once, on first use. The same here: the `Data`
//! folder next to the executable, unless [`set_data_directory`] named another one before the first use. A catalogue
//! that is not there is empty, not an error (as in the C#).

use std::path::{Path, PathBuf};
use std::sync::OnceLock;

/// Built in, as the C# embeds them (PitCrew.Core.ai_rosters.json and PitCrew.Core.career_ladder.json).
pub(crate) const AI_ROSTERS_JSON: &str = include_str!("../../../../../PitCrew.Core/Championship/ai_rosters.json");
pub(crate) const CAREER_LADDER_JSON: &str = include_str!("../../../../../PitCrew.Core/Championship/career_ladder.json");

pub const TRACKS_FILE: &str = "ams2_tracks.psv";
pub const LIVERIES_FILE: &str = "ams2_liveries.psv";

static DATA_DIRECTORY: OnceLock<PathBuf> = OnceLock::new();

/// Another folder for the catalogues than `Data` next to the executable. Only before they are first used; false when
/// a folder was already set.
pub fn set_data_directory(directory: &Path) -> bool {
    DATA_DIRECTORY.set(directory.to_path_buf()).is_ok()
}

/// The folder the catalogues are read from.
pub fn data_directory() -> PathBuf {
    DATA_DIRECTORY
        .get_or_init(|| {
            std::env::current_exe()
                .ok()
                .and_then(|exe| exe.parent().map(|dir| dir.join("Data")))
                .unwrap_or_else(|| PathBuf::from("Data"))
        })
        .clone()
}

/// The text of a catalogue; `None` when the file is not there or does not read.
#[cfg(not(test))]
pub(crate) fn read_catalogue(file: &str) -> Option<String> {
    std::fs::read_to_string(data_directory().join(file)).ok()
}

/// The tests read the catalogues of the C# tree, so they need no folder next to the test program.
#[cfg(test)]
pub(crate) fn read_catalogue(file: &str) -> Option<String> {
    match file {
        TRACKS_FILE => Some(include_str!("../../../../../PitCrew.Core/Championship/Data/ams2_tracks.psv").to_string()),
        LIVERIES_FILE => Some(include_str!("../../../../../PitCrew.Core/Championship/Data/ams2_liveries.psv").to_string()),
        _ => None,
    }
}

/// The lines of a catalogue that hold data: no empty lines, no comments (`#`).
pub(crate) fn data_lines(text: &str) -> impl Iterator<Item = &str> {
    text.strip_prefix('\u{feff}').unwrap_or(text).lines().filter(|line| !line.trim().is_empty() && !line.starts_with('#'))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_folder_is_next_to_the_program_unless_named() {
        let directory = data_directory();
        assert!(directory.ends_with("Data") || !set_data_directory(Path::new("elsewhere")));
        // Once used it stays
        assert!(!set_data_directory(Path::new("elsewhere")));
        assert_eq!(data_directory(), directory);
    }

    #[test]
    fn comments_and_empty_lines_are_skipped() {
        let lines: Vec<_> = data_lines("\u{feff}# note\r\n\r\nkey|display|grid\r\n  \nA|B|3\n").collect();
        assert_eq!(lines, ["key|display|grid", "A|B|3"]);
    }
}
