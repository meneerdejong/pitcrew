//! Port of `Ai/AiUsage.cs`.

use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::Mutex;

use super::json::Node;

/// What the AI cost since PitCrew started (Docs/PLAN-AI-COACHING.md part 8): the requests, and the tokens the
/// providers report for them. Tokens, not money: prices differ per model and change, and the provider's own bill is
/// the truth. Codex reports no tokens (the user's subscription pays), so its runs count as requests only.
#[derive(Default)]
pub struct AiUsage {
    requests: AtomicI64,
    tokens_in: AtomicI64,
    tokens_out: AtomicI64,
    changed: Mutex<Option<Box<dyn Fn() + Send + Sync>>>,
}

impl AiUsage {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn requests(&self) -> i64 {
        self.requests.load(Ordering::SeqCst)
    }

    pub fn tokens_in(&self) -> i64 {
        self.tokens_in.load(Ordering::SeqCst)
    }

    pub fn tokens_out(&self) -> i64 {
        self.tokens_out.load(Ordering::SeqCst)
    }

    /// After every request (any thread). The C# event; here one listener.
    pub fn on_changed(&self, listener: Option<Box<dyn Fn() + Send + Sync>>) {
        *self.changed.lock().unwrap_or_else(|e| e.into_inner()) = listener;
    }

    fn fire(&self) {
        if let Some(listener) = self.changed.lock().unwrap_or_else(|e| e.into_inner()).as_ref() {
            listener();
        }
    }

    /// One request and what its answer says it cost ([`Self::read`]).
    pub fn add(&self, response_body: Option<&str>) {
        let (input, output) = Self::read(response_body);
        self.requests.fetch_add(1, Ordering::SeqCst);
        self.tokens_in.fetch_add(i64::from(input), Ordering::SeqCst);
        self.tokens_out.fetch_add(i64::from(output), Ordering::SeqCst);
        self.fire();
    }

    /// Tokens only, for a request already counted (the lines of Ollama's streamed answer).
    pub fn add_tokens(&self, input: i32, output: i32) {
        if input == 0 && output == 0 {
            return;
        }
        self.tokens_in.fetch_add(i64::from(input), Ordering::SeqCst);
        self.tokens_out.fetch_add(i64::from(output), Ordering::SeqCst);
        self.fire();
    }

    /// The tokens a provider says an answer cost, in each one's own words: OpenAI and OpenRouter
    /// (prompt/completion), Anthropic (input/output), Gemini (usageMetadata, thinking included), Ollama
    /// (prompt_eval_count/eval_count). 0 when the answer doesn't say.
    pub fn read(response_body: Option<&str>) -> (i32, i32) {
        let Some(body) = response_body.filter(|b| !b.trim().is_empty()) else {
            return (0, 0);
        };
        let Ok(root) = Node::parse(body) else { return (0, 0) };
        if !root.is_object() {
            return (0, 0);
        }
        let int = |node: Option<&Node>| node.and_then(Node::as_i32).unwrap_or(0);
        // The C# adds ints unchecked: they wrap
        if let Some(u) = root.node("usage").filter(|n| n.is_object()) {
            return (
                int(u.get("prompt_tokens")).wrapping_add(int(u.get("input_tokens"))),
                int(u.get("completion_tokens")).wrapping_add(int(u.get("output_tokens"))),
            );
        }
        if let Some(g) = root.node("usageMetadata").filter(|n| n.is_object()) {
            return (int(g.get("promptTokenCount")), int(g.get("candidatesTokenCount")).wrapping_add(int(g.get("thoughtsTokenCount"))));
        }
        (int(root.get("prompt_eval_count")), int(root.get("eval_count")))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicI32;
    use std::sync::Arc;

    #[test]
    fn every_provider_says_its_tokens_in_its_own_words() {
        assert_eq!(AiUsage::read(Some(r#"{"usage":{"prompt_tokens":12,"completion_tokens":5}}"#)), (12, 5));
        assert_eq!(AiUsage::read(Some(r#"{"usage":{"input_tokens":7,"output_tokens":3}}"#)), (7, 3));
        assert_eq!(AiUsage::read(Some(r#"{"usageMetadata":{"promptTokenCount":9,"candidatesTokenCount":4,"thoughtsTokenCount":6}}"#)), (9, 10));
        assert_eq!(AiUsage::read(Some(r#"{"prompt_eval_count":20,"eval_count":8}"#)), (20, 8));
        assert_eq!(AiUsage::read(Some(r#"{"usage":{"prompt_tokens":12.0,"completion_tokens":"5"}}"#)), (0, 0));
        assert_eq!(AiUsage::read(Some("[1]")), (0, 0));
        assert_eq!(AiUsage::read(Some("not json")), (0, 0));
        assert_eq!(AiUsage::read(Some("  ")), (0, 0));
        assert_eq!(AiUsage::read(None), (0, 0));
    }

    #[test]
    fn requests_and_tokens_add_up() {
        let usage = AiUsage::new();
        let fired = Arc::new(AtomicI32::new(0));
        let seen = fired.clone();
        usage.on_changed(Some(Box::new(move || {
            seen.fetch_add(1, Ordering::SeqCst);
        })));
        usage.add(Some(r#"{"usage":{"prompt_tokens":12,"completion_tokens":5}}"#));
        usage.add(None);
        usage.add_tokens(0, 0);
        usage.add_tokens(3, 4);
        assert_eq!((usage.requests(), usage.tokens_in(), usage.tokens_out()), (2, 15, 9));
        assert_eq!(fired.load(Ordering::SeqCst), 3);
    }
}
