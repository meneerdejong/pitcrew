use base64::{engine::general_purpose::STANDARD, Engine};
use pitcrew_services::phrases::L;
use reqwest::{redirect::Policy, Client, Response};
use ring::signature::{UnparsedPublicKey, ECDSA_P256_SHA256_FIXED};
use semver::Version;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::Write,
    path::{Path, PathBuf},
    sync::atomic::{AtomicBool, AtomicU8, Ordering},
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use url::Url;
const LIMIT: u64 = 1536 * 1024 * 1024;
const MAX_MANIFEST: u64 = 16 * 1024;
const SCHEMA: &str = "pitcrew-rust-release-v1";
pub(super) fn rejected() -> String {
    L::get("ui.rust_update.rejected")
}
fn failure() -> String {
    L::get("ui.linux.signed_failed")
}
fn now() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}
#[derive(Serialize, Deserialize, Clone, Default, PartialEq)]
pub struct Source {
    pub base: String,
    pub public_key: String,
}
impl Source {
    fn dir(&self, target: &str) -> Result<Url, String> {
        let mut u = Url::parse(self.base.trim()).map_err(|_| rejected())?;
        let test_loopback = cfg!(test)
            && u.scheme() == "http"
            && u.host_str()
                .and_then(|v| v.parse::<std::net::IpAddr>().ok())
                .is_some_and(|ip| ip.is_loopback());
        if (!test_loopback && u.scheme() != "https")
            || u.host().is_none()
            || !u.username().is_empty()
            || u.password().is_some()
            || u.query().is_some()
            || u.fragment().is_some()
            || !matches!(target, "linux-x64" | "windows-x64")
        {
            return Err(rejected());
        }
        u.path_segments_mut()
            .map_err(|_| rejected())?
            .pop_if_empty()
            .extend(["pitcrew-rust-v1", target, ""]);
        Ok(u)
    }
    fn key(&self) -> Result<Vec<u8>, String> {
        STANDARD
            .decode(self.public_key.trim())
            .ok()
            .filter(|v| v.len() == 65 && v[0] == 4)
            .ok_or_else(rejected)
    }
    pub fn valid(&self, target: &str) -> bool {
        self.key().is_ok() && self.dir(target).is_ok()
    }
    fn trust_id(&self, target: &str) -> Result<String, String> {
        let mut h = Sha256::new();
        h.update(self.dir(target)?.as_str());
        h.update(self.key()?);
        Ok(format!("{:x}", h.finalize()))
    }
}
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Envelope {
    pub payload: String,
    pub signature: String,
}
#[derive(Clone, Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
pub(super) struct Metadata {
    pub schema: String,
    pub product: String,
    pub target: String,
    pub version: String,
    pub sequence: u64,
    pub expires: u64,
    pub file: String,
    pub size: u64,
    pub sha256: String,
}
#[derive(Clone)]
pub struct Offer {
    pub(super) release: Metadata,
    pub(super) envelope: Vec<u8>,
}
impl Offer {
    pub fn version(&self) -> &str {
        &self.release.version
    }
}
pub enum Check {
    None,
    Current,
    Available(Offer),
}
#[derive(Serialize, Deserialize)]
struct Seen {
    sequence: u64,
    version: String,
    digest: String,
}
fn http(timeout: Duration) -> Result<Client, String> {
    Client::builder()
        .user_agent(concat!("PitCrew-Rust/", env!("CARGO_PKG_VERSION")))
        .redirect(Policy::none())
        .connect_timeout(Duration::from_secs(8))
        .read_timeout(Duration::from_secs(20))
        .timeout(timeout)
        .build()
        .map_err(|_| failure())
}
async fn fetch(url: Url, timeout: Duration) -> Result<Response, String> {
    http(timeout)?.get(url).send().await.map_err(|_| failure())
}
fn cancellable<T>(
    flag: &AtomicBool,
    future: impl std::future::Future<Output = Result<T, String>>,
) -> Result<T, String> {
    if flag.load(Ordering::Acquire) {
        return Err(failure());
    }
    let rt = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|_| failure())?;
    rt.block_on(async{
        tokio::pin!(future);
        loop{tokio::select!{result=&mut future=>return result,_=tokio::time::sleep(Duration::from_millis(40))=>if flag.load(Ordering::Acquire){return Err(failure())}}}
    })
}
fn verify(
    source: &Source,
    envelope: &[u8],
    target: &str,
    at: u64,
) -> Result<(Metadata, Version, String), String> {
    let e: Envelope = serde_json::from_slice(envelope).map_err(|_| rejected())?;
    let payload = STANDARD.decode(e.payload).map_err(|_| rejected())?;
    let signature = STANDARD.decode(e.signature).map_err(|_| rejected())?;
    if payload.len() > 4096 {
        return Err(rejected());
    }
    UnparsedPublicKey::new(&ECDSA_P256_SHA256_FIXED, source.key()?)
        .verify(&payload, &signature)
        .map_err(|_| rejected())?;
    let m: Metadata = serde_json::from_slice(&payload).map_err(|_| rejected())?;
    let version = Version::parse(&m.version).map_err(|_| rejected())?;
    if m.schema != SCHEMA
        || m.product != "pitcrew-rust"
        || m.target != target
        || m.sequence == 0
        || m.expires <= at
        || m.size == 0
        || m.size > LIMIT
        || !version.pre.is_empty()
        || !version.build.is_empty()
        || m.file != format!("PitCrew-Rust-{version}-{target}.zip")
        || m.sha256.len() != 64
        || !m
            .sha256
            .bytes()
            .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
    {
        return Err(rejected());
    }
    Ok((m, version, format!("{:x}", Sha256::digest(&payload))))
}
fn remember(
    root: &Path,
    source: &Source,
    target: &str,
    m: &Metadata,
    version: &Version,
    digest: &str,
) -> Result<(), String> {
    let file = format!("rust-release-{}.json", source.trust_id(target)?);
    let path = root.join(&file);
    match fs::read(&path) {
        Ok(bytes) => {
            let old: Seen = serde_json::from_slice(&bytes).map_err(|_| rejected())?;
            if m.sequence < old.sequence
                || *version < Version::parse(&old.version).map_err(|_| rejected())?
                || m.sequence == old.sequence && digest != old.digest
            {
                return Err(rejected());
            }
            if m.sequence == old.sequence {
                return Ok(());
            }
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => (),
        Err(_) => return Err(failure()),
    }
    let next = Seen {
        sequence: m.sequence,
        version: m.version.clone(),
        digest: digest.into(),
    };
    crate::resources::save_setting(
        root,
        &file,
        &serde_json::to_string(&next).expect("release fields"),
    )
    .map_err(|_| failure())
}
pub fn check(
    source: &Source,
    target: &str,
    current: &str,
    root: &Path,
    cancel: &AtomicBool,
) -> Result<Check, String> {
    if cancel.load(Ordering::Acquire) {
        return Err(failure());
    }
    source.key()?;
    let url = source
        .dir(target)?
        .join("release.json")
        .map_err(|_| rejected())?;
    let bytes = cancellable(cancel, async {
        let mut response = fetch(url, Duration::from_secs(10)).await?;
        if matches!(response.status().as_u16(), 204 | 404) {
            return Ok(None);
        }
        if response.status().as_u16() != 200
            || response.content_length().is_some_and(|s| s > MAX_MANIFEST)
        {
            return Err(failure());
        }
        let mut bytes = Vec::new();
        while let Some(chunk) = response.chunk().await.map_err(|_| failure())? {
            if chunk.len() as u64 > MAX_MANIFEST - bytes.len() as u64 {
                return Err(rejected());
            }
            bytes.extend_from_slice(&chunk);
        }
        Ok(Some(bytes))
    })?;
    let Some(bytes) = bytes else {
        return Ok(Check::None);
    };
    if bytes.len() as u64 > MAX_MANIFEST || cancel.load(Ordering::Acquire) {
        return Err(failure());
    }
    let (release, version, digest) = verify(source, &bytes, target, now())?;
    let current = Version::parse(current).map_err(|_| rejected())?;
    remember(root, source, target, &release, &version, &digest)?;
    Ok(if version > current {
        Check::Available(Offer {
            release,
            envelope: bytes,
        })
    } else {
        Check::Current
    })
}
pub fn download(
    source: &Source,
    offer: &Offer,
    target: &str,
    current: &str,
    root: &Path,
    folder: &Path,
    cancel: &AtomicBool,
    progress: &AtomicU8,
) -> Result<PathBuf, String> {
    let (m, version, digest) = verify(source, &offer.envelope, target, now())?;
    if version <= Version::parse(current).map_err(|_| rejected())? || cancel.load(Ordering::Acquire)
    {
        return Err(rejected());
    }
    remember(root, source, target, &m, &version, &digest)?;
    let dest = folder.join(&m.file);
    if dest.try_exists().map_err(|_| failure())? {
        return Err(L::get("ui.rust_update.exists"));
    }
    let url = source.dir(target)?.join(&m.file).map_err(|_| rejected())?;
    let mut temp = tempfile::NamedTempFile::new_in(folder).map_err(|_| failure())?;
    let (n, hash) = cancellable(cancel, async {
        let mut input = fetch(url, Duration::from_secs(1800)).await?;
        if input.status().as_u16() != 200
            || input.content_length().is_some_and(|size| size != m.size)
        {
            return Err(rejected());
        }
        let mut n = 0u64;
        let mut hash = Sha256::new();
        while let Some(chunk) = input.chunk().await.map_err(|_| failure())? {
            if cancel.load(Ordering::Acquire) {
                return Err(failure());
            }
            n += chunk.len() as u64;
            if n > m.size {
                return Err(rejected());
            }
            hash.update(&chunk);
            temp.write_all(&chunk).map_err(|_| failure())?;
            progress.store((n * 99 / m.size) as u8, Ordering::Relaxed);
        }
        Ok((n, hash))
    })?;
    if n != m.size || format!("{:x}", hash.finalize()) != m.sha256 {
        return Err(rejected());
    }
    temp.as_file_mut().sync_all().map_err(|_| failure())?;
    super::bundle::verify(temp.as_file(), &m.version, target, cancel)?;
    verify(source, &offer.envelope, target, now())?;
    remember(root, source, target, &m, &version, &digest)?;
    if cancel.load(Ordering::Acquire) {
        return Err(failure());
    }
    temp.persist_noclobber(&dest).map_err(|_| failure())?;
    progress.store(100, Ordering::Relaxed);
    Ok(dest)
}
