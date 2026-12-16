//! Port of `AiChatService.Tools.cs`.
//!
//! Conversations in which the coach looks things up with PitCrew's tools (Docs/PLAN-AI-COACHING.md, part 3): the
//! model asks for a tool, PitCrew runs it and sends the result back, until the model answers. Every provider has its
//! own format. The conversation is kept as that provider's JSON, so what the model sends (Claude's thinking blocks
//! with their signatures, Gemini's thought signatures, OpenRouter's reasoning details) goes back to it unchanged: the
//! providers require that for tool use with their reasoning models.

use std::sync::mpsc;
use std::time::{Duration, Instant};

use super::chat_service::{provider_label, snippet, AiChatService, CallError, ChatMessage, Target, THINKING_TOKENS};
use super::host::{text, text_with};
use super::json::{Encoder, Node, Obj};
use super::model_catalog::AiModelCatalog;
use super::number_guard::NumberGuard;
use super::text::{length, prefix, status_name};
use super::tool::{AiToolCall, AiToolReply, ToolJson, ToolSet};
use crate::api::host::{check, is_cancelled, Cancel};
use crate::api::rate_limiter::Limited;
use crate::api::wire::escape_data_string;

/// What the C# lets escape from a conversation with tools instead of putting it in the reply: the caller cancelled,
/// or an exception outside its own `try` (the Codex program that cannot be started).
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ChatFault {
    Cancelled,
    Thrown(String),
}

struct ToolRequest {
    id: String,
    name: String,
    arguments: String,
}

/// One round with the provider: its text, the tools it asked for, and its own message for the conversation.
struct ToolRound {
    text: String,
    truncated: bool,
    requests: Vec<ToolRequest>,
    message: Option<Node>,
    error: Option<String>,
}

impl ToolRound {
    fn empty() -> Self {
        ToolRound { text: String::new(), truncated: false, requests: Vec::new(), message: None, error: None }
    }
}

/// Why a round broke off.
enum RoundError {
    Cancelled,
    Failed(CallError),
}

impl From<String> for RoundError {
    fn from(message: String) -> Self {
        RoundError::Failed(CallError::from(message))
    }
}

fn str_of(node: Option<&Node>) -> Option<&str> {
    node.and_then(Node::as_str)
}

/// Arguments as JSON text: OpenAI sends a string, Ollama and Gemini an object.
fn args(node: Option<&Node>) -> String {
    match node {
        None => "{}".to_string(),
        Some(Node::String(text)) => text.clone(),
        Some(other) => other.to_json(Encoder::Default),
    }
}

/// `text[..max] + "…"` for a text longer than `max`.
pub(super) fn clip(text: &str, max: usize) -> String {
    if length(text) <= max {
        text.to_string()
    } else {
        format!("{}…", prefix(text, max))
    }
}

fn gemini_text(role: &str, text: &str) -> Node {
    Obj::new().put("role", role).put("parts", Node::Array(vec![Obj::new().put("text", text).done()])).done()
}

fn message(role: &str, content: &str) -> Node {
    Obj::new().put("role", role).put("content", content).done()
}

/// `JsonNode`'s `node["name"]` on a node that is no object throws; the C# does not expect it and neither does this:
/// the round fails with that exception's message.
fn object_member<'a>(node: &'a Node, name: &str) -> Result<Option<&'a Node>, String> {
    match node {
        Node::Object(_) => Ok(node.node(name)),
        Node::Null => Err("Object reference not set to an instance of an object.".to_string()),
        _ => Err("The node must be of type 'JsonObject'.".to_string()),
    }
}

impl AiChatService {
    /// After this many rounds of tool calls the model has to answer with what it has.
    pub const MAX_TOOL_ROUNDS: i32 = 6;
    /// The answer budget with tools: a chat answer or a debrief rather than a spoken one-liner.
    pub const TOOL_ANSWER_TOKENS: i32 = 600;

    /// Added for every coach that has tools. English, like the identity rule; the answer language is set apart.
    pub const TOOL_RULE: &'static str = "TOOLS: You can look up the driver's data with PitCrew's tools (laps, corners, fuel, tyres, setup, the race). \
Look it up instead of guessing: every number you say must come from a tool result in this conversation. \
If the data isn't there, say so in a few words. Answer in your own voice; don't recite the raw data.";

    /// Told to the model once when its answer holds numbers PitCrew didn't give (NumberGuard): it may look them up or
    /// leave them out. English, like the other rules.
    pub const NUMBER_CHECK: &'static str = "NUMBER CHECK: these numbers in your answer are not in PitCrew's data: {0}. Every number you say must come from a \
tool result in this conversation or from the question. Look them up with the tools or leave them out, and give \
your whole answer again.";

    /// The time a tool gets (the C#'s `ToolTimeLimit`, 15 s there and here; a test shortens it).
    #[cfg(test)]
    pub(crate) fn set_tool_time_limit(&self, limit: Duration) {
        *self.tool_time_limit.lock().unwrap() = limit;
    }

    /// Ask a coach something with `tools` to look things up. Only the question and the final answer are kept in the
    /// coach's chat history; the tool calls come back in the reply (for the eval and the log), not in the history.
    ///
    /// * `answer_tokens`: [`Self::TOOL_ANSWER_TOKENS`] unless the caller wants another budget.
    /// * `context`: extra context for the system prompt, as the plain chat's race context (the AI tab's trained
    ///   driver profile); the session data itself comes from the tools.
    /// * `guard_numbers`: the number guard (on unless a caller has its own): every number in the answer must be one
    ///   PitCrew gave in this conversation. Unbacked numbers get the model one more try ([`Self::NUMBER_CHECK`]);
    ///   after that the sentences that hold them are left out, and with nothing left the answer fails.
    /// * `remember`: keep the question and answer in the coach's chat history (not for a calm-moment line: its facts
    ///   would crowd the history, and the next line gets its own).
    #[allow(clippy::too_many_arguments)]
    pub fn chat_with_tools(
        &self, persona: &str, user_message: &str, tools: &ToolSet, answer_tokens: i32, lang: Option<&str>, context: Option<&str>, guard_numbers: bool,
        cancel: Cancel, remember: bool,
    ) -> Result<AiToolReply, ChatFault> {
        let host = self.host.as_ref();
        let mut calls: Vec<AiToolCall> = Vec::new();
        check(cancel).map_err(|_| ChatFault::Cancelled)?;
        if !self.is_configured() {
            return Ok(AiToolReply::new(text(host, "chat.ai_not_configured"), calls, 0, true));
        }
        if !PERSONA_KEYS.contains(&persona) {
            return Ok(AiToolReply::new(text_with(host, "chat.unknown_persona", &[persona]), calls, 0, true));
        }
        if !self.state().server_prompts_loaded {
            self.load_server_prompts(cancel).map_err(|_| ChatFault::Cancelled)?;
        }
        check(cancel).map_err(|_| ChatFault::Cancelled)?;
        let lang = lang.filter(|l| !l.is_empty()).map_or_else(|| host.language(), str::to_string);

        let mut system = self.build_system_prompt(persona, &lang, context);
        if !tools.is_empty() {
            system.push_str("\n\n");
            system.push_str(Self::TOOL_RULE);
        }
        let target = self.target();
        if AiModelCatalog::is_cli(&target.provider) {
            return self.chat_with_cli(&target.provider, persona, user_message, tools, &system, context, guard_numbers, cancel, remember);
        }
        let history = self.history(persona);
        let mut conversation = Self::start_conversation(&target, &system, &history, user_message);
        let mut round = 0;
        let mut checked_once = false;
        let label = provider_label(&target.provider);
        loop {
            round += 1;
            let must_answer = round > Self::MAX_TOOL_ROUNDS || tools.is_empty();
            let answer = match self.tool_round(&target, &system, &conversation, tools, answer_tokens, must_answer, cancel) {
                Ok(answer) => answer,
                Err(RoundError::Cancelled) => return Err(ChatFault::Cancelled),
                Err(RoundError::Failed(error)) if error.too_many => return Ok(AiToolReply::new(text(host, "chat.rate_limit_reached"), calls, round, true)),
                Err(RoundError::Failed(error)) => {
                    host.debug_log(&format!("[AiChat] Tool chat error: {}", error.message));
                    return Ok(AiToolReply::new(text_with(host, "chat.ai_error", &[&error.message]), calls, round, true));
                }
            };
            if let Some(error) = answer.error {
                return Ok(AiToolReply::new(error, calls, round, true));
            }

            if answer.requests.is_empty() || must_answer {
                let mut said = answer.text.trim().to_string();
                if said.is_empty() {
                    return Ok(AiToolReply::new(text_with(host, "chat.empty_reply", &[&label, &target.model]), calls, round, true));
                }
                let mut unbacked: Vec<String> = Vec::new();
                if guard_numbers {
                    // What PitCrew gave in this conversation: the question (with its data), the context, every tool result
                    let guard = NumberGuard::new([user_message, context.unwrap_or("")].into_iter().chain(calls.iter().map(|c| c.result.as_str())));
                    unbacked = guard.unbacked(&said);
                    if let (false, false, Some(message)) = (unbacked.is_empty(), checked_once, &answer.message) {
                        checked_once = true;
                        self.log_guard(persona, &format!("not in PitCrew's data: {}; asked once more", unbacked.join(", ")));
                        conversation.push(message.clone());
                        let check_text = format!("{}\n\n{}", Self::NUMBER_CHECK.replace("{0}", &unbacked.join(", ")), Self::language_instruction(&lang));
                        conversation.push(if target.provider == AiModelCatalog::GEMINI { gemini_text("user", &check_text) } else { message_of("user", &check_text) });
                        continue;
                    }
                    if !unbacked.is_empty() {
                        said = guard.keep_backed(&said);
                        self.log_guard(
                            persona,
                            &format!(
                                "still not in PitCrew's data: {}; {}",
                                unbacked.join(", "),
                                if said.is_empty() { "nothing left, not shown" } else { "those sentences left out" }
                            ),
                        );
                        if said.is_empty() {
                            let mut failed = AiToolReply::new(text_with(host, "chat.numbers_unbacked", &[&label]), calls, round, true);
                            failed.unbacked = unbacked;
                            return Ok(failed);
                        }
                    } else if checked_once {
                        self.log_guard(persona, "the second answer is backed");
                    }
                }
                if remember {
                    self.remember(persona, user_message, &said);
                }
                let mut done = AiToolReply::new(said, calls, round, false);
                done.unbacked = unbacked;
                return Ok(done);
            }

            if let Some(message) = answer.message {
                conversation.push(message);
            }
            let mut results: Vec<(ToolRequest, AiToolCall)> = Vec::new();
            for request in answer.requests {
                let call = self.run_tool(tools, &request, cancel)?;
                calls.push(call.clone());
                results.push((request, call));
            }
            Self::add_tool_results(&target, &mut conversation, &results);
        }
    }

    /// The question and the answer into the coach's history, the last twenty turns kept.
    pub(super) fn remember(&self, persona: &str, user_message: &str, answer: &str) {
        let mut s = self.state();
        let history = s.conversations.entry(persona.to_string()).or_default();
        history.push(ChatMessage::new("user", user_message));
        history.push(ChatMessage::new("assistant", answer));
        if history.len() > 20 {
            let extra = history.len() - 20;
            history.drain(..extra);
        }
    }

    fn start_conversation(target: &Target, system: &str, history: &[ChatMessage], user_message: &str) -> Vec<Node> {
        let mut messages = Vec::new();
        match target.provider.as_str() {
            // The system prompt goes beside the messages
            AiModelCatalog::ANTHROPIC => {
                messages.extend(history.iter().map(|m| message_of(&m.role, &m.content)));
                messages.push(message_of("user", user_message));
            }
            // The same, with "model" for the coach's turns
            AiModelCatalog::GEMINI => {
                messages.extend(history.iter().map(|m| gemini_text(if m.role == "assistant" { "model" } else { "user" }, &m.content)));
                messages.push(gemini_text("user", user_message));
            }
            // OpenAI, OpenRouter, Ollama: the system prompt is the first message
            _ => {
                messages.push(message_of("system", system));
                messages.extend(history.iter().map(|m| message_of(&m.role, &m.content)));
                messages.push(message_of("user", user_message));
            }
        }
        messages
    }

    /// One round, with the same thinking-room retry as the plain chat: a reasoning model that spends the whole budget
    /// on thinking gets one retry with room, and keeps that room for the next calls.
    #[allow(clippy::too_many_arguments)]
    fn tool_round(
        &self, target: &Target, system: &str, conversation: &[Node], tools: &ToolSet, answer_tokens: i32, must_answer: bool, cancel: Cancel,
    ) -> Result<ToolRound, RoundError> {
        let key = Self::thinking_key(target);
        let has_room = self.has_thinking_room(&key);
        let tokens = if has_room { answer_tokens + THINKING_TOKENS } else { answer_tokens };
        let mut answer = self.send_tool_round(target, system, conversation, tools, tokens, must_answer, cancel)?;
        if answer.error.is_none() && answer.requests.is_empty() && answer.text.trim().is_empty() && answer.truncated && !has_room {
            self.remember_thinking_room(&key);
            answer = self.send_tool_round(target, system, conversation, tools, answer_tokens + THINKING_TOKENS, must_answer, cancel)?;
        }
        Ok(answer)
    }

    #[allow(clippy::too_many_arguments)]
    fn send_tool_round(
        &self, target: &Target, system: &str, conversation: &[Node], tools: &ToolSet, max_tokens: i32, must_answer: bool, cancel: Cancel,
    ) -> Result<ToolRound, RoundError> {
        let (url, body, headers) = Self::build_tool_request(target, system, conversation, tools, max_tokens, must_answer);
        let header_refs: Vec<(&str, &str)> = headers.iter().map(|(n, v)| (n.as_str(), v.as_str())).collect();
        let sent = self.rate_limiter.execute(
            &target.provider,
            || -> Result<(u16, String), CallError> {
                let response = self.http.send("POST", &url, &header_refs, Some(&body), false)?;
                self.usage().add(Some(&response.body));
                if response.status == 429 {
                    return Err(CallError::rate_limited());
                }
                Ok((response.status, response.body))
            },
            cancel,
        );
        let (status, body) = match sent {
            Ok(answer) => answer,
            Err(Limited::Cancelled) => return Err(RoundError::Cancelled),
            Err(Limited::Failed(error)) => return Err(RoundError::Failed(error)),
        };
        if is_cancelled(cancel) {
            return Err(RoundError::Cancelled);
        }
        if !(200..=299).contains(&status) {
            return Ok(self.failed(target, status, &body));
        }
        Ok(match target.provider.as_str() {
            AiModelCatalog::ANTHROPIC => Self::parse_anthropic_round(&body)?,
            AiModelCatalog::GEMINI => Self::parse_gemini_round(&body)?,
            AiModelCatalog::OLLAMA => self.parse_ollama_round(target, &body)?,
            _ => self.parse_chat_completions_round(target, &body)?,
        })
    }

    fn failed(&self, target: &Target, status: u16, body: &str) -> ToolRound {
        let error = text_with(self.host.as_ref(), "chat.provider_error", &[&provider_label(&target.provider), &status_name(status), snippet(body)]);
        ToolRound { error: Some(error), ..ToolRound::empty() }
    }

    /// The address, the body and the headers of one round.
    fn build_tool_request(
        target: &Target, system: &str, conversation: &[Node], tools: &ToolSet, max_tokens: i32, must_answer: bool,
    ) -> (String, String, Vec<(String, String)>) {
        let with_tools = !tools.is_empty();
        let function_tools = || {
            Node::Array(
                tools
                    .tools
                    .iter()
                    .map(|t| {
                        Obj::new()
                            .put("type", "function")
                            .put("function", Obj::new().put("name", t.name.as_str()).put("description", t.description.as_str()).put("parameters", t.parameters.clone()))
                            .done()
                    })
                    .collect(),
            )
        };
        let header = |name: &str, value: &str| (name.to_string(), value.to_string());
        let messages = Node::Array(conversation.to_vec());

        match target.provider.as_str() {
            AiModelCatalog::ANTHROPIC => {
                let mut request = Obj::new().put("model", target.model.as_str()).put("max_tokens", max_tokens).put("system", system).put("messages", messages);
                if with_tools {
                    let list = tools
                        .tools
                        .iter()
                        .map(|t| Obj::new().put("name", t.name.as_str()).put("description", t.description.as_str()).put("input_schema", t.parameters.clone()).done())
                        .collect();
                    request = request.put("tools", Node::Array(list)).put("tool_choice", Obj::new().put("type", if must_answer { "none" } else { "auto" }));
                }
                (
                    format!("{}/messages", AiModelCatalog::ANTHROPIC_BASE),
                    request.done().to_json(Encoder::Default),
                    vec![header("x-api-key", &target.api_key), header("anthropic-version", "2023-06-01")],
                )
            }
            AiModelCatalog::GEMINI => {
                let mut request = Obj::new()
                    .put("system_instruction", Obj::new().put("parts", Node::Array(vec![Obj::new().put("text", system).done()])))
                    .put("contents", messages)
                    .put("generationConfig", Obj::new().put("maxOutputTokens", max_tokens));
                if with_tools {
                    // Gemini rejects an object schema without properties: a tool without arguments has no "parameters"
                    let declarations = tools
                        .tools
                        .iter()
                        .map(|t| {
                            let mut declaration = Obj::new().put("name", t.name.as_str()).put("description", t.description.as_str());
                            if t.has_parameters() {
                                declaration = declaration.put("parameters", t.parameters.clone());
                            }
                            declaration.done()
                        })
                        .collect();
                    request = request
                        .put("tools", Node::Array(vec![Obj::new().put("functionDeclarations", Node::Array(declarations)).done()]))
                        .put("toolConfig", Obj::new().put("functionCallingConfig", Obj::new().put("mode", if must_answer { "NONE" } else { "AUTO" })));
                }
                (
                    format!("{}/models/{}:generateContent", AiModelCatalog::GEMINI_BASE, escape_data_string(&target.model)),
                    request.done().to_json(Encoder::Default),
                    vec![header("x-goog-api-key", &target.api_key)],
                )
            }
            AiModelCatalog::OLLAMA => {
                let mut request = Obj::new().put("model", target.ollama_model.as_str()).put("messages", messages).put("stream", false).put("think", false);
                // Ollama has no tool_choice: to make the model answer, the tools are left out
                if with_tools && !must_answer {
                    request = request.put("tools", function_tools());
                }
                (format!("{}/api/chat", target.ollama_url), request.done().to_json(Encoder::Default), Vec::new())
            }
            _ => {
                let open_router = target.provider == AiModelCatalog::OPENROUTER;
                // OpenAI's current models want max_completion_tokens; OpenRouter speaks max_tokens (as in the plain chat)
                let mut request = Obj::new()
                    .put("model", target.model.as_str())
                    .put("messages", messages)
                    .put(if open_router { "max_tokens" } else { "max_completion_tokens" }, max_tokens);
                if with_tools {
                    request = request.put("tools", function_tools()).put("tool_choice", if must_answer { "none" } else { "auto" });
                }
                let base = if open_router { AiModelCatalog::OPENROUTER_BASE } else { AiModelCatalog::OPENAI_BASE };
                let mut headers = vec![header("Authorization", &format!("Bearer {}", target.api_key))];
                if open_router {
                    headers.push(header("HTTP-Referer", "https://pitcrewdrive.nl"));
                    headers.push(header("X-OpenRouter-Title", "PitCrew"));
                }
                (format!("{base}/chat/completions"), request.done().to_json(Encoder::Default), headers)
            }
        }
    }

    /// `JsonNode.Parse(body) as JsonObject ?? new JsonObject()`.
    fn root_object(body: &str) -> Result<Node, String> {
        let root = Node::parse(body).map_err(|e| e.0)?;
        Ok(if root.is_object() { root } else { Node::Object(Vec::new()) })
    }

    /// The tool calls of an OpenAI-style message.
    fn function_calls(message: Option<&Node>) -> Result<Vec<ToolRequest>, String> {
        let mut requests = Vec::new();
        if let Some(tool_calls) = message.and_then(|m| m.node("tool_calls")).and_then(Node::as_array) {
            for call in tool_calls {
                let function = if call.is_null() { None } else { object_member(call, "function")? };
                let of_function = |name: &str| function.map_or(Ok(None), |f| object_member(f, name));
                requests.push(ToolRequest {
                    id: if call.is_null() { None } else { str_of(object_member(call, "id")?) }.unwrap_or("").to_string(),
                    name: str_of(of_function("name")?).unwrap_or("").to_string(),
                    arguments: args(of_function("arguments")?),
                });
            }
        }
        Ok(requests)
    }

    fn parse_chat_completions_round(&self, target: &Target, body: &str) -> Result<ToolRound, String> {
        let root = Self::root_object(body)?;
        // OpenRouter can report an upstream failure as a 200 with an "error" object and no choices
        let Some(choices) = root.node("choices").and_then(Node::as_array).filter(|c| !c.is_empty()) else {
            return Ok(match root.node("error") {
                Some(error) => self.failed(target, 200, &error.to_json(Encoder::Default)),
                None => ToolRound::empty(),
            });
        };
        let choice = &choices[0];
        let message = object_member(choice, "message")?.filter(|m| m.is_object());
        Ok(ToolRound {
            text: str_of(message.and_then(|m| m.node("content"))).unwrap_or("").to_string(),
            truncated: str_of(choice.node("finish_reason")) == Some("length"),
            requests: Self::function_calls(message)?,
            message: message.cloned(),
            error: None,
        })
    }

    fn parse_anthropic_round(body: &str) -> Result<ToolRound, String> {
        let root = Self::root_object(body)?;
        let content: Vec<Node> = root.node("content").and_then(Node::as_array).cloned().unwrap_or_default();
        let mut said = String::new();
        let mut requests = Vec::new();
        for block in content.iter().filter(|b| !b.is_null()) {
            match str_of(object_member(block, "type")?) {
                Some("text") => said.push_str(str_of(block.node("text")).unwrap_or("")),
                Some("tool_use") => requests.push(ToolRequest {
                    id: str_of(block.node("id")).unwrap_or("").to_string(),
                    name: str_of(block.node("name")).unwrap_or("").to_string(),
                    arguments: args(block.node("input")),
                }),
                _ => {}
            }
        }
        // The whole content goes back as it came, thinking blocks and their signatures included
        let message = Obj::new().put("role", "assistant").put("content", Node::Array(content)).done();
        Ok(ToolRound { text: said, truncated: str_of(root.node("stop_reason")) == Some("max_tokens"), requests, message: Some(message), error: None })
    }

    fn parse_gemini_round(body: &str) -> Result<ToolRound, String> {
        let root = Self::root_object(body)?;
        let Some(candidates) = root.node("candidates").and_then(Node::as_array).filter(|c| !c.is_empty()) else {
            return Ok(ToolRound::empty());
        };
        let candidate = &candidates[0];
        let content = object_member(candidate, "content")?.filter(|c| c.is_object());
        let mut said = String::new();
        let mut requests = Vec::new();
        // When thinking eats the whole budget there is no content at all; thought summaries are not part of the answer
        if let Some(parts) = content.and_then(|c| c.node("parts")).and_then(Node::as_array) {
            for part in parts.iter().filter(|p| !p.is_null()) {
                if let Some(call) = object_member(part, "functionCall")?.filter(|c| c.is_object()) {
                    requests.push(ToolRequest {
                        id: str_of(call.node("id")).unwrap_or("").to_string(),
                        name: str_of(call.node("name")).unwrap_or("").to_string(),
                        arguments: args(call.node("args")),
                    });
                    continue;
                }
                if part.node("thought").and_then(Node::as_bool) == Some(true) {
                    continue;
                }
                said.push_str(str_of(part.node("text")).unwrap_or(""));
            }
        }
        // Back as it came: the parts carry Gemini's thought signatures
        let mut message = content.cloned();
        if let Some(message) = message.as_mut() {
            if message.node("role").is_none() {
                message.set("role", "model");
            }
        }
        Ok(ToolRound { text: said, truncated: str_of(candidate.node("finishReason")) == Some("MAX_TOKENS"), requests, message, error: None })
    }

    fn parse_ollama_round(&self, target: &Target, body: &str) -> Result<ToolRound, String> {
        let root = Self::root_object(body)?;
        if let Some(error) = str_of(root.node("error")) {
            return Ok(self.failed(target, 200, error));
        }
        let message = root.node("message").filter(|m| m.is_object());
        Ok(ToolRound {
            text: str_of(message.and_then(|m| m.node("content"))).unwrap_or("").to_string(),
            truncated: str_of(root.node("done_reason")) == Some("length"),
            requests: Self::function_calls(message)?,
            message: message.cloned(),
            error: None,
        })
    }

    fn add_tool_results(target: &Target, conversation: &mut Vec<Node>, results: &[(ToolRequest, AiToolCall)]) {
        match target.provider.as_str() {
            AiModelCatalog::ANTHROPIC => {
                let blocks = results
                    .iter()
                    .map(|(request, call)| {
                        let mut block = Obj::new().put("type", "tool_result").put("tool_use_id", request.id.as_str()).put("content", call.result.as_str());
                        if call.failed {
                            block = block.put("is_error", true);
                        }
                        block.done()
                    })
                    .collect();
                conversation.push(Obj::new().put("role", "user").put("content", Node::Array(blocks)).done());
            }
            AiModelCatalog::GEMINI => {
                let parts = results
                    .iter()
                    .map(|(request, call)| {
                        // Gemini wants the result as an object
                        let parsed = Node::parse(&call.result).unwrap_or_else(|_| Node::from(call.result.as_str()));
                        let response = if parsed.is_object() { parsed } else { Obj::new().put("result", parsed).done() };
                        let mut function_response = Obj::new().put("name", request.name.as_str()).put("response", response);
                        if !request.id.is_empty() {
                            function_response = function_response.put("id", request.id.as_str());
                        }
                        Obj::new().put("functionResponse", function_response).done()
                    })
                    .collect();
                conversation.push(Obj::new().put("role", "user").put("parts", Node::Array(parts)).done());
            }
            AiModelCatalog::OLLAMA => {
                for (request, call) in results {
                    conversation.push(Obj::new().put("role", "tool").put("content", call.result.as_str()).put("tool_name", request.name.as_str()).done());
                }
            }
            _ => {
                for (request, call) in results {
                    conversation.push(Obj::new().put("role", "tool").put("tool_call_id", request.id.as_str()).put("content", call.result.as_str()).done());
                }
            }
        }
    }

    pub(super) fn log_guard(&self, persona: &str, text: &str) {
        self.host.sync_log(&format!("NumberGuard: {persona}: {text}"));
    }

    fn run_tool(&self, tools: &ToolSet, request: &ToolRequest, cancel: Cancel) -> Result<AiToolCall, ChatFault> {
        let watch = Instant::now();
        let mut failed = false;
        let result = match tools.find(&request.name) {
            None => {
                failed = true;
                ToolJson::error(&format!("no tool '{}'", request.name))
            }
            Some(tool) => match Node::parse(if request.arguments.trim().is_empty() { "{}" } else { &request.arguments }) {
                Err(error) => {
                    failed = true;
                    ToolJson::error(&error.0)
                }
                Ok(arguments) => {
                    // Database reads block: off the caller's thread, with a time limit
                    let limit = *self.tool_time_limit.lock().unwrap_or_else(|e| e.into_inner());
                    let (send, receive) = mpsc::channel();
                    let run = tool.run.clone();
                    std::thread::spawn(move || {
                        let _ = send.send(run(&arguments));
                    });
                    let deadline = Instant::now() + limit;
                    let outcome = loop {
                        if is_cancelled(cancel) {
                            return Err(ChatFault::Cancelled);
                        }
                        let left = deadline.saturating_duration_since(Instant::now());
                        match receive.recv_timeout(left.min(Duration::from_millis(25))) {
                            Ok(outcome) => break Some(outcome),
                            Err(mpsc::RecvTimeoutError::Timeout) if !left.is_zero() => {}
                            // Out of time, or the handler panicked
                            Err(mpsc::RecvTimeoutError::Timeout) => break None,
                            Err(mpsc::RecvTimeoutError::Disconnected) => break Some(Err("the tool broke off".to_string())),
                        }
                    };
                    match outcome {
                        None => {
                            failed = true;
                            ToolJson::error("the tool took too long")
                        }
                        Some(Ok(json)) => json,
                        Some(Err(message)) => {
                            failed = true;
                            ToolJson::error(&message)
                        }
                    }
                }
            },
        };
        let milliseconds = watch.elapsed().as_millis() as i64;
        self.host.sync_log(&format!(
            "AiTool: {}({}) {milliseconds} ms, {} chars{}",
            request.name,
            clip(&request.arguments, 80),
            length(&result),
            if failed { format!(", failed: {}", clip(&result, 120)) } else { String::new() }
        ));
        Ok(AiToolCall { name: request.name.clone(), arguments: request.arguments.clone(), result, milliseconds, failed })
    }
}

/// The personas there are prompts for (the keys of the C#'s `PersonaPrompts`).
const PERSONA_KEYS: [&str; 3] = ["Jack", "Carlo", "Fred"];

fn message_of(role: &str, content: &str) -> Node {
    message(role, content)
}
