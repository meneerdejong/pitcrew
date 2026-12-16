//! Port of `AppLog.cs`: the app's diagnostic logs and the log file that keeps itself small.

use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};

/// The app's diagnostic logs in %LocalAppData%\PitCrew, each with one shared [`RotatingLog`].
///
/// There is exactly one instance per file: sync.log is written from the window and from the API client, vr_debug.log
/// from three places. Only when they all use the same instance do they share the lock and the size that is kept, and
/// so do not rotate through each other.
///
/// For tests the folder can be redirected with the environment variable PITCREW_LOG_DIR, set before anything is
/// logged for the first time. Without it a tool or test writes to %TEMP%\pitcrew-tool-logs\<program>; only the apps
/// themselves write into the real logs (since 27 October 2026, before that also every forgotten test run).
///
/// startup.log and crash.log are not in here: the first is emptied at every start, the second only grows on a crash.
pub struct AppLog;

/// `AppLog.FolderVariable`.
pub const FOLDER_VARIABLE: &str = "PITCREW_LOG_DIR";

const APP_PROGRAMS: [&str; 4] = ["PitCrew", "PitCrew.Linux", "PitCrew.Mcp", "PaintBoothHelper"];

impl AppLog {
    pub const FOLDER_VARIABLE: &'static str = FOLDER_VARIABLE;

    /// The log folder, decided once, at the first use (the C# static field with its explicit static constructor:
    /// not before PITCREW_LOG_DIR can have been set).
    pub fn folder() -> &'static Path {
        static FOLDER: OnceLock<PathBuf> = OnceLock::new();
        FOLDER.get_or_init(|| {
            let overridden = std::env::var(FOLDER_VARIABLE).ok();
            Self::folder_for(overridden.as_deref(), program_name().as_deref())
        })
    }

    pub fn sync() -> &'static RotatingLog {
        static LOG: OnceLock<RotatingLog> = OnceLock::new();
        LOG.get_or_init(|| RotatingLog::new(Self::folder().join("sync.log")))
    }

    pub fn coaching() -> &'static RotatingLog {
        static LOG: OnceLock<RotatingLog> = OnceLock::new();
        LOG.get_or_init(|| RotatingLog::new(Self::folder().join("coaching.log")))
    }

    pub fn vr() -> &'static RotatingLog {
        static LOG: OnceLock<RotatingLog> = OnceLock::new();
        LOG.get_or_init(|| RotatingLog::new(Self::folder().join("vr_debug.log")))
    }

    /// The log folder for PITCREW_LOG_DIR's value and the program's name (the C# entry assembly; here the
    /// executable's name without its extension).
    pub fn folder_for(overridden: Option<&str>, program: Option<&str>) -> PathBuf {
        if let Some(folder) = overridden.filter(|f| !f.trim().is_empty()) {
            return PathBuf::from(folder);
        }
        // A tool that forgot PITCREW_LOG_DIR wrote into the player's own sync.log (26 October 2026: practice-sim's
        // "Automobilista 2 / Test / Test car", 18 lines in the owner's log).
        match program {
            Some(name) if name.eq_ignore_ascii_case("pitcrew-rust") || APP_PROGRAMS.iter().any(|app| app.eq_ignore_ascii_case(name)) => {
                writable_profile_for(Some(name))
            }
            _ => std::env::temp_dir().join("pitcrew-tool-logs").join(program.unwrap_or("unknown")),
        }
    }
}

/// The name of the running program: the executable without folder and extension. A test binary of cargo
/// ("pitcrew_services-0a1b2c") is no app, so it logs to the temp folder like any tool.
fn program_name() -> Option<String> {
    let exe = std::env::current_exe().ok()?;
    Some(exe.file_stem()?.to_string_lossy().into_owned())
}

/// `Environment.GetFolderPath(SpecialFolder.LocalApplicationData)`: %LOCALAPPDATA% on Windows; elsewhere
/// $XDG_DATA_HOME, or ~/.local/share. Empty when none of them is set, as .NET gives "".
pub fn local_application_data() -> PathBuf {
    if cfg!(windows) {
        return std::env::var_os("LOCALAPPDATA").map(PathBuf::from).unwrap_or_default();
    }
    match std::env::var_os("XDG_DATA_HOME").filter(|v| !v.is_empty()) {
        Some(folder) => PathBuf::from(folder),
        None => match std::env::var_os("HOME").filter(|v| !v.is_empty()) {
            Some(home) => PathBuf::from(home).join(".local").join("share"),
            None => PathBuf::new(),
        },
    }
}

/// Fallback for services that were not given an explicit player profile by their host.
pub(crate) fn writable_profile_folder() -> PathBuf {
    writable_profile_for(program_name().as_deref())
}

fn writable_profile_for(program: Option<&str>) -> PathBuf {
    if program.is_some_and(|p| p.eq_ignore_ascii_case("pitcrew-rust")) {
        let directory = if cfg!(windows) { "PitCrew RUST" } else { "pitcrew-rust" };
        let base = local_application_data();
        // XDG_DATA_HOME must be absolute. Keep the same HOME fallback as the desktop.
        if !cfg!(windows) && !base.is_absolute() {
            if let Some(home) = std::env::var_os("HOME") {
                return PathBuf::from(home).join(".local/share").join(directory);
            }
        }
        base.join(directory)
    } else {
        local_application_data().join("PitCrew")
    }
}

/// A log file that keeps itself small.
///
/// The logs grew forever (sync.log was 214 MB). Now the file, as soon as the next line no longer fits, goes to
/// name.1.log; what was there moves to name.2.log, and so on, and what goes past the last generation disappears. The
/// line that caused the rotation is the first of the new file, so none of the newest lines is lost and the current
/// file stays under the limit. A line is never split in two: every append is one whole line.
///
/// The size is kept in memory (one look at the file at the first line and then every [`RESYNC_EVERY`] lines, in case
/// another process writes too), not asked per line. A file that is already far too large from before the rotation
/// existed is put away at the first line and brought back to its last `max_bytes`; otherwise such a lump stayed for
/// months as the first generation.
///
/// Never fails. If the file cannot be opened (locked, disk full, folder unreachable) that one line is dropped. If the
/// file cannot be renamed (someone is looking with a program that does not allow sharing for delete) the too large
/// file is written on and it is tried again after [`RESYNC_EVERY`] lines.
///
/// Inside this process a lock serialises all writers and rotations. To the outside every line opens the file shared
/// for reading, writing and deleting, and only with the right to append: a second process or a reader blocks nothing
/// and overwrites nothing. Two processes rotating at once can move a generation too many; that costs old lines, never
/// the newest.
pub struct RotatingLog {
    path: PathBuf,
    max_bytes: i64,
    generations: i32,
    gate: Mutex<State>,
}

struct State {
    /// -1: not measured yet
    size: i64,
    since_sync: i32,
    /// so many lines no new try to rotate after a failed rotation
    backoff: i32,
}

pub const DEFAULT_MAX_BYTES: i64 = 5 * 1024 * 1024;
pub const DEFAULT_GENERATIONS: i32 = 2;

/// After so many lines the size that is kept is compared with the file again.
pub const RESYNC_EVERY: i32 = 500;

impl RotatingLog {
    pub const DEFAULT_MAX_BYTES: i64 = DEFAULT_MAX_BYTES;
    pub const DEFAULT_GENERATIONS: i32 = DEFAULT_GENERATIONS;
    pub const RESYNC_EVERY: i32 = RESYNC_EVERY;

    pub fn new(path: impl Into<PathBuf>) -> Self {
        Self::with_limits(path, DEFAULT_MAX_BYTES, DEFAULT_GENERATIONS)
    }

    pub fn with_limits(path: impl Into<PathBuf>, max_bytes: i64, generations: i32) -> Self {
        RotatingLog {
            path: path.into(),
            max_bytes: max_bytes.max(1),
            generations: generations.max(1),
            gate: Mutex::new(State { size: -1, since_sync: 0, backoff: 0 }),
        }
    }

    pub fn file_path(&self) -> &Path {
        &self.path
    }

    /// The path of generation `n`: sync.log becomes sync.1.log, sync.2.log, ...
    pub fn generation_path(&self, n: i32) -> PathBuf {
        let stem = self.path.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
        let extension = self.path.extension().map(|e| format!(".{}", e.to_string_lossy())).unwrap_or_default();
        let name = format!("{stem}.{n}{extension}");
        match self.path.parent().filter(|folder| !folder.as_os_str().is_empty()) {
            Some(folder) => folder.join(name),
            None => PathBuf::from(name),
        }
    }

    /// Adds `text`, with a line end if the caller wants one. Never fails.
    pub fn append(&self, text: &str) {
        if text.is_empty() {
            return;
        }
        let bytes = text.as_bytes();
        // A writer that panicked with the lock held leaves the state as it was: still good enough to log with
        let mut state = self.gate.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        self.make_room(&mut state, bytes.len() as i64);

        // Only the right to append, not to write: then Windows itself puts the line at the end of the file,
        // atomically, also when a second process writes at the same moment (with the right to write about 18% of the
        // lines of three processes were overwritten). Rust's append mode asks for exactly that right on Windows, and
        // shares the file for reading, writing and deleting; elsewhere it is an ordinary append.
        let written = OpenOptions::new().append(true).create(true).open(&self.path).and_then(|mut f| f.write_all(bytes));
        if written.is_ok() {
            state.size += bytes.len() as i64;
        }
        // Logging must never get in the way of a user action, the sync or the driving.
    }

    fn make_room(&self, state: &mut State, incoming: i64) {
        let resync = state.size < 0 || {
            state.since_sync += 1;
            state.since_sync >= RESYNC_EVERY
        };
        if resync {
            if state.size < 0 {
                if let Some(folder) = self.path.parent().filter(|f| !f.as_os_str().is_empty()) {
                    let _ = fs::create_dir_all(folder);
                }
            }
            state.size = fs::metadata(&self.path).map(|m| m.len() as i64).unwrap_or(0);
            state.since_sync = 0;
        }

        if state.backoff > 0 {
            state.backoff -= 1;
            return;
        }

        if state.size > 0 && state.size + incoming > self.max_bytes {
            if self.rotate() {
                state.size = 0;
            } else {
                state.backoff = RESYNC_EVERY;
            }
        }
    }

    /// Moves the generations up and puts the current file away. False when that did not work.
    fn rotate(&self) -> bool {
        if !self.path.exists() {
            return true; // taken away by someone else: nothing to rotate
        }
        // name.1 becomes name.2 (and overwrites it), and so on; what goes past the last one disappears.
        for i in (1..self.generations).rev() {
            let from = self.generation_path(i);
            if from.exists() && fs::rename(&from, self.generation_path(i + 1)).is_err() {
                return false;
            }
        }
        if fs::rename(&self.path, self.generation_path(1)).is_err() {
            return false;
        }

        self.keep_tail(&self.generation_path(1));
        true
    }

    /// Brings a too large file back to its last `max_bytes`, from a whole line on. If that fails the file stays as
    /// it was: too large, but whole.
    fn keep_tail(&self, path: &Path) {
        let mut temp = path.as_os_str().to_owned();
        temp.push(".tmp");
        let temp = PathBuf::from(temp);
        let done = (|| -> std::io::Result<()> {
            let keep = self.max_bytes.min(256 * 1024 * 1024) as usize;
            let mut buffer = vec![0u8; keep];
            let mut read = 0;
            {
                let mut input = File::open(path)?;
                let length = input.metadata()?.len();
                if length as i64 <= self.max_bytes {
                    return Ok(());
                }
                input.seek(SeekFrom::Start(length - keep as u64))?;
                while read < keep {
                    let n = input.read(&mut buffer[read..])?;
                    if n == 0 {
                        break;
                    }
                    read += n;
                }
            }

            // Begun in the middle of a line (and maybe of a character): that first line goes.
            let skip = buffer[..read].iter().position(|b| *b == b'\n').map_or(0, |at| at + 1);

            File::create(&temp)?.write_all(&buffer[skip..read])?;
            fs::rename(&temp, path)
        })();
        if done.is_err() {
            let _ = fs::remove_file(&temp); // the temporary file is no harm to leave
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_folder(name: &str) -> PathBuf {
        let folder = std::env::temp_dir().join(format!("pitcrew-rust-log-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    #[test]
    fn the_folder_follows_the_variable_then_the_program() {
        assert_eq!(AppLog::folder_for(Some("X:\\logs"), Some("PitCrew")), PathBuf::from("X:\\logs"));
        let tool = AppLog::folder_for(Some("  "), Some("practice-sim"));
        assert_eq!(tool, std::env::temp_dir().join("pitcrew-tool-logs").join("practice-sim"));
        assert_eq!(AppLog::folder_for(None, None), std::env::temp_dir().join("pitcrew-tool-logs").join("unknown"));
        assert_eq!(AppLog::folder_for(None, Some("pitcrew")), local_application_data().join("PitCrew"));
        assert_eq!(AppLog::folder_for(None, Some("PitCrew.Linux")), local_application_data().join("PitCrew"));
    }

    #[test]
    fn rust_logs_database_and_coach_defaults_use_the_separate_profile() {
        let root = writable_profile_for(Some("PitCrew-Rust"));
        let directory = if cfg!(windows) { "PitCrew RUST" } else { "pitcrew-rust" };
        assert!(root.ends_with(directory));
        assert_ne!(root, writable_profile_for(Some("PitCrew")));
        assert_eq!(AppLog::folder_for(None, Some("pitcrew-rust")), root);
    }

    #[test]
    fn generations_are_named_before_the_extension() {
        let log = RotatingLog::new(Path::new("logs").join("sync.log"));
        assert_eq!(log.generation_path(1), Path::new("logs").join("sync.1.log"));
        assert_eq!(RotatingLog::new("plain").generation_path(2), PathBuf::from("plain.2"));
    }

    #[test]
    fn a_full_file_moves_up_and_the_newest_line_starts_the_new_one() {
        let folder = temp_folder("rotate");
        let log = RotatingLog::with_limits(folder.join("sync.log"), 100, 2);
        let line = |n: usize| format!("line {n:03} {}\n", "x".repeat(30)); // 40 bytes
        for n in 0..7 {
            log.append(&line(n));
        }
        // 0 and 1 fit (80), 2 rotates; 2 and 3 fit, 4 rotates; 4 and 5 fit, 6 rotates
        assert_eq!(fs::read_to_string(folder.join("sync.log")).unwrap(), line(6));
        assert_eq!(fs::read_to_string(folder.join("sync.1.log")).unwrap(), line(4) + &line(5));
        assert_eq!(fs::read_to_string(folder.join("sync.2.log")).unwrap(), line(2) + &line(3));
        log.append("");
        assert_eq!(fs::read_to_string(folder.join("sync.log")).unwrap(), line(6));
        let _ = fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_file_that_was_far_too_large_keeps_its_last_whole_lines() {
        let folder = temp_folder("tail");
        let path = folder.join("coaching.log");
        let old: String = (0..40).map(|n| format!("old {n:02}\n")).collect(); // 7 bytes a line, 280 in all
        fs::write(&path, &old).unwrap();
        let log = RotatingLog::with_limits(&path, 50, 2);
        log.append("new\n");
        assert_eq!(fs::read_to_string(&path).unwrap(), "new\n");
        // The last 50 bytes start in the middle of "old 32": that line goes, seven whole ones stay
        let kept: String = (33..40).map(|n| format!("old {n:02}\n")).collect();
        assert_eq!(fs::read_to_string(folder.join("coaching.1.log")).unwrap(), kept);
        assert!(!folder.join("coaching.1.log.tmp").exists());
        let _ = fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_folder_that_cannot_be_made_drops_the_line_without_failing() {
        let folder = temp_folder("blocked");
        fs::write(folder.join("file"), "x").unwrap();
        let log = RotatingLog::new(folder.join("file").join("sub").join("sync.log"));
        log.append("lost\n");
        log.append("lost too\n");
        let _ = fs::remove_dir_all(&folder);
    }
}
