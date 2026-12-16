//! Port of `AiModelCatalog.cs`.
//!
//! Everything PitCrew knows about the AI providers' models, in one place.
//!
//! Model IDs used to be hard-coded in the request code, which left users stuck on whatever was current when the app
//! was written. Now the model is a setting, and the list the user picks from is fetched live from the provider (so it
//! never goes stale). The static [`AiModelCatalog::suggested_models`] are only a fallback for when the list cannot
//! be fetched (offline, no API key yet): the model box is editable, so any ID can be typed in.

use super::http::Http;
use super::json::Node;
use super::text::{ordinal, prefix};
use crate::api::host::{check, Cancel};
use crate::api::wire::escape_data_string;

pub struct AiModelCatalog;

/// Why a model list did not come: the provider refused (`status`, the C#'s `HttpRequestException` with its
/// StatusCode), there was no connection, the call was cancelled, or the answer was not what the parsers expect (the
/// C#'s `JsonException` or `InvalidOperationException`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ModelListError {
    pub status: Option<u16>,
    pub message: String,
}

impl std::fmt::Display for ModelListError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}

fn shape(message: &str) -> ModelListError {
    ModelListError { status: None, message: message.to_string() }
}

fn parse(json: &str) -> Result<Node, ModelListError> {
    Node::parse(json).map_err(|e| shape(&e.0))
}

/// `EnumerateArray()`: throws on anything that is no array.
fn array(node: &Node) -> Result<&Vec<Node>, ModelListError> {
    node.as_array().ok_or_else(|| shape("The requested operation requires an element of type 'Array'."))
}

/// `x.GetString()`: null for a JSON null, throws on anything else that is no string.
fn string_or_null(node: &Node) -> Result<Option<&str>, ModelListError> {
    match node {
        Node::String(text) => Ok(Some(text)),
        Node::Null => Ok(None),
        _ => Err(shape("The requested operation requires an element of type 'String'.")),
    }
}

/// `m.TryGetProperty("created", out var c) && c.TryGetInt64(out var created) ? created : 0`: TryGetInt64 throws on
/// what is no number.
fn created(model: &Node) -> Result<i64, ModelListError> {
    match model.get("created") {
        None => Ok(0),
        Some(Node::Number(_)) => Ok(model.get("created").and_then(Node::as_i64).unwrap_or(0)),
        Some(_) => Err(shape("The requested operation requires an element of type 'Number'.")),
    }
}

/// `TryGetProperty` on an element of an array: throws when the element is no object.
fn member<'a>(element: &'a Node, name: &str) -> Result<Option<&'a Node>, ModelListError> {
    if element.is_object() {
        Ok(element.get(name))
    } else {
        Err(shape("The requested operation requires an element of type 'Object'."))
    }
}

/// The C#'s local `GetString`: the string of a member that is a string, of an element that is an object.
fn get_string<'a>(element: &'a Node, property: &str) -> Option<&'a str> {
    element.get(property).and_then(Node::as_str)
}

const OPENAI_NON_CHAT: [&str; 16] = [
    "audio", "realtime", "transcribe", "tts", "image", "embedding", "moderation", "instruct", "codex", "search", "deep-research",
    "whisper", "dall-e", "sora", "davinci", "babbage",
];

const GEMINI_NON_CHAT: [&str; 8] = ["image", "tts", "live", "native-audio", "embedding", "robotics", "computer-use", "aqa"];

/// Newest first, then by id.
fn newest_first(mut models: Vec<(String, i64)>) -> Vec<String> {
    models.sort_by(|a, b| b.1.cmp(&a.1).then_with(|| ordinal(&a.0, &b.0)));
    models.into_iter().map(|m| m.0).collect()
}

impl AiModelCatalog {
    pub const OPENAI: &'static str = "openai";
    pub const ANTHROPIC: &'static str = "anthropic";
    pub const GEMINI: &'static str = "gemini";
    pub const OPENROUTER: &'static str = "openrouter";
    pub const OLLAMA: &'static str = "ollama";
    /// The Codex CLI with the user's own ChatGPT login (codex_cli): no key, the model is Codex's unless chosen.
    pub const CODEX: &'static str = "codex";

    /// The Antigravity CLI uses the user's own Google sign-in.
    pub const ANTIGRAVITY: &'static str = "antigravity";

    pub fn is_cli(provider: &str) -> bool {
        matches!(provider, Self::CODEX | Self::ANTIGRAVITY)
    }

    pub(crate) const OPENAI_BASE: &'static str = "https://api.openai.com/v1";
    pub(crate) const ANTHROPIC_BASE: &'static str = "https://api.anthropic.com/v1";
    pub(crate) const GEMINI_BASE: &'static str = "https://generativelanguage.googleapis.com/v1beta";
    pub(crate) const OPENROUTER_BASE: &'static str = "https://openrouter.ai/api/v1";

    /// The model used when the user has not picked one. Update here when a provider retires it.
    pub fn default_model(provider: &str) -> &'static str {
        match provider {
            Self::OPENAI => "gpt-6-luna",
            Self::ANTHROPIC => "claude-sonnet-5",
            Self::GEMINI => "gemini-3.8-flash",
            Self::OPENROUTER => "openai/gpt-6-luna",
            Self::OLLAMA => "llama3",
            _ => "",
        }
    }

    /// Fallback choices shown when the live list is unavailable. The default comes first.
    pub fn suggested_models(provider: &str) -> &'static [&'static str] {
        match provider {
            Self::OPENAI => &["gpt-6-luna", "gpt-6-sol", "gpt-6-astra"],
            Self::ANTHROPIC => &["claude-sonnet-5", "claude-opus-5-5", "claude-opus-5", "claude-fable-5-1", "claude-haiku-4-5"],
            Self::GEMINI => &["gemini-3.8-flash", "gemini-3.7-flash", "gemini-3.5-flash-lite"],
            Self::OPENROUTER => &["openai/gpt-6-luna", "anthropic/claude-sonnet-5", "google/gemini-3.8-flash"],
            Self::OLLAMA => &["llama3"],
            _ => &[],
        }
    }

    /// Whether listing this provider's models needs the user's API key.
    pub fn list_needs_api_key(provider: &str) -> bool {
        matches!(provider, Self::OPENAI | Self::ANTHROPIC | Self::GEMINI)
    }

    /// Gemini lists models as "models/gemini-…"; the request URL wants them without the prefix.
    pub fn normalize_model_id(provider: &str, model: Option<&str>) -> String {
        let id = model.unwrap_or("").trim();
        if provider == Self::GEMINI && id.get(..7).is_some_and(|p| p.eq_ignore_ascii_case("models/")) {
            return id[7..].to_string();
        }
        id.to_string()
    }

    /// Fetch the models the provider currently offers, newest first where the provider says so. An error with a
    /// status when the provider refuses.
    pub fn fetch(http: &Http, provider: &str, api_key: &str, ollama_url: &str, cancel: Cancel) -> Result<Vec<String>, ModelListError> {
        if Self::list_needs_api_key(provider) && api_key.trim().is_empty() {
            return Ok(Vec::new());
        }
        match provider {
            Self::OPENAI => {
                let bearer = format!("Bearer {api_key}");
                Self::parse_openai(&send(http, &format!("{}/models", Self::OPENAI_BASE), &[("Authorization", &bearer)], cancel)?)
            }
            Self::ANTHROPIC => Self::fetch_anthropic(http, api_key, cancel),
            Self::GEMINI => Self::parse_gemini(&send(
                http,
                &format!("{}/models?pageSize=1000", Self::GEMINI_BASE),
                &[("x-goog-api-key", api_key)],
                cancel,
            )?),
            // The catalogue is public: it works before the user has entered a key.
            Self::OPENROUTER => Self::parse_openrouter(&send(http, &format!("{}/models", Self::OPENROUTER_BASE), &[], cancel)?),
            Self::ANTIGRAVITY => super::AntigravityCli::models(&super::SystemProcessRunner, None, cancel),
            Self::OLLAMA => {
                let url = if ollama_url.trim().is_empty() { "http://localhost:11434" } else { ollama_url.trim_end_matches('/') };
                Self::parse_ollama(&send(http, &format!("{url}/api/tags"), &[], cancel)?)
            }
            _ => Ok(Vec::new()),
        }
    }

    // Anthropic pages its list (default 20 per page). Ask for the maximum and follow the cursor.
    fn fetch_anthropic(http: &Http, api_key: &str, cancel: Cancel) -> Result<Vec<String>, ModelListError> {
        let mut all = Vec::new();
        let mut after: Option<String> = None;
        for _page in 0..5 {
            let url = format!(
                "{}/models?limit=1000{}",
                Self::ANTHROPIC_BASE,
                after.as_deref().map_or(String::new(), |a| format!("&after_id={}", escape_data_string(a)))
            );
            let body = send(http, &url, &[("x-api-key", api_key), ("anthropic-version", "2023-06-01")], cancel)?;
            let (ids, has_more, last_id) = Self::parse_anthropic(&body)?;
            all.extend(ids);
            match last_id {
                Some(last) if has_more && !last.is_empty() => after = Some(last),
                _ => break,
            }
        }
        Ok(all)
    }

    // ── Parsers (public so a test tool can run them against captured JSON) ──────────────────────────

    pub fn parse_openai(json: &str) -> Result<Vec<String>, ModelListError> {
        let root = parse(json)?;
        let Some(data) = member(&root, "data")? else { return Ok(Vec::new()) };
        let mut models = Vec::new();
        for m in array(data)? {
            let Some(id) = get_string(m, "id") else { continue };
            let bytes = id.as_bytes();
            let chat_family = id.starts_with("gpt-") || id.starts_with("chatgpt-") || (bytes.len() > 1 && bytes[0] == b'o' && bytes[1].is_ascii_digit());
            if !chat_family || OPENAI_NON_CHAT.iter().any(|t| id.contains(t)) {
                continue;
            }
            models.push((id.to_string(), created(m)?));
        }
        Ok(newest_first(models))
    }

    /// The ids, whether there are more, and the last id.
    pub fn parse_anthropic(json: &str) -> Result<(Vec<String>, bool, Option<String>), ModelListError> {
        let root = parse(json)?;
        let mut ids = Vec::new();
        if let Some(data) = member(&root, "data")? {
            for m in array(data)? {
                if let Some(id) = get_string(m, "id") {
                    ids.push(id.to_string()); // the API lists newest first
                }
            }
        }
        let has_more = root.get("has_more").and_then(Node::as_bool) == Some(true);
        Ok((ids, has_more, get_string(&root, "last_id").map(str::to_string)))
    }

    pub fn parse_gemini(json: &str) -> Result<Vec<String>, ModelListError> {
        let root = parse(json)?;
        let Some(models) = member(&root, "models")? else { return Ok(Vec::new()) };
        let mut ids = Vec::new();
        for m in array(models)? {
            let name = Self::normalize_model_id(Self::GEMINI, get_string(m, "name"));
            if !name.starts_with("gemini") || GEMINI_NON_CHAT.iter().any(|t| name.contains(t)) {
                continue;
            }
            // Only models that can generate text; the list also has embedding-only models etc.
            if let Some(methods) = member(m, "supportedGenerationMethods")? {
                let mut generates = false;
                for method in array(methods)? {
                    if string_or_null(method)? == Some("generateContent") {
                        generates = true;
                        break;
                    }
                }
                if !generates {
                    continue;
                }
            }
            ids.push(name);
        }
        // Gemini gives no release date; descending IDs put gemini-3.x above gemini-2.x.
        ids.sort_by(|a, b| ordinal(b, a));
        Ok(ids)
    }

    pub fn parse_openrouter(json: &str) -> Result<Vec<String>, ModelListError> {
        let root = parse(json)?;
        let Some(data) = member(&root, "data")? else { return Ok(Vec::new()) };
        let mut models = Vec::new();
        for m in array(data)? {
            let Some(id) = get_string(m, "id") else { continue };
            if id.ends_with(":batch") {
                continue; // async batch variants can't answer a chat turn
            }
            // Chat needs text out. Skip image/audio generators (their output_modalities carry more than "text").
            if let Some(arch) = m.get("architecture") {
                if let Some(outs) = member(arch, "output_modalities")?.and_then(Node::as_array) {
                    let mut mods = Vec::new();
                    for out in outs {
                        mods.push(string_or_null(out)?);
                    }
                    if !mods.contains(&Some("text")) || mods.iter().any(|x| *x != Some("text")) {
                        continue;
                    }
                }
            }
            models.push((id.to_string(), created(m)?));
        }
        Ok(newest_first(models))
    }

    pub fn parse_ollama(json: &str) -> Result<Vec<String>, ModelListError> {
        let root = parse(json)?;
        let mut names = Vec::new();
        if let Some(models) = member(&root, "models")? {
            for m in array(models)? {
                if let Some(name) = get_string(m, "name") {
                    names.push(name.to_string());
                }
            }
        }
        Ok(names)
    }
}

fn send(http: &Http, url: &str, headers: &[(&str, &str)], cancel: Cancel) -> Result<String, ModelListError> {
    let cancelled = || ModelListError { status: None, message: crate::api::host::CANCELLED_MESSAGE.to_string() };
    check(cancel).map_err(|_| cancelled())?;
    let reply = http.send("GET", url, headers, None, false).map_err(|message| ModelListError { status: None, message })?;
    check(cancel).map_err(|_| cancelled())?;
    if !reply.is_success() {
        return Err(ModelListError {
            status: Some(reply.status),
            message: format!("{} {}: {}", reply.status, reply.reason, prefix(&reply.body, 100)),
        });
    }
    Ok(reply.body)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_openai_list_keeps_the_chat_models_newest_first() {
        let json = r#"{"data":[
            {"id":"gpt-6-luna","created":300},{"id":"gpt-6-sol","created":300},{"id":"o4-mini","created":250},
            {"id":"gpt-6-audio","created":400},{"id":"text-embedding-4","created":500},{"id":"chatgpt-6","created":1.5},
            {"id":"gpt-old"},{"id":7},{"id":"ox"}]}"#;
        assert_eq!(AiModelCatalog::parse_openai(json).unwrap(), ["gpt-6-luna", "gpt-6-sol", "o4-mini", "chatgpt-6", "gpt-old"]);
        assert_eq!(AiModelCatalog::parse_openai("{}").unwrap(), Vec::<String>::new());
        assert!(AiModelCatalog::parse_openai(r#"{"data":{}}"#).is_err());
        assert!(AiModelCatalog::parse_openai(r#"{"data":[{"id":"gpt-x","created":"then"}]}"#).is_err());
        assert!(AiModelCatalog::parse_openai("nope").is_err());
    }

    #[test]
    fn the_other_lists() {
        let (ids, more, last) = AiModelCatalog::parse_anthropic(r#"{"data":[{"id":"claude-sonnet-5"},{"id":"claude-opus-5"}],"has_more":true,"last_id":"claude-opus-5"}"#).unwrap();
        assert_eq!((ids.as_slice(), more, last.as_deref()), (&["claude-sonnet-5".to_string(), "claude-opus-5".to_string()][..], true, Some("claude-opus-5")));
        assert_eq!(AiModelCatalog::parse_anthropic("{}").unwrap(), (Vec::new(), false, None));

        let gemini = r#"{"models":[
            {"name":"models/gemini-3.5-flash-lite","supportedGenerationMethods":["generateContent"]},
            {"name":"models/gemini-3.8-flash","supportedGenerationMethods":["countTokens","generateContent"]},
            {"name":"models/gemini-3.8-flash-image","supportedGenerationMethods":["generateContent"]},
            {"name":"models/gemini-embedder","supportedGenerationMethods":["embedContent"]},
            {"name":"models/gemini-3.7-flash"},{"name":"models/text-bison"}]}"#;
        assert_eq!(AiModelCatalog::parse_gemini(gemini).unwrap(), ["gemini-3.8-flash", "gemini-3.7-flash", "gemini-3.5-flash-lite"]);

        let router = r#"{"data":[
            {"id":"a/text","created":5,"architecture":{"output_modalities":["text"]}},
            {"id":"b/image","created":9,"architecture":{"output_modalities":["text","image"]}},
            {"id":"c/plain","created":7},{"id":"d/x:batch","created":99},
            {"id":"e/audio","created":8,"architecture":{"output_modalities":["audio"]}}]}"#;
        assert_eq!(AiModelCatalog::parse_openrouter(router).unwrap(), ["c/plain", "a/text"]);
        assert_eq!(AiModelCatalog::parse_ollama(r#"{"models":[{"name":"qwen2.5:3b"},{"name":"llama3"},{"nom":"x"}]}"#).unwrap(), ["qwen2.5:3b", "llama3"]);
    }

    #[test]
    fn defaults_and_ids() {
        assert_eq!(AiModelCatalog::default_model("anthropic"), "claude-sonnet-5");
        assert_eq!(AiModelCatalog::default_model("codex"), "");
        assert_eq!(AiModelCatalog::suggested_models("gemini")[0], AiModelCatalog::default_model("gemini"));
        assert!(AiModelCatalog::list_needs_api_key("openai") && !AiModelCatalog::list_needs_api_key("openrouter"));
        assert_eq!(AiModelCatalog::normalize_model_id("gemini", Some(" Models/gemini-3.8-flash ")), "gemini-3.8-flash");
        assert_eq!(AiModelCatalog::normalize_model_id("openai", Some("models/x")), "models/x");
        assert_eq!(AiModelCatalog::normalize_model_id("openai", None), "");
    }
}
