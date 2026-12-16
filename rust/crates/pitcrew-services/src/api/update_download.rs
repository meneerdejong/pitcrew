//! Port of `UpdateDownloadPolicy.cs`: the updater never sends an account token, accepts only PitCrew HTTPS, and
//! verifies the release hash.
//!
//! The C# takes an `HttpClient`; here the one request it makes sits behind [`Fetcher`], so the policy can be tested
//! without a network (its hosts are the real ones, which no test may call).

use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::time::Duration;

use ring::digest;
use ring::rand::{SecureRandom, SystemRandom};

use super::host::{is_cancelled, Cancel, CANCELLED_MESSAGE};
use super::url::{self, Address};
use super::wire;

/// The answer to one GET that follows no redirect.
pub struct Fetched {
    pub status: u16,
    /// The `Location` header.
    pub location: Option<String>,
    /// The `Content-Length` header.
    pub content_length: Option<u64>,
    /// The address that answered, when it is another than the one asked (`response.RequestMessage.RequestUri`).
    pub answered_by: Option<String>,
    pub body: Box<dyn Read>,
}

/// One GET without credentials and without following a redirect. `stall` is how long the headers, and after them
/// every read of the body, may take.
pub trait Fetcher {
    fn get(&self, url: &str, stall: Duration) -> Result<Fetched, String>;
}

/// The fetcher of the app: plain `ureq`, no redirects, no account token, no overall timeout.
#[derive(Default)]
pub struct HttpFetcher;

impl HttpFetcher {
    pub fn new() -> Self {
        Self
    }
}

impl Fetcher for HttpFetcher {
    fn get(&self, url: &str, stall: Duration) -> Result<Fetched, String> {
        let agent = ureq::AgentBuilder::new()
            .user_agent(concat!("PitCrew-Rust/", env!("CARGO_PKG_VERSION")))
            .redirects(0)
            .timeout_connect(stall)
            .timeout_read(stall)
            .build();
        let response = match agent.get(url).call() {
            Ok(response) | Err(ureq::Error::Status(_, response)) => response,
            Err(error) => return Err(error.to_string()),
        };
        Ok(Fetched {
            status: response.status(),
            location: response.header("Location").map(str::to_string),
            content_length: response.header("Content-Length").and_then(|v| v.trim().parse().ok()),
            answered_by: Some(response.get_url().to_string()),
            body: response.into_reader(),
        })
    }
}

pub struct UpdateDownloadPolicy;

impl UpdateDownloadPolicy {
    pub fn is_trusted_url(url: &str) -> bool {
        Address::parse(url).is_some_and(|uri| {
            uri.scheme == "https"
                && uri.is_default_port()
                && uri.user_info.is_empty()
                && matches!(uri.host.as_str(), "pit.pitcrewdrive.nl" | "pitcrewdrive.nl" | "api.pitcrewdrive.nl")
        })
    }

    pub fn is_sha256(value: Option<&str>) -> bool {
        value.is_some_and(|v| v.len() == 64 && v.bytes().all(|b| b.is_ascii_hexdigit()))
    }

    /// `PitCrew-<32 hex digits>.msi` with a new random name.
    pub fn new_installer_path(directory: &Path) -> PathBuf {
        let mut id = [0u8; 16];
        // Without the system's random numbers the name is still one of this moment
        if SystemRandom::new().fill(&mut id).is_err() {
            let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_nanos());
            id = nanos.to_le_bytes();
        }
        directory.join(format!("PitCrew-{}.msi", wire::hex(&id, false)))
    }

    /// Downloads the installer into `directory` and hands its path back when its SHA-256 is the expected one.
    /// `Ok(None)`: refused (an untrusted address, no hash, too large, the wrong hash). `Err`: what the C# throws
    /// (no answer, an error status, a stalled download, cancelled), with the message.
    pub fn download_verified(
        fetcher: &dyn Fetcher, url: &str, expected_sha256: Option<&str>, directory: &Path, progress: Option<&dyn Fn(i32)>,
        cancel: Cancel, stall_timeout: Option<Duration>,
    ) -> Result<Option<PathBuf>, String> {
        let Some(expected) = expected_sha256.filter(|_| Self::is_trusted_url(url) && Self::is_sha256(expected_sha256)) else {
            return Ok(None);
        };
        let stall = stall_timeout.unwrap_or(Duration::from_secs(30));
        let mut url = url.to_string();
        let mut path: Option<PathBuf> = None;
        let mut verified = false;
        let mut run = || -> Result<Option<PathBuf>, String> {
            for _redirects in 0..=3 {
                if !Self::is_trusted_url(&url) {
                    return Ok(None);
                }
                if is_cancelled(cancel) {
                    return Err(CANCELLED_MESSAGE.to_string());
                }
                let mut response = fetcher.get(&url, stall)?;
                if let (300..=399, Some(location)) = (response.status, response.location.as_deref()) {
                    url = url::resolve(&url, location).ok_or_else(|| "Invalid URI: The format of the URI could not be determined.".to_string())?;
                    continue;
                }
                if !(200..=299).contains(&response.status) {
                    return Err(format!("Response status code does not indicate success: {}.", response.status));
                }
                if !Self::is_trusted_url(response.answered_by.as_deref().unwrap_or(&url)) {
                    return Ok(None);
                }
                fs::create_dir_all(directory).map_err(|e| e.to_string())?;
                let target = Self::new_installer_path(directory);
                path = Some(target.clone());
                let length = response.content_length;
                const MAX_BYTES: u64 = 1536 * 1024 * 1024;
                if length.is_some_and(|l| l > MAX_BYTES) {
                    return Ok(None);
                }
                {
                    let mut output = OpenOptions::new().write(true).create_new(true).open(&target).map_err(|e| e.to_string())?;
                    let mut buffer = vec![0u8; 81920];
                    let mut total: u64 = 0;
                    loop {
                        if is_cancelled(cancel) {
                            return Err(CANCELLED_MESSAGE.to_string());
                        }
                        let read = response.body.read(&mut buffer).map_err(|e| e.to_string())?;
                        if read == 0 {
                            break;
                        }
                        total += read as u64;
                        if total > MAX_BYTES {
                            return Err("Installer exceeds the download limit".to_string());
                        }
                        output.write_all(&buffer[..read]).map_err(|e| e.to_string())?;
                        if let (Some(length), Some(progress)) = (length.filter(|l| *l > 0), progress) {
                            progress((100 * total / length) as i32);
                        }
                    }
                }
                verified = Self::matches_sha256(&target, expected).map_err(|e| e.to_string())?;
                return Ok(verified.then_some(target));
            }
            Ok(None)
        };
        let result = run();
        if !verified {
            if let Some(path) = &path {
                let _ = fs::remove_file(path);
            }
        }
        result
    }

    pub fn matches_sha256(path: &Path, expected: &str) -> std::io::Result<bool> {
        if !Self::is_sha256(Some(expected)) {
            return Ok(false);
        }
        let mut stream = File::open(path)?;
        let mut context = digest::Context::new(&digest::SHA256);
        let mut buffer = vec![0u8; 81920];
        loop {
            let read = stream.read(&mut buffer)?;
            if read == 0 {
                break;
            }
            context.update(&buffer[..read]);
        }
        Ok(wire::hex(context.finish().as_ref(), false) == expected.to_ascii_lowercase())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    /// Plays scripted answers and notes what was asked; nothing leaves the process.
    struct Script {
        asked: RefCell<Vec<String>>,
        answers: RefCell<Vec<(u16, Option<&'static str>, Vec<u8>)>>,
    }

    impl Script {
        fn new(answers: Vec<(u16, Option<&'static str>, Vec<u8>)>) -> Self {
            Self { asked: RefCell::new(Vec::new()), answers: RefCell::new(answers) }
        }
    }

    impl Fetcher for Script {
        fn get(&self, url: &str, _stall: Duration) -> Result<Fetched, String> {
            self.asked.borrow_mut().push(url.to_string());
            let mut answers = self.answers.borrow_mut();
            if answers.is_empty() {
                return Err("no answer scripted".to_string());
            }
            let (status, location, body) = answers.remove(0);
            Ok(Fetched {
                status,
                location: location.map(str::to_string),
                content_length: Some(body.len() as u64),
                answered_by: None,
                body: Box::new(std::io::Cursor::new(body)),
            })
        }
    }

    fn folder(name: &str) -> PathBuf {
        let folder = std::env::temp_dir().join(format!("pitcrew-update-test-{}-{name}", std::process::id()));
        let _ = fs::remove_dir_all(&folder);
        folder
    }

    #[test]
    fn only_pitcrew_https_is_trusted() {
        assert!(UpdateDownloadPolicy::is_trusted_url("https://pit.pitcrewdrive.nl/downloads/PitCrew.msi"));
        assert!(UpdateDownloadPolicy::is_trusted_url("https://PitCrewDrive.nl/x"));
        assert!(UpdateDownloadPolicy::is_trusted_url("https://api.pitcrewdrive.nl:443/x"));
        assert!(!UpdateDownloadPolicy::is_trusted_url("http://pitcrewdrive.nl/x"));
        assert!(!UpdateDownloadPolicy::is_trusted_url("https://pitcrewdrive.nl:8443/x"));
        assert!(!UpdateDownloadPolicy::is_trusted_url("https://user@pitcrewdrive.nl/x"));
        assert!(!UpdateDownloadPolicy::is_trusted_url("https://pitcrewdrive.nl.example.com/x"));
        assert!(!UpdateDownloadPolicy::is_trusted_url("/x"));
        assert!(UpdateDownloadPolicy::is_sha256(Some(&"aB".repeat(32))));
        assert!(!UpdateDownloadPolicy::is_sha256(Some(&"g".repeat(64))));
        assert!(!UpdateDownloadPolicy::is_sha256(Some("abc")));
        assert!(!UpdateDownloadPolicy::is_sha256(None));
    }

    #[test]
    fn a_download_is_kept_only_with_the_right_hash() {
        let data = b"installer bytes".to_vec();
        let hash = wire::sha256_hex(&data).to_ascii_uppercase();
        let dir = folder("ok");

        // A redirect to a trusted address is followed; the file is kept
        let script = Script::new(vec![(302, Some("/files/PitCrew.msi"), Vec::new()), (200, None, data.clone())]);
        let seen = RefCell::new(Vec::new());
        let progress = |p: i32| seen.borrow_mut().push(p);
        let path = UpdateDownloadPolicy::download_verified(
            &script, "https://pitcrewdrive.nl/download", Some(&hash), &dir, Some(&progress), None, None,
        )
        .unwrap()
        .expect("verified");
        assert_eq!(*script.asked.borrow(), ["https://pitcrewdrive.nl/download", "https://pitcrewdrive.nl/files/PitCrew.msi"]);
        assert_eq!(fs::read(&path).unwrap(), data);
        assert_eq!(*seen.borrow(), [100]);
        let name = path.file_name().unwrap().to_string_lossy().into_owned();
        assert!(name.starts_with("PitCrew-") && name.ends_with(".msi") && name.len() == 8 + 32 + 4);

        // The wrong hash: nothing is left behind
        let dir = folder("wrong");
        let script = Script::new(vec![(200, None, data.clone())]);
        let wrong = "0".repeat(64);
        let result = UpdateDownloadPolicy::download_verified(&script, "https://pitcrewdrive.nl/d", Some(&wrong), &dir, None, None, None);
        assert_eq!(result, Ok(None));
        assert_eq!(fs::read_dir(&dir).unwrap().count(), 0);

        // A redirect away from PitCrew is not followed; no hash or an untrusted start asks nothing at all
        let script = Script::new(vec![(302, Some("https://example.com/PitCrew.msi"), Vec::new())]);
        assert_eq!(UpdateDownloadPolicy::download_verified(&script, "https://pitcrewdrive.nl/d", Some(&hash), &dir, None, None, None), Ok(None));
        assert_eq!(script.asked.borrow().len(), 1);
        let script = Script::new(Vec::new());
        assert_eq!(UpdateDownloadPolicy::download_verified(&script, "https://pitcrewdrive.nl/d", None, &dir, None, None, None), Ok(None));
        assert_eq!(UpdateDownloadPolicy::download_verified(&script, "https://example.com/d", Some(&hash), &dir, None, None, None), Ok(None));
        assert!(script.asked.borrow().is_empty());

        // More than three redirects, and an error status
        let hop = || (302, Some("/again"), Vec::new());
        let script = Script::new(vec![hop(), hop(), hop(), hop(), (200, None, data.clone())]);
        assert_eq!(UpdateDownloadPolicy::download_verified(&script, "https://pitcrewdrive.nl/d", Some(&hash), &dir, None, None, None), Ok(None));
        assert_eq!(script.asked.borrow().len(), 4);
        let script = Script::new(vec![(404, None, Vec::new())]);
        assert!(UpdateDownloadPolicy::download_verified(&script, "https://pitcrewdrive.nl/d", Some(&hash), &dir, None, None, None).is_err());
        let _ = fs::remove_dir_all(folder("ok"));
        let _ = fs::remove_dir_all(folder("wrong"));
    }
}
