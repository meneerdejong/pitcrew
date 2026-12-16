//! Port of `SharedMemory/SharedMemoryMap.cs`.

use std::fmt;

/// Why a map could not be opened or read.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MapError {
    /// The map is not there, which the readers take as "game not running" (the C# `FileNotFoundException`).
    NotFound,
    /// Not the name of a map (the C# `ArgumentException`).
    InvalidName,
    /// Anything else: no rights, a bridge that changed size or stopped, a read outside the map (the C# `IOException`
    /// and `UnauthorizedAccessException`), with the message.
    Io(String),
}

impl fmt::Display for MapError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            MapError::NotFound => f.write_str("Shared-memory bridge is absent."),
            MapError::InvalidName => f.write_str("Expected a shared-memory map name, not a path."),
            MapError::Io(message) => f.write_str(message),
        }
    }
}

impl std::error::Error for MapError {}

/// Bytes that can be copied out by offset: a [`SharedMemoryMap`], or a plain slice in a test.
pub trait MapBytes {
    /// How many bytes there are.
    fn len(&self) -> usize;

    fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// Copies `dst.len()` bytes from `offset` into `dst`; an error when that reaches outside the bytes.
    fn read(&self, offset: usize, dst: &mut [u8]) -> Result<(), MapError>;
}

impl MapBytes for [u8] {
    fn len(&self) -> usize {
        <[u8]>::len(self)
    }

    fn read(&self, offset: usize, dst: &mut [u8]) -> Result<(), MapError> {
        let end = offset.checked_add(dst.len()).filter(|&end| end <= <[u8]>::len(self)).ok_or_else(outside)?;
        dst.copy_from_slice(&self[offset..end]);
        Ok(())
    }
}

fn outside() -> MapError {
    MapError::Io("Read outside the shared-memory map.".to_owned())
}

/// A game's shared memory, opened by its Windows name, for reading.
///
/// Windows: the named map the game made, as the readers always opened it. Linux: a game under Proton makes its maps
/// inside its own Wine prefix, out of reach of a Linux program. simshmbridge (Spacefreak18, GPL-3.0: a Linux helper
/// plus a small exe started in the game's prefix) gives each one a file in /dev/shm under the same name without
/// "Local\" ($pcars2$, acpmf_physics, LMU_Data; the names are in its simapi headers), and that file is read instead.
/// The bytes are the game's own, so the readers' offsets stay as they are. A map that isn't there is
/// [`MapError::NotFound`] either way, which the readers take as "game not running". Docs/LINUX-SUPPORT.md.
///
/// On any other system no map is ever found.
///
/// The C# hands out a `MemoryMappedFile` and the reader makes a view accessor; here the map is its own view, and
/// bytes are copied out with [`read`](MapBytes::read). A reader copies what it needs and parses the copy.
pub struct SharedMemoryMap {
    inner: platform::Map,
}

impl SharedMemoryMap {
    /// Opens the map `name` ("$pcars2$", "LMU_Data", "Local\acpmf_physics").
    pub fn open_read(name: &str) -> Result<Self, MapError> {
        Ok(Self { inner: platform::Map::open(name)? })
    }

    /// The size of the view in bytes. On Windows that is the map rounded up to whole pages (4 kB), as the C#
    /// accessor's `Capacity` is; on Linux the size of the bridge's file.
    pub fn len(&self) -> usize {
        self.inner.len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// Refreshes the safe Linux bridge copy before parsing a frame. Windows maps are already live.
    pub fn refresh(&mut self) -> Result<(), MapError> {
        self.inner.refresh()
    }

    /// Copies `dst.len()` bytes from `offset` into `dst`.
    pub fn read(&self, offset: usize, dst: &mut [u8]) -> Result<(), MapError> {
        self.inner.read(offset, dst)
    }

    /// The /dev/shm file that holds a map on Linux: the Windows name without its "Local\" or "Global\" part.
    pub fn linux_path(name: &str) -> Result<String, MapError> {
        let leaf = match name.find('\\') {
            Some(slash) => &name[slash + 1..],
            None => name,
        };
        if leaf.trim().is_empty() || leaf == "." || leaf == ".." || leaf.contains(['/', '\\', '\0']) {
            return Err(MapError::InvalidName);
        }
        Ok(format!("/dev/shm/{leaf}"))
    }
}

impl MapBytes for SharedMemoryMap {
    fn len(&self) -> usize {
        SharedMemoryMap::len(self)
    }

    fn read(&self, offset: usize, dst: &mut [u8]) -> Result<(), MapError> {
        SharedMemoryMap::read(self, offset, dst)
    }
}

/// What the PitCrew bridge writes in its heartbeat file next to a map: the raw file's write time (a Windows file
/// time: 100 ns steps since 1601, UTC) and its length.
#[cfg(any(target_os = "linux", test))]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct Heartbeat {
    timestamp: i64,
    length: i32,
}

/// Reads a heartbeat file: four ASCII lines, "PITCREW-BRIDGE-1", 64 hex digits, the time and the length.
#[cfg(any(target_os = "linux", test))]
fn parse_heartbeat(bytes: &[u8]) -> Result<Heartbeat, MapError> {
    /// The C# `NumberStyles.None`: digits only, no sign and no spaces.
    fn digits<T: std::str::FromStr>(text: &str) -> Option<T> {
        if text.is_empty() || !text.bytes().all(|c| c.is_ascii_digit()) {
            return None;
        }
        text.parse().ok()
    }

    if bytes.is_empty() || bytes.len() > 512 {
        return Err(MapError::Io("Invalid bridge heartbeat size.".to_owned()));
    }
    if bytes.iter().any(|&value| value > 127) {
        return Err(MapError::Io("Invalid bridge heartbeat encoding.".to_owned()));
    }
    let invalid = || MapError::Io("Invalid bridge heartbeat.".to_owned());
    let text = std::str::from_utf8(bytes).map_err(|_| invalid())?;
    let lines: Vec<&str> = text.trim_end_matches('\n').split('\n').collect();
    if lines.len() != 4
        || lines[0] != "PITCREW-BRIDGE-1"
        || lines[1].len() != 64
        || !lines[1].bytes().all(|c| c.is_ascii_hexdigit())
    {
        return Err(invalid());
    }
    match (digits::<i64>(lines[2]), digits::<i32>(lines[3])) {
        (Some(timestamp), Some(length)) => Ok(Heartbeat { timestamp, length }),
        _ => Err(invalid()),
    }
}

#[cfg(windows)]
mod platform {
    use super::{outside, MapError};
    use std::ffi::c_void;
    use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_FILE_NOT_FOUND, HANDLE};
    use windows_sys::Win32::System::Memory::{
        MapViewOfFile, OpenFileMappingW, UnmapViewOfFile, VirtualQuery, FILE_MAP_READ, MEMORY_BASIC_INFORMATION,
        MEMORY_MAPPED_VIEW_ADDRESS,
    };

    pub struct Map {
        handle: HANDLE,
        view: *const u8,
        len: usize,
    }

    // SAFETY: the handle and the view belong to this value alone and neither is tied to the thread that made them;
    // all access to the view goes through `read`, which only copies bytes out.
    unsafe impl Send for Map {}

    impl Map {
        pub fn open(name: &str) -> Result<Self, MapError> {
            let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
            // SAFETY: `wide` is a NUL-terminated UTF-16 string that lives through the call.
            let handle = unsafe { OpenFileMappingW(FILE_MAP_READ, 0, wide.as_ptr()) };
            if handle.is_null() {
                // SAFETY: reads this thread's last error, set by the call above.
                let error = unsafe { GetLastError() };
                return Err(if error == ERROR_FILE_NOT_FOUND {
                    MapError::NotFound
                } else {
                    MapError::Io(format!("Cannot open shared memory '{name}' (Windows error {error})."))
                });
            }
            // SAFETY: `handle` is the valid mapping handle opened above; length 0 maps the whole mapping.
            let view = unsafe { MapViewOfFile(handle, FILE_MAP_READ, 0, 0, 0) };
            if view.Value.is_null() {
                // SAFETY: as above; then the handle opened above is closed exactly once.
                let error = unsafe { GetLastError() };
                unsafe { CloseHandle(handle) };
                return Err(MapError::Io(format!("Cannot view shared memory '{name}' (Windows error {error}).")));
            }
            // SAFETY: an all-zero MEMORY_BASIC_INFORMATION is a valid value of this plain C struct.
            let mut info: MEMORY_BASIC_INFORMATION = unsafe { std::mem::zeroed() };
            // SAFETY: `view.Value` is the base of the view mapped above and `info` is a writable struct of the size
            // passed.
            let written = unsafe { VirtualQuery(view.Value, &mut info, std::mem::size_of::<MEMORY_BASIC_INFORMATION>()) };
            let map = Map { handle, view: view.Value as *const u8, len: if written == 0 { 0 } else { info.RegionSize } };
            if map.len == 0 {
                return Err(MapError::Io(format!("Cannot measure shared memory '{name}'.")));
            }
            Ok(map)
        }

        pub fn len(&self) -> usize {
            self.len
        }

        pub fn refresh(&mut self) -> Result<(), MapError> {
            Ok(())
        }

        pub fn read(&self, offset: usize, dst: &mut [u8]) -> Result<(), MapError> {
            offset.checked_add(dst.len()).filter(|&end| end <= self.len).ok_or_else(outside)?;
            // SAFETY: the view stays mapped for as long as `self` lives and `offset..offset + dst.len()` lies inside
            // the region Windows reported for it (checked above). The game writes these bytes while they are copied:
            // they are read through a raw pointer, never through a reference, and every bit pattern is a valid `u8`;
            // a torn frame is the reader's concern (sequence numbers, the LMU lock). `dst` is a separate buffer.
            unsafe { std::ptr::copy_nonoverlapping(self.view.add(offset), dst.as_mut_ptr(), dst.len()) };
            Ok(())
        }
    }

    impl Drop for Map {
        fn drop(&mut self) {
            // SAFETY: the view and the handle were made in `open`, are owned by this value and are released once.
            unsafe {
                UnmapViewOfFile(MEMORY_MAPPED_VIEW_ADDRESS { Value: self.view as *mut c_void });
                CloseHandle(self.handle);
            }
        }
    }
}

#[cfg(target_os = "linux")]
mod platform {
    use super::{outside, parse_heartbeat, MapBytes, MapError, SharedMemoryMap};
    use std::fs::{File, OpenOptions};
    use std::io::{ErrorKind, Read, Seek, SeekFrom};
    use std::os::unix::fs::{MetadataExt, OpenOptionsExt};
    use std::path::Path;
    use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

    const MAXIMUM_BRIDGE_BYTES: u64 = 64 * 1024 * 1024;
    const OWNERSHIP_TIMEOUT: Duration = Duration::from_secs(5);
    /// 1601-01-01 to 1970-01-01 in 100 ns steps: what a Windows file time counts from.
    const FILE_TIME_AT_UNIX_EPOCH: i64 = 116_444_736_000_000_000;

    /// The bridge frame and its heartbeat are not the same snapshot (the C# `PublicationInProgressException`, which
    /// is an `IOException` too).
    enum ReadError {
        Map(MapError),
        PublicationInProgress,
    }

    impl From<MapError> for ReadError {
        fn from(error: MapError) -> Self {
            ReadError::Map(error)
        }
    }

    // A file-backed mapping can terminate the whole process with SIGBUS when a bridge restarts and truncates its
    // file. Parsers read a fixed-size copy instead. Refresh reopens the path, so atomic bridge replacement also
    // follows the new inode.
    pub struct Map {
        path: String,
        /// What the last read brought in; only a copy that passed the heartbeat check is published.
        incoming: Vec<u8>,
        /// What the parsers read.
        published: Vec<u8>,
        owned: bool,
        last_accepted_owned: Option<Instant>,
    }

    impl Map {
        pub fn open(name: &str) -> Result<Self, MapError> {
            let path = SharedMemoryMap::linux_path(name)?;
            let size = file_length(&open_linux_file(&path)?)?;
            if size == 0 || size > MAXIMUM_BRIDGE_BYTES {
                return Err(MapError::Io("Invalid shared-memory bridge size.".to_owned()));
            }
            let mut map = Map {
                path,
                incoming: vec![0; size as usize],
                published: Vec::new(),
                owned: false,
                last_accepted_owned: None,
            };
            map.read_fresh_snapshot()?;
            map.published = map.incoming.clone();
            Ok(map)
        }

        pub fn len(&self) -> usize {
            self.published.len()
        }

        pub fn refresh(&mut self) -> Result<(), MapError> {
            if self.read_fresh_snapshot()? {
                self.published.copy_from_slice(&self.incoming);
            }
            Ok(())
        }

        pub fn read(&self, offset: usize, dst: &mut [u8]) -> Result<(), MapError> {
            self.published[..].read(offset, dst).map_err(|_| outside())
        }

        fn read_fresh_snapshot(&mut self) -> Result<bool, MapError> {
            // Our bridge publishes a small heartbeat before replacing the raw file. A reader can briefly observe the
            // previous inode with the next heartbeat; retry by reopening both.
            let mut attempt = 0;
            loop {
                let error = match self.read_once() {
                    Ok(()) => return Ok(true),
                    Err(error) => error,
                };
                if attempt < 2 {
                    std::thread::sleep(Duration::from_millis(1));
                    attempt += 1;
                    continue;
                }
                return match error {
                    // Publishing two files is not atomic. A preempted producer may leave the new marker visible for
                    // longer than a scheduler tick. Retain the last safe copy, without ever publishing mismatched
                    // bytes or extending the ownership timeout.
                    ReadError::PublicationInProgress
                        if self.last_accepted_owned.is_some_and(|at| at.elapsed() < OWNERSHIP_TIMEOUT) =>
                    {
                        Ok(false)
                    }
                    ReadError::PublicationInProgress => {
                        Err(MapError::Io("Bridge frame and heartbeat are not the same snapshot.".to_owned()))
                    }
                    ReadError::Map(error) => Err(error),
                };
            }
        }

        fn read_once(&mut self) -> Result<(), ReadError> {
            let mut file = open_linux_file(&self.path)?;
            read_snapshot(&mut file, &mut self.incoming)?;
            self.validate_heartbeat(&file)
        }

        fn validate_heartbeat(&mut self, raw: &File) -> Result<(), ReadError> {
            let leaf = Path::new(&self.path).file_name().map(|name| name.to_string_lossy().into_owned()).unwrap_or_default();
            let marker = format!("/dev/shm/.pitcrew-owned-heartbeat.{leaf}");
            let mut heartbeat = match open_linux_file(&marker) {
                Ok(file) => file,
                // Existing third-party bridges have no marker.
                Err(MapError::NotFound) if !self.owned => return Ok(()),
                Err(error) => return Err(error.into()),
            };
            let length = file_length(&heartbeat)?;
            if length == 0 || length > 512 {
                return Err(MapError::Io("Invalid bridge heartbeat size.".to_owned()).into());
            }
            let mut bytes = vec![0; length as usize];
            heartbeat.read_exact(&mut bytes).map_err(io_error)?;
            let beat = parse_heartbeat(&bytes)?;

            let modified = raw.metadata().and_then(|data| data.modified()).map_err(io_error)?;
            let matches = beat.length as i64 == self.incoming.len() as i64 && beat.timestamp == file_time(modified);
            // A killed helper can leave its marker behind when a third-party bridge later takes over the public raw
            // path. Only a new connection may accept that distinct frame, after the marker itself has stopped
            // changing for the full ownership timeout.
            if !matches && !self.owned {
                let marker_modified = heartbeat.metadata().and_then(|data| data.modified()).map_err(io_error)?;
                if older_than(marker_modified, OWNERSHIP_TIMEOUT) && is_unowned_legacy_file(raw)? {
                    return Ok(());
                }
            }
            self.owned = true;
            if !matches {
                return Err(ReadError::PublicationInProgress);
            }
            if older_than(modified, OWNERSHIP_TIMEOUT) {
                return Err(MapError::Io("The PitCrew bridge stopped updating.".to_owned()).into());
            }
            self.last_accepted_owned = Some(Instant::now());
            Ok(())
        }
    }

    fn io_error(error: std::io::Error) -> MapError {
        if error.kind() == ErrorKind::NotFound {
            MapError::NotFound
        } else {
            MapError::Io(error.to_string())
        }
    }

    fn older_than(time: SystemTime, age: Duration) -> bool {
        SystemTime::now().duration_since(time).is_ok_and(|elapsed| elapsed > age)
    }

    /// A time as the Windows file time the bridge writes in its heartbeat (the C# `ToFileTimeUtc`).
    fn file_time(time: SystemTime) -> i64 {
        let ticks = match time.duration_since(UNIX_EPOCH) {
            Ok(after) => (after.as_nanos() / 100) as i64,
            Err(before) => -((before.duration().as_nanos() / 100) as i64),
        };
        ticks + FILE_TIME_AT_UNIX_EPOCH
    }

    fn file_length(file: &File) -> Result<u64, MapError> {
        file.metadata().map(|data| data.len()).map_err(io_error)
    }

    fn read_snapshot(file: &mut File, bytes: &mut [u8]) -> Result<(), MapError> {
        if file_length(file)? != bytes.len() as u64 {
            return Err(MapError::Io("Shared-memory bridge changed size; reconnect required.".to_owned()));
        }
        file.read_exact(bytes).map_err(io_error)?;
        if file_length(file)? != bytes.len() as u64 {
            return Err(MapError::Io("Shared-memory bridge changed size during read.".to_owned()));
        }
        Ok(())
    }

    fn is_unowned_legacy_file(raw: &File) -> Result<bool, MapError> {
        // Our bridge retains a private hardlink to its published inode. A crash between marker/raw renames must not
        // turn that older owned inode into permanent legacy data. The link count of the open descriptor (fstat)
        // avoids following a replacement path or a symlink.
        let data = raw.metadata().map_err(|_| MapError::Io("Cannot verify shared-memory bridge ownership.".to_owned()))?;
        Ok(data.nlink() == 1)
    }

    fn open_linux_file(path: &str) -> Result<File, MapError> {
        // O_NOFOLLOW prevents a raced symlink from redirecting /dev/shm access. O_NONBLOCK also keeps a malicious
        // FIFO from hanging the telemetry loop; non-regular files fail the length/read.
        // ARM64 keeps its AArch32-compatible O_NOFOLLOW value; x86/x64 use asm-generic.
        const O_CLOEXEC: i32 = 1 << 19;
        const O_NONBLOCK: i32 = 1 << 11;
        const O_NOFOLLOW: i32 = if cfg!(any(target_arch = "arm", target_arch = "aarch64")) { 1 << 15 } else { 1 << 17 };
        let mut file = OpenOptions::new()
            .read(true)
            .custom_flags(O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK)
            .open(path)
            .map_err(|error| match error.kind() {
                ErrorKind::NotFound => MapError::NotFound,
                _ => MapError::Io(format!("Cannot open shared-memory bridge. ({error})")),
            })?;
        if file.seek(SeekFrom::Current(0)).is_err() {
            return Err(MapError::Io("Shared-memory bridge must be a seekable file.".to_owned()));
        }
        Ok(file)
    }
}

#[cfg(not(any(windows, target_os = "linux")))]
mod platform {
    use super::MapError;

    /// No game runs here: no map is ever found.
    pub struct Map(());

    impl Map {
        pub fn open(_name: &str) -> Result<Self, MapError> {
            Err(MapError::NotFound)
        }

        pub fn len(&self) -> usize {
            0
        }

        pub fn refresh(&mut self) -> Result<(), MapError> {
            Ok(())
        }

        pub fn read(&self, _offset: usize, _dst: &mut [u8]) -> Result<(), MapError> {
            Err(super::outside())
        }
    }
}

/// A named map made by the test itself, standing in for a game. Windows only.
#[cfg(all(test, windows))]
pub(crate) mod test_map {
    use std::ffi::c_void;
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Memory::{
        CreateFileMappingW, MapViewOfFile, UnmapViewOfFile, FILE_MAP_WRITE, MEMORY_MAPPED_VIEW_ADDRESS, PAGE_READWRITE,
    };

    pub struct TestMap {
        pub name: String,
        handle: HANDLE,
        view: *mut u8,
        size: usize,
    }

    impl TestMap {
        /// A map of `size` zero bytes under a name no game uses, unique to this process and `tag`.
        pub fn create(tag: &str, size: usize) -> Self {
            let name = format!("PitCrewRustTest_{}_{tag}", std::process::id());
            let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
            // SAFETY: a pagefile-backed mapping of `size` bytes under a NUL-terminated name that lives through the
            // call; no security attributes.
            let handle =
                unsafe { CreateFileMappingW(INVALID_HANDLE_VALUE, std::ptr::null(), PAGE_READWRITE, 0, size as u32, wide.as_ptr()) };
            assert!(!handle.is_null(), "CreateFileMapping failed");
            // SAFETY: `handle` is the mapping made above.
            let view = unsafe { MapViewOfFile(handle, FILE_MAP_WRITE, 0, 0, 0) };
            assert!(!view.Value.is_null(), "MapViewOfFile failed");
            TestMap { name, handle, view: view.Value as *mut u8, size }
        }

        pub fn write(&self, offset: usize, bytes: &[u8]) {
            assert!(offset + bytes.len() <= self.size);
            // SAFETY: the range lies inside the view of `size` bytes made in `create` (asserted above), which stays
            // mapped while `self` lives; `bytes` is a separate buffer.
            unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), self.view.add(offset), bytes.len()) };
        }
    }

    impl Drop for TestMap {
        fn drop(&mut self) {
            // SAFETY: the view and the handle were made in `create` and are released once.
            unsafe {
                UnmapViewOfFile(MEMORY_MAPPED_VIEW_ADDRESS { Value: self.view as *mut c_void });
                CloseHandle(self.handle);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn linux_path_drops_the_namespace_and_refuses_paths() {
        assert_eq!(SharedMemoryMap::linux_path("$pcars2$").unwrap(), "/dev/shm/$pcars2$");
        assert_eq!(SharedMemoryMap::linux_path("Local\\acpmf_physics").unwrap(), "/dev/shm/acpmf_physics");
        assert_eq!(SharedMemoryMap::linux_path("Global\\LMU_Data").unwrap(), "/dev/shm/LMU_Data");
        for bad in ["", "  ", ".", "..", "Local\\", "Local\\..", "a/b", "Local\\a\\b", "a\0b"] {
            assert_eq!(SharedMemoryMap::linux_path(bad), Err(MapError::InvalidName), "{bad:?}");
        }
    }

    #[test]
    fn a_slice_reads_inside_its_bounds_only() {
        let bytes = [1u8, 2, 3, 4];
        let mut two = [0u8; 2];
        bytes[..].read(2, &mut two).unwrap();
        assert_eq!(two, [3, 4]);
        assert!(bytes[..].read(3, &mut two).is_err());
        assert!(bytes[..].read(usize::MAX, &mut two).is_err());
    }

    #[test]
    fn heartbeat_is_four_strict_lines() {
        let hash = "0123456789abcdefABCDEF0123456789abcdef0123456789abcdef0123456789";
        let good = format!("PITCREW-BRIDGE-1\n{hash}\n134000000000000000\n20704\n");
        assert_eq!(parse_heartbeat(good.as_bytes()), Ok(Heartbeat { timestamp: 134_000_000_000_000_000, length: 20704 }));
        // Trailing newlines are trimmed; no newline at all is fine too.
        assert!(parse_heartbeat(format!("{good}\n\n").as_bytes()).is_ok());
        assert!(parse_heartbeat(good.trim_end().as_bytes()).is_ok());

        let bad = [
            String::new(),
            good.replace("BRIDGE-1", "BRIDGE-2"),
            good.replace(hash, &hash[1..]),
            good.replace(hash, &hash.replace('0', "g")),
            good.replace("134000000000000000", "-1"),
            good.replace("134000000000000000", " 1"),
            good.replace("20704", "+20704"),
            good.replace("20704", "99999999999"),
            good.replace("20704\n", "20704\nextra\n"),
            good.replace("PITCREW", "PITCRÉW"),
            "x".repeat(513),
        ];
        for text in bad {
            assert!(parse_heartbeat(text.as_bytes()).is_err(), "{text:?}");
        }
    }

    #[test]
    fn a_map_nobody_made_is_not_found() {
        let name = format!("PitCrewRustTest_{}_absent", std::process::id());
        assert!(matches!(SharedMemoryMap::open_read(&name), Err(MapError::NotFound)));
    }

    #[cfg(windows)]
    #[test]
    fn reads_a_named_windows_map() {
        let made = test_map::TestMap::create("map", 5000);
        made.write(4990, &[7, 8, 9]);
        let mut map = SharedMemoryMap::open_read(&made.name).unwrap();
        // Whole pages, as the C# accessor's Capacity.
        assert_eq!(map.len(), 8192);
        map.refresh().unwrap();
        let mut three = [0u8; 3];
        map.read(4990, &mut three).unwrap();
        assert_eq!(three, [7, 8, 9]);
        // The view is live: a later write shows without reopening.
        made.write(0, &[42]);
        let mut one = [0u8; 1];
        map.read(0, &mut one).unwrap();
        assert_eq!(one, [42]);
        assert!(map.read(8190, &mut three).is_err());
    }
}
