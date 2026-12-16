use super::{links, rally, Game, Info, State};
use pitcrew_core::install::{proton_paths, steam_library};
use std::{
    env, fs,
    path::{Path, PathBuf},
};

fn version(path: &Path) -> Option<Vec<u32>> {
    let v: Vec<_> = path
        .file_name()?
        .to_str()?
        .split('.')
        .map(str::parse::<u32>)
        .collect::<Result<_, _>>()
        .ok()?;
    (2..=4).contains(&v.len()).then_some(v)
}

fn user_folder(dir: &Path) -> Option<PathBuf> {
    let dir = if dir.file_name()?.eq_ignore_ascii_case("mods") {
        dir.parent()?
    } else {
        dir
    };
    let current = dir.join("current");
    let dir = if current.is_dir() {
        current.as_path()
    } else {
        dir
    };
    let marker = dir.file_name()?;
    if dir.is_dir()
        && (marker.eq_ignore_ascii_case("current")
            || version(dir).is_some()
            || ["mods", "settings", "vehicles", "levels"]
                .iter()
                .any(|d| dir.join(d).is_dir()))
    {
        Some(dir.into())
    } else {
        None
    }
}

fn value(path: &Path, key: &str) -> Option<String> {
    fs::read_to_string(path)
        .ok()?
        .lines()
        .filter_map(|line| line.trim_start_matches('\u{feff}').trim().split_once('='))
        .find(|(k, _)| k.trim().eq_ignore_ascii_case(key))
        .map(|(_, v)| v.trim().to_owned())
        .filter(|v| !v.is_empty())
}

fn custom(local: &Path) -> Option<PathBuf> {
    let install = value(&local.join("BeamNG/BeamNG.drive.ini"), "installPath")?;
    let prefix = local
        .ancestors()
        .find(|p| p.file_name().is_some_and(|s| s == "drive_c"))
        .and_then(Path::parent);
    let resolve = |path: &str| {
        if cfg!(not(windows)) && path.as_bytes().get(1) == Some(&b':') {
            return proton_paths::resolve(path, prefix?);
        }
        Some(PathBuf::from(path))
    };
    let install = resolve(&install)?;
    let user = resolve(&value(&install.join("startup.ini"), "UserPath")?)?;
    let user = install.join(user);
    if user.join("current").is_dir() {
        Some(user.join("current"))
    } else {
        Some(user)
    }
}

pub(crate) fn beam_folders(chosen: Option<&Path>) -> Vec<PathBuf> {
    if let Some(chosen) = chosen {
        return user_folder(chosen).into_iter().collect();
    }
    if let Some(override_dir) = env::var_os("BNG_USER_DIR").and_then(|d| user_folder(Path::new(&d)))
    {
        return vec![override_dir];
    }
    let mut locals: Vec<_> = dirs::data_local_dir().into_iter().collect();
    if !cfg!(windows) {
        locals.extend(proton_paths::local_app_data("284160", None));
    }
    beam_locations(locals)
}

fn beam_locations(locals: Vec<PathBuf>) -> Vec<PathBuf> {
    let mut result = Vec::new();
    for local in locals {
        for folder in custom(&local)
            .into_iter()
            .chain(Some(local.join("BeamNG/BeamNG.drive/current")))
        {
            if folder.is_dir() && !result.contains(&folder) {
                result.push(folder);
            }
        }
        if result.is_empty() {
            let latest = fs::read_dir(local.join("BeamNG.drive"))
                .into_iter()
                .flatten()
                .filter_map(Result::ok)
                .map(|e| e.path())
                .filter(|p| p.is_dir())
                .filter_map(|p| Some((version(&p)?, p)))
                .max_by(|a, b| a.0.cmp(&b.0));
            if let Some((_, dir)) = latest {
                result.push(dir);
            }
        }
    }
    result
}

fn dirt_config(chosen: Option<&Path>) -> Option<PathBuf> {
    if let Some(dir) = chosen {
        return Some(dir.join(rally::DR_FILE));
    }
    let mut docs = if cfg!(windows) {
        vec![]
    } else {
        proton_paths::documents("690790", None)
    };
    docs.extend(dirs::document_dir().or_else(|| Some(dirs::home_dir()?.join("Documents"))));
    docs.into_iter()
        .map(|p| {
            p.join("My Games/DiRT Rally 2.0/hardwaresettings")
                .join(rally::DR_FILE)
        })
        .find(|p| p.is_file())
}

#[cfg(windows)]
fn fixed_drives() -> Vec<PathBuf> {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetLogicalDrives() -> u32;
        fn GetDriveTypeW(root: *const u16) -> u32;
    }
    // Query only mounted drive-letter roots, and try the named game folders on fixed disks.
    let mask = unsafe { GetLogicalDrives() };
    (0..26)
        .filter(|i| mask & (1 << i) != 0)
        .map(|i| format!("{}:\\", char::from(b'A' + i)))
        .filter(|s| {
            let wide: Vec<_> = s.encode_utf16().chain(Some(0)).collect();
            unsafe { GetDriveTypeW(wide.as_ptr()) == 3 }
        })
        .map(PathBuf::from)
        .collect()
}

fn rbr_config(chosen: Option<&Path>) -> Option<PathBuf> {
    if let Some(dir) = chosen {
        return Some(dir.join(rally::RBR_FILE));
    }
    let mut dirs: Vec<_> = env::var_os("RBR_DIR")
        .map(PathBuf::from)
        .into_iter()
        .collect();
    dirs.extend(steam_library::game_folders(
        "steamapps/common/Richard Burns Rally",
    ));
    #[cfg(windows)]
    for disk in fixed_drives() {
        dirs.push(disk.join("Richard Burns Rally"));
        dirs.push(disk.join("Games/Richard Burns Rally"));
    }
    #[cfg(not(windows))]
    for prefix in proton_paths::all_prefixes(None) {
        for dir in [
            "drive_c/Richard Burns Rally",
            "drive_c/Games/Richard Burns Rally",
            "drive_c/Program Files/Richard Burns Rally",
            "drive_c/Program Files (x86)/Richard Burns Rally",
        ] {
            dirs.push(prefix.join(dir));
        }
    }
    dirs.into_iter()
        .map(|p| p.join(rally::RBR_FILE))
        .find(|p| rally::rbr(p) != State::Missing)
}

pub(super) fn detect(game: Game, chosen: Option<&Path>) -> Info {
    let mut info = Info {
        state: State::Missing,
        paths: Vec::new(),
        port: 20777,
    };
    match game {
        Game::Ac => {
            let folder = chosen.map(Path::to_owned).or_else(|| {
                steam_library::game_folders("steamapps/common/assettocorsa")
                    .into_iter()
                    .find(|p| p.join("acs.exe").is_file())
            });
            if let Some(folder) = folder {
                info.state = links::ac(&folder);
                info.paths.push(folder);
            }
        }
        Game::Beam => {
            info.paths = beam_folders(chosen);
            info.state = links::beam(&info.paths);
        }
        Game::Dirt => {
            if let Some(file) = dirt_config(chosen) {
                (info.state, info.port) = rally::dirt(&file);
                info.paths.push(file);
            }
        }
        Game::Rbr => {
            info.port = 6777;
            if let Some(file) = rbr_config(chosen) {
                info.state = rally::rbr(&file);
                info.paths.push(file);
            }
        }
    }
    info
}

pub(super) fn port(root: &Path) -> u16 {
    let chosen = super::chosen(root, Game::Dirt);
    dirt_config(chosen.as_deref())
        .map(|file| rally::dirt(&file).1)
        .unwrap_or(20777)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn beam_prefers_current_and_custom_folders_over_old_versions() {
        let temp = tempfile::tempdir().unwrap();
        let local = temp.path().join("local");
        let guess = || beam_locations(vec![local.clone()]);
        for v in ["0.9", "0.25", "version"] {
            fs::create_dir_all(local.join("BeamNG.drive").join(v)).unwrap();
        }
        assert_eq!(guess(), [local.join("BeamNG.drive/0.25")]);
        let current = local.join("BeamNG/BeamNG.drive/current");
        fs::create_dir_all(&current).unwrap();
        assert_eq!(guess(), [current.clone()]);
        let install = temp.path().join("installed game");
        let custom = install.join("my settings/current");
        fs::create_dir_all(&custom).unwrap();
        fs::write(
            local.join("BeamNG/BeamNG.drive.ini"),
            format!("installPath={}\n", install.display()),
        )
        .unwrap();
        fs::write(
            install.join("startup.ini"),
            "; comment\nUserPath = my settings\n",
        )
        .unwrap();
        assert_eq!(guess(), [custom, current]);
        assert!(!install.join("my settings/current/mods").exists());
    }
}
