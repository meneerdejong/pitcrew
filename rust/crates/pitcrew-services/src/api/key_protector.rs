//! Port of `ApiKeyProtector.cs`.

use std::fmt;

use super::wire::{base64_decode, base64_encode};

const ENTROPY: &[u8] = b"PitCrew.AiSettings.v1";

/// The C#'s `CryptographicException`: the key could not be protected.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProtectError(pub String);

impl fmt::Display for ProtectError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for ProtectError {}

/// Encrypts/decrypts API keys using Windows DPAPI (current user scope).
/// Encrypted data is returned as a Base64 string suitable for JSON storage.
/// Backward compatible: plain-text keys from old settings files are returned as-is.
///
/// Outside Windows (the Linux build, Docs/LINUX-SUPPORT.md) there is no DPAPI: see [`local_key`].
pub struct ApiKeyProtector;

impl ApiKeyProtector {
    pub fn protect(plain_text: &str) -> Result<String, ProtectError> {
        if plain_text.is_empty() {
            return Ok(String::new());
        }
        #[cfg(windows)]
        {
            dpapi::protect(plain_text.as_bytes(), ENTROPY).map(|sealed| base64_encode(&sealed))
        }
        #[cfg(not(windows))]
        {
            local_key::protect(plain_text.as_bytes(), &local_key::key_path())
        }
    }

    pub fn unprotect(base64_cipher: &str) -> String {
        if base64_cipher.is_empty() {
            return String::new();
        }
        #[cfg(windows)]
        {
            // Not valid Base64, or not ours to open: a plain-text key from before encryption was added
            let Some(encrypted) = base64_decode(base64_cipher) else {
                return base64_cipher.to_string();
            };
            match dpapi::unprotect(&encrypted, ENTROPY) {
                Some(plain) => String::from_utf8_lossy(&plain).into_owned(),
                None => base64_cipher.to_string(),
            }
        }
        #[cfg(not(windows))]
        {
            local_key::unprotect(base64_cipher, &local_key::key_path())
        }
    }
}

#[cfg(windows)]
mod dpapi {
    use super::ProtectError;
    use std::ptr;
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::Security::Cryptography::{
        CryptProtectData, CryptUnprotectData, CRYPTPROTECT_UI_FORBIDDEN, CRYPT_INTEGER_BLOB,
    };

    fn blob(data: &[u8]) -> CRYPT_INTEGER_BLOB {
        CRYPT_INTEGER_BLOB { cbData: data.len() as u32, pbData: data.as_ptr() as *mut u8 }
    }

    /// Copies what Windows handed back and frees it.
    fn take(out: CRYPT_INTEGER_BLOB) -> Vec<u8> {
        if out.pbData.is_null() {
            return Vec::new();
        }
        // SAFETY: Windows filled `out` with a buffer of cbData bytes that is ours to free with LocalFree.
        unsafe {
            let bytes = std::slice::from_raw_parts(out.pbData, out.cbData as usize).to_vec();
            LocalFree(out.pbData.cast());
            bytes
        }
    }

    /// `ProtectedData.Protect(data, entropy, DataProtectionScope.CurrentUser)`.
    pub fn protect(data: &[u8], entropy: &[u8]) -> Result<Vec<u8>, ProtectError> {
        let input = blob(data);
        let salt = blob(entropy);
        let mut out = CRYPT_INTEGER_BLOB { cbData: 0, pbData: ptr::null_mut() };
        // SAFETY: the blobs point at slices that live through the call; `out` is filled by Windows.
        let ok = unsafe {
            CryptProtectData(&input, ptr::null(), &salt, ptr::null(), ptr::null(), CRYPTPROTECT_UI_FORBIDDEN, &mut out)
        };
        if ok == 0 {
            return Err(ProtectError("Windows could not protect the key".to_string()));
        }
        Ok(take(out))
    }

    /// `ProtectedData.Unprotect`; `None` where that throws a CryptographicException.
    pub fn unprotect(data: &[u8], entropy: &[u8]) -> Option<Vec<u8>> {
        let input = blob(data);
        let salt = blob(entropy);
        let mut out = CRYPT_INTEGER_BLOB { cbData: 0, pbData: ptr::null_mut() };
        // SAFETY: as in `protect`.
        let ok = unsafe {
            CryptUnprotectData(&input, ptr::null_mut(), &salt, ptr::null(), ptr::null(), CRYPTPROTECT_UI_FORBIDDEN, &mut out)
        };
        if ok == 0 {
            return None;
        }
        Some(take(out))
    }
}

/// AES-GCM with a key of this user's own: 32 random bytes, made the first time a key is saved, in a file only this
/// user may read (0600) next to the app's data. That is what DPAPI's "current user" comes down to on one PC: another
/// account can't read the keys, a copy of the settings file alone is useless. Saved keys start with `aes1:`, so a key
/// typed in plain text (older settings) is still told apart. When the key file is gone, the saved keys can't be read
/// back and have to be entered again.
///
/// The C# also takes a named mutex around making the key, against a second PitCrew process doing the same. Here the
/// key file is published with a hard link, which only one process can win; the loser reads the winner's key.
#[cfg_attr(windows, allow(dead_code))]
pub(crate) mod local_key {
    use super::{base64_decode, base64_encode, ProtectError, ENTROPY};
    use ring::aead::{Aad, LessSafeKey, Nonce, UnboundKey, AES_256_GCM};
    use ring::rand::{SecureRandom, SystemRandom};
    use std::fs;
    use std::io::{self, Write};
    use std::path::{Path, PathBuf};
    use std::sync::Mutex;

    const PREFIX: &str = "aes1:";
    const NONCE_SIZE: usize = 12;
    const TAG_SIZE: usize = 16;
    static GATE: Mutex<()> = Mutex::new(());

    /// `Environment.SpecialFolder.LocalApplicationData` outside Windows ($XDG_DATA_HOME, else ~/.local/share), then
    /// PitCrew/api-keys.key.
    pub fn key_path() -> PathBuf {
        let data = std::env::var_os("XDG_DATA_HOME")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
            .or_else(|| std::env::var_os("HOME").map(|home| PathBuf::from(home).join(".local").join("share")))
            .unwrap_or_default();
        data.join("pitcrew-rust").join("api-keys.key")
    }

    fn random(buffer: &mut [u8]) -> Result<(), ProtectError> {
        SystemRandom::new().fill(buffer).map_err(|_| ProtectError("No random numbers".to_string()))
    }

    fn cipher(key: &[u8]) -> Option<LessSafeKey> {
        UnboundKey::new(&AES_256_GCM, key).ok().map(LessSafeKey::new)
    }

    // The key file as a parameter: a test can use a folder of its own.
    pub fn protect(data: &[u8], key_path: &Path) -> Result<String, ProtectError> {
        let key = load(key_path, true)?.ok_or_else(|| ProtectError("No encryption key".to_string()))?;
        let mut nonce = [0u8; NONCE_SIZE];
        random(&mut nonce)?;
        let mut text = data.to_vec();
        let tag = cipher(&key)
            .and_then(|aes| {
                aes.seal_in_place_separate_tag(Nonce::assume_unique_for_key(nonce), Aad::from(ENTROPY), &mut text).ok()
            })
            .ok_or_else(|| ProtectError("The key could not be encrypted".to_string()))?;
        let mut sealed = Vec::with_capacity(NONCE_SIZE + TAG_SIZE + text.len());
        sealed.extend_from_slice(&nonce);
        sealed.extend_from_slice(tag.as_ref());
        sealed.extend_from_slice(&text);
        Ok(format!("{PREFIX}{}", base64_encode(&sealed)))
    }

    pub fn unprotect(text: &str, key_path: &Path) -> String {
        let Some(packed) = text.strip_prefix(PREFIX) else {
            return text.to_string();
        };
        let opened = (|| {
            let sealed = base64_decode(packed)?;
            let key = load(key_path, false).ok()??;
            if sealed.len() < NONCE_SIZE + TAG_SIZE {
                return None;
            }
            let nonce = Nonce::try_assume_unique_for_key(&sealed[..NONCE_SIZE]).ok()?;
            // ring wants the tag behind the text
            let mut work = sealed[NONCE_SIZE + TAG_SIZE..].to_vec();
            work.extend_from_slice(&sealed[NONCE_SIZE..NONCE_SIZE + TAG_SIZE]);
            let plain = cipher(&key)?.open_in_place(nonce, Aad::from(ENTROPY), &mut work).ok()?;
            Some(String::from_utf8_lossy(plain).into_owned())
        })();
        opened.unwrap_or_default()
    }

    fn load(path: &Path, create: bool) -> Result<Option<Vec<u8>>, ProtectError> {
        let _gate = GATE.lock().unwrap_or_else(|e| e.into_inner());
        let failed = |e: io::Error| ProtectError(e.to_string());
        if path.exists() {
            return read_existing(path).map(Some);
        }
        if !create {
            return Ok(None);
        }
        let directory = path.parent().unwrap_or(Path::new("."));
        let new_directory = !directory.exists();
        fs::create_dir_all(directory).map_err(failed)?;
        if new_directory {
            set_mode(directory, 0o700).map_err(failed)?;
        }
        // Publish a complete key atomically. Another process must never see a half-written key or overwrite it.
        let mut name = [0u8; 16];
        random(&mut name)?;
        let file_name = path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
        let temporary = directory.join(format!(".{file_name}.{}.tmp", super::super::wire::hex(&name, false)));
        let mut key = vec![0u8; 32];
        random(&mut key)?;
        let published = (|| -> io::Result<bool> {
            let mut file = create_private(&temporary)?;
            file.write_all(&key)?;
            file.sync_all()?;
            drop(file);
            match fs::hard_link(&temporary, path) {
                Ok(()) => Ok(true),
                Err(_) if path.exists() => Ok(false),
                Err(e) => Err(e),
            }
        })();
        let _ = fs::remove_file(&temporary);
        match published.map_err(failed)? {
            true => Ok(Some(key)),
            false => read_existing(path).map(Some),
        }
    }

    fn read_existing(path: &Path) -> Result<Vec<u8>, ProtectError> {
        let failed = |e: io::Error| ProtectError(e.to_string());
        if fs::symlink_metadata(path).map_err(failed)?.file_type().is_symlink() {
            return Err(ProtectError("The PitCrew encryption key must be a regular private file".to_string()));
        }
        set_mode(path, 0o600).map_err(failed)?;
        let key = fs::read(path).map_err(failed)?;
        if key.len() != 32 {
            return Err(ProtectError("The existing PitCrew encryption key is damaged; it was not replaced".to_string()));
        }
        Ok(key)
    }

    #[cfg(unix)]
    fn set_mode(path: &Path, mode: u32) -> io::Result<()> {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(path, fs::Permissions::from_mode(mode))
    }

    #[cfg(not(unix))]
    fn set_mode(_path: &Path, _mode: u32) -> io::Result<()> {
        Ok(())
    }

    fn create_private(path: &Path) -> io::Result<fs::File> {
        let mut options = fs::OpenOptions::new();
        options.write(true).create_new(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600);
        }
        options.open(path)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn protect_round_trip_and_plain_text_passes() {
        assert_eq!(ApiKeyProtector::protect("").unwrap(), "");
        assert_eq!(ApiKeyProtector::unprotect(""), "");
        #[cfg(windows)]
        {
            let sealed = ApiKeyProtector::protect("made-up-token").unwrap();
            assert_ne!(sealed, "made-up-token");
            assert_eq!(ApiKeyProtector::unprotect(&sealed), "made-up-token");
            // A plain key of old settings comes back as it is: not base64, and base64 that is no cipher text
            assert_eq!(ApiKeyProtector::unprotect("sk-plain key!"), "sk-plain key!");
            assert_eq!(ApiKeyProtector::unprotect("QUJDRA=="), "QUJDRA==");
        }
    }

    #[test]
    fn local_key_round_trip() {
        let folder = std::env::temp_dir().join(format!("pitcrew-key-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        let key = folder.join("sub").join("api-keys.key");
        let sealed = local_key::protect("made-up-token é".as_bytes(), &key).unwrap();
        assert!(sealed.starts_with("aes1:"));
        assert_eq!(std::fs::read(&key).unwrap().len(), 32);
        assert_eq!(local_key::unprotect(&sealed, &key), "made-up-token é");
        // The same key is used again, and every sealing differs (a new nonce)
        let again = local_key::protect(b"made-up-token", &key).unwrap();
        assert_ne!(again, local_key::protect(b"made-up-token", &key).unwrap());
        assert_eq!(local_key::unprotect(&again, &key), "made-up-token");
        // Plain text passes, damaged text and a missing key give nothing
        assert_eq!(local_key::unprotect("plain", &key), "plain");
        assert_eq!(local_key::unprotect("aes1:AAAA", &key), "");
        let mut broken = sealed.clone();
        broken.replace_range(10..11, if &sealed[10..11] == "A" { "B" } else { "A" });
        assert_eq!(local_key::unprotect(&broken, &key), "");
        assert_eq!(local_key::unprotect(&sealed, &folder.join("none.key")), "");
        // A damaged key file is not replaced
        std::fs::write(&key, b"short").unwrap();
        assert!(local_key::protect(b"x", &key).is_err());
        assert_eq!(std::fs::read(&key).unwrap(), b"short");
        let _ = std::fs::remove_dir_all(&folder);
    }
}
