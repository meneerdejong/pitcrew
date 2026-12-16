//! Port of `Setup/Files/SetupFiles.cs`.
//!
//! Reads and writes the setup files of the games PitCrew supports.
//!
//! Writing never touches the game's file in place unless asked: [`save_as`] puts a new setup next to it, which the
//! game lists in its setup screen the next time it is opened; [`overwrite`] keeps a `.pitcrew.bak` of the file
//! first. Both write to a temporary file and move it over, so a crash never leaves half a setup.

use super::setup_file::{format_error, SetupFile, SetupFormat, SetupFormatError, SetupValue};
use super::{json_setup_codec, proto_setup_codec, text_setup_codecs};
use crate::championship::dotnet::contains_ignore_case;
use crate::install::steam_library;
use std::path::{Path, PathBuf};

/// Where a game keeps its setups, and whether PitCrew can read and write them.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct GameSetupSupport {
    pub game: &'static str,
    pub format: Option<SetupFormat>,
    pub extension: &'static str,
    pub can_write: bool,
    pub note: &'static str,
}

pub const SUPPORT: [GameSetupSupport; 10] = [
    GameSetupSupport {
        game: "Assetto Corsa",
        format: Some(SetupFormat::AcIni),
        extension: ".ini",
        can_write: true,
        note: r"Documents\Assetto Corsa\setups\<car>\<track>\*.ini; values are clicks or units per car (the car's setup.ini says which).",
    },
    GameSetupSupport {
        game: "Assetto Corsa Competizione",
        format: Some(SetupFormat::AccJson),
        extension: ".json",
        can_write: true,
        note: r"Documents\Assetto Corsa Competizione\Setups\<car>\<track>\*.json; every number is a click of the garage list.",
    },
    GameSetupSupport {
        game: "Assetto Corsa EVO",
        format: Some(SetupFormat::AcEvoProto),
        extension: ".carsetup",
        can_write: true,
        note: r"Documents\ACE\Car Setups\<car>\<track>\*.carsetup; protobuf, values by field path, meaning not mapped yet.",
    },
    GameSetupSupport {
        game: "Le Mans Ultimate",
        format: Some(SetupFormat::LmuSvm),
        extension: ".svm",
        can_write: true,
        note: r"<game>\UserData\player\Settings\<track>\*.svm (saved) and UserData\player\TempModFile.svm (the car you sit in, read only); values are steps of the garage list.",
    },
    GameSetupSupport {
        game: "Richard Burns Rally",
        format: Some(SetupFormat::RbrLsp),
        extension: ".lsp",
        can_write: true,
        note: r"<game>\SavedGames\<car>\*.lsp; physical units (N/m, Pa, m).",
    },
    GameSetupSupport {
        game: "BeamNG.drive",
        format: Some(SetupFormat::BeamNgPc),
        extension: ".pc",
        can_write: true,
        note: r"%LOCALAPPDATA%\BeamNG\BeamNG.drive\current\vehicles\<model>\*.pc; parts and tuning vars.",
    },
    GameSetupSupport {
        game: "Automobilista 2",
        format: None,
        extension: ".vts",
        can_write: false,
        note: r"Documents\Automobilista 2\savegame\<id>\automobilista 2\vehiclesetups_1_6\*.vts are encrypted; not readable.",
    },
    GameSetupSupport {
        game: "RaceRoom Racing Experience",
        format: None,
        extension: ".svm",
        can_write: false,
        note: r"Documents\My Games\SimBin\RaceRoom Racing Experience\UserData\CarSetups\<track>\<layout>\*.svm are encrypted; the .uvm next to them holds only the seat.",
    },
    GameSetupSupport {
        game: "DiRT Rally 2.0",
        format: None,
        extension: "",
        can_write: false,
        note: "Setups live inside the profile save (Steam userdata 690790); no setup files.",
    },
    GameSetupSupport {
        game: "Assetto Corsa Rally",
        format: None,
        extension: "",
        can_write: false,
        note: r"Setups live inside %LOCALAPPDATA%\acr\Saved\SaveGames\*.sav; no setup files.",
    },
];

fn support(format: SetupFormat) -> &'static GameSetupSupport {
    SUPPORT.iter().find(|s| s.format == Some(format)).expect("every format has its game")
}

pub fn game_name(format: SetupFormat) -> &'static str {
    support(format).game
}

/// Reading or writing a setup file went wrong: the file is no setup (or the change does not fit it), or the disk
/// said no.
#[derive(Debug)]
pub enum SetupFileError {
    Format(SetupFormatError),
    Io(std::io::Error),
}

impl std::fmt::Display for SetupFileError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            SetupFileError::Format(e) => e.fmt(f),
            SetupFileError::Io(e) => e.fmt(f),
        }
    }
}

impl std::error::Error for SetupFileError {}

impl From<SetupFormatError> for SetupFileError {
    fn from(e: SetupFormatError) -> Self {
        SetupFileError::Format(e)
    }
}

impl From<std::io::Error> for SetupFileError {
    fn from(e: std::io::Error) -> Self {
        SetupFileError::Io(e)
    }
}

fn file_name(path: &Path) -> String {
    path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()
}

/// The format of a setup file from where it is and what it is called, or `None` when PitCrew cannot read it.
pub fn format_for(path: &str) -> Option<SetupFormat> {
    // The extension: from the last dot of the file's name (a backslash separates folders too in a Windows path).
    let name = path.rsplit(['/', '\\']).next().unwrap_or(path);
    let ext = name.rfind('.').map_or(String::new(), |dot| name[dot..].to_lowercase());
    let p = path.replace('/', "\\");
    match ext.as_str() {
        ".ini" => Some(SetupFormat::AcIni),
        ".json" => Some(SetupFormat::AccJson),
        ".carsetup" => Some(SetupFormat::AcEvoProto),
        // RaceRoom's .svm has the same name but is encrypted.
        ".svm" if !contains_ignore_case(&p, r"\SimBin\") => Some(SetupFormat::LmuSvm),
        ".lsp" => Some(SetupFormat::RbrLsp),
        ".pc" => Some(SetupFormat::BeamNgPc),
        _ => None,
    }
}

pub fn load(path: &Path) -> Result<SetupFile, SetupFileError> {
    let Some(format) = format_for(&path.to_string_lossy()) else {
        return Err(SetupFormatError(format!("{}: not a setup PitCrew can read.", file_name(path))).into());
    };
    let data = std::fs::read(path)?;
    let (car, track) = car_and_track(format, path);
    Ok(parse(data, format, Some(path), &car, &track)?)
}

pub fn parse(
    data: Vec<u8>,
    format: SetupFormat,
    path: Option<&Path>,
    car: &str,
    track: &str,
) -> Result<SetupFile, SetupFormatError> {
    let values: Vec<SetupValue> = match format {
        SetupFormat::AcIni => text_setup_codecs::read_ac_ini(&data)?,
        SetupFormat::LmuSvm => text_setup_codecs::read_svm(&data)?,
        SetupFormat::RbrLsp => text_setup_codecs::read_lsp(&data)?,
        SetupFormat::AccJson | SetupFormat::BeamNgPc => json_setup_codec::read(&data, format)?,
        SetupFormat::AcEvoProto => proto_setup_codec::read(&data)?,
    };
    // The car name inside the file beats the folder when the file has one.
    let in_file = values
        .iter()
        .find(|v| matches!(v.key.as_str(), "CAR/MODEL" | "carName" | "model" | "VehicleClassSetting"))
        .map(|v| v.raw.trim_matches('"').to_owned());
    let mut file = SetupFile::new(format, data, values);
    file.path = path.map(Path::to_path_buf);
    file.car = in_file.filter(|name| !name.is_empty()).unwrap_or_else(|| car.to_owned());
    file.track = track.to_owned();
    file.name = path.and_then(Path::file_stem).map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
    Ok(file)
}

/// A setup from bytes alone: no file, no folders to say the car and the track.
pub fn parse_bytes(data: &[u8], format: SetupFormat) -> Result<SetupFile, SetupFormatError> {
    parse(data.to_vec(), format, None, "", "")
}

/// Car and track from the folders: most games keep `<car>\<track>\file`.
fn car_and_track(format: SetupFormat, path: &Path) -> (String, String) {
    let full = std::path::absolute(path).unwrap_or_else(|_| path.to_path_buf());
    let dir = full.parent().unwrap_or(Path::new("."));
    let name = file_name(dir);
    let parent = dir.parent().map(file_name).unwrap_or_default();
    match format {
        SetupFormat::AcIni | SetupFormat::AccJson | SetupFormat::AcEvoProto => (parent, name),
        SetupFormat::LmuSvm => {
            if name.eq_ignore_ascii_case("player") {
                (String::new(), String::new())
            } else {
                (String::new(), name)
            }
        }
        SetupFormat::RbrLsp | SetupFormat::BeamNgPc => (name, String::new()),
    }
}

/// The characters a file name cannot hold on this system (`Path.GetInvalidFileNameChars`).
fn invalid_in_file_name(c: char) -> bool {
    if cfg!(windows) {
        (c as u32) < 32 || matches!(c, '"' | '<' | '>' | '|' | ':' | '*' | '?' | '\\' | '/')
    } else {
        c == '\0' || c == '/'
    }
}

/// Writes the setup, with its changes, as a new file next to the one it came from (or in `folder`), and returns its
/// path. An existing file of that name is never replaced.
pub fn save_as(setup: &SetupFile, name: &str, folder: Option<&Path>) -> Result<PathBuf, SetupFileError> {
    if name.trim().is_empty() || name.chars().any(invalid_in_file_name) || name.contains("..") {
        return Err(SetupFormatError(format!("'{name}' cannot be a file name.")).into());
    }
    let own_folder = setup.path.as_deref().and_then(Path::parent);
    let Some(mut folder) = folder.or(own_folder).map(Path::to_path_buf) else {
        return Err(SetupFormatError("No folder to save in.".to_owned()).into());
    };
    if let Some(path) = setup.path.as_deref().filter(|path| is_game_temp_file(path)) {
        if Some(folder.as_path()) == own_folder {
            folder = lmu_settings_folder(path, &setup.track)?;
        }
    }
    let target = folder.join(format!("{name}{}", support(setup.format()).extension));
    if target.exists() {
        return Err(SetupFormatError(format!("{} already exists.", target.display())).into());
    }
    std::fs::create_dir_all(&folder)?;
    write_atomic(&target, &setup.to_bytes()?, false)?;
    Ok(target)
}

/// Writes the changes into the file itself, after keeping the first original as `.pitcrew.bak`.
pub fn overwrite(setup: &SetupFile) -> Result<(), SetupFileError> {
    let Some(path) = setup.path.as_deref() else {
        return Err(SetupFormatError("This setup has no file.".to_owned()).into());
    };
    if is_game_temp_file(path) {
        return Err(SetupFormatError(
            "TempModFile.svm is the game's own working copy; save a new setup instead.".to_owned(),
        )
        .into());
    }
    let current = std::fs::read(path)?;
    if current != setup.original_bytes() {
        return Err(SetupFormatError(format!(
            "{} changed since it was read (the game saved it?); read it again first.",
            path.display()
        ))
        .into());
    }
    let backup = with_suffix(path, ".pitcrew.bak");
    if !backup.exists() {
        std::fs::copy(path, &backup)?;
    }
    write_atomic(path, &setup.to_bytes()?, true)?;
    Ok(())
}

fn with_suffix(path: &Path, suffix: &str) -> PathBuf {
    let mut name = path.as_os_str().to_owned();
    name.push(suffix);
    PathBuf::from(name)
}

fn write_atomic(target: &Path, data: &[u8], overwrite: bool) -> std::io::Result<()> {
    let temp = with_suffix(target, ".pitcrew.tmp");
    std::fs::write(&temp, data)?;
    let moved = if !overwrite && target.exists() {
        Err(std::io::Error::new(std::io::ErrorKind::AlreadyExists, "the file exists already"))
    } else {
        std::fs::rename(&temp, target)
    };
    if moved.is_err() {
        let _ = std::fs::remove_file(&temp);
    }
    moved
}

fn is_game_temp_file(path: &Path) -> bool {
    file_name(path).eq_ignore_ascii_case("TempModFile.svm")
}

fn lmu_settings_folder(temp_file: &Path, track: &str) -> Result<PathBuf, SetupFormatError> {
    if track.trim().is_empty() {
        return format_error("Say which track's folder the LMU setup goes in.");
    }
    Ok(temp_file.parent().unwrap_or(Path::new("")).join("Settings").join(track))
}

/// The user's Documents folder (`Environment.SpecialFolder.MyDocuments`): on Linux what user-dirs.dirs says, else
/// `~/Documents`; on Windows the folder under the user's profile.
pub(crate) fn documents_folder() -> PathBuf {
    let Some(home) = crate::install::user_profile() else { return PathBuf::new() };
    if !cfg!(windows) {
        let config = std::env::var_os("XDG_CONFIG_HOME")
            .filter(|v| !v.is_empty())
            .map_or_else(|| home.join(".config"), PathBuf::from);
        if let Ok(text) = crate::install::read_text(&config.join("user-dirs.dirs")) {
            for line in text.lines() {
                if let Some(value) = line.trim().strip_prefix("XDG_DOCUMENTS_DIR=") {
                    let value = value.trim().trim_matches('"');
                    if let Some(rest) = value.strip_prefix("$HOME") {
                        return home.join(rest.trim_start_matches('/'));
                    }
                    if value.starts_with('/') {
                        return PathBuf::from(value);
                    }
                }
            }
        }
    }
    home.join("Documents")
}

/// The user's local application data (`Environment.SpecialFolder.LocalApplicationData`).
fn local_app_data_folder() -> PathBuf {
    if cfg!(windows) {
        std::env::var_os("LOCALAPPDATA").map(PathBuf::from).unwrap_or_default()
    } else {
        std::env::var_os("XDG_DATA_HOME")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
            .or_else(|| crate::install::user_profile().map(|home| home.join(".local").join("share")))
            .unwrap_or_default()
    }
}

/// The folders each game keeps its setups in, those that exist on this computer.
pub fn roots(rbr_folder: Option<&Path>) -> Vec<(SetupFormat, PathBuf)> {
    let docs = documents_folder();
    let local = local_app_data_folder();
    let mut list = vec![
        (SetupFormat::AcIni, docs.join("Assetto Corsa").join("setups")),
        (SetupFormat::AccJson, docs.join("Assetto Corsa Competizione").join("Setups")),
        (SetupFormat::AcEvoProto, docs.join("ACE").join("Car Setups")),
        (SetupFormat::BeamNgPc, local.join("BeamNG").join("BeamNG.drive").join("current").join("vehicles")),
    ];
    for dir in steam_library::game_folders(r"steamapps\common\Le Mans Ultimate") {
        list.push((SetupFormat::LmuSvm, dir.join("UserData").join("player")));
    }
    let rbr = [rbr_folder.map(Path::to_path_buf), Some(PathBuf::from(r"C:\Richard Burns Rally"))]
        .into_iter()
        .flatten()
        .chain(steam_library::game_folders(r"steamapps\common\Richard Burns Rally"));
    for dir in rbr {
        if !dir.as_os_str().is_empty() {
            list.push((SetupFormat::RbrLsp, dir.join("SavedGames")));
        }
    }
    let mut found: Vec<(SetupFormat, PathBuf)> = Vec::new();
    for root in list {
        if root.1.is_dir() && !found.contains(&root) {
            found.push(root);
        }
    }
    found
}

/// As many files as one search takes in: a game's setup folder holds hundreds, not hundreds of thousands.
const MAX_FILES: usize = 100_000;
const MAX_FOLDER_DEPTH: usize = 32;

/// Every file under `folder` whose name ends in `extension` (as the system compares names: without regard to case on
/// Windows), with when it was last written.
pub(crate) fn files_with_extension(folder: &Path, extension: &str) -> std::io::Result<Vec<(PathBuf, std::time::SystemTime)>> {
    let mut files = Vec::new();
    let mut folders = vec![(folder.to_path_buf(), 0usize)];
    while let Some((dir, depth)) = folders.pop() {
        for entry in std::fs::read_dir(&dir)? {
            let entry = entry?;
            let kind = entry.file_type()?;
            if kind.is_dir() {
                if depth < MAX_FOLDER_DEPTH {
                    folders.push((entry.path(), depth + 1));
                }
                continue;
            }
            let name = entry.file_name().to_string_lossy().into_owned();
            let fits = if cfg!(windows) { name.to_lowercase().ends_with(&extension.to_lowercase()) } else { name.ends_with(extension) };
            if fits && files.len() < MAX_FILES {
                let written = entry.metadata().and_then(|m| m.modified()).unwrap_or(std::time::UNIX_EPOCH);
                files.push((entry.path(), written));
            }
        }
    }
    Ok(files)
}

/// Every setup file of every game on this computer, newest first per game.
pub fn find_all(rbr_folder: Option<&Path>) -> Vec<PathBuf> {
    let mut all = Vec::new();
    for (format, folder) in roots(rbr_folder) {
        let Ok(mut files) = files_with_extension(&folder, support(format).extension) else { continue };
        files.sort_by(|a, b| b.1.cmp(&a.1));
        all.extend(files.into_iter().map(|(path, _)| path));
    }
    all
}
