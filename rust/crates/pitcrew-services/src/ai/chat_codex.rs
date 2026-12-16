//! Port of AiChatService.Codex.cs and AiChatService.Antigravity.cs.
//!
//! Codex and Antigravity use the driver's sign-in, without an API key. Every question is
//! one CLI run. PitCrew's MCP server logs each call, so the number
//! guard and Jack's plan work as with the API providers. Too slow for anything said while driving (a new process per
//! question): for the chat, the Analyse button and the reports after a session.

use std::time::Duration;

use super::antigravity_cli::AntigravityCli;
use super::model_catalog::AiModelCatalog;
use super::chat_service::{provider_label, snippet, AiChatService, CallError, ChatMessage};
use super::chat_tools::{clip, ChatFault};
use super::codex_cli::{CodexCli, Found, ProcessRunner, State, McpLaunch, McpServer, Outcome, ProcessError, Request};
use super::host::{text, text_with};
use super::number_guard::NumberGuard;
use super::text::{fixed_f64, NEW_LINE};
use super::tool::{AiToolCall, AiToolReply, ToolSet};
use crate::api::host::Cancel;

fn fault(error: ProcessError) -> ChatFault {
    match error {
        ProcessError::Cancelled => ChatFault::Cancelled,
        ProcessError::Failed(message) => ChatFault::Thrown(message),
    }
}

enum Cli {
    Codex(Found),
    Antigravity(String),
}

impl Cli {
    fn find(service: &AiChatService, provider: &str) -> Result<Self, String> {
        let host = service.host.as_ref();
        match provider {
            AiModelCatalog::ANTIGRAVITY => AntigravityCli::find(service.antigravity_path().as_deref())
                .map(Self::Antigravity)
                .ok_or_else(|| text(host, if cfg!(windows) { "ui.ai.antigravity_not_installed" } else { "ui.ai.antigravity_linux_not_installed" })),
            AiModelCatalog::CODEX => CodexCli::find(service.codex_path().as_deref())
                .map(Self::Codex)
                .ok_or_else(|| text(host, "ui.ai.codex_not_installed")),
            _ => Err(text(host, "chat.unknown_provider")),
        }
    }

    fn run(&self, runner: &dyn ProcessRunner, request: &Request, server: Option<&McpServer>, cancel: Cancel) -> Result<Outcome, ProcessError> {
        match self {
            Self::Codex(codex) => CodexCli::run(runner, request, codex, server, cancel),
            Self::Antigravity(agy) => AntigravityCli::run(runner, request, agy, server, cancel),
        }
    }
}

impl AiChatService {
    pub fn antigravity_path(&self) -> Option<String> {
        self.state().antigravity_path.clone()
    }

    pub fn set_antigravity_path(&self, path: Option<&str>) {
        self.state().antigravity_path = path.map(str::to_string);
    }

    pub fn cli_status(&self, provider: &str, cancel: Cancel) -> Option<State> {
        let runner = self.runner.as_ref();
        match provider {
            AiModelCatalog::ANTIGRAVITY => AntigravityCli::status(runner, self.antigravity_path().as_deref(), cancel).ok(),
            AiModelCatalog::CODEX => CodexCli::status(runner, self.codex_path().as_deref(), cancel).ok(),
            _ => None,
        }
    }

    /// A codex.exe or codex.js to use instead of the installed one (tests); `None`: find it.
    pub fn codex_path(&self) -> Option<String> {
        self.state().codex_path.clone()
    }

    pub fn set_codex_path(&self, path: Option<&str>) {
        self.state().codex_path = path.map(str::to_string);
    }

    /// PitCrew.Mcp.exe to use instead of the one next to the app (tests); `None`: next to the app.
    pub fn mcp_server_path(&self) -> Option<String> {
        self.state().mcp_server_path.clone()
    }

    pub fn set_mcp_server_path(&self, path: Option<&str>) {
        self.state().mcp_server_path = path.map(str::to_string);
    }

    /// A CLI run that takes longer is stopped: it looks things up and thinks, but a debrief shouldn't hang.
    pub fn codex_time_limit(&self) -> Duration {
        self.state().codex_time_limit
    }

    pub fn set_codex_time_limit(&self, limit: Duration) {
        self.state().codex_time_limit = limit;
    }

    /// The model the user typed. Empty means the CLI's own default.
    fn cli_model(&self) -> Option<String> {
        let model = self.state().model.clone();
        (!model.trim().is_empty()).then_some(model)
    }

    #[allow(clippy::too_many_arguments)]
    pub(super) fn chat_with_cli(
        &self, provider: &str, persona: &str, user_message: &str, tools: &ToolSet, system: &str, context: Option<&str>, guard_numbers: bool, cancel: Cancel, remember: bool,
    ) -> Result<AiToolReply, ChatFault> {
        let host = self.host.as_ref();
        let mut calls: Vec<AiToolCall> = Vec::new();
        let cli = match Cli::find(self, provider) {
            Ok(cli) => cli,
            Err(error) => return Ok(AiToolReply::new(error, calls, 0, true)),
        };
        let label = provider_label(provider);
        let mcp_path = self.mcp_server_path();
        let time_limit = self.codex_time_limit();
        let mut server: Option<McpServer> = None;
        let launch: Option<McpLaunch> = match tools.launch.as_ref().filter(|_| !tools.is_empty()).map(|launch| launch()) {
            None => None,
            // No session to talk about yet
            Some(Err(message)) => return Ok(AiToolReply::new(text_with(host, "chat.ai_error", &[&message]), calls, 0, true)),
            Some(Ok(launch)) => {
                server = CodexCli::mcp_server(mcp_path.as_deref());
                if server.is_none() {
                    return Ok(AiToolReply::new(text_with(host, "chat.ai_error", &["PitCrew.Mcp is missing next to PitCrew"]), calls, 0, true));
                }
                Some(launch)
            }
        };
        let model = self.cli_model();
        let request = |prompt: &str| Request { instructions: system.to_string(), prompt: prompt.to_string(), model: model.clone(), tools: launch.clone(), time_limit };

        let first = cli.run(self.runner.as_ref(), &request(user_message), server.as_ref(), cancel).map_err(fault)?;
        calls.extend(first.calls.iter().cloned());
        self.usage().add(None); // The CLI reports no tokens: the user's subscription pays
        self.log_cli(&label, persona, &first);
        if !first.ok {
            let error = text_with(host, "chat.provider_error", &[&label, &first.exit_code.to_string(), snippet(&first.error)]);
            return Ok(AiToolReply::new(error, calls, 1, true));
        }

        let mut said = first.answer.clone();
        let mut rounds = 1;
        let mut unbacked: Vec<String> = Vec::new();
        if guard_numbers {
            // What PitCrew gave: the question with its data, the context, every tool result. Never the first answer itself.
            let guard = |calls: &[AiToolCall]| NumberGuard::new([user_message, context.unwrap_or("")].into_iter().chain(calls.iter().map(|c| c.result.as_str())));
            unbacked = guard(&calls).unbacked(&said);
            if !unbacked.is_empty() {
                self.log_guard(persona, &format!("not in PitCrew's data: {}; asked once more", unbacked.join(", ")));
                // A CLI run keeps nothing: the second one gets the first answer and the check in its question
                let again = format!("{user_message}\n\nYOUR FIRST ANSWER:\n{said}\n\n{}", Self::NUMBER_CHECK.replace("{0}", &unbacked.join(", ")));
                let second = cli.run(self.runner.as_ref(), &request(&again), server.as_ref(), cancel).map_err(fault)?;
                calls.extend(second.calls.iter().cloned());
                self.usage().add(None);
                self.log_cli(&label, persona, &second);
                rounds = 2;
                if second.ok {
                    said = second.answer.clone();
                }
                let checked = guard(&calls);
                unbacked = checked.unbacked(&said);
                if !unbacked.is_empty() {
                    said = checked.keep_backed(&said);
                    self.log_guard(
                        persona,
                        &format!(
                            "still not in PitCrew's data: {}; {}",
                            unbacked.join(", "),
                            if said.is_empty() { "nothing left, not shown" } else { "those sentences left out" }
                        ),
                    );
                    if said.is_empty() {
                        let mut failed = AiToolReply::new(text_with(host, "chat.numbers_unbacked", &[&label]), calls, rounds, true);
                        failed.unbacked = unbacked;
                        return Ok(failed);
                    }
                } else {
                    self.log_guard(persona, "the second answer is backed");
                }
            }
        }

        if remember {
            self.remember(persona, user_message, &said);
        }
        let mut done = AiToolReply::new(said, calls, rounds, false);
        done.unbacked = unbacked;
        Ok(done)
    }

    /// The plain chat (no tools) through a CLI: the conversation so far goes in the question, a run keeps nothing.
    pub(super) fn call_cli(&self, provider: &str, system_prompt: &str, history: &[ChatMessage]) -> Result<String, CallError> {
        let host = self.host.as_ref();
        let cli = match Cli::find(self, provider) {
            Ok(cli) => cli,
            Err(error) => return Ok(error),
        };
        let label = provider_label(provider);
        let time_limit = self.codex_time_limit();
        let mut prompt = String::new();
        for m in &history[..history.len().saturating_sub(1)] {
            prompt.push_str(if m.role == "assistant" { "COACH: " } else { "DRIVER: " });
            prompt.push_str(&m.content);
            prompt.push_str(NEW_LINE);
        }
        if history.len() > 1 {
            prompt.push_str(NEW_LINE);
        }
        prompt.push_str(history.last().map_or("", |m| m.content.as_str()));
        let request = Request { instructions: system_prompt.to_string(), prompt, model: self.cli_model(), tools: None, time_limit };
        let outcome = cli.run(self.runner.as_ref(), &request, None, None).map_err(|error| match error {
            ProcessError::Cancelled => CallError::from(crate::api::host::CANCELLED_MESSAGE.to_string()),
            ProcessError::Failed(message) => CallError::from(message),
        })?;
        self.usage().add(None);
        self.log_cli(&label, "chat", &outcome);
        Ok(if outcome.ok {
            outcome.answer
        } else {
            text_with(host, "chat.provider_error", &[&label, &outcome.exit_code.to_string(), snippet(&outcome.error)])
        })
    }

    fn log_cli(&self, label: &str, persona: &str, outcome: &Outcome) {
        self.host.sync_log(&format!(
            "{label}: {persona}: exit {}, {} s, {} tool calls{}",
            outcome.exit_code,
            fixed_f64(outcome.seconds, 1, 1),
            outcome.calls.len(),
            if outcome.ok { String::new() } else { format!(", failed: {}", clip(&outcome.error, 160)) }
        ));
    }
}
