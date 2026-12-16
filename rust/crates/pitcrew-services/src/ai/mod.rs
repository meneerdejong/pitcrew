//! AI chat and its tools: the port of the AI layer of `PitCrew.Services`.
//!
//! | C# | here |
//! |---|---|
//! | `AiChatService.cs` (the service, the plain chat of every provider, the settings file) | [`chat_service`] |
//! | `AiChatService.Tools.cs` (conversations with tools, the number check) | [`chat_tools`] |
//! | AiChatService.Codex.cs and AiChatService.Antigravity.cs | [`chat_codex`] |
//! | `AiChatService.Replay.cs` (Fred's booth role, the replay context) | [`chat_replay`] |
//! | `AiModelCatalog.cs` | [`model_catalog`] |
//! | `Ai/AiTool.cs` (`AiTool`, `AiToolCall`, `AiToolReply`, `ToolJson`, `ToolSchema`) | [`tool`] |
//! | `Ai/AiUsage.cs` | [`usage`] |
//! | `Ai/CalmMoments.cs` | [`calm_moments`] |
//! | `Ai/CoachTools.cs` (`CoachTools`, `LapClock`; `ICoachLive` and `CoachLine` are in [`host`]) | [`coach_tools`] |
//! | Ai/AntigravityCli.cs | [antigravity_cli] |
//! | `Ai/CodexCli.cs` (`CodexCli`, `McpLaunch`; `IMcpToolSource` is [`tool::ToolSet`]'s `launch`) | [`codex_cli`] |
//! | `Ai/FocusPoint.cs` | `storage::focus_point` (ported with the store; used from there) |
//! | `Ai/NumberGuard.cs` | [`number_guard`] |
//! | `Ai/SpokenLineCheck.cs` | [`spoken_line_check`] |
//!
//! Not from the C#: [`json`] (JSON kept in the order and with the numbers it came, written with .NET's two
//! encoders), [`text`] (.NET's number formats, line ends, local dates, status names), [`http`] (the `HttpClient`)
//! and [`host`] (the stand-ins for what is not ported yet: localization and logs, the session analysis, the setup
//! advisor, the live session).
//!
//! # Held to the C#
//!
//! `testdata/tour_script.txt` is a tour of some 690 commands that both the C# and this port run: the C# through
//! `testdata/GoldenGenerator.cs` (the real `AiChatService` behind a handler that sends every request to a recording
//! server on 127.0.0.1; its "Codex" is the generator itself, never the CLI), the port through the test `tour`. What
//! the C# made of it is `testdata/golden_tour.txt`, and the port has to make the same of it line for line: every
//! request (method, path, the provider's headers, the body byte for byte), every answer, every tool call with its
//! result, the lines for sync.log, and the arguments and the question a Codex run would get.
//!
//! Antigravity arrived after this tour. Its separate fake CLI tests cover model and sign-in checks,
//! workspace contents, permissions, chat history, tool calls, the number guard and conversation cleanup.
//!
//! The tour covers: the plain chat, the picture chat, the model lists and the conversations with tools of the original
//! providers (answers, thinking that eats the budget, the errors each provider has, the number check in its three
//! outcomes, six rounds of tools and the forced answer); the settings file read and written; every coach tool on the
//! sessions of `testdata/telemetry.db` (the database the store's own generator wrote, copied here), without and with
//! a live session; the number guard, the spoken-line check, the calm-moment questions and their engine, the usage
//! reader, the model list parsers, the Codex arguments and the status names.
//!
//! It does not cover: a provider that cannot be reached or sends what is no JSON (the texts are .NET's own), the
//! two-minute timeout, a 429 that is retried (2, 4 and 8 seconds; only Ollama's, which is not retried, is in the
//! tour), cancelling halfway, the fifteen seconds a tool gets (`tests` has those, without the C# beside it), the
//! languages whose prompts come from the language files, and the real `SystemProcessRunner`. The session analysis
//! and the setup advice in the tool results are the C#'s own numbers (`testdata/analysis.jsonl`), so the tour shows
//! that the tools word them as the C# does, not that they are measured the same. The dates in `coach_memory` are
//! those of this PC's clock: the tour holds between UTC-12 and UTC+2.
//!
//! # What differs
//!
//! * Blocking instead of async: a call runs on the caller's thread. Where the C# takes a `CancellationToken` a call
//!   takes the `api::Cancel` flag, looked at between its steps; a request on its way runs to its end or its timeout
//!   (so `reset_profile_settings` cannot call requests back; their answers are dropped).
//! * `ureq` sends a `User-Agent` and `Accept-Encoding: gzip`; the C#'s `HttpClient` sends neither.
//! * Ollama's plain chat is read whole and then line by line, not while it streams.
//! * The texts of .NET's own exceptions (no connection, text that is no JSON) are Rust's where the C# shows them in
//!   "AI call error: ...".
//! * Only 0-9 are digits for the number guard and the corner check (see [`number_guard`]).
//! * [`codex_cli`] finds Codex on Linux too, and lists its other differences.
//! * The settings' dictionaries are lists of pairs in the order of the file.
//!
//! # Texts that follow the system the C# is built on
//!
//! The C# builds the coaches' questions with `StringBuilder.AppendLine` and has four languages' prompts as verbatim
//! strings over several lines. Both carry the line end of where the app was built: `\r\n` on Windows, `\n` on Linux.
//! So do they here ([`text::NEW_LINE`]).
//!
//! # Suspected bugs of the C#, kept
//!
//! * `RestoreSettingsJson`: the "backward compatibility" for coach voices in the old format (a file name instead of
//!   an object) never runs for such a file: the deserializer throws first and nothing of the file is loaded. What it
//!   does do: a file with `"coachVoices": null` (which `SaveSettingsAsync` writes) loads as an empty list, not as
//!   none.
//! * `NumberGuard.KeepBacked` splits a line after "2." as after any sentence, so the marker of a numbered list is
//!   judged as a number of its own and is left out unless a 2 happens to be in the data.
//! * A number in other digits than 0-9 in a model's answer makes `NumberGuard` throw (FormatException): not kept,
//!   here it is not read as a number.
//! * `SpokenLineCheck.WrongCorners` with a corner format without `{0}` throws when the line holds that word: here
//!   such a format matches nothing.
//! * `ChatWithImageAsync` takes a 429 as an ordinary failure ("Error from Gemini: TooManyRequests"), without the
//!   retry the other calls have. Kept.
//! * A provider's error answer (`provider_error`) and "unknown provider" are returned as the coach's answer and so
//!   kept in the chat history as what the coach said; a question whose call fails stays in the history without an
//!   answer. Kept.
//! * `CodexCli.Find` looks for `codex.exe` on every system. Not kept (see [`codex_cli`]).
//! * `CoachTools`: a `"corner": null` argument, or one of another kind, is "no corner given". Kept.

pub mod antigravity_cli;
pub mod calm_moments;
pub mod chat_codex;
pub mod chat_replay;
pub mod chat_service;
pub mod chat_tools;
pub mod coach_tools;
pub mod codex_cli;
pub mod host;
pub mod http;
pub mod json;
pub mod model_catalog;
pub mod number_guard;
pub mod spoken_line_check;
pub mod text;
pub mod tool;
pub mod usage;

#[cfg(test)]
mod tests;
#[cfg(test)]
mod tour;

pub use antigravity_cli::AntigravityCli;
pub use calm_moments::CalmMoments;
pub use chat_service::{AiChatService, ChatMessage, CoachVoiceConfig};
pub use chat_tools::ChatFault;
pub use coach_tools::CoachTools;
pub use codex_cli::{CodexCli, McpLaunch, ProcessRunner, SystemProcessRunner};
pub use host::{AiHost, CoachLine, CoachLive, DefaultAiHost, FieldCar, SessionAnalysis, SessionAnalyzer, SetupAdvice, SetupAdvisor};
pub use model_catalog::AiModelCatalog;
pub use number_guard::NumberGuard;
pub use spoken_line_check::SpokenLineCheck;
pub use tool::{AiTool, AiToolCall, AiToolReply, ToolJson, ToolSchema, ToolSet};
pub use usage::AiUsage;
