//! Port of `SharedMemory/AcOnlineLobby.cs`.
//!
//! The online server an Assetto Corsa session runs on, for the race voice room. AC's shared memory has no names of
//! the other drivers (AMS2 and LMU do, and the server matches on those), but joining a server writes it to
//! Documents\Assetto Corsa\cfg\race.ini: [REMOTE] ACTIVE=1, SERVER_IP, SERVER_PORT (also when Content Manager starts
//! it; checked on the owner's PC 8 October 2026). Only a hash of ip:port leaves the PC; the file's GUID (the Steam
//! id), the password and the names stay where they are.

use super::ac_pages::documents_folder;
use super::online_lobby;
use crate::install::read_text;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

/// A race.ini older than this is from an earlier session (AC leaves ACTIVE=1 behind).
pub const MAX_AGE: Duration = Duration::from_secs(12 * 60 * 60);

/// Documents\Assetto Corsa\cfg\race.ini; `None` when the system has no Documents folder to name.
pub fn default_path() -> Option<PathBuf> {
    documents_folder().map(|documents| documents.join("Assetto Corsa").join("cfg").join("race.ini"))
}

/// The lobby id (24 hex characters) of the online server in race.ini, or `None` for an offline session.
/// `path`: `None` for [`default_path`]; `now`: `None` for the system's clock.
pub fn read(path: Option<&Path>, now: Option<SystemTime>) -> Option<String> {
    let default = if path.is_none() { default_path() } else { None };
    let path = path.or(default.as_deref())?;
    let file = std::fs::metadata(path).ok().filter(|file| file.is_file())?;
    let written = file.modified().ok()?;
    // A file written after `now` is not too old.
    if now.unwrap_or_else(SystemTime::now).duration_since(written).is_ok_and(|age| age > MAX_AGE) {
        return None;
    }
    from_ini(read_text(path).ok()?.lines())
}

/// The lobby id from the lines of a race.ini, or `None` when [REMOTE] is not active.
pub fn from_ini<'a>(lines: impl IntoIterator<Item = &'a str>) -> Option<String> {
    let mut in_remote = false;
    let (mut active, mut ip, mut port) = (None, None, None);
    for raw in lines {
        let line = raw.trim();
        if line.starts_with('[') {
            in_remote = line.eq_ignore_ascii_case("[REMOTE]");
            continue;
        }
        if !in_remote {
            continue;
        }
        let Some(eq) = line.find('=').filter(|&eq| eq > 0) else { continue };
        let (key, value) = (line[..eq].trim().to_uppercase(), line[eq + 1..].trim());
        match key.as_str() {
            "ACTIVE" => active = Some(value),
            "SERVER_IP" => ip = Some(value),
            "SERVER_PORT" => port = Some(value),
            _ => {}
        }
    }
    let (ip, port) = (ip.filter(|ip| !ip.is_empty())?, port.filter(|port| !port.is_empty())?);
    if active != Some("1") {
        return None;
    }
    Some(online_lobby::id("ac", &format!("{ip}:{port}")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;

    const ONLINE: &str = "[RACE]\nTRACK=ks_vallelunga\nSERVER_IP=1.1.1.1\n\n[remote]\n ACTIVE = 1 \nSERVER_IP=192.0.2.10\nSERVER_PORT=9600\nGUID=76561190000000000\nPASSWORD=secret\n=odd\n\n[LAP_INVALIDATOR]\nALLOWED_TYRES_OUT=2\nSERVER_PORT=1\n";

    #[test]
    fn the_id_is_a_hash_of_the_server_in_the_remote_section() {
        let id = from_ini(ONLINE.lines()).unwrap();
        assert_eq!(id, online_lobby::id("ac", "192.0.2.10:9600"));
        assert_eq!(id.len(), 24);
        assert!(id.chars().all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase()));
        // Nothing of the address is in it.
        assert!(!id.contains("192") || !id.contains("9600"));
        // Another port is another server.
        assert_ne!(from_ini(ONLINE.replace("9600", "9601").lines()), Some(id));
    }

    #[test]
    fn offline_or_incomplete_is_no_lobby() {
        assert_eq!(from_ini(ONLINE.replace("ACTIVE = 1", "ACTIVE=0").lines()), None);
        assert_eq!(from_ini(ONLINE.replace("SERVER_PORT=9600", "SERVER_PORT=").lines()), None);
        assert_eq!(from_ini(ONLINE.replace("SERVER_IP=192.0.2.10\n", "").lines()), None);
        assert_eq!(from_ini(ONLINE.replace("[remote]", "[REMOTE_OLD]").lines()), None);
        assert_eq!(from_ini("".lines()), None);
        assert_eq!(from_ini(["ACTIVE=1", "SERVER_IP=192.0.2.10", "SERVER_PORT=9600"]), None);
    }

    #[test]
    fn an_old_race_ini_is_from_an_earlier_session() {
        let dir = TestDir::new("ac-online-lobby");
        let path = dir.file("race.ini", ONLINE.replace('\n', "\r\n").as_bytes());
        let expected = Some(online_lobby::id("ac", "192.0.2.10:9600"));
        assert_eq!(read(Some(&path), None), expected);
        let written = std::fs::metadata(&path).unwrap().modified().unwrap();
        assert_eq!(read(Some(&path), Some(written + MAX_AGE)), expected);
        assert_eq!(read(Some(&path), Some(written + MAX_AGE + Duration::from_secs(1))), None);
        // A clock behind the file is not "too old".
        assert_eq!(read(Some(&path), Some(written - Duration::from_secs(60))), expected);
        assert_eq!(read(Some(&dir.path().join("absent.ini")), None), None);
    }
}
