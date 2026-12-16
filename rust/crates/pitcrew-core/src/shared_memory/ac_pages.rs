//! What the readers of the Assetto Corsa family share: the three pages (physics, graphics, static) as named maps,
//! wchar_t strings, the bounds-checked field readers of the ACC/EVO mappers, a clock, and the user's Documents folder.
//!
//! Not a port of one C# file: every C# reader of the family carries its own copy of these few lines.

use super::bytes::{f32_at, i32_at};
use super::{MapBytes, MapError, SharedMemoryMap};
use std::path::PathBuf;
use std::sync::OnceLock;
use std::time::Instant;

/// The pages Assetto Corsa, ACC and AC Rally share (with different layouts behind the same names).
pub(crate) const ACPMF_NAMES: [&str; 3] = [r"Local\acpmf_physics", r"Local\acpmf_graphics", r"Local\acpmf_static"];

fn started() -> Instant {
    static STARTED: OnceLock<Instant> = OnceLock::new();
    *STARTED.get_or_init(Instant::now)
}

/// Milliseconds on a clock that only runs forward (the C# `Environment.TickCount64`). It starts a day in, as the
/// system's clock is never near zero either: a moment of 0 ("never") is then long ago, not just now.
pub(crate) fn tick_ms() -> i64 {
    86_400_000 + started().elapsed().as_millis() as i64
}

/// Seconds on the same clock, for what the C# passes as a `DateTime`.
pub(crate) fn clock_seconds() -> f64 {
    started().elapsed().as_secs_f64()
}

/// Seconds since the Unix epoch (UTC), for `TrackLimitTelemetry::observed_at_utc`.
pub(crate) fn unix_seconds() -> f64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0.0, |since| since.as_secs_f64())
}

/// An int at `o`, 0 when the page is shorter (the `I` of the C# mappers).
#[inline]
pub(crate) fn int_or_zero(b: &[u8], o: usize) -> i32 {
    if o + 4 <= b.len() {
        i32_at(b, o)
    } else {
        0
    }
}

/// A float at `o`, 0 when the page is shorter or the number is not finite (the `F` of the C# mappers).
#[inline]
pub(crate) fn finite_or_zero(b: &[u8], o: usize) -> f32 {
    if o + 4 > b.len() {
        return 0.0;
    }
    let value = f32_at(b, o);
    if value.is_finite() {
        value
    } else {
        0.0
    }
}

/// `N` floats in a row, each as [`finite_or_zero`].
#[inline]
pub(crate) fn finite_floats<const N: usize>(b: &[u8], o: usize) -> [f32; N] {
    std::array::from_fn(|i| finite_or_zero(b, o + i * 4))
}

/// A UTF-16 (wchar_t) string of at most `max_chars` characters at `offset`, up to its two-byte NUL; "" when the field
/// reaches outside the bytes. Not trimmed. Halves of a pair that do not fit together become U+FFFD.
pub(crate) fn wide_string(b: &[u8], offset: usize, max_chars: usize) -> String {
    let Some(field) = b.get(offset..offset + max_chars * 2) else { return String::new() };
    let units: Vec<u16> =
        field.chunks_exact(2).map(|pair| u16::from_le_bytes([pair[0], pair[1]])).take_while(|&unit| unit != 0).collect();
    String::from_utf16_lossy(&units)
}

/// The C# `string.Length`: UTF-16 code units.
pub(crate) fn utf16_len(text: &str) -> usize {
    text.encode_utf16().count()
}

/// The C# `StringComparison.OrdinalIgnoreCase`: equal character by character after upper-casing each one on its own.
pub(crate) fn eq_ignore_case(a: &str, b: &str) -> bool {
    fn upper(c: char) -> char {
        let mut mapped = c.to_uppercase();
        match (mapped.next(), mapped.next()) {
            (Some(one), None) => one,
            _ => c,
        }
    }
    let (mut left, mut right) = (a.chars(), b.chars());
    loop {
        match (left.next(), right.next()) {
            (None, None) => return true,
            (Some(x), Some(y)) if x == y || upper(x) == upper(y) => {}
            _ => return false,
        }
    }
}

/// The user's Documents folder (the C# `SpecialFolder.MyDocuments`); `None` when the system does not say.
///
/// Windows: where the shell says it is (it can be moved, to OneDrive for one), else "Documents" in the user's folder.
/// Linux, as .NET finds it: $XDG_DOCUMENTS_DIR when it is an absolute path, else what the desktop's `user-dirs.dirs`
/// says, else ~/Documents. (A game under Proton keeps its Documents inside its own prefix,
/// `crate::install::proton_paths::documents`, which the C# callers do not look in either.)
pub(crate) fn documents_folder() -> Option<PathBuf> {
    if let Some(shell) = platform::documents_from_shell() {
        return Some(shell);
    }
    crate::install::user_profile().map(|home| home.join("Documents"))
}

/// The folder `key` names in the text of an XDG `user-dirs.dirs` (`XDG_DOCUMENTS_DIR="$HOME/Documenten"`, or an
/// absolute path between the quotes), read the way .NET reads it for `Environment.GetFolderPath`. `None` when the
/// file does not name it.
#[cfg_attr(windows, allow(dead_code))]
fn xdg_user_dir(content: &str, key: &str, home: &std::path::Path) -> Option<PathBuf> {
    const HOME: &str = "$HOME/";
    for line in content.lines() {
        let rest = line.trim_start();
        let Some(rest) = rest.strip_prefix(key) else { continue };
        let Some(rest) = rest.trim_start().strip_prefix('=') else { continue };
        let Some(rest) = rest.trim_start().strip_prefix('"') else { continue };
        let (relative_to_home, rest) = match rest.strip_prefix(HOME) {
            Some(rest) => (true, rest),
            None if rest.starts_with('/') => (false, rest),
            None => continue,
        };
        // At least one character between the quotes
        let Some(end) = rest.find('"').filter(|&end| end > 0) else { continue };
        let path = &rest[..end];
        return Some(if relative_to_home { home.join(path) } else { PathBuf::from(path) });
    }
    None
}

#[cfg(windows)]
mod platform {
    use std::path::PathBuf;
    use windows_sys::Win32::Foundation::ERROR_SUCCESS;
    use windows_sys::Win32::System::Registry::{RegGetValueW, HKEY_CURRENT_USER, RRF_RT_REG_EXPAND_SZ, RRF_RT_REG_SZ};

    /// No path in the registry is longer than this many bytes; a value that claims more is not read.
    const MAX_VALUE_BYTES: u32 = 64 * 1024;

    fn wide(text: &str) -> Vec<u16> {
        text.encode_utf16().chain(std::iter::once(0)).collect()
    }

    /// "Personal" under the user's shell folders: the Documents folder, with %USERPROFILE% and the like filled in.
    pub fn documents_from_shell() -> Option<PathBuf> {
        let sub_key = wide(r"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
        let value_name = wide("Personal");
        let flags = RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ;
        let mut bytes: u32 = 0;
        // SAFETY: the two names are NUL-terminated UTF-16 strings that live through the call; with no data buffer the
        // call only writes the needed size (in bytes) to `bytes`.
        let status = unsafe {
            RegGetValueW(
                HKEY_CURRENT_USER,
                sub_key.as_ptr(),
                value_name.as_ptr(),
                flags,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                &mut bytes,
            )
        };
        if status != ERROR_SUCCESS || bytes == 0 || bytes > MAX_VALUE_BYTES {
            return None;
        }
        let mut buffer = vec![0u16; (bytes as usize).div_ceil(2)];
        let mut written = (buffer.len() * 2) as u32;
        // SAFETY: as above; `buffer` is writable for `written` bytes, the size passed.
        let status = unsafe {
            RegGetValueW(
                HKEY_CURRENT_USER,
                sub_key.as_ptr(),
                value_name.as_ptr(),
                flags,
                std::ptr::null_mut(),
                buffer.as_mut_ptr().cast(),
                &mut written,
            )
        };
        if status != ERROR_SUCCESS {
            return None;
        }
        let length = buffer.iter().position(|&c| c == 0).unwrap_or(buffer.len());
        let value = String::from_utf16_lossy(&buffer[..length]);
        // A variable the system could not fill in stays as %NAME%: that is no folder.
        (!value.trim().is_empty() && !value.contains('%')).then(|| PathBuf::from(value))
    }
}

#[cfg(not(windows))]
mod platform {
    use std::path::PathBuf;

    pub fn documents_from_shell() -> Option<PathBuf> {
        const KEY: &str = "XDG_DOCUMENTS_DIR";
        let absolute = |name: &str| std::env::var_os(name).map(PathBuf::from).filter(|dir| dir.is_absolute());
        if let Some(dir) = absolute(KEY) {
            return Some(dir);
        }
        let home = crate::install::user_profile()?;
        let config = absolute("XDG_CONFIG_HOME").unwrap_or_else(|| home.join(".config"));
        // The file is a few lines; one that claims to be big is not read.
        let file = config.join("user-dirs.dirs");
        if std::fs::metadata(&file).ok()?.len() > 64 * 1024 {
            return None;
        }
        super::xdg_user_dir(&std::fs::read_to_string(file).ok()?, KEY, &home)
    }
}

/// The three pages of one game, opened together and closed together.
pub(crate) struct PageMaps {
    names: [String; 3],
    maps: Option<[SharedMemoryMap; 3]>,
}

impl PageMaps {
    pub fn new(names: [&str; 3]) -> Self {
        Self { names: names.map(str::to_owned), maps: None }
    }

    pub fn is_open(&self) -> bool {
        self.maps.is_some()
    }

    /// Opens all three, or none: a game that has made only some of its pages is not there yet.
    pub fn open(&mut self) -> Result<(), MapError> {
        if self.maps.is_some() {
            return Ok(());
        }
        let physics = SharedMemoryMap::open_read(&self.names[0])?;
        let graphics = SharedMemoryMap::open_read(&self.names[1])?;
        let statics = SharedMemoryMap::open_read(&self.names[2])?;
        self.maps = Some([physics, graphics, statics]);
        Ok(())
    }

    pub fn close(&mut self) {
        self.maps = None;
    }

    fn map(&mut self, index: usize) -> Result<&mut SharedMemoryMap, MapError> {
        let map = &mut self.maps.as_mut().ok_or(MapError::NotFound)?[index];
        map.refresh()?;
        Ok(map)
    }

    /// The first `size` bytes of page `index`; an error when the page is shorter than its layout.
    pub fn read_exact(&mut self, index: usize, size: usize) -> Result<Vec<u8>, MapError> {
        let map = self.map(index)?;
        if map.len() < size {
            return Err(MapError::Io("Shared-memory page is shorter than its layout.".to_owned()));
        }
        let mut bytes = vec![0; size];
        MapBytes::read(map, 0, &mut bytes)?;
        Ok(bytes)
    }

    /// At most the first `maximum` bytes of page `index`: fewer when the page is shorter.
    pub fn read_up_to(&mut self, index: usize, maximum: usize) -> Result<Vec<u8>, MapError> {
        let map = self.map(index)?;
        let mut bytes = vec![0; maximum.min(map.len())];
        MapBytes::read(map, 0, &mut bytes)?;
        Ok(bytes)
    }
}

/// Byte pages for the tests of the family: zeroed, written at the offsets of the game's structs.
#[cfg(test)]
pub(crate) mod test_page {
    pub(crate) struct Page(pub Vec<u8>);

    impl Page {
        pub fn new(size: usize) -> Self {
            Page(vec![0; size])
        }
        pub fn i32(&mut self, offset: usize, value: i32) -> &mut Self {
            self.0[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
            self
        }
        pub fn f32(&mut self, offset: usize, value: f32) -> &mut Self {
            self.0[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
            self
        }
        pub fn f32s(&mut self, offset: usize, values: &[f32]) -> &mut Self {
            for (i, value) in values.iter().enumerate() {
                self.f32(offset + i * 4, *value);
            }
            self
        }
        pub fn u64(&mut self, offset: usize, value: u64) -> &mut Self {
            self.0[offset..offset + 8].copy_from_slice(&value.to_le_bytes());
            self
        }
        pub fn byte(&mut self, offset: usize, value: u8) -> &mut Self {
            self.0[offset] = value;
            self
        }
        /// One byte per character (AC EVO), the rest of a field of `field` bytes zeroed.
        pub fn text(&mut self, offset: usize, field: usize, value: &str) -> &mut Self {
            self.0[offset..offset + field].fill(0);
            self.0[offset..offset + value.len()].copy_from_slice(value.as_bytes());
            self
        }
        /// wchar_t (AC, ACC, ACR), the rest of a field of `chars` characters zeroed.
        pub fn wide(&mut self, offset: usize, chars: usize, value: &str) -> &mut Self {
            self.0[offset..offset + chars * 2].fill(0);
            for (i, unit) in value.encode_utf16().enumerate() {
                self.0[offset + i * 2..offset + i * 2 + 2].copy_from_slice(&unit.to_le_bytes());
            }
            self
        }
    }
}

#[cfg(test)]
mod tests {
    use super::test_page::Page;
    use super::*;

    #[test]
    fn wide_strings_stop_at_the_nul_and_stay_inside_the_page() {
        let mut page = Page::new(80);
        page.wide(4, 33, "Zoë's Ångström");
        assert_eq!(wide_string(&page.0, 4, 33), "Zoë's Ångström");
        // A field without a NUL is read to its end; one that reaches outside the page is empty.
        page.wide(4, 3, "abc");
        assert_eq!(wide_string(&page.0, 4, 3), "abc");
        assert_eq!(wide_string(&page.0, 60, 33), "");
        assert_eq!(wide_string(&page.0, 70, 5), "");
    }

    #[test]
    fn fields_outside_the_page_and_numbers_that_are_none_read_as_zero() {
        let mut page = Page::new(12);
        page.i32(0, -7).f32(4, 1.5).f32(8, f32::NAN);
        assert_eq!((int_or_zero(&page.0, 0), int_or_zero(&page.0, 9)), (-7, 0));
        assert_eq!((finite_or_zero(&page.0, 4), finite_or_zero(&page.0, 8), finite_or_zero(&page.0, 12)), (1.5, 0.0, 0.0));
        assert_eq!(finite_floats::<3>(&page.0, 4), [1.5, 0.0, 0.0]);
    }

    #[test]
    fn ids_compare_without_case() {
        assert!(eq_ignore_case("KS_Vallelunga", "ks_vallelunga"));
        assert!(eq_ignore_case("Zoë", "ZOË"));
        assert!(!eq_ignore_case("spa", "spa "));
        assert!(eq_ignore_case("", ""));
        assert_eq!(utf16_len("a\u{1F3C1}"), 3);
    }

    #[test]
    fn the_clock_runs_forward() {
        let (first_ms, first_s) = (tick_ms(), clock_seconds());
        assert!(tick_ms() >= first_ms && clock_seconds() >= first_s);
        assert!(unix_seconds() > 1.7e9);
    }

    #[test]
    fn pages_that_are_not_there_do_not_open() {
        let name = format!("PitCrewRustTest_{}_no_pages", std::process::id());
        let mut pages = PageMaps::new([&name, &name, &name]);
        assert!(pages.open().is_err());
        assert!(!pages.is_open());
        assert!(pages.read_exact(0, 4).is_err());
    }

    #[cfg(windows)]
    #[test]
    fn three_pages_open_together_and_a_short_page_is_refused() {
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        let made = [TestMap::create("pages_p", 64), TestMap::create("pages_g", 64), TestMap::create("pages_s", 64)];
        made[1].write(8, &[1, 2, 3, 4]);
        let mut pages = PageMaps::new([&made[0].name, &made[1].name, &made[2].name]);
        assert!(pages.open().is_ok() && pages.is_open());
        assert_eq!(&pages.read_exact(1, 16).unwrap()[8..12], &[1, 2, 3, 4]);
        // The view is whole pages of 4 kB, as the C# accessor's Capacity: beyond that the layout does not fit.
        assert!(pages.read_exact(0, 1 << 20).is_err());
        assert!(pages.read_up_to(0, 1 << 20).unwrap().len() >= 64);
        pages.close();
        assert!(!pages.is_open());
    }

    #[test]
    fn the_documents_folder_is_somewhere_under_a_home() {
        // Whatever the system says, it is a path with a name; nothing is read from it here.
        if let Some(documents) = documents_folder() {
            assert!(documents.file_name().is_some());
        }
    }

    #[test]
    fn the_desktops_own_list_names_the_documents_folder() {
        let home = std::path::Path::new("/home/andre");
        let named = |content: &str| xdg_user_dir(content, "XDG_DOCUMENTS_DIR", home);
        let file = "# This file is written by xdg-user-dirs-update\nXDG_DESKTOP_DIR=\"$HOME/Bureaublad\"\nXDG_DOCUMENTS_DIR=\"$HOME/Documenten\"\n";
        assert_eq!(named(file), Some(home.join("Documenten")));
        assert_eq!(named("  XDG_DOCUMENTS_DIR = \"/data/docs\"  # moved"), Some(PathBuf::from("/data/docs")));
        // Not named, commented out, not a path, empty, or no closing quote: the file does not say.
        for content in [
            "",
            "XDG_DESKTOP_DIR=\"$HOME/Desktop\"",
            "#XDG_DOCUMENTS_DIR=\"$HOME/Documents\"",
            "XDG_DOCUMENTS_DIR=\"Documents\"",
            "XDG_DOCUMENTS_DIR=$HOME/Documents",
            "XDG_DOCUMENTS_DIR=\"$HOME/\"",
            "XDG_DOCUMENTS_DIR=\"/data/docs",
        ] {
            assert_eq!(named(content), None, "{content}");
        }
        // The first line that names it decides
        assert_eq!(named("XDG_DOCUMENTS_DIR=\"bad\"\nXDG_DOCUMENTS_DIR=\"/second\""), Some(PathBuf::from("/second")));
    }
}
