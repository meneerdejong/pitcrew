//! Port of `SharedMemory/ProcessCheck.cs`.
//!
//! Is one of these programs running (process name without .exe)?
//! A list of all processes of the system is a snapshot made on every call. The readers asked for it 20 times a second
//! (every telemetry tick without a connection) and the game detection once per game name, some fifteen snapshots per
//! round (14 Oct 2026, performance research into the AMS2 stutters). Now one snapshot of the process names, refreshed
//! at most every [`MAX_AGE`] and shared by all checks.

use std::collections::HashSet;
use std::sync::Mutex;
use std::time::{Duration, Instant};

pub const MAX_AGE: Duration = Duration::from_secs(2);

/// The names of the last snapshot, lower-cased (the C# set compares without case), and when it was taken.
// `None` until the first snapshot: an empty first snapshot that never expired meant no game was ever seen running
// (15 Oct 2026, a `long.MinValue` start time whose age overflowed).
static SNAPSHOT: Mutex<Option<(HashSet<String>, Instant)>> = Mutex::new(None);

/// Is one of `process_names` (without .exe, any case) running?
pub fn any_running<I, S>(process_names: I) -> bool
where
    I: IntoIterator<Item = S>,
    S: AsRef<str>,
{
    let mut guard = SNAPSHOT.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let now = Instant::now();
    let fresh = matches!(&*guard, Some((_, taken)) if now.duration_since(*taken) < MAX_AGE);
    if !fresh {
        *guard = Some((platform::process_names(), now));
    }
    let names = &guard.as_ref().expect("snapshot was just taken").0;
    process_names.into_iter().any(|name| names.contains(&name.as_ref().to_lowercase()))
}

fn add(names: &mut HashSet<String>, name: &str) {
    names.insert(name.to_lowercase());
}

fn add_without_exe(names: &mut HashSet<String>, name: &str) {
    if name.len() > 4 && name.is_char_boundary(name.len() - 4) && name[name.len() - 4..].eq_ignore_ascii_case(".exe") {
        add(names, &name[..name.len() - 4]);
    }
}

/// A Windows game on Linux runs under Wine (Proton), and its process is named after the Windows file, .exe and all
/// ("AMS2AVX.exe"); Linux also cuts a process name at 15 characters ("Le Mans Ultima"). The readers look for the file
/// name without .exe, as on Windows, so that is added too: from the name itself, and from the command line (the
/// Windows path of the exe) when the name may have been cut.
#[cfg(any(target_os = "linux", test))]
fn add_wine_names(names: &mut HashSet<String>, name: &str, command_line: impl FnOnce() -> Option<String>) {
    add_without_exe(names, name);
    if name.encode_utf16().count() < 15 {
        return;
    }
    let Some(command_line) = command_line() else { return };
    let program = command_line.split('\0').next().unwrap_or("");
    let file = match program.rfind(['\\', '/']) {
        Some(slash) => &program[slash + 1..],
        None => program,
    };
    if !file.is_empty() {
        add(names, file);
        add_without_exe(names, file);
    }
}

#[cfg(windows)]
mod platform {
    use super::{add, add_without_exe};
    use std::collections::HashSet;
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W, TH32CS_SNAPPROCESS,
    };

    /// More processes than any PC runs: the walk stops here whatever Windows answers.
    const MAX_PROCESSES: usize = 65_536;

    /// The process names of now, as .NET's `Process.ProcessName` gives them: the exe's file name without ".exe".
    pub fn process_names() -> HashSet<String> {
        let mut names = HashSet::new();
        // SAFETY: asks Windows for a snapshot of the process list; no pointers are passed.
        let snapshot = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
        if snapshot == INVALID_HANDLE_VALUE {
            return names;
        }
        // SAFETY: an all-zero PROCESSENTRY32W is a valid value of this plain C struct.
        let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
        entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
        // SAFETY: `snapshot` is the valid handle from above and `entry` is writable with its size filled in.
        let mut more = unsafe { Process32FirstW(snapshot, &mut entry) } != 0;
        let mut seen = 0;
        while more && seen < MAX_PROCESSES {
            let len = entry.szExeFile.iter().position(|&c| c == 0).unwrap_or(entry.szExeFile.len());
            let file = String::from_utf16_lossy(&entry.szExeFile[..len]);
            if file.len() > 4 && file.is_char_boundary(file.len() - 4) && file[file.len() - 4..].eq_ignore_ascii_case(".exe") {
                add_without_exe(&mut names, &file);
            } else {
                add(&mut names, &file);
            }
            seen += 1;
            // SAFETY: as for Process32FirstW.
            more = unsafe { Process32NextW(snapshot, &mut entry) } != 0;
        }
        // SAFETY: closes the snapshot handle made above, once.
        unsafe { CloseHandle(snapshot) };
        names
    }
}

#[cfg(target_os = "linux")]
mod platform {
    use super::{add, add_wine_names};
    use std::collections::HashSet;

    /// More processes than a PC runs (the kernel's own ceiling is 4 million pids): the walk stops here.
    const MAX_PROCESSES: usize = 1 << 22;

    /// The process names of now: /proc/<pid>/comm of every process, plus the names a Wine game is known by.
    pub fn process_names() -> HashSet<String> {
        let mut names = HashSet::new();
        let Ok(entries) = std::fs::read_dir("/proc") else { return names };
        for entry in entries.take(MAX_PROCESSES).flatten() {
            let file_name = entry.file_name();
            let Some(pid) = file_name.to_str().filter(|name| !name.is_empty() && name.bytes().all(|c| c.is_ascii_digit())) else {
                continue;
            };
            // A process that ended meanwhile, or one of another user: skip it.
            let Ok(comm) = std::fs::read(format!("/proc/{pid}/comm")) else { continue };
            let comm = String::from_utf8_lossy(&comm);
            let name = comm.strip_suffix('\n').unwrap_or(&comm);
            add(&mut names, name);
            add_wine_names(&mut names, name, || {
                std::fs::read(format!("/proc/{pid}/cmdline")).ok().map(|bytes| String::from_utf8_lossy(&bytes).into_owned())
            });
        }
        names
    }
}

#[cfg(not(any(windows, target_os = "linux")))]
mod platform {
    use std::collections::HashSet;

    /// No game runs here.
    pub fn process_names() -> HashSet<String> {
        let _ = super::add;
        let _ = super::add_without_exe;
        HashSet::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn wine(name: &str, command_line: Option<&str>) -> HashSet<String> {
        let mut names = HashSet::new();
        add(&mut names, name);
        add_wine_names(&mut names, name, || command_line.map(str::to_owned));
        names
    }

    #[test]
    fn wine_names_lose_their_exe() {
        let names = wine("AMS2AVX.exe", None);
        assert!(names.contains("ams2avx.exe") && names.contains("ams2avx"));
        // Only a real extension: ".exe" alone is a name.
        assert_eq!(wine(".exe", None).len(), 1);
        assert_eq!(wine("steam", None).len(), 1);
    }

    #[test]
    fn a_cut_name_is_completed_from_the_command_line() {
        // Linux cuts "Le Mans Ultimate.exe" at 15 characters.
        let names = wine("Le Mans Ultimat", Some("Z:\\games\\Le Mans Ultimate\\Le Mans Ultimate.exe\0-fullscreen\0"));
        assert!(names.contains("le mans ultimate.exe") && names.contains("le mans ultimate"));
        let names = wine("some-long-daemon", Some("/usr/bin/some-long-daemon-name\0"));
        assert!(names.contains("some-long-daemon-name"));
        // A short name was not cut: the command line is not read at all.
        let mut asked = false;
        let mut short = HashSet::new();
        add_wine_names(&mut short, "AMS2.exe", || {
            asked = true;
            None
        });
        assert!(!asked);
        // An unreadable or empty command line adds nothing.
        assert_eq!(wine("Le Mans Ultimat", None).len(), 1);
        assert_eq!(wine("Le Mans Ultimat", Some("")).len(), 1);
    }

    #[cfg(any(windows, target_os = "linux"))]
    #[test]
    fn the_test_itself_is_running_and_a_made_up_game_is_not() {
        let exe = std::env::current_exe().unwrap();
        let own = exe.file_stem().unwrap().to_string_lossy().into_owned();
        // Linux cuts the name at 15 characters; the cut name is in the snapshot as well.
        let cut: String = own.chars().take(15).collect();
        assert!(any_running([own.to_uppercase(), cut]), "{own} not in the process list");
        assert!(!any_running(["PitCrewRust no such game"]));
        assert!(!any_running(Vec::<String>::new()));
    }
}
