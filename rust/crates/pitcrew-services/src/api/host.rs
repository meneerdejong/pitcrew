//! What the server connection needs from the rest of the app, and small shared pieces: cancellation, the JSON
//! helpers that behave as `JsonElement` does, and an object writer that keeps the order of its members.

use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use serde::Serialize;
use serde_json::Value;

use super::wire;

/// The parts of the app the C# client reaches through statics: the localization (`L.Get`,
/// `LocalizationService.Instance.CurrentLanguage`), the sync log (`AppLog.Sync`), the debug output, the version of
/// the running program and the setup-capability cache. Every method has a default, so a host only fills in what it
/// has; the modules that port those C# classes take them over.
pub trait ApiHost: Send + Sync {
    /// `L.Get(key, args)`: the text in the app's language, or `None` for the English text built in here.
    fn text(&self, _key: &str, _args: &[&str]) -> Option<String> {
        None
    }

    /// `LocalizationService.Instance.CurrentLanguage` ("en", "nl", ...).
    fn language(&self) -> String {
        "en".to_string()
    }

    /// A line for sync.log (`AppLog.Sync.Append`). The C# puts `[HH:mm:ss.fff] ` of the local clock in front and a
    /// line end behind; here the line comes without them and the log adds them.
    fn sync_log(&self, _line: &str) {}

    /// `Debug.WriteLine`: only seen with a debugger attached.
    fn debug_log(&self, _line: &str) {}

    /// Major, minor and build of the running app (`Assembly.GetEntryAssembly().GetName().Version`); `None` is the
    /// C#'s "0.0.0".
    fn app_version(&self) -> Option<(u32, u32, u32)> {
        let part = |text: &str| text.parse::<u32>().unwrap_or(0);
        Some((part(env!("CARGO_PKG_VERSION_MAJOR")), part(env!("CARGO_PKG_VERSION_MINOR")), part(env!("CARGO_PKG_VERSION_PATCH"))))
    }

    /// `SetupCapabilityService.Forget(baseUrl, user)`: the account is gone, drop what was kept for it.
    fn forget_setup_capabilities(&self, _base_url: &str, _user: i32) {}

    /// `SetupCapabilityService.Stop()`, when the client is dropped.
    fn stop_setup_capabilities(&self) {}
}

/// A host with every default.
pub struct DefaultHost;
impl ApiHost for DefaultHost {}

/// The English texts of the keys the server connection uses (Localization/Strings/en.json).
const ENGLISH: &[(&str, &str)] = &[
    ("ui.account.login_failed", "Login failed"),
    ("ui.account.register_failed", "Registration failed"),
    ("ui.session_delete.done", "Session deleted."),
    ("ui.session_delete.recording", "The session you are driving cannot be deleted; it can be deleted once it has ended."),
    ("ui.session_delete.needs_login", "This session is also on the PitCrew server. Log in to delete it there too; nothing has been deleted."),
    ("ui.session_delete.not_found", "This session was not found; it may already have been deleted."),
    ("ui.session_delete.server_failed", "The server could not delete the session ({0}). Nothing has been deleted; try again later."),
    ("ui.api.empty_response", "Server returned an empty response"),
    ("ui.api.html_response", "Server returned HTML instead of JSON (server may be down or returning an error page)"),
    ("ui.api.invalid_json", "Server returned invalid JSON: {0}"),
    ("ui.api.registered", "Registration successful"),
    ("ui.api.not_logged_in", "Not logged in"),
    ("ui.api.parse_session_failed", "Failed to read the session response"),
    ("ui.api.create_session_failed", "Failed to create the session"),
    ("ui.api.export_session_http", "session {0}: HTTP {1}"),
];

/// `L.Get`: the host's text, else the English one with `{0}`, `{1}` filled in, else the key itself.
pub fn text(host: &dyn ApiHost, key: &str, args: &[&str]) -> String {
    if let Some(text) = host.text(key, args) {
        return text;
    }
    let mut text = ENGLISH.iter().find(|(k, _)| *k == key).map_or(key, |(_, v)| v).to_string();
    for (index, arg) in args.iter().enumerate() {
        text = text.replace(&format!("{{{index}}}"), arg);
    }
    text
}

/// The C#'s `CancellationToken`: a flag the caller sets from another thread. It is looked at between the steps of a
/// call; a request that is already on its way runs to its end or its timeout.
pub type Cancel<'a> = Option<&'a AtomicBool>;

/// The C#'s `OperationCanceledException`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Cancelled;

/// What `OperationCanceledException.Message` says, where the C# hands the message on as an error text.
pub const CANCELLED_MESSAGE: &str = "The operation was canceled.";

pub fn is_cancelled(cancel: Cancel) -> bool {
    cancel.is_some_and(|flag| flag.load(Ordering::SeqCst))
}

/// `token.ThrowIfCancellationRequested()`.
pub fn check(cancel: Cancel) -> Result<(), Cancelled> {
    if is_cancelled(cancel) {
        Err(Cancelled)
    } else {
        Ok(())
    }
}

/// `Task.Delay(delay, token)`: sleeps in short steps and stops when the flag is set.
pub fn sleep(delay: Duration, cancel: Cancel) -> Result<(), Cancelled> {
    let end = Instant::now() + delay;
    loop {
        check(cancel)?;
        let left = end.saturating_duration_since(Instant::now());
        if left.is_zero() {
            return Ok(());
        }
        std::thread::sleep(left.min(Duration::from_millis(25)));
    }
}

/// Reading a `JsonElement` the wrong way throws in the C# (a property of something that is no object, `GetInt32` of
/// a string), and the method's own `catch` turns that into "no answer". `Thrown` is that exception.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Thrown;

pub type Read<T> = Result<T, Thrown>;

/// `JsonElement.TryGetProperty`: throws on anything that is not an object.
pub fn try_prop<'a>(value: &'a Value, name: &str) -> Read<Option<&'a Value>> {
    value.as_object().map(|object| object.get(name)).ok_or(Thrown)
}

/// `JsonElement.GetProperty`: throws when it is not there.
pub fn prop<'a>(value: &'a Value, name: &str) -> Read<&'a Value> {
    try_prop(value, name)?.ok_or(Thrown)
}

/// `JsonElement.GetInt32`: throws on anything but a whole number that fits.
pub fn int32(value: &Value) -> Read<i32> {
    try_int32(value).ok_or(Thrown)
}

/// `JsonElement.TryGetInt32` of a number (a number with a fraction or out of range: false).
pub fn try_int32(value: &Value) -> Option<i32> {
    value.as_i64().and_then(|n| i32::try_from(n).ok())
}

/// `JsonElement.GetString`: null for a JSON null, throws on anything else that is no string.
pub fn string(value: &Value) -> Read<Option<String>> {
    match value {
        Value::String(text) => Ok(Some(text.clone())),
        Value::Null => Ok(None),
        _ => Err(Thrown),
    }
}

/// `JsonElement.GetBoolean`.
pub fn boolean(value: &Value) -> Read<bool> {
    value.as_bool().ok_or(Thrown)
}

/// `JsonElement.GetDouble`/`GetSingle`/`GetDecimal`: throws on anything but a number.
pub fn number(value: &Value) -> Read<f64> {
    value.as_f64().ok_or(Thrown)
}

/// `JsonElement.EnumerateArray`.
pub fn array(value: &Value) -> Read<&Vec<Value>> {
    value.as_array().ok_or(Thrown)
}

/// The string of a member that is a string, else `None` (the C#'s local `Str` helpers).
pub fn str_member(value: &Value, name: &str) -> Option<String> {
    value.as_object()?.get(name)?.as_str().map(str::to_string)
}

/// A JSON object written member by member in the order given, as the C# writes its anonymous objects (a
/// `serde_json::Value` would sort them by name).
pub struct Obj {
    text: String,
}

impl Default for Obj {
    fn default() -> Self {
        Self::new()
    }
}

impl Obj {
    pub fn new() -> Self {
        Self { text: String::from("{") }
    }

    /// A member with its value; `None` is written as null.
    pub fn put<T: Serialize + ?Sized>(mut self, name: &str, value: &T) -> Self {
        let json = wire::to_json(value).unwrap_or_else(|_| "null".to_string());
        self.push(name, &json);
        self
    }

    /// A member that is left out when it is `None` (`JsonIgnoreCondition.WhenWritingNull`).
    pub fn put_some<T: Serialize>(self, name: &str, value: &Option<T>) -> Self {
        match value {
            Some(value) => self.put(name, value),
            None => self,
        }
    }

    /// A member whose value is JSON text already.
    pub fn put_raw(mut self, name: &str, json: &str) -> Self {
        self.push(name, json);
        self
    }

    fn push(&mut self, name: &str, json: &str) {
        if self.text.len() > 1 {
            self.text.push(',');
        }
        self.text.push_str(&wire::to_json(name).unwrap_or_default());
        self.text.push(':');
        self.text.push_str(json);
    }

    pub fn finish(mut self) -> String {
        self.text.push('}');
        self.text
    }
}

/// A list of JSON texts as a JSON array.
pub fn raw_array(items: &[String]) -> String {
    format!("[{}]", items.join(","))
}
