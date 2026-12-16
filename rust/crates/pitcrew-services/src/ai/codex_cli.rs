//! Port of `Ai/CodexCli.cs`.
//!
//! Starting the program goes through [`ProcessRunner`], so a test never starts one: [`SystemProcessRunner`] is the
//! C#'s `RunProcessAsync`, and the tests hand in a fake.
//!
//! What differs from the C#:
//! * The C# looks for `codex.exe`, `codex.cmd` and `node.exe` on every system, so its Linux build never finds
//!   Codex. Here those are the Windows names; elsewhere it is `codex` and `node`.
//! * PitCrew's tool server is looked for as the C# does (`PitCrew.Mcp.exe`, else `PitCrew.Mcp.dll` run with
//!   `dotnet`); the C# prefers the `dotnet.exe` of its own runtime, which a Rust program does not have.
//! * `Process.Kill(entireProcessTree: true)`: on Windows through `taskkill /T`; elsewhere only the program itself is
//!   stopped, not what it started.

use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

use super::json::Node;
use super::text::fixed_f64;
use super::tool::AiToolCall;
use crate::api::host::{is_cancelled, Cancel};
use crate::storage::dotnet::new_guid_n;

/// What an MCP client needs to start PitCrew's tool server (PitCrew.Mcp) for one conversation.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct McpLaunch {
    pub db_path: String,
    pub session_id: i32,
    pub persona: String,
    pub lang: String,
}

/// How to start Codex: a native codex.exe, or node with the npm package's script (no shell in between).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Found {
    pub file: String,
    pub prefix: Vec<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct State {
    pub installed: bool,
    pub logged_in: bool,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Request {
    pub instructions: String,
    pub prompt: String,
    pub model: Option<String>,
    pub tools: Option<McpLaunch>,
    pub time_limit: Duration,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Outcome {
    pub ok: bool,
    pub answer: String,
    pub error: String,
    pub exit_code: i32,
    pub calls: Vec<AiToolCall>,
    pub seconds: f64,
}

/// How PitCrew's tool server starts: the command and its arguments.
pub type McpServer = (String, Vec<String>);

/// What a run of a program gave. `exit`: `None` when it ran out of time (then it was stopped, with all it started).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProcessResult {
    pub exit: Option<i32>,
    pub stdout: String,
    pub stderr: String,
}

/// Why a program gave nothing: the caller cancelled, or it could not be started (the C#'s Win32Exception or
/// InvalidOperationException, with its message).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ProcessError {
    Cancelled,
    Failed(String),
}

/// Starts a program without a shell and without a window, gives it `stdin`, and waits for it for at most
/// `time_limit`.
pub trait ProcessRunner: Send + Sync {
    fn run(&self, file: &str, args: &[String], stdin: &str, work_dir: Option<&str>, time_limit: Duration, cancel: Cancel)
        -> Result<ProcessResult, ProcessError>;
}

/// The real thing (`RunProcessAsync`).
pub struct SystemProcessRunner;

impl ProcessRunner for SystemProcessRunner {
    fn run(
        &self, file: &str, args: &[String], stdin: &str, work_dir: Option<&str>, time_limit: Duration, cancel: Cancel,
    ) -> Result<ProcessResult, ProcessError> {
        let mut command = Command::new(file);
        command.args(args).stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::piped());
        if let Some(dir) = work_dir {
            command.current_dir(dir);
        }
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            command.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
        }
        if is_cancelled(cancel) {
            return Err(ProcessError::Cancelled);
        }
        let mut child = command.spawn().map_err(|e| ProcessError::Failed(format!("could not start {file}: {e}")))?;
        let read = |pipe: Option<Box<dyn Read + Send>>| {
            std::thread::spawn(move || {
                let mut bytes = Vec::new();
                if let Some(mut pipe) = pipe {
                    // Bound retained output even if a CLI is stuck in a loop. Still drain the
                    // rest so the child can exit and the watchdog can stop it at the deadline.
                    let _ = pipe.by_ref().take(16 * 1024 * 1024).read_to_end(&mut bytes);
                    let _ = std::io::copy(&mut pipe, &mut std::io::sink());
                }
                String::from_utf8_lossy(&bytes).into_owned()
            })
        };
        let stdout = read(child.stdout.take().map(|p| Box::new(p) as Box<dyn Read + Send>));
        let stderr = read(child.stderr.take().map(|p| Box::new(p) as Box<dyn Read + Send>));
        if let Some(mut pipe) = child.stdin.take() {
            if !stdin.is_empty() {
                // A long prompt can fill the pipe before a stuck CLI reads it. Keep the deadline
                // and cancellation checks running even then. The pipe closes when the child exits.
                let input = stdin.to_owned();
                std::thread::spawn(move || {
                    let _ = pipe.write_all(input.as_bytes());
                });
            }
        }

        let deadline = Instant::now() + time_limit;
        let exit = loop {
            match child.try_wait() {
                Ok(Some(status)) => break Some(status.code().unwrap_or(-1)),
                Ok(None) => {}
                Err(e) => return Err(ProcessError::Failed(e.to_string())),
            }
            let cancelled = is_cancelled(cancel);
            if cancelled || Instant::now() >= deadline {
                kill_tree(&mut child);
                let _ = child.wait();
                if cancelled {
                    return Err(ProcessError::Cancelled);
                }
                break None;
            }
            std::thread::sleep(Duration::from_millis(20));
        };
        Ok(ProcessResult { exit, stdout: stdout.join().unwrap_or_default(), stderr: stderr.join().unwrap_or_default() })
    }
}

#[cfg(windows)]
fn kill_tree(child: &mut std::process::Child) {
    use std::os::windows::process::CommandExt;
    let _ = Command::new("taskkill")
        .args(["/PID", &child.id().to_string(), "/T", "/F"])
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .creation_flags(0x0800_0000)
        .status();
    let _ = child.kill();
}

#[cfg(not(windows))]
fn kill_tree(child: &mut std::process::Child) {
    let _ = child.kill();
}

const CODEX_EXE: &str = if cfg!(windows) { "codex.exe" } else { "codex" };
const CODEX_SHIM: &str = if cfg!(windows) { "codex.cmd" } else { "codex" };
const NODE_EXE: &str = if cfg!(windows) { "node.exe" } else { "node" };

fn is_file(path: &Path) -> bool {
    path.is_file()
}

fn text_of(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

fn search_dirs() -> Vec<PathBuf> {
    let mut dirs: Vec<PathBuf> = std::env::var("PATH")
        .unwrap_or_default()
        .split(if cfg!(windows) { ';' } else { ':' })
        .map(str::trim)
        .filter(|d| !d.is_empty())
        .map(|d| PathBuf::from(d.trim_matches('"')))
        .collect();
    // npm's global folder, also when it isn't on the PATH of a process started from the Start menu
    // (`Environment.SpecialFolder.ApplicationData`)
    let app_data = if cfg!(windows) {
        std::env::var("APPDATA").unwrap_or_default()
    } else {
        std::env::var("XDG_CONFIG_HOME")
            .ok()
            .filter(|d| !d.is_empty())
            .unwrap_or_else(|| std::env::var("HOME").map(|h| format!("{h}/.config")).unwrap_or_default())
    };
    dirs.push(Path::new(&app_data).join("npm"));
    dirs
}

fn find_on_path(file: &str) -> Option<String> {
    search_dirs().into_iter().map(|d| d.join(file)).find(|p| is_file(p)).map(|p| text_of(&p))
}

/// The Codex CLI (OpenAI's coding agent) as an AI provider, so a ChatGPT subscription can pay for the coaches instead
/// of API tokens (Docs/PLAN-AI-COACHING.md part 7). The user installs Codex and logs in themselves (codex login);
/// PitCrew never reads, stores or passes on that login, it only asks whether there is one (codex login status).
///
/// Each conversation is one locked-down run: `codex exec` from an empty temporary folder, the user's own Codex
/// settings left out (--ignore-user-config), Codex's own tools off (shell, web search, images), a read-only sandbox
/// that never asks for approval, nothing kept afterwards (--ephemeral), the coach's prompt in place of Codex's coding
/// instructions (model_instructions_file), the question on stdin, and PitCrew's read-only coach tools as the only
/// tools (PitCrew.Mcp, started by Codex). The flags follow OpenAI's documentation of October 2026.
static NATIVE_MCP: std::sync::OnceLock<std::path::PathBuf> = std::sync::OnceLock::new();
pub struct CodexCli;

impl CodexCli {
    /// Codex on this PC, or `None`. `override_path`: a codex.exe or codex.js to use instead (tests).
    pub fn find(override_path: Option<&str>) -> Option<Found> {
        if let Some(path) = override_path.filter(|p| !p.trim().is_empty()) {
            if !is_file(Path::new(path)) {
                return None;
            }
            return if path.to_lowercase().ends_with(".js") {
                find_on_path(NODE_EXE).map(|node| Found { file: node, prefix: vec![path.to_string()] })
            } else {
                Some(Found { file: path.to_string(), prefix: Vec::new() })
            };
        }
        let dirs = search_dirs();
        for dir in &dirs {
            if is_file(&dir.join(CODEX_EXE)) {
                return Some(Found { file: text_of(&dir.join(CODEX_EXE)), prefix: Vec::new() });
            }
        }
        // An npm install puts a codex.cmd shim on the PATH; run its script with node directly, so arguments with
        // spaces and quotes reach Codex as they are (cmd.exe would reparse them)
        for dir in &dirs {
            if !is_file(&dir.join(CODEX_SHIM)) {
                continue;
            }
            let script = dir.join("node_modules").join("@openai").join("codex").join("bin").join("codex.js");
            let node = if is_file(&dir.join(NODE_EXE)) { Some(text_of(&dir.join(NODE_EXE))) } else { find_on_path(NODE_EXE) };
            if let (true, Some(node)) = (is_file(&script), node) {
                return Some(Found { file: node, prefix: vec![text_of(&script)] });
            }
        }
        None
    }

    /// Installed, and logged in (`codex login status` exits with 0 then). Never reads the login itself. `Err`: the
    /// caller cancelled.
    pub fn status(runner: &dyn ProcessRunner, override_path: Option<&str>, cancel: Cancel) -> Result<State, ProcessError> {
        let Some(codex) = Self::find(override_path) else {
            return Ok(State { installed: false, logged_in: false });
        };
        let args: Vec<String> = codex.prefix.iter().cloned().chain(["login".to_string(), "status".to_string()]).collect();
        match runner.run(&codex.file, &args, "", None, Duration::from_secs(15), cancel) {
            Ok(result) => Ok(State { installed: true, logged_in: result.exit == Some(0) }),
            Err(ProcessError::Cancelled) if is_cancelled(cancel) => Err(ProcessError::Cancelled),
            Err(_) => Ok(State { installed: true, logged_in: false }),
        }
    }

    /// The desktop executable also serves its read-only coach tools over stdio.
    pub fn use_native_mcp() {
        if let Ok(path) = std::env::current_exe() { let _ = NATIVE_MCP.set(path); }
    }

    /// The native desktop host, or the standalone helper when embedded in another application.
    pub fn mcp_server(override_exe: Option<&str>) -> Option<McpServer> {
        if let Some(exe) = override_exe.filter(|p| !p.trim().is_empty()) {
            return is_file(Path::new(exe)).then(|| (exe.to_string(), Vec::new()));
        }
        if let Some(path) = NATIVE_MCP.get() {
            return Some((text_of(path), vec!["--coach-mcp".to_owned()]));
        }
        let base = std::env::current_exe().ok().and_then(|p| p.parent().map(Path::to_path_buf)).unwrap_or_default();
        let exe = base.join("PitCrew.Mcp.exe");
        if is_file(&exe) {
            return Some((text_of(&exe), Vec::new()));
        }
        // The installer takes the app's dlls and json files: the server's dll and runtime config are among them
        let dll = base.join("PitCrew.Mcp.dll");
        is_file(&dll).then(|| ("dotnet".to_string(), vec![text_of(&dll)]))
    }

    /// The arguments of one run (without the Codex program itself). Public for the tests.
    pub fn exec_arguments(
        request: &Request, work_dir: &str, answer_file: &str, instructions_file: &str, log_file: &str, server: Option<&McpServer>,
    ) -> Vec<String> {
        let mut a: Vec<String> = [
            "exec", "--ephemeral", "--skip-git-repo-check", "--ignore-user-config", "--sandbox", "read-only", "-C", work_dir, "-o", answer_file,
            "-c", "approval_policy=\"never\"", "-c", "features.shell_tool=false", "-c", "web_search=\"disabled\"", "-c", "tools.view_image=false", "-c",
        ]
        .iter()
        .map(|s| s.to_string())
        .collect();
        a.push(format!("model_instructions_file={}", Self::toml(instructions_file)));
        if let Some(model) = request.model.as_deref().filter(|m| !m.is_empty()) {
            a.push("-m".to_string());
            a.push(model.to_string());
        }
        if let (Some((command, args)), Some(tools)) = (server, &request.tools) {
            let session = tools.session_id.to_string();
            let server_args: Vec<String> = args
                .iter()
                .map(String::as_str)
                .chain(["--db", tools.db_path.as_str(), "--session", session.as_str(), "--persona", tools.persona.as_str(), "--lang", tools.lang.as_str(), "--log", log_file])
                .map(Self::toml)
                .collect();
            a.extend(
                [
                    "-c".to_string(),
                    format!("mcp_servers.pitcrew.command={}", Self::toml(command)),
                    "-c".to_string(),
                    format!("mcp_servers.pitcrew.args=[{}]", server_args.join(",")),
                    "-c".to_string(),
                    "mcp_servers.pitcrew.required=true".to_string(),
                    "-c".to_string(),
                    "mcp_servers.pitcrew.startup_timeout_sec=30".to_string(),
                    "-c".to_string(),
                    "mcp_servers.pitcrew.tool_timeout_sec=30".to_string(),
                    // The tools only read: no approval to wait for in a run nobody can answer
                    "-c".to_string(),
                    "mcp_servers.pitcrew.default_tools_approval_mode=\"approve\"".to_string(),
                ],
            );
        }
        a.push("-".to_string()); // the question comes on stdin
        a
    }

    /// A TOML string for a -c value: a literal string ('...', no escapes: Windows paths as they are) when it can be.
    pub fn toml(value: &str) -> String {
        if !value.contains('\'') && !value.chars().any(char::is_control) {
            return format!("'{value}'");
        }
        let mut out = String::from("\"");
        for c in value.chars() {
            match c {
                '"' => out.push_str("\\\""),
                '\\' => out.push_str("\\\\"),
                '\n' => out.push_str("\\n"),
                '\r' => out.push_str("\\r"),
                '\t' => out.push_str("\\t"),
                c if c.is_control() => out.push_str(&format!("\\u{:04X}", c as u32)),
                c => out.push(c),
            }
        }
        out.push('"');
        out
    }

    /// One conversation: the run, its answer, and the tool calls the server logged. `Err`: the caller cancelled, or
    /// the program could not be started.
    pub fn run(runner: &dyn ProcessRunner, request: &Request, codex: &Found, server: Option<&McpServer>, cancel: Cancel) -> Result<Outcome, ProcessError> {
        if is_cancelled(cancel) {
            return Err(ProcessError::Cancelled);
        }
        let dir = std::env::temp_dir().join("pitcrew-codex").join(new_guid_n());
        let work = dir.join("work"); // the workspace Codex sees: empty
        let watch = Instant::now();
        let result = (|| {
            std::fs::create_dir_all(&work).map_err(|e| ProcessError::Failed(e.to_string()))?;
            let answer_file = dir.join("answer.txt");
            let instructions_file = dir.join("instructions.md");
            let log_file = dir.join("calls.jsonl");
            std::fs::write(&instructions_file, request.instructions.as_bytes()).map_err(|e| ProcessError::Failed(e.to_string()))?;
            let mut args = codex.prefix.clone();
            args.extend(Self::exec_arguments(request, &text_of(&work), &text_of(&answer_file), &text_of(&instructions_file), &text_of(&log_file), server));
            let run = runner.run(&codex.file, &args, &request.prompt, Some(&text_of(&work)), request.time_limit, cancel)?;
            let calls = read_calls(&log_file);
            let seconds = watch.elapsed().as_secs_f64();
            let Some(exit) = run.exit else {
                return Ok(Outcome {
                    ok: false,
                    answer: String::new(),
                    error: format!("no answer within {} s", fixed_f64(request.time_limit.as_secs_f64(), 0, 1)),
                    exit_code: -1,
                    calls,
                    seconds,
                });
            };
            let answer = match std::fs::read(&answer_file) {
                Ok(bytes) => {
                    let text = String::from_utf8_lossy(&bytes).into_owned();
                    text.strip_prefix('\u{FEFF}').map_or(text.clone(), str::to_string)
                }
                Err(_) => run.stdout.clone(),
            };
            let answer = answer.trim().to_string();
            let ok = exit == 0 && !answer.is_empty();
            let error = if ok { String::new() } else { last_lines(if run.stderr.is_empty() { &run.stdout } else { &run.stderr }, 3) };
            Ok(Outcome { ok, answer, error, exit_code: exit, calls, seconds })
        })();
        let _ = std::fs::remove_dir_all(&dir);
        result
    }
}

/// The server's call log: one JSON line per tool call.
pub(super) fn read_calls(log_file: &Path) -> Vec<AiToolCall> {
    let mut calls = Vec::new();
    let Ok(bytes) = std::fs::read(log_file) else { return calls };
    let text = String::from_utf8_lossy(&bytes);
    for line in text.strip_prefix('\u{FEFF}').unwrap_or(&text).lines() {
        let Ok(e) = Node::parse(line) else { continue };
        // GetProperty and the typed getters throw on what is missing or of another kind: the line is skipped then
        let string = |name: &str, default: &str| match e.get(name) {
            Some(Node::String(text)) => Some(text.clone()),
            Some(Node::Null) => Some(default.to_string()),
            _ => None,
        };
        let (Some(name), Some(arguments), Some(result), Some(ms), Some(failed)) = (
            string("name", ""),
            string("arguments", "{}"),
            string("result", ""),
            e.get("ms").and_then(Node::as_i64),
            e.get("failed").and_then(Node::as_bool),
        ) else {
            continue;
        };
        calls.push(AiToolCall { name, arguments, result, milliseconds: ms, failed });
    }
    calls
}

pub(super) fn last_lines(text: &str, count: usize) -> String {
    let normal = text.replace("\r\n", "\n");
    let lines: Vec<&str> = normal.split('\n').filter(|l| !l.is_empty()).collect();
    lines[lines.len().saturating_sub(count)..].join(" | ").trim().to_string()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    /// A Codex that is never started: notes what it would have been started with, and plays an answer.
    pub(crate) struct FakeRunner {
        pub seen: Mutex<Vec<(String, Vec<String>, String)>>,
        pub exit: Option<i32>,
        pub answer: Option<String>,
        pub stdout: String,
        pub stderr: String,
        pub log: Option<String>,
    }

    impl ProcessRunner for FakeRunner {
        fn run(&self, file: &str, args: &[String], stdin: &str, _dir: Option<&str>, _limit: Duration, _cancel: Cancel) -> Result<ProcessResult, ProcessError> {
            self.seen.lock().unwrap().push((file.to_string(), args.to_vec(), stdin.to_string()));
            let after = |flag: &str| args.iter().position(|a| a == flag).and_then(|i| args.get(i + 1)).cloned();
            if let (Some(answer), Some(path)) = (&self.answer, after("-o")) {
                std::fs::write(path, answer).unwrap();
            }
            if let Some(log) = &self.log {
                let dir = Path::new(&after("-C").unwrap()).parent().unwrap().to_path_buf();
                std::fs::write(dir.join("calls.jsonl"), log).unwrap();
            }
            Ok(ProcessResult { exit: self.exit, stdout: self.stdout.clone(), stderr: self.stderr.clone() })
        }
    }

    fn request(tools: bool) -> Request {
        Request {
            instructions: "You are Jack.".to_string(),
            prompt: "How was lap 7?".to_string(),
            model: Some("gpt-6-sol".to_string()),
            tools: tools.then(|| McpLaunch { db_path: r"C:\Users\it's me\telemetry.db".to_string(), session_id: 286, persona: "Jack".to_string(), lang: "nl".to_string() }),
            time_limit: Duration::from_secs(180),
        }
    }

    #[test]
    fn the_arguments_of_a_run() {
        let server = (r"C:\App\PitCrew.Mcp.exe".to_string(), Vec::new());
        let args = CodexCli::exec_arguments(&request(true), r"C:\t\work", r"C:\t\answer.txt", r"C:\t\instructions.md", r"C:\t\calls.jsonl", Some(&server));
        assert_eq!(
            args,
            [
                "exec", "--ephemeral", "--skip-git-repo-check", "--ignore-user-config", "--sandbox", "read-only", "-C", r"C:\t\work", "-o",
                r"C:\t\answer.txt", "-c", "approval_policy=\"never\"", "-c", "features.shell_tool=false", "-c", "web_search=\"disabled\"", "-c",
                "tools.view_image=false", "-c", r"model_instructions_file='C:\t\instructions.md'", "-m", "gpt-6-sol", "-c",
                r"mcp_servers.pitcrew.command='C:\App\PitCrew.Mcp.exe'", "-c",
                r#"mcp_servers.pitcrew.args=['--db',"C:\\Users\\it's me\\telemetry.db",'--session','286','--persona','Jack','--lang','nl','--log','C:\t\calls.jsonl']"#,
                "-c", "mcp_servers.pitcrew.required=true", "-c", "mcp_servers.pitcrew.startup_timeout_sec=30", "-c",
                "mcp_servers.pitcrew.tool_timeout_sec=30", "-c", "mcp_servers.pitcrew.default_tools_approval_mode=\"approve\"", "-",
            ]
        );
        let plain = CodexCli::exec_arguments(&Request { model: None, ..request(false) }, "w", "a", "i", "l", Some(&server));
        assert_eq!(plain.len(), 21);
        assert_eq!(plain.last().map(String::as_str), Some("-"));
        assert_eq!(CodexCli::toml("a\tb\u{1}"), "\"a\\tb\\u0001\"");
    }

    #[test]
    fn a_run_gives_its_answer_and_the_calls_the_server_logged() {
        let codex = Found { file: "codex-that-is-never-started".to_string(), prefix: vec!["codex.js".to_string()] };
        let runner = FakeRunner {
            seen: Mutex::new(Vec::new()),
            exit: Some(0),
            answer: Some("\u{FEFF}  Brake later.\r\n".to_string()),
            stdout: "noise".to_string(),
            stderr: String::new(),
            log: Some(
                "{\"name\":\"lap_list\",\"arguments\":\"{}\",\"result\":\"{\\\"laps\\\":3}\",\"ms\":12,\"failed\":false}\nnot json\n{\"name\":\"x\"}\n{\"name\":null,\"arguments\":null,\"result\":\"r\",\"ms\":1,\"failed\":true}\n"
                    .to_string(),
            ),
        };
        let outcome = CodexCli::run(&runner, &request(false), &codex, None, None).unwrap();
        assert!(outcome.ok);
        assert_eq!((outcome.answer.as_str(), outcome.error.as_str(), outcome.exit_code), ("Brake later.", "", 0));
        assert_eq!(
            outcome.calls,
            [
                AiToolCall { name: "lap_list".to_string(), arguments: "{}".to_string(), result: "{\"laps\":3}".to_string(), milliseconds: 12, failed: false },
                AiToolCall { name: String::new(), arguments: "{}".to_string(), result: "r".to_string(), milliseconds: 1, failed: true },
            ]
        );
        let seen = runner.seen.lock().unwrap();
        assert_eq!(seen[0].0, "codex-that-is-never-started");
        assert_eq!(seen[0].1[..2], ["codex.js".to_string(), "exec".to_string()]);
        assert_eq!(seen[0].2, "How was lap 7?");
        // The temporary folder is gone
        let work = &seen[0].1[seen[0].1.iter().position(|a| a == "-C").unwrap() + 1];
        assert!(!Path::new(work).exists());
    }

    #[test]
    fn a_run_that_fails_or_runs_out_of_time() {
        let codex = Found { file: "codex-that-is-never-started".to_string(), prefix: Vec::new() };
        let failing = FakeRunner {
            seen: Mutex::new(Vec::new()),
            exit: Some(1),
            answer: None,
            stdout: "out".to_string(),
            stderr: "one\r\n\r\ntwo\nthree\nfour\n".to_string(),
            log: None,
        };
        let outcome = CodexCli::run(&failing, &request(false), &codex, None, None).unwrap();
        assert_eq!((outcome.ok, outcome.answer.as_str(), outcome.error.as_str(), outcome.exit_code), (false, "out", "two | three | four", 1));

        let slow = FakeRunner { seen: Mutex::new(Vec::new()), exit: None, answer: None, stdout: String::new(), stderr: String::new(), log: None };
        let outcome = CodexCli::run(&slow, &request(false), &codex, None, None).unwrap();
        assert_eq!((outcome.ok, outcome.error.as_str(), outcome.exit_code), (false, "no answer within 180 s", -1));

        let cancel = std::sync::atomic::AtomicBool::new(true);
        assert_eq!(CodexCli::run(&slow, &request(false), &codex, None, Some(&cancel)), Err(ProcessError::Cancelled));
        assert_eq!(slow.seen.lock().unwrap().len(), 1);
    }
}
