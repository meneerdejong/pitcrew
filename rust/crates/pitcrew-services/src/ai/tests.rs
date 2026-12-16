//! What the golden tour (`tour.rs`) cannot show, because the C# and the port differ there by design or because it
//! takes a clock: no server at the other end, a tool that takes too long or breaks off, a caller that cancels, and a
//! profile reset while a question is out. Loopback only.

use std::net::TcpListener;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;

use super::chat_service::AiChatService;
use super::chat_tools::ChatFault;
use super::json::Node;
use super::tool::{AiTool, ToolSchema, ToolSet};

/// An address on this PC where nothing listens.
fn dead_end() -> String {
    let listener = TcpListener::bind("127.0.0.1:0").expect("a loopback port");
    let port = listener.local_addr().expect("the port").port();
    drop(listener);
    format!("http://127.0.0.1:{port}")
}

/// A server on this PC that answers every request with `body`, at most `requests` times.
fn one_answer(body: &'static str, requests: usize, wait: Duration) -> (String, std::thread::JoinHandle<()>) {
    use std::io::{BufRead, BufReader, Read, Write};
    let listener = TcpListener::bind("127.0.0.1:0").expect("a loopback port");
    let url = format!("http://127.0.0.1:{}", listener.local_addr().expect("the port").port());
    let thread = std::thread::spawn(move || {
        for stream in listener.incoming().take(requests).flatten() {
            let mut reader = BufReader::new(stream.try_clone().expect("a second handle"));
            let mut length = 0usize;
            // At most 200 header lines
            for _ in 0..200 {
                let mut line = String::new();
                if reader.read_line(&mut line).unwrap_or(0) == 0 || line.trim_end().is_empty() {
                    break;
                }
                if let Some((name, value)) = line.split_once(':') {
                    if name.eq_ignore_ascii_case("content-length") {
                        length = value.trim().parse().unwrap_or(0);
                    }
                }
            }
            let mut sent = vec![0u8; length.min(1 << 20)];
            let _ = reader.read_exact(&mut sent);
            std::thread::sleep(wait);
            let mut stream = stream;
            let _ = write!(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len());
        }
    });
    (url, thread)
}

const CALLS_SLOW: &str = r#"{"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"c1","type":"function","function":{"name":"slow","arguments":"{}"}},{"id":"c2","type":"function","function":{"name":"broken","arguments":"{}"}},{"id":"c3","type":"function","function":{"name":"slow","arguments":"{nope"}}]},"finish_reason":"tool_calls"}]}"#;

#[test]
fn no_server_is_an_error_the_user_can_read() {
    let ai = AiChatService::new();
    ai.set_gateway(Some(&dead_end()));
    ai.configure("openai", Some("sk-made-up"), None, None, None);
    let answer = ai.chat("Jack", "Hello?", None, Some("en"));
    assert!(answer.starts_with("⚠ AI call error: "), "{answer}");
    // The question stays in the history without an answer, as in the C#
    assert_eq!(ai.history("Jack").len(), 1);
    assert_eq!(ai.usage().requests(), 0);

    let reply = ai.chat_with_tools("Jack", "Hello?", &ToolSet::none(), 600, Some("en"), None, true, None, true).unwrap();
    assert!(reply.failed && reply.text.starts_with("⚠ AI call error: ") && reply.rounds == 1, "{reply:?}");
    assert!(ai.fetch_models(None, None, None, None).is_err());
    ai.configure("ollama", None, Some(&dead_end()), None, None);
    ai.set_gateway(None);
    ai.warm_up_ollama(); // swallowed
}

#[test]
fn a_tool_that_takes_too_long_or_breaks_off_fails_and_the_conversation_goes_on() {
    let (url, server) = one_answer(CALLS_SLOW, 7, Duration::ZERO);
    let ai = AiChatService::new();
    ai.set_gateway(Some(&url));
    ai.set_tool_time_limit(Duration::from_millis(60));
    ai.configure("openai", Some("sk-made-up"), None, None, None);
    let slow = AiTool::new("slow", "Takes its time.", ToolSchema::none(), |_| {
        std::thread::sleep(Duration::from_millis(400));
        Ok("{}".to_string())
    });
    let broken = AiTool::new("broken", "Breaks off.", ToolSchema::none(), |_: &Node| panic!("the tool of the test breaks off"));
    // Every round asks for the tools again: after six rounds the seventh has to answer, and has nothing to say
    let reply = ai.chat_with_tools("Jack", "Hello?", &ToolSet::of(vec![slow, broken]), 600, Some("en"), None, true, None, false).unwrap();
    server.join().unwrap();
    assert_eq!(reply.rounds, 7);
    assert!(reply.failed && reply.text.contains("returned no answer"), "{}", reply.text);
    assert_eq!(reply.calls.len(), 18);
    assert_eq!((reply.calls[0].result.as_str(), reply.calls[0].failed), (r#"{"error":"the tool took too long"}"#, true));
    assert_eq!((reply.calls[1].result.as_str(), reply.calls[1].failed), (r#"{"error":"the tool broke off"}"#, true));
    // Arguments that are no JSON never reach the tool
    assert!(reply.calls[2].failed && reply.calls[2].result.starts_with(r#"{"error":""#));
    assert!(ai.history("Jack").is_empty());
}

#[test]
fn a_caller_that_cancels_gets_nothing() {
    let (url, server) = one_answer(CALLS_SLOW, 1, Duration::ZERO);
    let ai = Arc::new(AiChatService::new());
    ai.set_gateway(Some(&url));
    ai.configure("openai", Some("sk-made-up"), None, None, None);
    let cancel = Arc::new(AtomicBool::new(false));
    let from_tool = cancel.clone();
    let slow = AiTool::new("slow", "Cancels the caller.", ToolSchema::none(), move |_| {
        from_tool.store(true, Ordering::SeqCst);
        std::thread::sleep(Duration::from_millis(200));
        Ok("{}".to_string())
    });
    let result = ai.chat_with_tools("Jack", "Hello?", &ToolSet::of(vec![slow]), 600, Some("en"), None, true, Some(&cancel), true);
    server.join().unwrap();
    assert_eq!(result, Err(ChatFault::Cancelled));
    assert!(ai.history("Jack").is_empty());
}

#[test]
fn an_answer_that_comes_after_a_profile_reset_is_dropped() {
    // The server answers a second late: by then the profile is another one
    let (url, server) = one_answer(r#"{"choices":[{"message":{"content":"Too late."},"finish_reason":"stop"}]}"#, 1, Duration::from_millis(600));
    let ai = Arc::new(AiChatService::new());
    ai.set_gateway(Some(&url));
    ai.configure("openai", Some("sk-made-up"), None, None, None);
    ai.set_custom_prompt("Jack", "You are Jack.");
    let asking = ai.clone();
    let chat = std::thread::spawn(move || asking.chat("Jack", "Hello?", None, Some("en")));
    std::thread::sleep(Duration::from_millis(200));
    ai.reset_profile_settings();
    assert_eq!(chat.join().unwrap(), "");
    server.join().unwrap();
    assert!(ai.history("Jack").is_empty());
    assert!(!ai.is_configured() && !ai.has_api_key());
    assert_eq!(ai.provider(), "none");
}
