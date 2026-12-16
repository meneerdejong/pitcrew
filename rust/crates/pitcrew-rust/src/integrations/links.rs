use super::{atomic, State};
use pitcrew_services::api::zip::ZipWriter;
use std::{
    fs,
    io::{self, Read},
    path::{Path, PathBuf},
};

macro_rules! asset {
    ($file:literal) => {
        include_bytes!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/../../../PitCrew.Services/Integrations/",
            $file
        ))
        .as_slice()
    };
}
const AC: [(&str, &[u8]); 3] = [
    ("pitcrew.lua", asset!("AssettoCorsa/pitcrew.lua")),
    ("manifest.ini", asset!("AssettoCorsa/manifest.ini")),
    ("icon.png", asset!("AssettoCorsa/icon.png")),
];
const BNG: [(&str, &[u8]); 4] = [
    (
        "lua/vehicle/protocols/pitcrew.lua",
        asset!("BeamNG/pitcrew.lua"),
    ),
    (
        "lua/vehicle/extensions/pitcrewDriftAi.lua",
        asset!("BeamNG/pitcrew_driftai.lua"),
    ),
    (
        "lua/ge/extensions/pitcrewGame.lua",
        asset!("BeamNG/pitcrew_game.lua"),
    ),
    (
        "scripts/pitcrew/modScript.lua",
        asset!("BeamNG/pitcrew_modscript.lua"),
    ),
];

pub(super) fn ac(game: &Path) -> State {
    if !game.join("acs.exe").is_file() {
        return State::Missing;
    }
    if !game.join("extension/lua").is_dir() {
        return State::NoCsp;
    }
    let app = game.join("apps/lua/pitcrew");
    if AC.iter().any(|(name, _)| !app.join(name).is_file()) {
        return State::Off;
    }
    if AC.iter().all(|(name, data)| {
        fs::metadata(app.join(name)).is_ok_and(|s| s.len() == data.len() as u64)
            && fs::read(app.join(name)).is_ok_and(|s| s == *data)
    }) {
        State::Ready
    } else {
        State::Outdated
    }
}

pub(super) fn install_ac(game: &Path) -> io::Result<()> {
    if !matches!(ac(game), State::Ready | State::Outdated | State::Off) {
        return Err(io::Error::other("Assetto Corsa / CSP"));
    }
    let app = game.join("apps/lua/pitcrew");
    fs::create_dir_all(&app)?;
    for (name, data) in AC {
        atomic(&app.join(name), data)?;
    }
    Ok(())
}

pub(super) fn beam(folders: &[PathBuf]) -> State {
    if folders.is_empty() {
        return State::Missing;
    }
    let mut installed = false;
    for dir in folders {
        let path = dir.join("mods/pitcrew.zip");
        if !path.is_file() {
            continue;
        }
        installed = true;
        let verified = (|| -> Option<bool> {
            let mut archive = zip::ZipArchive::new(fs::File::open(&path).ok()?).ok()?;
            for (name, data) in BNG {
                let mut asset = archive.by_name(name).ok()?;
                if asset.size() != data.len() as u64 {
                    return Some(false);
                }
                let mut buf = Vec::with_capacity(data.len());
                (&mut asset)
                    .take(data.len() as u64 + 1)
                    .read_to_end(&mut buf)
                    .ok()?;
                if buf != data {
                    return Some(false);
                }
            }
            Some(true)
        })();
        if verified != Some(true) {
            return State::Outdated;
        }
    }
    if installed {
        State::Ready
    } else {
        State::Off
    }
}

pub(super) fn install_beam(folders: &[PathBuf]) -> io::Result<()> {
    if folders.is_empty() {
        return Err(io::Error::other("BeamNG.drive"));
    }
    let mut zip = ZipWriter::new(Vec::new());
    for (name, data) in BNG {
        zip.add(name, data, true)?;
    }
    let bytes = zip.finish()?;
    for dir in folders {
        if !dir.is_dir() {
            return Err(io::Error::new(
                io::ErrorKind::NotFound,
                dir.display().to_string(),
            ));
        }
        let mods = dir.join("mods");
        fs::create_dir_all(&mods)?;
        atomic(&mods.join("pitcrew.zip"), &bytes)?;
    }
    Ok(())
}

const MAX_ASSET: u64 = 512 * 1024;

/// SHA-256 over file contents, not ZIP metadata or compression settings.
/// Normalise Windows line endings in the text files only.
fn digest<'a>(files: impl IntoIterator<Item = (&'a str, Vec<u8>)>) -> Option<String> {
    use sha2::{Digest, Sha256};
    let mut sha = Sha256::new();
    for (name, data) in files {
        sha.update(name.as_bytes());
        sha.update([0]);
        if name.ends_with(".png") {
            sha.update(data);
        } else {
            sha.update(
                std::str::from_utf8(&data)
                    .ok()?
                    .replace("\r\n", "\n")
                    .as_bytes(),
            );
        }
        sha.update([0]);
    }
    Some(format!("{:x}", sha.finalize()))
}

fn bounded_read(reader: impl Read) -> Option<Vec<u8>> {
    let mut bytes = Vec::new();
    reader.take(MAX_ASSET + 1).read_to_end(&mut bytes).ok()?;
    (bytes.len() <= MAX_ASSET as usize).then_some(bytes)
}

fn ac_original(folder: &Path) -> Option<String> {
    let app = folder.join("apps/lua/pitcrew");
    if ["apps", "apps/lua", "apps/lua/pitcrew"]
        .iter()
        .any(|d| folder.join(d).is_symlink())
    {
        return None;
    }
    let mut files = Vec::new();
    for (name, _) in AC {
        let path = app.join(name);
        if !fs::symlink_metadata(&path).ok()?.is_file() {
            return None;
        }
        files.push((name, bounded_read(fs::File::open(path).ok()?)?));
    }
    digest(files)
}

fn beam_original(folder: &Path) -> Option<String> {
    let path = folder.join("mods/pitcrew.zip");
    let meta = fs::symlink_metadata(&path).ok()?;
    if folder.join("mods").is_symlink() || !meta.is_file() || meta.len() > MAX_ASSET {
        return None;
    }
    let mut archive = zip::ZipArchive::new(fs::File::open(path).ok()?).ok()?;
    // The PCB1-3 links shipped only the protocol, then also the drift AI.
    // Unknown or extra members may be the driver's work.
    if !matches!(archive.len(), 1 | 2 | 4) {
        return None;
    }
    let mut files = Vec::new();
    for &(name, _) in &BNG[..archive.len()] {
        files.push((name, bounded_read(archive.by_name(name).ok()?)?));
    }
    digest(files)
}

pub(super) fn upgrade(
    game: super::Game,
    paths: &[PathBuf],
    allowed: impl Fn() -> bool,
) -> Option<io::Result<()>> {
    use super::{originals, Game};
    let known = match game {
        Game::Ac => originals::AC,
        Game::Beam => originals::BEAM,
        _ => return None,
    };
    upgrade_originals(game, paths, known, allowed)
}

fn upgrade_originals(
    game: super::Game,
    paths: &[PathBuf],
    known: &[&str],
    allowed: impl Fn() -> bool,
) -> Option<io::Result<()>> {
    use super::Game;
    let mut updated = None;
    for folder in paths {
        let inspect = match game {
            Game::Ac => ac_original,
            Game::Beam => beam_original,
            _ => return None,
        };
        let Some(signature) = inspect(folder).filter(|s| known.contains(&s.as_str())) else {
            continue;
        };
        // Recheck the file after the process check. A missing sibling profile
        // or a customised copy never receives an automatic first install.
        if !allowed() || inspect(folder) != Some(signature) {
            continue;
        }
        let result = if game == Game::Ac {
            install_ac(folder)
        } else {
            install_beam(std::slice::from_ref(folder))
        };
        if result.is_err() {
            return Some(result);
        }
        updated = Some(Ok(()));
    }
    updated
}

#[cfg(test)]
mod tests {
    use super::super::Game;
    use super::*;

    #[test]
    fn only_a_known_closed_game_link_is_replaced_and_only_in_its_original_folder() {
        let temp = tempfile::tempdir().unwrap();
        let dirs: Vec<_> = ["original", "custom", "uninstalled"]
            .map(|name| temp.path().join(name))
            .into();
        for dir in &dirs {
            fs::create_dir(dir).unwrap();
        }
        let write_link = |dir: &Path, extra| {
            let mods = dir.join("mods");
            fs::create_dir(&mods).unwrap();
            let mut zip = ZipWriter::new(Vec::new());
            zip.add(BNG[0].0, b"previous\r\nprotocol", true).unwrap();
            if extra {
                zip.add("own.lua", b"do not replace", true).unwrap();
            }
            fs::write(mods.join("pitcrew.zip"), zip.finish().unwrap()).unwrap();
        };
        write_link(&dirs[0], false);
        write_link(&dirs[1], true);
        let custom = dirs[1].join("mods/pitcrew.zip");
        let before = fs::read(&custom).unwrap();
        let old = digest([(BNG[0].0, b"previous\nprotocol".to_vec())]).unwrap();
        let known = [old.as_str()];
        assert!(upgrade(Game::Beam, &dirs, || true).is_none());
        assert!(upgrade_originals(Game::Beam, &dirs, &known, || false).is_none());
        assert_eq!(beam(&dirs[..1]), State::Outdated);
        upgrade_originals(Game::Beam, &dirs, &known, || true)
            .unwrap()
            .unwrap();
        assert_eq!(beam(&dirs[..1]), State::Ready);
        assert_eq!(fs::read(custom).unwrap(), before);
        assert!(!dirs[2].join("mods").exists());
        assert!(upgrade_originals(Game::Beam, &dirs, &known, || true).is_none());
    }

    #[test]
    fn assetto_manual_edits_before_or_during_the_process_check_are_preserved() {
        let temp = tempfile::tempdir().unwrap();
        let game = temp.path();
        fs::write(game.join("acs.exe"), []).unwrap();
        fs::create_dir_all(game.join("extension/lua")).unwrap();
        let dirs = [game.to_owned()];
        assert!(upgrade(Game::Ac, &dirs, || true).is_none());
        assert!(!game.join("apps").exists());
        install_ac(game).unwrap();
        let lua = game.join("apps/lua/pitcrew/pitcrew.lua");
        fs::write(&lua, b"previous script").unwrap();
        let old = ac_original(game).unwrap();
        let known = [old.as_str()];
        assert!(upgrade(Game::Ac, &dirs, || true).is_none());
        assert!(upgrade_originals(Game::Ac, &dirs, &known, || {
            fs::write(&lua, b"custom").unwrap();
            true
        })
        .is_none());
        assert_eq!(fs::read(&lua).unwrap(), b"custom");
        fs::write(&lua, b"previous script").unwrap();
        upgrade_originals(Game::Ac, &dirs, &known, || true)
            .unwrap()
            .unwrap();
        assert_eq!(ac(game), State::Ready);
    }
}
