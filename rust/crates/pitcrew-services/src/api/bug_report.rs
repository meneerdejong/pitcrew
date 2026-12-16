//! Port of `BugReport.cs`.

use std::fs;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

use serde::ser::{SerializeMap, Serializer};
use serde::{Deserialize, Serialize};

use super::wire::{self, base64_encode};
use super::zip::ZipWriter;

/// `Environment.NewLine`, which the C#'s `StringBuilder.AppendLine` writes.
const NL: &str = if cfg!(windows) { "\r\n" } else { "\n" };

/// `LogRedactor` (LogRedactor.cs), which is ported with the app log: paths, names and keys taken out of a text.
pub trait LogRedactor {
    /// `LogRedactor.Redact`: the text without personal data; `None` for no text, or when it could not be checked.
    fn redact(&self, text: Option<&str>, windows_user: Option<&str>, machine_name: Option<&str>) -> Option<String>;

    /// `LogRedactor.RedactSecrets`: the text without tokens and keys.
    fn redact_secrets(&self, text: &str) -> String;
}

/// The exception behind a crash, as it goes along in a report.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct CrashInfo {
    pub r#type: String,
    pub message: String,
    pub stack: String,
    pub at: String,

    /// The PitCrew version that crashed. A crash is sent at the next start, maybe after an update: report #7
    /// (19 October 2026) came from 0.8.5 but was a crash of 0.8.4 five days earlier, fixed in 0.8.5, and looked like
    /// a regression.
    pub version: String,

    /// Where the app caught it: "UI Thread Exception", "Fatal Exception", ... Not sent (the server does not know it).
    pub origin: String,
}

impl Serialize for CrashInfo {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(5))?;
        map.serialize_entry("type", &self.r#type)?;
        map.serialize_entry("message", &self.message)?;
        map.serialize_entry("stack", &self.stack)?;
        map.serialize_entry("at", &self.at)?;
        map.serialize_entry("version", &self.version)?;
        map.end()
    }
}

/// A value of the diagnostics snapshot (the C#'s `object?` in a `Dictionary<string, object?>`).
#[derive(Debug, Clone, PartialEq)]
pub enum ContextValue {
    Null,
    Text(String),
    Bool(bool),
    Int(i64),
    Float(f64),
    Map(Context),
}

/// The diagnostics snapshot: names with their values, in the order they were added.
pub type Context = Vec<(String, ContextValue)>;

impl ContextValue {
    /// `value?.ToString() ?? ""`. (A number with a fraction is written with a point; the C# writes it in the
    /// language of Windows.)
    pub fn text(&self) -> String {
        match self {
            ContextValue::Null => String::new(),
            ContextValue::Text(text) => text.clone(),
            ContextValue::Bool(value) => if *value { "True" } else { "False" }.to_string(),
            ContextValue::Int(value) => value.to_string(),
            ContextValue::Float(value) => wire::to_json(value).unwrap_or_default(),
            ContextValue::Map(_) => "System.Collections.Generic.Dictionary`2[System.String,System.Object]".to_string(),
        }
    }
}

impl Serialize for ContextValue {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        match self {
            ContextValue::Null => serializer.serialize_unit(),
            ContextValue::Text(text) => serializer.serialize_str(text),
            ContextValue::Bool(value) => serializer.serialize_bool(*value),
            ContextValue::Int(value) => serializer.serialize_i64(*value),
            ContextValue::Float(value) => serializer.serialize_f64(*value),
            ContextValue::Map(map) => serialize_pairs(map, serializer),
        }
    }
}

fn serialize_pairs<S: Serializer, V: Serialize>(pairs: &[(String, V)], serializer: S) -> Result<S::Ok, S::Error> {
    let mut map = serializer.serialize_map(Some(pairs.len()))?;
    for (key, value) in pairs {
        map.serialize_entry(key, value)?;
    }
    map.end()
}

/// `dictionary[key] = value`.
fn set(context: &mut Context, key: &str, value: ContextValue) {
    match context.iter_mut().find(|(k, _)| k == key) {
        Some(entry) => entry.1 = value,
        None => context.push((key.to_string(), value)),
    }
}

/// What the user fills in in the window, plus what the app knows itself.
#[derive(Debug, Clone, PartialEq)]
pub struct BugReportInput {
    pub kind: String,
    pub area: String,
    pub title: String,
    pub description: String,
    pub steps: String,

    /// Send the diagnostics (system, game, database status) and the log files along.
    pub include_diagnostics: bool,

    /// JPEG of the PitCrew window; only sent when the user ticks it.
    pub screenshot: Option<Vec<u8>>,

    pub crash: Option<CrashInfo>,

    /// Snapshot of the app: version, Windows, game, language, database status, ...
    pub context: Context,
}

impl Default for BugReportInput {
    fn default() -> Self {
        Self {
            kind: BugReportKinds::BUG.to_string(),
            area: BugReportAreas::OTHER.to_string(),
            title: String::new(),
            description: String::new(),
            steps: String::new(),
            include_diagnostics: true,
            screenshot: None,
            crash: None,
            context: Vec::new(),
        }
    }
}

pub struct BugReportKinds;

impl BugReportKinds {
    pub const BUG: &'static str = "bug";
    pub const CRASH: &'static str = "crash";

    /// An idea or request rather than a problem. Must match KINDS in Server/routes/bug_report_routes.py.
    pub const FEATURE: &'static str = "feature";
}

/// The parts the user chooses from. The values must match AREAS in Server/routes/bug_report_routes.py; unknown
/// values become "other" there.
pub struct BugReportAreas;

impl BugReportAreas {
    pub const COACHING: &'static str = "coaching";
    pub const AUDIO: &'static str = "audio";
    pub const GAME: &'static str = "game";
    pub const SYNC: &'static str = "sync";
    pub const UI: &'static str = "ui";
    pub const VR: &'static str = "vr";
    pub const TRANSLATION: &'static str = "translation";
    pub const AI: &'static str = "ai";
    pub const OTHER: &'static str = "other";

    pub const ALL: [&'static str; 9] =
        [Self::COACHING, Self::AUDIO, Self::GAME, Self::SYNC, Self::UI, Self::VR, Self::TRANSLATION, Self::AI, Self::OTHER];
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum BugReportSendError {
    #[default]
    None,
    NotLoggedIn,
    /// The server does not know the route: it has not been updated yet.
    NotSupported,
    RateLimited,
    TooLarge,
    Network,
    Server,
    Cancelled,
}

/// Outcome of the sending; the window translates the error into an explanation for the user.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct BugReportSendResult {
    pub success: bool,
    pub reference: String,
    pub error: BugReportSendError,
    pub status_code: i32,
}

impl BugReportSendResult {
    pub fn ok(reference: String, status_code: i32) -> Self {
        Self { success: true, reference, status_code, ..Default::default() }
    }

    pub fn failed(error: BugReportSendError, status_code: i32) -> Self {
        Self { error, status_code, ..Default::default() }
    }
}

/// The JSON body of POST /api/bug-reports (snake_case, see the client).
#[derive(Debug, Clone, PartialEq)]
pub struct BugReportPayload {
    pub kind: String,
    pub area: String,
    pub title: String,
    pub description: String,
    pub steps: String,
    pub app_version: String,
    pub os_info: String,
    pub language: String,
    pub game: String,
    pub context: Context,
    pub crash: Option<CrashInfo>,
    /// File name and text, in the order collected.
    pub logs: Vec<(String, String)>,

    /// Written as base64 text, as the server expects.
    pub screenshot_jpeg: Option<Vec<u8>>,
}

impl Default for BugReportPayload {
    fn default() -> Self {
        Self {
            kind: BugReportKinds::BUG.to_string(),
            area: BugReportAreas::OTHER.to_string(),
            title: String::new(),
            description: String::new(),
            steps: String::new(),
            app_version: String::new(),
            os_info: String::new(),
            language: String::new(),
            game: String::new(),
            context: Vec::new(),
            crash: None,
            logs: Vec::new(),
            screenshot_jpeg: None,
        }
    }
}

struct Pairs<'a, V>(&'a [(String, V)]);

impl<V: Serialize> Serialize for Pairs<'_, V> {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serialize_pairs(self.0, serializer)
    }
}

impl Serialize for BugReportPayload {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(None)?;
        map.serialize_entry("kind", &self.kind)?;
        map.serialize_entry("area", &self.area)?;
        map.serialize_entry("title", &self.title)?;
        map.serialize_entry("description", &self.description)?;
        map.serialize_entry("steps", &self.steps)?;
        map.serialize_entry("app_version", &self.app_version)?;
        map.serialize_entry("os_info", &self.os_info)?;
        map.serialize_entry("language", &self.language)?;
        map.serialize_entry("game", &self.game)?;
        map.serialize_entry("context", &Pairs(&self.context))?;
        if let Some(crash) = &self.crash {
            map.serialize_entry("crash", crash)?;
        }
        map.serialize_entry("logs", &Pairs(&self.logs))?;
        if let Some(shot) = &self.screenshot_jpeg {
            map.serialize_entry("screenshot_jpeg", &base64_encode(shot))?;
        }
        map.end()
    }
}

/// Builds a bug report: the user's text, a diagnostics snapshot and the last lines of the log files, everything
/// stripped of paths and keys.
pub struct BugReportBuilder;

impl BugReportBuilder {
    /// Which log files may go along, and how much of the end of each.
    pub const LOG_FILES: [(&'static str, usize); 5] = [
        ("sync.log", 192 * 1024),
        ("coaching.log", 48 * 1024),
        ("startup.log", 24 * 1024),
        ("crash.log", 64 * 1024),
        ("vr_debug.log", 32 * 1024),
    ];

    /// Together never more than this of log text (the server allows 1 MB, nginx 10).
    pub const TOTAL_LOG_BUDGET: usize = 400 * 1024;

    /// A screenshot above this size does not go along.
    pub const MAX_SCREENSHOT_BYTES: usize = 900 * 1024;

    /// The end of a file as text. Reads shared with whoever still writes the file (the app writes sync.log
    /// itself), and jumps to the end instead of reading everything: sync.log is tens to hundreds of megabytes for an
    /// ordinary user. Gives `None` when the file does not exist or is empty.
    pub fn read_tail(path: &Path, max_bytes: usize) -> Option<String> {
        let mut stream = fs::File::open(path).ok()?;
        let length = stream.metadata().ok()?.len();
        if length == 0 {
            return None;
        }
        let start = length.saturating_sub(max_bytes as u64);
        stream.seek(SeekFrom::Start(start)).ok()?;
        let mut buffer = Vec::with_capacity((length - start) as usize);
        stream.take(length - start).read_to_end(&mut buffer).ok()?;
        let read = buffer.len();

        let text = String::from_utf8_lossy(&buffer).into_owned();
        if start == 0 {
            return Some(text);
        }

        // Started in the middle of a line (and maybe in the middle of a character): that first line goes.
        let text = match text.find('\n') {
            Some(first_break) => &text[first_break + 1..],
            None => &text[..],
        };
        Some(format!("[... only the last {} KB of {} KB shown ...]\n{text}", read / 1024, length / 1024))
    }

    /// The logs of `log_folder`, cleaned and within the total budget.
    pub fn collect_logs(
        log_folder: &Path, redactor: &dyn LogRedactor, windows_user: Option<&str>, machine_name: Option<&str>,
    ) -> Vec<(String, String)> {
        let mut logs = Vec::new();
        let mut budget = Self::TOTAL_LOG_BUDGET as i64;
        for (file, max_bytes) in Self::LOG_FILES {
            if budget <= 0 {
                break;
            }
            let Some(tail) = Self::read_tail(&log_folder.join(file), max_bytes.min(budget as usize)) else { continue };
            if tail.trim().is_empty() {
                continue;
            }
            let clean = redactor
                .redact(Some(&tail), windows_user, machine_name)
                .unwrap_or_else(|| "[log omitted: it could not be checked for personal data]".to_string());
            budget -= clean.len() as i64;
            logs.push((file.to_string(), clean));
        }
        logs
    }

    /// "NullReferenceException: Object reference not set..." as the suggested title. Cleaned like the crash message
    /// itself: the title comes from Windows' message, not from the player, and report #9 (25 October 2026) sent the
    /// Windows user name along that way in "Could not find file 'C:\Users\...\Documents\PitCrew\DebugLogs'".
    pub fn crash_title(crash: &CrashInfo, redactor: &dyn LogRedactor, windows_user: Option<&str>, machine_name: Option<&str>) -> String {
        let short_type = match crash.r#type.rfind('.') {
            Some(dot) => &crash.r#type[dot + 1..],
            None => &crash.r#type[..],
        };
        let clean = redactor.redact(Some(&crash.message), windows_user, machine_name).unwrap_or_default();
        let first_line = clean.split('\n').next().unwrap_or("").trim();
        let title = if first_line.is_empty() { short_type.to_string() } else { format!("{short_type}: {first_line}") };
        let units: Vec<u16> = title.encode_utf16().collect();
        if units.len() > 120 {
            format!("{}...", String::from_utf16_lossy(&units[..117]))
        } else {
            title
        }
    }

    /// Turns input into the message that is sent or saved. All text the app adds itself (context, crash, logs) is
    /// cleaned; what the user typed is not.
    pub fn build(
        input: &BugReportInput, log_folder: &Path, redactor: &dyn LogRedactor, windows_user: Option<&str>, machine_name: Option<&str>,
    ) -> BugReportPayload {
        let clean = |s: &str| redactor.redact(Some(s), windows_user, machine_name).unwrap_or_default();
        let crash_version = input.crash.as_ref().map(|c| c.version.as_str()).filter(|v| !v.is_empty());

        let mut payload = BugReportPayload {
            kind: if input.crash.is_some() { BugReportKinds::CRASH.to_string() } else { input.kind.clone() },
            area: input.area.clone(),
            title: input.title.trim().to_string(),
            description: input.description.trim().to_string(),
            steps: input.steps.trim().to_string(),
            // The version the report is about: for a crash the one that crashed, not the one sending it
            app_version: clean(&crash_version.map_or_else(|| context_text(&input.context, "app_version"), str::to_string)),
            os_info: clean(&context_text(&input.context, "os")),
            language: context_text(&input.context, "ui_language"),
            game: clean(&context_text(&input.context, "game")),
            ..Default::default()
        };

        if let Some(crash) = &input.crash {
            payload.crash = Some(CrashInfo {
                r#type: clean(&crash.r#type),
                message: clean(&crash.message),
                stack: clean(&crash.stack),
                at: crash.at.clone(),
                version: clean(&crash.version),
                origin: String::new(),
            });
        }

        if input.include_diagnostics {
            payload.context = clean_context(&input.context, redactor, windows_user, machine_name);
            if let Some(crash) = &input.crash {
                if !crash.origin.is_empty() {
                    set(&mut payload.context, "crash_origin", ContextValue::Text(crash.origin.clone()));
                }
                if !crash.version.is_empty() {
                    set(&mut payload.context, "crash_app_version", ContextValue::Text(crash.version.clone()));
                }
            }
            payload.logs = Self::collect_logs(log_folder, redactor, windows_user, machine_name);
        }

        if let Some(shot) = &input.screenshot {
            if !shot.is_empty() && shot.len() <= Self::MAX_SCREENSHOT_BYTES {
                payload.screenshot_jpeg = Some(shot.clone());
            }
        }

        payload
    }

    // ── What is sent, readable ──

    /// The report as plain text: this is what the user sees in the window before pressing Send, and what is in the
    /// zip file as report.txt. Everything that is sent is in it; nothing goes along that cannot be read here.
    pub fn render_text(p: &BugReportPayload) -> String {
        let mut sb = String::new();
        let mut line = |text: &str| {
            sb.push_str(text);
            sb.push_str(NL);
        };
        line(&format!("Type:        {}", p.kind));
        line(&format!("Area:        {}", p.area));
        line(&format!("Title:       {}", p.title));
        if !p.description.is_empty() {
            line("");
            line(if p.kind == BugReportKinds::FEATURE { "The idea" } else { "What happened" });
            line(&p.description);
        }
        if !p.steps.is_empty() {
            line("");
            line("Steps");
            line(&p.steps);
        }

        line("");
        line("── System ──");
        line(&format!("PitCrew:     {}", p.app_version));
        line(&format!("Windows:     {}", p.os_info));
        line(&format!("Language:    {}", p.language));
        line(&format!("Game:        {}", p.game));

        if let Some(crash) = &p.crash {
            line("");
            line("── Crash ──");
            line(&format!("{}: {}", crash.r#type, crash.message));
            line(&crash.stack);
        }

        if !p.context.is_empty() {
            line("");
            line("── Diagnostics ──");
            let mut flat = Vec::new();
            flatten(&mut flat, &p.context, "");
            for entry in flat {
                line(&entry);
            }
        }

        for (name, text) in &p.logs {
            line("");
            line(&format!("── {name} ({} KB) ──", text.len() / 1024));
            line(text.trim_end());
        }

        line("");
        line("── Screenshot ──");
        line(&match &p.screenshot_jpeg {
            Some(shot) => format!("included ({} KB)", shot.len() / 1024),
            None => "not included".to_string(),
        });
        sb
    }

    // ── Saving as a zip file ──

    /// Writes the report as a zip file: for who cannot log in, or does not reach the server. report.json is exactly
    /// the message that would be sent.
    pub fn write_zip(payload: &BugReportPayload, zip_path: &Path) -> std::io::Result<()> {
        let mut zip = ZipWriter::new(fs::File::create(zip_path)?);
        zip.add("report.txt", Self::render_text(payload).as_bytes(), true)?;
        let json = wire::to_json_indented_relaxed(payload).map_err(std::io::Error::other)?;
        zip.add("report.json", json.as_bytes(), true)?;
        for (name, text) in &payload.logs {
            zip.add(&format!("logs/{name}"), text.as_bytes(), true)?;
        }
        if let Some(shot) = &payload.screenshot_jpeg {
            zip.add("screenshot.jpg", shot, false)?;
        }
        zip.finish()?;
        Ok(())
    }
}

fn context_text(context: &Context, key: &str) -> String {
    context.iter().find(|(k, _)| k == key).map(|(_, value)| value.text()).unwrap_or_default()
}

fn clean_context(context: &Context, redactor: &dyn LogRedactor, windows_user: Option<&str>, machine_name: Option<&str>) -> Context {
    let walk = |value: &ContextValue| match value {
        ContextValue::Text(s) => ContextValue::Text(redactor.redact(Some(s), windows_user, machine_name).unwrap_or_default()),
        ContextValue::Map(d) => ContextValue::Map(clean_context(d, redactor, windows_user, machine_name)),
        other => other.clone(),
    };
    context.iter().map(|(key, value)| (key.clone(), walk(value))).collect()
}

fn flatten(out: &mut Vec<String>, values: &Context, prefix: &str) {
    for (key, value) in values {
        match value {
            ContextValue::Map(nested) => flatten(out, nested, &format!("{prefix}{key}.")),
            _ => out.push(format!("{prefix}{key}: {}", value.text())),
        }
    }
}

/// The crash of last time, kept until the app runs again and the user can be asked whether it may be reported.
/// Sending during the crash itself cannot be done: at a fatal error the process is gone before an HTTP request is
/// done.
pub struct PendingCrash;

// CrashInfo.origin is not sent (the server does not know it); in the file it has to be.
#[derive(Serialize, Deserialize, Default)]
#[serde(default)]
struct SavedCrash {
    r#type: String,
    message: String,
    stack: String,
    at: String,
    origin: String,
    version: String,
}

impl PendingCrash {
    const FILE_NAME: &'static str = "last_crash.json";

    /// A crash of long ago is no longer worth a question: 14 days, in milliseconds.
    pub const MAX_AGE_MILLIS: i64 = 14 * 24 * 3600 * 1000;

    /// Records the crash. Never fails loudly: this runs in the middle of an error handler.
    ///
    /// The C# takes the exception and reads the rest itself; here the caller hands over what it read: the type
    /// and message of the underlying cause (not the wrapper around it, which is the same at every crash and says
    /// nothing), its stack, the local time as "yyyy-MM-ddTHH:mm:ss" and the running version (major.minor.build).
    pub fn save(
        folder: &Path, type_name: &str, message: &str, stack: &str, origin: &str, now_local: &str, running_version: &str,
        redactor: &dyn LogRedactor,
    ) {
        let saved = SavedCrash {
            r#type: type_name.to_string(),
            message: redactor.redact_secrets(message), // a socket URL carries the login token
            stack: stack.to_string(),
            at: now_local.to_string(),
            origin: origin.to_string(),
            version: running_version.to_string(),
        };
        // Reporting a crash must never become a crash itself.
        let _ = fs::create_dir_all(folder);
        if let Ok(json) = wire::to_json_indented(&saved) {
            let _ = fs::write(folder.join(Self::FILE_NAME), json);
        }
    }

    /// The saved crash, or `None` when there is none, it is damaged or too old. `now_local` is the local time as
    /// "yyyy-MM-ddTHH:mm:ss", the clock the crash was stamped with.
    pub fn load(folder: &Path, now_local: &str) -> Option<CrashInfo> {
        let text = fs::read_to_string(folder.join(Self::FILE_NAME)).ok()?;
        let saved = serde_json::from_str::<Option<SavedCrash>>(text.trim_start_matches('\u{feff}')).ok()??;
        if saved.r#type.trim().is_empty() {
            return None;
        }
        let millis = |text: &str| super::client_sync::iso_utc(Some(text)).and_then(|iso| iso_millis(&iso));
        if let (Some(when), Some(now)) = (millis(&saved.at), millis(now_local)) {
            if now - when > Self::MAX_AGE_MILLIS {
                return None;
            }
        }
        Some(CrashInfo {
            r#type: saved.r#type,
            message: saved.message,
            stack: saved.stack,
            at: saved.at,
            origin: saved.origin,
            version: saved.version,
        })
    }

    pub fn clear(folder: &Path) {
        // a file left behind costs a second question at most
        let _ = fs::remove_file(folder.join(Self::FILE_NAME));
    }
}

/// Milliseconds since 1970 of "yyyy-MM-ddTHH:mm:ss.fffZ".
fn iso_millis(iso: &str) -> Option<i64> {
    let number = |range: std::ops::Range<usize>| iso.get(range)?.parse::<i64>().ok();
    let days = super::client_sync::days_from_civil(number(0..4)?, number(5..7)?, number(8..10)?);
    Some(days * 86_400_000 + ((number(11..13)? * 60 + number(14..16)?) * 60 + number(17..19)?) * 1000 + number(20..23)?)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Takes the user's name out, as the real redactor would.
    struct TestRedactor;
    impl LogRedactor for TestRedactor {
        fn redact(&self, text: Option<&str>, windows_user: Option<&str>, _machine: Option<&str>) -> Option<String> {
            let text = text?;
            Some(match windows_user {
                Some(user) => text.replace(user, "<user>"),
                None => text.to_string(),
            })
        }
        fn redact_secrets(&self, text: &str) -> String {
            text.replace("token=secret", "token=<removed>")
        }
    }

    fn folder(name: &str) -> std::path::PathBuf {
        let folder = std::env::temp_dir().join(format!("pitcrew-bug-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    #[test]
    fn the_tail_of_a_log() {
        let dir = folder("tail");
        let path = dir.join("sync.log");
        assert_eq!(BugReportBuilder::read_tail(&path, 100), None);
        fs::write(&path, "").unwrap();
        assert_eq!(BugReportBuilder::read_tail(&path, 100), None);
        fs::write(&path, "one\ntwo\n").unwrap();
        assert_eq!(BugReportBuilder::read_tail(&path, 100).as_deref(), Some("one\ntwo\n"));
        let big: String = (0..400).map(|i| format!("line {i:04}\n")).collect();
        fs::write(&path, &big).unwrap();
        let tail = BugReportBuilder::read_tail(&path, 2048 + 5).unwrap();
        assert!(tail.starts_with("[... only the last 2 KB of 3 KB shown ...]\nline "), "{tail}");
        assert!(tail.ends_with("line 0399\n"));
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_report_is_built_cleaned_and_rendered() {
        let dir = folder("build");
        fs::write(dir.join("sync.log"), "C:\\Users\\andre\\x\n").unwrap();
        fs::write(dir.join("crash.log"), "   \n").unwrap();
        let input = BugReportInput {
            title: "  It broke  ".to_string(),
            description: "andre saw it".to_string(),
            screenshot: Some(vec![1, 2, 3]),
            crash: Some(CrashInfo {
                r#type: "System.NullReferenceException".to_string(),
                message: "No file C:\\Users\\andre\\a\nsecond line".to_string(),
                stack: "at X".to_string(),
                at: "2026-11-01T10:00:00".to_string(),
                version: "0.8.6".to_string(),
                origin: "UI Thread Exception".to_string(),
            }),
            context: vec![
                ("app_version".to_string(), ContextValue::Text("0.8.7".to_string())),
                ("os".to_string(), ContextValue::Text("Windows 11 (andre)".to_string())),
                ("ui_language".to_string(), ContextValue::Text("nl".to_string())),
                ("db".to_string(), ContextValue::Map(vec![("rows".to_string(), ContextValue::Int(12)), ("ok".to_string(), ContextValue::Bool(true))])),
                ("nothing".to_string(), ContextValue::Null),
            ],
            ..Default::default()
        };
        let payload = BugReportBuilder::build(&input, &dir, &TestRedactor, Some("andre"), None);
        assert_eq!(payload.kind, "crash");
        assert_eq!(payload.title, "It broke");
        assert_eq!(payload.description, "andre saw it", "what the user typed is not cleaned");
        assert_eq!(payload.app_version, "0.8.6");
        assert_eq!(payload.os_info, "Windows 11 (<user>)");
        assert_eq!(payload.logs, vec![("sync.log".to_string(), "C:\\Users\\<user>\\x\n".to_string())]);
        assert_eq!(payload.context.last().unwrap(), &("crash_app_version".to_string(), ContextValue::Text("0.8.6".to_string())));
        assert_eq!(
            BugReportBuilder::crash_title(input.crash.as_ref().unwrap(), &TestRedactor, Some("andre"), None),
            "NullReferenceException: No file C:\\Users\\<user>\\a"
        );

        let json = wire::to_json(&payload).unwrap();
        assert!(json.starts_with("{\"kind\":\"crash\",\"area\":\"other\",\"title\":\"It broke\","), "{json}");
        assert!(json.contains("\"db\":{\"rows\":12,\"ok\":true},\"nothing\":null,\"crash_origin\":\"UI Thread Exception\""), "{json}");
        assert!(json.contains("\"crash\":{\"type\":\"System.NullReferenceException\",") && !json.contains("\"origin\""));
        assert!(json.ends_with("\"screenshot_jpeg\":\"AQID\"}"), "{json}");

        let text = BugReportBuilder::render_text(&payload);
        assert!(text.contains(&format!("Type:        crash{NL}Area:        other{NL}Title:       It broke{NL}{NL}What happened{NL}")));
        assert!(text.contains(&format!("── Diagnostics ──{NL}app_version: 0.8.7{NL}")));
        assert!(text.contains(&format!("db.rows: 12{NL}db.ok: True{NL}nothing: {NL}")));
        assert!(text.ends_with(&format!("── Screenshot ──{NL}included (0 KB){NL}")));

        let zip = dir.join("report.zip");
        BugReportBuilder::write_zip(&payload, &zip).unwrap();
        let out = dir.join("out");
        super::super::zip::extract_to_directory(&zip, &out).unwrap();
        assert_eq!(fs::read_to_string(out.join("report.txt")).unwrap(), text);
        assert_eq!(fs::read(out.join("screenshot.jpg")).unwrap(), [1, 2, 3]);
        assert!(fs::read_to_string(out.join("report.json")).unwrap().contains("\"title\": \"It broke\""));
        assert!(out.join("logs").join("sync.log").exists());

        // Without diagnostics nothing of the app's own goes along
        let bare = BugReportBuilder::build(&BugReportInput { include_diagnostics: false, ..input.clone() }, &dir, &TestRedactor, None, None);
        assert!(bare.context.is_empty() && bare.logs.is_empty());
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_pending_crash_is_kept_for_two_weeks() {
        let dir = folder("crash");
        assert_eq!(PendingCrash::load(&dir, "2026-11-01T10:00:00"), None);
        PendingCrash::save(&dir, "System.IO.IOException", "ws://x?token=secret", "at Y", "Fatal Exception", "2026-11-01T10:00:00", "0.8.7", &TestRedactor);
        let loaded = PendingCrash::load(&dir, "2026-11-15T09:59:59").unwrap();
        assert_eq!(loaded.message, "ws://x?token=<removed>");
        assert_eq!((loaded.origin.as_str(), loaded.version.as_str(), loaded.at.as_str()), ("Fatal Exception", "0.8.7", "2026-11-01T10:00:00"));
        assert_eq!(PendingCrash::load(&dir, "2026-11-15T10:00:01"), None);
        PendingCrash::clear(&dir);
        assert_eq!(PendingCrash::load(&dir, "2026-11-01T10:00:00"), None);
        let _ = fs::remove_dir_all(&dir);
    }
}
