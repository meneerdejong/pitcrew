//! Where the games are installed (port of PitCrew.Core/Install).
//!
//! The two C# static classes are modules here: [`steam_library`] (`SteamLibrary`: where Steam and its libraries
//! are, from the registry on Windows and from the known folders on Linux) and [`proton_paths`] (`ProtonPaths`: the
//! Wine prefixes of games under Proton, and Windows paths inside them).

pub mod proton_paths;
pub mod steam_library;

use std::path::{Path, PathBuf};

/// A text file as the C# `File.ReadAllText` gives it: UTF-8, without the byte order mark, bytes that are not UTF-8
/// becoming U+FFFD.
pub(crate) fn read_text(path: &Path) -> std::io::Result<String> {
    let bytes = std::fs::read(path)?;
    let text = String::from_utf8_lossy(&bytes);
    Ok(text.strip_prefix('\u{feff}').unwrap_or(&text).to_owned())
}

/// The user's own folder (the C# `SpecialFolder.UserProfile`); `None` when the system does not say.
pub(crate) fn user_profile() -> Option<PathBuf> {
    let variable = if cfg!(windows) { "USERPROFILE" } else { "HOME" };
    std::env::var_os(variable).filter(|home| !home.is_empty()).map(PathBuf::from)
}

/// A folder of files for one test, under the system's temporary folder, removed again when the test ends.
#[cfg(test)]
pub(crate) mod test_dir {
    use std::path::{Path, PathBuf};

    pub(crate) struct TestDir(PathBuf);

    impl TestDir {
        pub fn new(tag: &str) -> Self {
            let path = std::env::temp_dir().join(format!("pitcrew-rust-test-{}-{tag}", std::process::id()));
            let _ = std::fs::remove_dir_all(&path);
            std::fs::create_dir_all(&path).unwrap();
            TestDir(path)
        }

        pub fn path(&self) -> &Path {
            &self.0
        }

        /// Makes the folder `relative` (with '/' between the parts) and returns it.
        pub fn dir(&self, relative: &str) -> PathBuf {
            let path = self.0.join(relative);
            std::fs::create_dir_all(&path).unwrap();
            path
        }

        /// Writes the file `relative`, making its folder first, and returns it.
        pub fn file(&self, relative: &str, content: &[u8]) -> PathBuf {
            let path = self.0.join(relative);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(&path, content).unwrap();
            path
        }
    }

    impl Drop for TestDir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn text_files_lose_their_byte_order_mark() {
        let dir = test_dir::TestDir::new("read-text");
        let with_mark = dir.file("mark.txt", b"\xEF\xBB\xBFhello");
        let latin = dir.file("latin.txt", b"caf\xE9");
        assert_eq!(read_text(&with_mark).unwrap(), "hello");
        assert_eq!(read_text(&latin).unwrap(), "caf\u{fffd}");
        assert!(read_text(&dir.path().join("absent.txt")).is_err());
    }
}
