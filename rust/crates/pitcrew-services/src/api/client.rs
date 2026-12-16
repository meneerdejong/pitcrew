//! Port of `PitCrewApiClient.cs`: the client itself, the login and the account, the saved credentials and the
//! generic calls. The other regions of the C# file are in `client_sync.rs`, `client_data.rs` and `client_voice.rs`.
//!
//! The C# is async on one `HttpClient`; this is blocking on one `ureq` agent, for callers that run it on a worker
//! thread. Every method takes `&self`: the login state sits behind a lock, as other threads read it while a call
//! runs. What differs on the wire is listed in `mod.rs`.

use std::collections::HashSet;
use std::io::Read as _;
use std::path::Path;
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::{Duration, Instant};

use serde::Deserialize;
use serde::Serialize;
use serde_json::Value;

use super::dto::*;
use super::host::{self, check, text, ApiHost, Cancel, Cancelled, DefaultHost, Obj, Read, Thrown, CANCELLED_MESSAGE};
use super::key_protector::ApiKeyProtector;
use super::url::Address;
use super::wire::{self, escape_data_string};

/// No answer is kept in memory beyond this (the C#'s `HttpClient` allows 2 GB).
const MAX_REPLY_BYTES: u64 = 512 * 1024 * 1024;

/// What `InvalidOperationException` says where the C# reads JSON of another shape than it expects and hands the
/// message on.
pub(crate) const SHAPE_MESSAGE: &str = "The requested operation requires an element of another type.";

const JSON_TYPE: &str = "application/json; charset=utf-8";

/// A request body.
pub(crate) enum Body<'a> {
    /// No body at all (GET, DELETE).
    None,
    /// `PostAsync(url, null)`: a POST of nothing.
    Empty,
    /// JSON text (`StringContent`, `JsonContent`).
    Json(&'a str),
    /// JSON packed with gzip (`GzipJson`).
    GzipJson(&'a [u8]),
}

/// An answer read to its end.
pub(crate) struct Reply {
    pub status: u16,
    pub body: Vec<u8>,
    pub retry_after: Option<String>,
    pub content_length: Option<u64>,
}

impl Reply {
    /// `IsSuccessStatusCode`.
    pub fn ok(&self) -> bool {
        (200..=299).contains(&self.status)
    }

    /// `ReadAsStringAsync`.
    pub fn text(&self) -> String {
        String::from_utf8_lossy(&self.body).into_owned()
    }

    /// `ReadFromJsonAsync<JsonElement>`: `Err` where that throws (no JSON).
    pub fn json(&self) -> Read<Value> {
        serde_json::from_slice(&self.body).map_err(|_| Thrown)
    }
}

/// One request on an agent; an answer with an error status is an answer. `Err` is the C#'s `HttpRequestException`
/// (or its timeout), with its message.
pub(crate) fn call(
    agent: &ureq::Agent, method: &str, url: &str, headers: &[(&str, &str)], body: &Body, timeout: Option<Duration>,
) -> Result<ureq::Response, String> {
    let mut request = agent.request(method, url);
    for (name, value) in headers {
        request = request.set(name, value);
    }
    if let Some(timeout) = timeout {
        request = request.timeout(timeout);
    }
    let result = match body {
        Body::None => request.call(),
        Body::Empty => request.send_bytes(&[]),
        Body::Json(json) => request.set("Content-Type", JSON_TYPE).send_bytes(json.as_bytes()),
        Body::GzipJson(packed) => request.set("Content-Type", JSON_TYPE).set("Content-Encoding", "gzip").send_bytes(packed),
    };
    match result {
        Ok(response) | Err(ureq::Error::Status(_, response)) => Ok(response),
        Err(error) => Err(error.to_string()),
    }
}

/// Reads an answer to its end.
pub(crate) fn read_reply(response: ureq::Response) -> Result<Reply, String> {
    let status = response.status();
    let retry_after = response.header("Retry-After").map(str::to_string);
    let content_length = response.header("Content-Length").and_then(|v| v.trim().parse().ok());
    let mut body = Vec::new();
    response.into_reader().take(MAX_REPLY_BYTES).read_to_end(&mut body).map_err(|e| e.to_string())?;
    Ok(Reply { status, body, retry_after, content_length })
}

/// What the client tells whoever listens (the C#'s events).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ApiEvent {
    /// A 401 Unauthorized was received (token expired/invalid); the token is cleared.
    TokenExpired,
    /// The server says this account no longer exists or is blocked (401 with code "account_gone"). The token is
    /// cleared already. Unlike `TokenExpired`, logging in again does not help here.
    AccountGone,
    Error(String),
    LoginStatusChanged(bool),
}

type Listener = Box<dyn Fn(&ApiEvent) + Send + Sync>;

/// The account the setup-capability cache works for (`SetupCapabilityAuth`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetupCapabilityAuth {
    pub base_url: String,
    pub user: i32,
    pub token: String,
}

struct State {
    base_url: String,
    token: Option<String>,
    username: Option<String>,
    user_id: Option<i32>,
    display_name: String,
    capability_auth: Option<Arc<SetupCapabilityAuth>>,
}

/// HTTP client for the PitCrew server API.
/// Handles authentication, sessions, and telemetry upload.
pub struct PitCrewApiClient {
    pub(crate) agent: ureq::Agent,
    /// For answers written straight to disk: the C# counts its 120 s only up to the headers there.
    pub(crate) stream_agent: ureq::Agent,
    pub(crate) host: Arc<dyn ApiHost>,
    state: Mutex<State>,
    account_gone_lock: Mutex<()>,
    listeners: Mutex<Vec<Listener>>,
    pub(crate) gone_sessions: Mutex<HashSet<i32>>,
    /// All sync GETs share a request budget: when the last one went out.
    pub(crate) last_sync_read: Mutex<Option<Instant>>,
}

// Response DTOs
#[derive(Deserialize)]
struct RegisterResponse {
    #[serde(default)]
    user_id: i32,
    #[serde(default)]
    message: Option<String>,
}

#[derive(Deserialize)]
struct LoginResponse {
    #[serde(default)]
    token: Option<String>,
    #[serde(default)]
    username: Option<String>,
    #[serde(default)]
    user_id: Option<i32>,
    #[serde(default)]
    display_name: Option<String>,
}

#[derive(Deserialize)]
pub(crate) struct ErrorResponse {
    #[serde(default)]
    pub error: Option<String>,
}

#[derive(Serialize, Deserialize)]
struct SavedCredentials {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    base_url: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    username: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    token: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    user_id: Option<i32>,
}

impl Default for PitCrewApiClient {
    fn default() -> Self {
        Self::new()
    }
}

impl PitCrewApiClient {
    pub fn new() -> Self {
        Self::with_host(Arc::new(DefaultHost))
    }

    pub fn with_host(host: Arc<dyn ApiHost>) -> Self {
        // ureq always names itself; the C#'s HttpClient sends no User-Agent at all.
        let agent = || ureq::AgentBuilder::new().user_agent(concat!("PitCrew-Rust/", env!("CARGO_PKG_VERSION")));
        Self {
            agent: agent().timeout(Duration::from_secs(120)).build(),
            stream_agent: agent().timeout_connect(Duration::from_secs(120)).timeout_read(Duration::from_secs(120)).build(),
            host,
            state: Mutex::new(State {
                base_url: "https://api.pitcrewdrive.nl".to_string(),
                token: None,
                username: None,
                user_id: None,
                display_name: String::new(),
                capability_auth: None,
            }),
            account_gone_lock: Mutex::new(()),
            listeners: Mutex::new(Vec::new()),
            gone_sessions: Mutex::new(HashSet::new()),
            last_sync_read: Mutex::new(None),
        }
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn base_url(&self) -> String {
        self.state().base_url.clone()
    }

    pub fn set_base_url(&self, base_url: &str) {
        self.state().base_url = base_url.to_string();
    }

    pub fn is_logged_in(&self) -> bool {
        self.state().token.as_deref().is_some_and(|t| !t.is_empty())
    }

    pub fn username(&self) -> Option<String> {
        self.state().username.clone()
    }

    /// The display name (what others see and Fred and Ed say); empty when the player chose none. From the login or
    /// the profile.
    pub fn display_name(&self) -> String {
        self.state().display_name.clone()
    }

    pub fn user_id(&self) -> Option<i32> {
        self.state().user_id
    }

    pub fn auth_token(&self) -> Option<String> {
        self.state().token.clone()
    }

    /// Listen to the client's events (`OnTokenExpired`, `OnAccountGone`, `OnError`, `OnLoginStatusChanged`). A
    /// listener is called on the thread of the call that caused the event and must not add listeners itself.
    pub fn on_event(&self, listener: impl Fn(&ApiEvent) + Send + Sync + 'static) {
        self.listeners.lock().unwrap_or_else(|e| e.into_inner()).push(Box::new(listener));
    }

    fn raise(&self, event: ApiEvent) {
        for listener in self.listeners.lock().unwrap_or_else(|e| e.into_inner()).iter() {
            listener(&event);
        }
    }

    pub(crate) fn sync_file_log(&self, message: &str) {
        // The same log as the window's own sync lines; logging can't crash sync.
        self.host.sync_log(message);
    }

    pub(crate) fn debug(&self, message: &str) {
        self.host.debug_log(message);
    }

    pub(crate) fn text(&self, key: &str, args: &[&str]) -> String {
        text(self.host.as_ref(), key, args)
    }

    // ── Setup capabilities' account (PitCrewApiClient.SetupCapabilities.cs) ──

    pub fn capability_auth(&self) -> Option<Arc<SetupCapabilityAuth>> {
        self.state().capability_auth.clone()
    }

    fn set_capability_auth(state: &mut State, token: Option<&str>, user: Option<i32>, base_url: &str) {
        state.capability_auth = match (token, user) {
            (Some(token), Some(user)) if !token.is_empty() && user > 0 => Some(Arc::new(SetupCapabilityAuth {
                base_url: base_url.trim_end_matches('/').to_string(),
                user,
                token: token.to_string(),
            })),
            _ => None,
        };
    }

    fn remove_capability_account(&self, auth: Option<Arc<SetupCapabilityAuth>>) {
        let Some(auth) = auth else { return };
        {
            let mut state = self.state();
            if state.capability_auth.as_ref().is_some_and(|current| Arc::ptr_eq(current, &auth)) {
                state.capability_auth = None;
            }
        }
        self.host.forget_setup_capabilities(&auth.base_url, auth.user);
    }

    // ── Token expiry and a vanished account ──

    /// Invalidate the token and notify listeners when the server returns 401.
    fn handle_token_expired(&self) {
        self.sync_file_log("TOKEN EXPIRED: Server returned 401 — clearing token");
        {
            let mut state = self.state();
            let base_url = state.base_url.clone();
            Self::set_capability_auth(&mut state, None, None, &base_url);
            state.token = None;
            state.username = None;
            state.display_name = String::new();
            state.user_id = None;
        }
        self.raise(ApiEvent::TokenExpired);
        self.raise(ApiEvent::LoginStatusChanged(false));
    }

    /// Signaling revokes only the identity it authenticated, never a later login.
    pub fn invalidate_session(&self, authenticated_token: Option<&str>) {
        if self.is_current(authenticated_token) {
            self.handle_token_expired();
        }
    }

    fn handle_account_gone(&self) {
        {
            let _once = self.account_gone_lock.lock().unwrap_or_else(|e| e.into_inner());
            // Only the first time: requests that are under way get a 401 after this too, but then there is no token
            // any more and nothing to report.
            if self.state().token.is_none() {
                return;
            }
            self.sync_file_log("ACCOUNT GONE: server meldt dat het account niet meer bestaat of geblokkeerd is");
            self.remove_capability_account(self.capability_auth());
            let mut state = self.state();
            state.token = None;
            state.username = None;
            state.display_name = String::new();
            state.user_id = None;
        }
        self.raise(ApiEvent::AccountGone);
        self.raise(ApiEvent::LoginStatusChanged(false));
    }

    fn is_current(&self, token: Option<&str>) -> bool {
        token.is_some() && token == self.state().token.as_deref()
    }

    /// Watches every 401 (the C#'s `AccountGoneHandler`). There are dozens of calls that each have their own error
    /// handling; watching in one place catches them all, also the calls that treat a 401 as plain "failed".
    fn watch_unauthorized(&self, reply: &Reply, sent_token: Option<&str>) {
        if reply.status == 401 && self.is_current(sent_token) {
            let gone = reply.text().contains("\"account_gone\"");
            if self.is_current(sent_token) {
                if gone {
                    self.handle_account_gone();
                } else {
                    self.handle_token_expired();
                }
            }
        }
    }

    /// A request with the client's own headers: `X-Client-Source: app` and the login's bearer token.
    pub(crate) fn send_as(
        &self, token: Option<&str>, method: &str, url: &str, extra: &[(&str, &str)], body: Body, timeout: Option<Duration>,
    ) -> Result<Reply, String> {
        let bearer = token.map(|t| format!("Bearer {t}"));
        let mut headers: Vec<(&str, &str)> = vec![("X-Client-Source", "app")];
        if let Some(bearer) = &bearer {
            headers.push(("Authorization", bearer));
        }
        headers.extend_from_slice(extra);
        let reply = read_reply(call(&self.agent, method, url, &headers, &body, timeout)?)?;
        self.watch_unauthorized(&reply, token);
        Ok(reply)
    }

    pub(crate) fn send(&self, method: &str, url: &str, body: Body) -> Result<Reply, String> {
        let token = self.auth_token();
        self.send_as(token.as_deref(), method, url, &[], body, None)
    }

    pub(crate) fn get(&self, url: &str) -> Result<Reply, String> {
        self.send("GET", url, Body::None)
    }

    pub(crate) fn post_json(&self, url: &str, json: &str) -> Result<Reply, String> {
        self.send("POST", url, Body::Json(json))
    }

    /// `HttpCompletionOption.ResponseHeadersRead`: the status, and for a good answer its body still to be read. A
    /// refusal is read to its end here (the 401 watcher needs its text).
    pub(crate) fn get_stream(&self, url: &str) -> Result<(u16, Option<u64>, Option<Box<dyn std::io::Read + Send + Sync>>), String> {
        let token = self.auth_token();
        let bearer = token.as_ref().map(|t| format!("Bearer {t}"));
        let mut headers: Vec<(&str, &str)> = vec![("X-Client-Source", "app")];
        if let Some(bearer) = &bearer {
            headers.push(("Authorization", bearer));
        }
        let response = call(&self.stream_agent, "GET", url, &headers, &Body::None, None)?;
        let status = response.status();
        if (200..=299).contains(&status) {
            let length = response.header("Content-Length").and_then(|v| v.trim().parse().ok());
            return Ok((status, length, Some(response.into_reader())));
        }
        let reply = read_reply(response)?;
        self.watch_unauthorized(&reply, token.as_deref());
        Ok((status, None, None))
    }

    /// The pattern of most reads: a GET whose JSON is handed on as it is; `None` on any failure.
    pub(crate) fn get_json_or_none(&self, url: &str) -> Option<Value> {
        let reply = self.get(url).ok()?;
        if !reply.ok() {
            return None;
        }
        reply.json().ok()
    }

    /// The same for a POST with a JSON body.
    pub(crate) fn post_json_or_none(&self, url: &str, json: &str) -> Option<Value> {
        let reply = self.post_json(url, json).ok()?;
        if !reply.ok() {
            return None;
        }
        reply.json().ok()
    }

    /// Safely deserialize a JSON response. Gives nothing with a clear error when the server returns HTML/plaintext
    /// instead of JSON. (`Ok(None)` is a JSON null: no object and no error either.)
    pub(crate) fn safe_deserialize<T: for<'de> Deserialize<'de>>(&self, response_body: &str) -> Result<Option<T>, String> {
        if response_body.trim().is_empty() {
            return Err(self.text("ui.api.empty_response", &[]));
        }
        if response_body.trim_start().starts_with('<') {
            return Err(self.text("ui.api.html_response", &[]));
        }
        serde_json::from_str::<Option<T>>(response_body).map_err(|_| {
            // Truncate response for logging
            let units: Vec<u16> = response_body.encode_utf16().collect();
            let preview =
                if units.len() > 80 { format!("{}...", String::from_utf16_lossy(&units[..80])) } else { response_body.to_string() };
            self.text("ui.api.invalid_json", &[&preview])
        })
    }

    /// `SafeDeserialize<ErrorResponse>(body)?.Error`, with the parse error beside it.
    pub(crate) fn error_of(&self, body: &str) -> (Option<String>, Option<String>) {
        match self.safe_deserialize::<ErrorResponse>(body) {
            Ok(error) => (error.and_then(|e| e.error), None),
            Err(parse_error) => (None, Some(parse_error)),
        }
    }

    // ── Authentication ──

    /// Test connection to server.
    pub fn test_connection(&self) -> bool {
        match self.get(&format!("{}/health", self.base_url())) {
            Ok(reply) => reply.ok() && reply.text().contains("\"status\":\"ok\""),
            Err(message) => {
                self.raise(ApiEvent::Error(format!("Connection failed: {message}")));
                false
            }
        }
    }

    /// Register a new user account.
    pub fn register(&self, username: &str, email: &str, password: &str) -> RegisterResult {
        let json = Obj::new().put("username", username).put("email", email).put("password", password).finish();
        let reply = match self.post_json(&format!("{}/api/register", self.base_url()), &json) {
            Ok(reply) => reply,
            Err(message) => return RegisterResult { success: false, error: Some(message), ..Default::default() },
        };
        let response_json = reply.text();
        if reply.ok() {
            let (result, parse_err) = match self.safe_deserialize::<RegisterResponse>(&response_json) {
                Ok(result) => (result, None),
                Err(e) => (None, Some(e)),
            };
            RegisterResult {
                success: result.is_some(),
                user_id: result.as_ref().map_or(0, |r| r.user_id),
                message: Some(
                    result.and_then(|r| r.message).or(parse_err).unwrap_or_else(|| self.text("ui.api.registered", &[])),
                ),
                error: None,
            }
        } else {
            let (error, parse_err) = self.error_of(&response_json);
            RegisterResult {
                success: false,
                error: Some(error.or(parse_err).unwrap_or_else(|| self.text("ui.account.register_failed", &[]))),
                ..Default::default()
            }
        }
    }

    /// Login with username and password.
    pub fn login(&self, username: &str, password: &str, cancel: Cancel) -> LoginResult {
        let failed = |error: String| LoginResult { success: false, error: Some(error), ..Default::default() };
        let json = Obj::new().put("username", username).put("password", password).finish();
        let login_base_url = self.base_url();
        if host::is_cancelled(cancel) {
            return failed(CANCELLED_MESSAGE.to_string());
        }
        let reply = match self.post_json(&format!("{login_base_url}/api/login"), &json) {
            Ok(reply) => reply,
            Err(message) => return failed(message),
        };
        if host::is_cancelled(cancel) {
            return failed(CANCELLED_MESSAGE.to_string());
        }
        let response_json = reply.text();
        if reply.ok() {
            if let Ok(Some(result)) = self.safe_deserialize::<LoginResponse>(&response_json) {
                if let Some(token) = result.token.filter(|t| !t.is_empty()) {
                    // (The C# cancels its pending requests here; a blocking request cannot be called back.)
                    let name = result.username.unwrap_or_else(|| username.to_string());
                    {
                        let mut state = self.state();
                        state.token = Some(token.clone());
                        state.username = Some(name.clone());
                        state.user_id = result.user_id;
                        state.display_name = result.display_name.unwrap_or_default();
                        // The token goes with every request from here on
                        Self::set_capability_auth(&mut state, Some(&token), result.user_id, &login_base_url);
                    }
                    self.raise(ApiEvent::LoginStatusChanged(true));
                    return LoginResult { success: true, username: Some(name), token: Some(token), error: None };
                }
            }
        }
        let (error, parse_err) = self.error_of(&response_json);
        failed(error.or(parse_err).unwrap_or_else(|| self.text("ui.account.login_failed", &[])))
    }

    /// Logout and clear credentials.
    pub fn logout(&self) {
        {
            let mut state = self.state();
            let base_url = state.base_url.clone();
            Self::set_capability_auth(&mut state, None, None, &base_url);
            state.token = None;
            state.username = None;
            state.display_name = String::new();
            state.user_id = None;
        }
        self.raise(ApiEvent::LoginStatusChanged(false));
    }

    /// Deletes the account on the server, with all its data. Wipes nothing locally: the app does that only once
    /// this has succeeded.
    pub fn delete_account(&self, password: &str) -> AccountDeleteResult {
        let account = self.capability_auth();
        let failed = |error: String| AccountDeleteResult { success: false, error: Some(error), ..Default::default() };
        let json = Obj::new().put("password", password).finish();
        let reply = match self.send("DELETE", &format!("{}/api/profile", self.base_url()), Body::Json(&json)) {
            Ok(reply) => reply,
            Err(message) => return failed(message),
        };
        let body = reply.text();
        if reply.ok() {
            // 202 + completed=false: the account is blocked, the server finishes the wiping later. For the app the
            // account is gone in both cases.
            let mut completed = true;
            if let Ok(doc) = serde_json::from_str::<Value>(&body) {
                match host::try_prop(&doc, "completed") {
                    Ok(Some(Value::Bool(false))) => completed = false,
                    Ok(_) => {}
                    // JSON that is no object: the C# reads a member of it, which throws past its JsonException catch
                    Err(Thrown) => return failed(SHAPE_MESSAGE.to_string()),
                }
            }
            self.sync_file_log(&format!("DELETE ACCOUNT: HTTP {} completed={}", reply.status, if completed { "True" } else { "False" }));
            self.remove_capability_account(account);
            return AccountDeleteResult { success: true, completed, ..Default::default() };
        }
        let (error, parse_err) = self.error_of(&body);
        self.sync_file_log(&format!("DELETE ACCOUNT FAILED: HTTP {}", reply.status));
        AccountDeleteResult {
            success: false,
            completed: false,
            wrong_password: reply.status == 403,
            error: Some(error.or(parse_err).unwrap_or_else(|| format!("HTTP {}", reply.status))),
        }
    }

    /// Puts a copy of all the player's own data in a folder: pitcrew-gegevens.json plus a CSV per session with
    /// telemetry. Everything is streamed straight to disk; a telemetry export can be hundreds of megabytes.
    pub fn export_my_data(
        &self, target_folder: &Path, progress: Option<&dyn Fn(i32, i32)>, cancel: Cancel,
    ) -> Result<DataExportResult, Cancelled> {
        const CSV_PREFIX: &str = "/api/profile/export/sessions/";
        enum Stop {
            Cancelled,
            Failed(String),
            Result(DataExportResult),
        }
        impl From<Cancelled> for Stop {
            fn from(_: Cancelled) -> Self {
                Stop::Cancelled
            }
        }
        impl From<std::io::Error> for Stop {
            fn from(e: std::io::Error) -> Self {
                Stop::Failed(e.to_string())
            }
        }
        impl From<Thrown> for Stop {
            fn from(_: Thrown) -> Self {
                Stop::Failed(SHAPE_MESSAGE.to_string())
            }
        }
        let base_url = self.base_url();
        let download = |url: &str, path: &Path| -> Result<Option<u16>, Stop> {
            check(cancel)?;
            let (status, _, body) = self.get_stream(url).map_err(Stop::Failed)?;
            let Some(mut body) = body else { return Ok(Some(status)) };
            let mut file = std::fs::File::create(path)?;
            let mut buffer = vec![0u8; 81920];
            loop {
                check(cancel)?;
                let read = body.read(&mut buffer)?;
                if read == 0 {
                    break;
                }
                std::io::Write::write_all(&mut file, &buffer[..read])?;
            }
            Ok(None)
        };
        let run = || -> Result<DataExportResult, Stop> {
            std::fs::create_dir_all(target_folder)?;
            let json_path = target_folder.join("pitcrew-gegevens.json");
            if let Some(status) = download(&format!("{base_url}/api/profile/export"), &json_path)? {
                return Err(Stop::Result(DataExportResult { error: Some(format!("HTTP {status}")), ..Default::default() }));
            }

            let mut downloads: Vec<(i32, String)> = Vec::new();
            let doc: Value = serde_json::from_slice(&std::fs::read(&json_path)?).map_err(|e| Stop::Failed(e.to_string()))?;
            if let Some(driving) = host::try_prop(&doc, "rijden")? {
                if let Some(Value::Array(sessions)) = host::try_prop(driving, "sessies")? {
                    for s in sessions {
                        let Some(id) = host::try_prop(s, "id")? else { continue };
                        if !id.is_number() {
                            return Err(Thrown.into());
                        }
                        let Some(session_id) = host::try_int32(id) else { continue };
                        let Some(tel) = host::try_prop(s, "telemetrie")? else { continue };
                        let Some(Value::String(path)) = host::try_prop(tel, "csv")? else { continue };
                        // Only follow our own export paths: the token goes along with the request.
                        if path.starts_with(CSV_PREFIX) {
                            downloads.push((session_id, path.clone()));
                        }
                    }
                }
            }

            let total = downloads.len() as i32;
            for (i, (session_id, path)) in downloads.iter().enumerate() {
                if let Some(progress) = progress {
                    progress(i as i32, total);
                }
                let file = target_folder.join(format!("sessie-{session_id}-telemetrie.csv"));
                if let Some(status) = download(&format!("{base_url}{path}"), &file)? {
                    return Err(Stop::Result(DataExportResult {
                        error: Some(self.text("ui.api.export_session_http", &[&session_id.to_string(), &status.to_string()])),
                        sessions: i as i32,
                        ..Default::default()
                    }));
                }
            }
            if let Some(progress) = progress {
                progress(total, total);
            }
            self.sync_file_log(&format!("EXPORT OK: {total} telemetriebestanden"));
            Ok(DataExportResult { success: true, sessions: total, error: None })
        };
        match run() {
            Ok(result) | Err(Stop::Result(result)) => Ok(result),
            Err(Stop::Cancelled) => Err(Cancelled),
            Err(Stop::Failed(message)) => {
                self.sync_file_log(&format!("EXPORT FAILED: {message}"));
                Ok(DataExportResult { error: Some(message), ..Default::default() })
            }
        }
    }

    // ── Generic authenticated calls ──
    // Used by feature modules (betting, championship) so they do not each need their own HTTP client or their own
    // copy of the auth/401 handling.

    /// Authenticated GET. Returns `None` on any failure; never panics.
    pub fn get_json(&self, path: &str) -> Option<Value> {
        match self.get(&format!("{}{path}", self.base_url())) {
            Ok(reply) if !reply.ok() => {
                self.sync_file_log(&format!("GET {path} FAILED: HTTP {}", reply.status));
                None
            }
            Ok(reply) => match reply.json() {
                Ok(json) => Some(json),
                Err(Thrown) => {
                    self.sync_file_log(&format!("GET {path} EXCEPTION: no JSON"));
                    None
                }
            },
            Err(message) => {
                self.sync_file_log(&format!("GET {path} EXCEPTION: {message}"));
                None
            }
        }
    }

    /// Authenticated GET where status 0 means no HTTP answer; callers can distinguish a missing protocol from a
    /// temporary failure.
    pub fn get_json_with_status(&self, path: &str) -> (i32, Option<Value>) {
        match self.get(&format!("{}{path}", self.base_url())) {
            Ok(reply) => {
                let body = reply.json().ok();
                if !reply.ok() {
                    self.sync_file_log(&format!("GET {path} FAILED: HTTP {}", reply.status));
                }
                (reply.status as i32, body)
            }
            Err(message) => {
                self.sync_file_log(&format!("GET {path} EXCEPTION: {message}"));
                (0, None)
            }
        }
    }

    /// For calls where the answer decides what happens to money: status 0 is no answer at all, which is not a
    /// refusal. The payload is written as it serializes (the C# writes the caller's object with the web defaults).
    pub fn post_json_with_status<T: Serialize + ?Sized>(&self, path: &str, payload: &T) -> (i32, Option<Value>) {
        let sent = wire::to_json(payload).map_err(|e| e.to_string()).and_then(|json| self.post_json(&format!("{}{path}", self.base_url()), &json));
        match sent {
            Ok(reply) => {
                let body = reply.json().ok();
                if !reply.ok() {
                    self.sync_file_log(&format!("POST {path} FAILED: HTTP {}", reply.status));
                }
                (reply.status as i32, body)
            }
            Err(message) => {
                self.sync_file_log(&format!("POST {path} EXCEPTION: {message}"));
                (0, None)
            }
        }
    }

    /// Authenticated POST. Returns success plus the parsed body, so the caller can show the server's own error
    /// message. Never panics.
    pub fn post_json_payload<T: Serialize + ?Sized>(&self, path: &str, payload: &T) -> (bool, Option<Value>) {
        let sent = wire::to_json(payload).map_err(|e| e.to_string()).and_then(|json| self.post_json(&format!("{}{path}", self.base_url()), &json));
        match sent {
            Ok(reply) => {
                let body = reply.json().ok();
                if !reply.ok() {
                    self.sync_file_log(&format!("POST {path} FAILED: HTTP {}", reply.status));
                    return (false, body);
                }
                (true, body)
            }
            Err(message) => {
                self.sync_file_log(&format!("POST {path} EXCEPTION: {message}"));
                (false, None)
            }
        }
    }

    /// Choose a new (public) account name. On success the client carries the new name and the new token the server
    /// sends (the token holds the name); save the credentials afterwards. Code: username_email, username_taken,
    /// username_invalid, or `None` when the server could not be reached.
    pub fn change_username(&self, new_name: &str) -> (bool, Option<String>, Option<String>) {
        let account = self.capability_auth();
        let json = Obj::new().put("username", new_name).finish();
        let reply = match self.post_json(&format!("{}/api/profile/username", self.base_url()), &json) {
            Ok(reply) => reply,
            Err(message) => {
                self.debug(&format!("[API] ChangeUsername error: {message}"));
                return (false, None, None);
            }
        };
        let Ok(body) = reply.json() else {
            self.debug("[API] ChangeUsername error: no JSON");
            return (false, None, None);
        };
        if !reply.ok() {
            return (false, host::str_member(&body, "code"), host::str_member(&body, "error"));
        }
        let token = host::str_member(&body, "token").filter(|t| !t.is_empty());
        let name = host::str_member(&body, "username").filter(|n| !n.is_empty());
        let (Some(token), Some(name)) = (token, name) else { return (false, None, None) };
        let mut state = self.state();
        state.token = Some(token.clone());
        state.username = Some(name);
        if let Some(account) = account {
            if state.capability_auth.as_ref().is_some_and(|current| Arc::ptr_eq(current, &account)) {
                state.capability_auth = Some(Arc::new(SetupCapabilityAuth { token, ..(*account).clone() }));
            }
        }
        (true, None, None)
    }

    /// Choose the display name (what other players see and Fred and Ed say; anything, also someone else's name).
    /// Empty clears it. Code: display_name_email, display_name_invalid, or `None` when the server could not be
    /// reached.
    pub fn set_display_name(&self, name: &str) -> (bool, Option<String>, Option<String>) {
        let json = Obj::new().put("display_name", name).finish();
        let reply = match self.post_json(&format!("{}/api/profile/display_name", self.base_url()), &json) {
            Ok(reply) => reply,
            Err(message) => {
                self.debug(&format!("[API] SetDisplayName error: {message}"));
                return (false, None, None);
            }
        };
        let Ok(body) = reply.json() else {
            self.debug("[API] SetDisplayName error: no JSON");
            return (false, None, None);
        };
        if !reply.ok() {
            return (false, host::str_member(&body, "code"), host::str_member(&body, "error"));
        }
        self.state().display_name = host::str_member(&body, "display_name").unwrap_or_default();
        (true, None, None)
    }

    /// How many of the player's recovery codes are left (routes/recovery_code_routes.py); `None` when unknown.
    pub fn get_recovery_codes_left(&self) -> Option<i32> {
        let reply = self.get(&format!("{}/api/account/recovery-codes", self.base_url())).ok()?;
        if !reply.ok() {
            return None;
        }
        let body = reply.json().ok()?;
        let n = host::try_prop(&body, "remaining").ok()??;
        // TryGetInt32 throws on anything that is no number; either way: unknown
        host::try_int32(n)
    }

    /// A new set of recovery codes, after the current password: the codes (shown once, the server keeps only their
    /// hash), or the server's code for why not ("recovery_password_wrong"; no codes and no reason: no answer).
    pub fn make_recovery_codes(&self, password: &str) -> (Option<Vec<String>>, Option<String>) {
        let json = Obj::new().put("password", password).finish();
        let read = || -> Read<(Option<Vec<String>>, Option<String>)> {
            let reply = self.post_json(&format!("{}/api/account/recovery-codes", self.base_url()), &json).map_err(|_| Thrown)?;
            let body = reply.json()?;
            if !reply.ok() {
                let code = match body.as_object().and_then(|o| o.get("code")) {
                    Some(code) => host::string(code)?,
                    None => None,
                };
                return Ok((None, code));
            }
            let mut codes = Vec::new();
            for v in host::array(host::prop(&body, "codes")?)? {
                codes.push(host::string(v)?.unwrap_or_default());
            }
            Ok((Some(codes), None))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] recovery codes error");
            (None, None)
        })
    }

    /// The display name from the profile (after a start with saved credentials, where no login answered it).
    pub fn refresh_display_name(&self) -> Option<String> {
        let profile = self.get_profile()?;
        if !profile.is_object() {
            return None;
        }
        let name = host::str_member(&profile, "display_name").unwrap_or_default();
        self.state().display_name = name.clone();
        Some(name)
    }

    /// A one-time address (10 minutes) to open in a browser: Steam's own sign-in links Steam to this account.
    pub fn get_steam_link_url(&self, lang: &str) -> Option<String> {
        let json = Obj::new().put("lang", lang).finish();
        let reply = self.post_json(&format!("{}/api/steam/link-ticket", self.base_url()), &json).ok()?;
        if !reply.ok() {
            return None;
        }
        let body = reply.json().ok()?;
        host::string(host::try_prop(&body, "url").ok()??).ok()?
    }

    /// The Steam name this account is linked to ("" when linked without a public name), or `None` when not linked.
    pub fn get_steam_name(&self) -> Option<String> {
        let body = self.get_json_or_none(&format!("{}/api/steam/link", self.base_url()))?;
        let linked = host::try_prop(&body, "linked").ok()??;
        if !host::boolean(linked).ok()? {
            return None;
        }
        Some(host::str_member(&body, "steam_name").unwrap_or_default())
    }

    pub fn unlink_steam(&self) -> bool {
        self.send("DELETE", &format!("{}/api/steam/link", self.base_url()), Body::None).is_ok_and(|r| r.ok())
    }

    // ── Credentials persistence ──

    /// Save credentials to file (token-based, no password stored).
    pub fn save_credentials(&self, filepath: &Path) -> std::io::Result<()> {
        let creds = {
            let state = self.state();
            SavedCredentials {
                base_url: Some(state.base_url.clone()),
                username: state.username.clone(),
                // DPAPI (another Windows account, a copy of the file or a synced AppData folder can't use it), like
                // the AI keys.
                token: match state.token.as_deref() {
                    Some(token) if !token.is_empty() => Some(ApiKeyProtector::protect(token).map_err(std::io::Error::other)?),
                    other => other.map(str::to_string),
                },
                user_id: state.user_id,
            }
        };
        let json = wire::to_json(&creds).map_err(std::io::Error::other)?;
        std::fs::write(filepath, json)
    }

    /// Load credentials from file.
    pub fn load_credentials(&self, filepath: &Path) -> bool {
        if !filepath.exists() {
            return false;
        }
        let Ok(json) = std::fs::read_to_string(filepath) else { return false };
        let Ok(Some(creds)) = serde_json::from_str::<Option<SavedCredentials>>(json.trim_start_matches('\u{feff}')) else {
            return false;
        };
        // A file from before the encryption holds the token in plain text: unprotect hands that back as it is.
        let token = ApiKeyProtector::unprotect(creds.token.as_deref().unwrap_or(""));
        if token.is_empty() {
            return false;
        }
        {
            let mut state = self.state();
            // The token only goes to an https server, or plain http on this PC (a test server).
            if let Some(saved_url) = creds.base_url.as_deref() {
                if Address::parse(saved_url).is_some_and(|saved| saved.scheme == "https" || saved.is_loopback()) {
                    state.base_url = saved_url.to_string();
                }
            }
            state.token = Some(token.clone());
            state.username = creds.username.clone();
            state.user_id = creds.user_id;
            let base_url = state.base_url.clone();
            Self::set_capability_auth(&mut state, Some(&token), creds.user_id, &base_url);
        }
        if Some(&token) == creds.token.as_ref() {
            let _ = self.save_credentials(filepath); // the plain one encrypted now
        }
        self.raise(ApiEvent::LoginStatusChanged(true));
        true
    }

    /// `Uri.EscapeDataString(LocalizationService.Instance.CurrentLanguage)`.
    pub(crate) fn language_query(&self) -> String {
        escape_data_string(&self.host.language())
    }
}

impl Drop for PitCrewApiClient {
    fn drop(&mut self) {
        self.host.stop_setup_capabilities();
    }
}
