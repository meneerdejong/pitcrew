//! Port of `Ai/AiTool.cs`.

use std::sync::Arc;

use super::codex_cli::McpLaunch;
use super::json::{Encoder, Node, Obj};

/// What a tool's handler gives back: its result as JSON text (what `ToolJson.Serialize` makes of the C# handler's
/// object), or the message of the exception the C# handler throws.
pub type ToolResult = Result<String, String>;

/// The handler: the arguments as sent by the model in, the result out. It may block (database reads); the caller
/// runs it off its own thread with a time limit.
pub type ToolRun = Arc<dyn Fn(&Node) -> ToolResult + Send + Sync>;

/// One read-only tool the AI coach may call to look something up in PitCrew's own data (Docs/PLAN-AI-COACHING.md,
/// part 3). Provider-neutral: `AiChatService` turns it into each provider's function-calling format, and a local MCP
/// server can serve the same list.
#[derive(Clone)]
pub struct AiTool {
    /// snake_case, the same for every provider ("lap_compare").
    pub name: String,
    /// What it returns, in English: the model reads this to decide when to call it.
    pub description: String,
    /// A JSON schema object (type, properties, required) built with [`ToolSchema`].
    pub parameters: Node,
    pub run: ToolRun,
}

impl AiTool {
    pub fn new(name: &str, description: &str, parameters: Node, run: impl Fn(&Node) -> ToolResult + Send + Sync + 'static) -> Self {
        AiTool { name: name.to_string(), description: description.to_string(), parameters, run: Arc::new(run) }
    }

    pub fn has_parameters(&self) -> bool {
        self.parameters.node("properties").and_then(Node::as_object).is_some_and(|p| !p.is_empty())
    }
}

impl std::fmt::Debug for AiTool {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("AiTool").field("name", &self.name).finish()
    }
}

/// A tool call as the model made it and what PitCrew answered, kept so an eval can replay the conversation.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AiToolCall {
    pub name: String,
    pub arguments: String,
    pub result: String,
    pub milliseconds: i64,
    pub failed: bool,
}

/// The answer of a conversation with tools. `failed`: the provider refused or broke off (`text` then says why,
/// readable for the user, as the plain chat does).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AiToolReply {
    pub text: String,
    pub calls: Vec<AiToolCall>,
    pub rounds: i32,
    pub failed: bool,
    /// Numbers the model kept saying that PitCrew never gave it (NumberGuard), after its second try: the sentences
    /// with them were left out of `text`, or (nothing left) the reply failed. Empty when every number was backed.
    pub unbacked: Vec<String>,
}

impl AiToolReply {
    pub fn new(text: String, calls: Vec<AiToolCall>, rounds: i32, failed: bool) -> Self {
        AiToolReply { text, calls, rounds, failed, unbacked: Vec::new() }
    }
}

/// The tools of a conversation. The C# passes an `IReadOnlyList<AiTool>` that may also be an `IMcpToolSource`
/// (CoachTools.For): here the list with, for such a one, how PitCrew's MCP server starts with the same tools. The
/// launch can fail as the C# getter throws ("no session with timed laps yet").
#[derive(Clone, Default)]
pub struct ToolSet {
    pub tools: Vec<AiTool>,
    pub launch: Option<Arc<dyn Fn() -> Result<McpLaunch, String> + Send + Sync>>,
}

impl ToolSet {
    pub fn none() -> Self {
        Self::default()
    }

    pub fn of(tools: Vec<AiTool>) -> Self {
        ToolSet { tools, launch: None }
    }

    pub fn len(&self) -> usize {
        self.tools.len()
    }

    pub fn is_empty(&self) -> bool {
        self.tools.is_empty()
    }

    pub fn find(&self, name: &str) -> Option<&AiTool> {
        self.tools.iter().find(|t| t.name == name)
    }
}

/// How a tool's result goes to the model: compact JSON, unknown values left out, accents and Korean kept readable.
pub struct ToolJson;

impl ToolJson {
    /// A result as the C# serializer writes it: a null is `{}`, a text goes as it is. (Leaving out the null members
    /// of an object is the builder's work here: [`Obj::opt`].)
    pub fn serialize(result: &Node) -> String {
        match result {
            Node::Null => "{}".to_string(),
            Node::String(text) => text.clone(),
            other => other.to_json(Encoder::Relaxed),
        }
    }

    pub fn error(message: &str) -> String {
        Obj::new().put("error", message).done().to_json(Encoder::Relaxed)
    }
}

/// The small part of JSON schema every provider accepts (Gemini takes only an OpenAPI subset): objects with typed
/// properties, descriptions, enums and required names.
pub struct ToolSchema;

impl ToolSchema {
    pub fn object(properties: Vec<(&str, Node, bool)>) -> Node {
        let mut props = Obj::new();
        let mut required: Vec<Node> = Vec::new();
        for (name, schema, is_required) in properties {
            props = props.put(name, schema);
            if is_required {
                required.push(Node::from(name));
            }
        }
        let mut result = Obj::new().put("type", "object").put("properties", props);
        if !required.is_empty() {
            result = result.put("required", Node::Array(required));
        }
        result.done()
    }

    pub fn none() -> Node {
        Self::object(Vec::new())
    }

    pub fn integer(description: &str) -> Node {
        Obj::new().put("type", "integer").put("description", description).done()
    }

    pub fn text(description: &str, choices: &[&str]) -> Node {
        let mut result = Obj::new().put("type", "string").put("description", description);
        if !choices.is_empty() {
            result = result.put("enum", Node::Array(choices.iter().map(|c| Node::from(*c)).collect()));
        }
        result.done()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_schema_as_the_providers_get_it() {
        let schema = ToolSchema::object(vec![
            ("lap", ToolSchema::integer("The lap."), true),
            ("against", ToolSchema::text("What with.", &["best", "previous"]), false),
        ]);
        assert_eq!(
            schema.to_json(Encoder::Default),
            r#"{"type":"object","properties":{"lap":{"type":"integer","description":"The lap."},"against":{"type":"string","description":"What with.","enum":["best","previous"]}},"required":["lap"]}"#
        );
        assert_eq!(ToolSchema::none().to_json(Encoder::Default), r#"{"type":"object","properties":{}}"#);
        let with = AiTool::new("a", "b", schema, |_| Ok("{}".to_string()));
        let without = AiTool::new("a", "b", ToolSchema::none(), |_| Ok("{}".to_string()));
        assert!(with.has_parameters() && !without.has_parameters());
    }

    #[test]
    fn a_result_as_the_model_gets_it() {
        assert_eq!(ToolJson::serialize(&Node::Null), "{}");
        assert_eq!(ToolJson::serialize(&Node::from("as it is")), "as it is");
        assert_eq!(ToolJson::error("no tool 'x' é"), r#"{"error":"no tool 'x' é"}"#);
        assert_eq!(ToolJson::error("say \"hi\""), r#"{"error":"say \"hi\""}"#);
    }
}
