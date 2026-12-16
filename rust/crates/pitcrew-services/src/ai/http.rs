//! Not from the C#: the `HttpClient` of `AiChatService`, blocking on `ureq`. One request in, the status and the
//! whole body out. The C#'s constructor takes an `HttpMessageHandler` "only for tests"; here that seam is the
//! gateway: every request goes to it instead of to its own host, with the host it was meant for in a header.

use std::sync::Mutex;
use std::time::Duration;

/// What came back.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HttpReply {
    pub status: u16,
    /// `HttpResponseMessage.ReasonPhrase`: the words the server put behind the status.
    pub reason: String,
    pub body: String,
}

impl HttpReply {
    /// `IsSuccessStatusCode`.
    pub fn is_success(&self) -> bool {
        (200..=299).contains(&self.status)
    }
}

/// The header a request through the gateway carries: scheme, host and port it was meant for.
pub const GATEWAY_ORIGIN_HEADER: &str = "X-PitCrew-Origin";

pub struct Http {
    agent: ureq::Agent,
    gateway: Mutex<Option<String>>,
}

impl Default for Http {
    fn default() -> Self {
        Self::new()
    }
}

impl Http {
    /// The C#'s `_client.Timeout = TimeSpan.FromSeconds(120)`.
    pub const TIMEOUT: Duration = Duration::from_secs(120);

    pub fn new() -> Self {
        let agent = ureq::AgentBuilder::new()
            .user_agent(concat!("PitCrew-Rust/", env!("CARGO_PKG_VERSION")))
            .timeout_connect(Self::TIMEOUT)
            .timeout_read(Self::TIMEOUT)
            .timeout_write(Self::TIMEOUT)
            .build();
        Http { agent, gateway: Mutex::new(None) }
    }

    /// Send every request to `base` ("http://127.0.0.1:5123") instead; `None` to stop that.
    pub fn set_gateway(&self, base: Option<&str>) {
        *self.gateway.lock().unwrap_or_else(|e| e.into_inner()) = base.map(|b| b.trim_end_matches('/').to_string());
    }

    /// One request. `body`: JSON, sent as `application/json; charset=utf-8` (the C#'s `StringContent`). An error is
    /// the transport's (no connection, a timeout): its text stands where the C# has `HttpRequestException.Message`.
    /// `streamed`: the C#'s `ResponseHeadersRead` (Ollama's chat), where the two minutes count per piece of the
    /// answer and not for the whole of it.
    pub fn send(&self, method: &str, url: &str, headers: &[(&str, &str)], body: Option<&str>, streamed: bool) -> Result<HttpReply, String> {
        let gateway = self.gateway.lock().unwrap_or_else(|e| e.into_inner()).clone();
        let (target, origin) = match gateway {
            Some(base) => {
                let (origin, rest) = split_origin(url);
                (format!("{base}{rest}"), Some(origin.to_string()))
            }
            None => (url.to_string(), None),
        };
        let mut request = self.agent.request(method, &target);
        if !streamed {
            request = request.timeout(Self::TIMEOUT);
        }
        for (name, value) in headers {
            request = request.set(name, value);
        }
        if let Some(origin) = &origin {
            request = request.set(GATEWAY_ORIGIN_HEADER, origin);
        }
        let result = match body {
            Some(text) => request.set("Content-Type", "application/json; charset=utf-8").send_string(text),
            None => request.call(),
        };
        match result {
            Ok(response) | Err(ureq::Error::Status(_, response)) => {
                let status = response.status();
                let reason = response.status_text().to_string();
                let body = response.into_string().map_err(|e| e.to_string())?;
                Ok(HttpReply { status, reason, body })
            }
            Err(error) => Err(error.to_string()),
        }
    }
}

/// "https://host:port" and what follows it.
fn split_origin(url: &str) -> (&str, &str) {
    let after_scheme = url.find("://").map_or(0, |i| i + 3);
    match url[after_scheme..].find(['/', '?']) {
        Some(i) => url.split_at(after_scheme + i),
        None => (url, ""),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_origin_is_cut_from_its_path() {
        assert_eq!(split_origin("https://api.openai.com/v1/models"), ("https://api.openai.com", "/v1/models"));
        assert_eq!(split_origin("http://localhost:11434"), ("http://localhost:11434", ""));
        assert_eq!(split_origin("http://localhost:11434?x=1"), ("http://localhost:11434", "?x=1"));
    }
}
