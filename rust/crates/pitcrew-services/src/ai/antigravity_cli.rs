//! Port of Ai/AntigravityCli.cs. The user signs in with agy itself. PitCrew only
//! asks for usage and models and never opens Google's credential files.
//! Each question has a new workspace. Global agy rules may still apply.
use super::codex_cli::{
    last_lines, read_calls, McpServer, Outcome, ProcessError, ProcessRunner, Request, State,
};
use super::model_catalog::ModelListError;
use crate::api::host::{is_cancelled, Cancel, CANCELLED_MESSAGE};
use serde_json::{json, Value};
use std::collections::HashSet;
use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

const PROBE: Duration = Duration::from_secs(20);
const RULES_LIMIT: usize = 20_000;

pub struct AntigravityCli;

impl AntigravityCli {
    pub fn find(override_path: Option<&str>) -> Option<String> {
        if let Some(path) = override_path.filter(|s| !s.trim().is_empty()) {
            return Path::new(path).is_file().then(|| path.to_owned());
        }
        let exe = if cfg!(windows) { "agy.exe" } else { "agy" };
        let path = env::var_os("PATH").unwrap_or_default();
        let local = env::var_os("LOCALAPPDATA").map(|p| PathBuf::from(p).join("agy/bin"));
        let home = env::var_os(if cfg!(windows) { "USERPROFILE" } else { "HOME" })
            .map(|p| PathBuf::from(p).join(".local/bin"));
        env::split_paths(&path)
            .chain(local)
            .chain(home)
            .filter(|dir| dir.is_absolute())
            .map(|dir| dir.join(exe))
            .find(|p| p.is_file())
            .map(|p| p.to_string_lossy().into_owned())
    }

    pub fn status(
        runner: &dyn ProcessRunner,
        path: Option<&str>,
        cancel: Cancel,
    ) -> Result<State, ProcessError> {
        let Some(file) = Self::find(path) else {
            return Ok(State {
                installed: false,
                logged_in: false,
            });
        };
        let logged_in = match runner.run(
            &file,
            &["usage".into(), "--json".into()],
            "",
            None,
            PROBE,
            cancel,
        ) {
            Ok(p) => p.exit == Some(0) && p.stdout.contains("\"SUCCESS\""),
            Err(ProcessError::Cancelled) => return Err(ProcessError::Cancelled),
            Err(_) => false,
        };
        Ok(State {
            installed: true,
            logged_in,
        })
    }

    pub fn models(
        runner: &dyn ProcessRunner,
        path: Option<&str>,
        cancel: Cancel,
    ) -> Result<Vec<String>, ModelListError> {
        let Some(file) = Self::find(path) else {
            return Ok(Vec::new());
        };
        match runner.run(&file, &["models".into()], "", None, PROBE, cancel) {
            Ok(p) if p.exit == Some(0) => {
                let mut seen = HashSet::new();
                Ok(p.stdout
                    .lines()
                    .filter_map(|line| line.split_once('\t'))
                    .filter(|(id, _)| !id.contains(' '))
                    .map(|(id, _)| id.trim())
                    .filter(|id| !id.is_empty() && seen.insert(*id))
                    .map(str::to_owned)
                    .collect())
            }
            Err(ProcessError::Cancelled) => Err(ModelListError {
                status: None,
                message: CANCELLED_MESSAGE.into(),
            }),
            _ => Ok(Vec::new()),
        }
    }

    fn args(request: &Request) -> Vec<String> {
        let settings = json!({
            "permissions": {
                "deny": ["command(*)", "write_file(*)", "read_file(*)", "read_url(*)", "execute_url(*)", "download_url(*)"],
                "allow": ["mcp(pitcrew/*)"]
            },
            "toolPermission": "request-review"
        });
        let mut args = vec![
            "--input-format".into(),
            "stream-json".into(),
            "--output-format".into(),
            "stream-json".into(),
            "--settings".into(),
            settings.to_string(),
            "--disable-slash-commands".into(),
            "--print-timeout".into(),
            format!("{}s", request.time_limit.as_secs().max(1)),
        ];
        if let Some(model) = request.model.as_ref().filter(|s| !s.is_empty()) {
            args.extend(["--model".into(), model.clone()]);
        }
        args
    }

    pub fn run(
        runner: &dyn ProcessRunner,
        request: &Request,
        file: &str,
        server: Option<&McpServer>,
        cancel: Cancel,
    ) -> Result<Outcome, ProcessError> {
        if is_cancelled(cancel) {
            return Err(ProcessError::Cancelled);
        }
        let io = |error: std::io::Error| ProcessError::Failed(error.to_string());
        let mut builder = tempfile::Builder::new();
        builder.prefix("pitcrew-agy-");
        #[cfg(unix)]
        {
            // Coach context and the call log contain private session data.
            use std::os::unix::fs::PermissionsExt;
            builder.permissions(fs::Permissions::from_mode(0o700));
        }
        let dir = builder.tempdir().map_err(io)?;
        let work = dir.path().join("work");
        fs::create_dir(&work).map_err(io)?;
        let log = dir.path().join("calls.jsonl");
        let start = Instant::now();
        let message = if request.instructions.len() <= RULES_LIMIT {
            fs::write(work.join("AGENTS.md"), &request.instructions).map_err(io)?;
            request.prompt.clone()
        } else {
            format!(
                "INSTRUCTIONS:\n{}\n\nQUESTION:\n{}",
                request.instructions, request.prompt
            )
        };
        if let (Some((command, prefix)), Some(tools)) = (server, request.tools.as_ref()) {
            let mut args = prefix.clone();
            args.extend([
                "--db".into(),
                tools.db_path.clone(),
                "--session".into(),
                tools.session_id.to_string(),
                "--persona".into(),
                tools.persona.clone(),
                "--lang".into(),
                tools.lang.clone(),
                "--log".into(),
                log.to_string_lossy().into_owned(),
            ]);
            let config = json!({"mcpServers":{"pitcrew":{"command":command,"args":args,"timeoutSeconds":30}}});
            let agents = work.join(".agents");
            fs::create_dir(&agents).map_err(io)?;
            fs::write(agents.join("mcp_config.json"), config.to_string()).map_err(io)?;
        }
        let stdin = format!(
            "{}\n",
            json!({"event":"user","message":{"content":message}})
        );
        let p = runner.run(
            file,
            &Self::args(request),
            &stdin,
            Some(&work.to_string_lossy()),
            request.time_limit + Duration::from_secs(15),
            cancel,
        )?;
        let result = read_result(&p.stdout);
        let ok = p.exit == Some(0) && result.status == "SUCCESS" && !result.answer.is_empty();
        let error = if ok {
            String::new()
        } else if p.exit.is_none() {
            format!("no answer within {:.0} s", request.time_limit.as_secs_f64())
        } else if !result.error.is_empty()
            || (!result.status.is_empty() && result.status != "SUCCESS")
        {
            format!("{} {}", result.status, result.error)
                .trim()
                .to_owned()
        } else if !p.stderr.trim().is_empty() {
            last_lines(&p.stderr, 3)
        } else {
            // Raw stdout can contain the question and tool results.
            "missing Antigravity result".into()
        };
        let outcome = Outcome {
            ok,
            error,
            answer: if ok { result.answer } else { String::new() },
            exit_code: p.exit.unwrap_or(-1),
            calls: read_calls(&log),
            seconds: start.elapsed().as_secs_f64(),
        };
        // Clean up just this conversation, even on an error. Never treat a malformed ID as a flag.
        let id = result.id;
        if !id.is_empty() && !id.starts_with('-') && !id.chars().any(char::is_whitespace) {
            let _ = runner.run(
                file,
                &["conversations".into(), "clean".into(), "--yes".into(), id],
                "",
                None,
                PROBE,
                None,
            );
        }
        Ok(outcome)
    }
}

#[derive(Default)]
struct StreamResult {
    id: String,
    status: String,
    error: String,
    answer: String,
}

fn read_result(stdout: &str) -> StreamResult {
    let mut result = StreamResult::default();
    for line in stdout.lines() {
        let Ok(event) = serde_json::from_str::<Value>(line) else {
            continue;
        };
        if let Some(id) = event["conversation_id"].as_str().filter(|s| !s.is_empty()) {
            result.id = id.into();
        }
        if event["event"] != "result" || !event["result"].is_object() {
            continue;
        }
        let field = |key: &str| event["result"][key].as_str().unwrap_or_default();
        if !field("conversation_id").is_empty() {
            result.id = field("conversation_id").into()
        }
        result.status = field("status").into();
        result.error = field("error").into();
        result.answer = field("response").trim().into();
        break;
    }
    result
}

#[cfg(test)]
mod tests;
