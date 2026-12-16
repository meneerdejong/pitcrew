//! A tiny HTTP server for the tests: listens on 127.0.0.1 on a port of the system's choosing, notes every request
//! and answers with what the test scripted (or `200 {}`). Nothing in the tests leaves this PC.

use std::collections::VecDeque;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::Duration;

/// A request as it arrived.
#[derive(Debug, Clone)]
pub struct Recorded {
    pub method: String,
    /// Path and query.
    pub target: String,
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

impl Recorded {
    pub fn header(&self, name: &str) -> Option<&str> {
        self.headers.iter().find(|(n, _)| n.eq_ignore_ascii_case(name)).map(|(_, v)| v.as_str())
    }

    /// The body as text, unpacked when it came with gzip.
    pub fn text(&self) -> String {
        if self.header("Content-Encoding").is_some_and(|e| e.eq_ignore_ascii_case("gzip")) {
            let mut text = String::new();
            if flate2::read::GzDecoder::new(&self.body[..]).read_to_string(&mut text).is_ok() {
                return text;
            }
        }
        String::from_utf8_lossy(&self.body).into_owned()
    }

    /// The request as a line of the golden file (`testdata/golden_requests.txt`): method, path and query, the
    /// headers the client chooses itself, and the body.
    pub fn line(&self) -> String {
        let h = |name: &str| self.header(name).unwrap_or("-");
        format!(
            "{} {} | auth={} | src={} | ver={} | ct={} | enc={} | {}",
            self.method,
            self.target,
            h("Authorization"),
            h("X-Client-Source"),
            h("X-Client-Version"),
            h("Content-Type"),
            h("Content-Encoding"),
            self.text()
        )
    }
}

/// An answer to play.
#[derive(Debug, Clone)]
pub struct Scripted {
    pub status: u16,
    pub headers: Vec<(String, String)>,
    pub body: Vec<u8>,
}

struct Shared {
    requests: Mutex<Vec<Recorded>>,
    script: Mutex<VecDeque<Scripted>>,
    stop: AtomicBool,
}

pub struct TestServer {
    port: u16,
    shared: Arc<Shared>,
    thread: Option<JoinHandle<()>>,
}

impl TestServer {
    pub fn start() -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").expect("a loopback port");
        let port = listener.local_addr().expect("the port").port();
        listener.set_nonblocking(true).expect("non-blocking");
        let shared = Arc::new(Shared { requests: Mutex::new(Vec::new()), script: Mutex::new(VecDeque::new()), stop: AtomicBool::new(false) });
        let for_thread = shared.clone();
        let thread = std::thread::spawn(move || {
            while !for_thread.stop.load(Ordering::SeqCst) {
                match listener.accept() {
                    Ok((stream, _)) => {
                        let _ = serve(stream, &for_thread);
                    }
                    Err(_) => std::thread::sleep(Duration::from_millis(2)),
                }
            }
        });
        Self { port, shared, thread: Some(thread) }
    }

    /// `http://127.0.0.1:<port>`.
    pub fn url(&self) -> String {
        format!("http://127.0.0.1:{}", self.port)
    }

    /// The next request gets this answer (answers are played in the order pushed; without one: `200 {}`).
    pub fn push(&self, status: u16, body: &str) {
        self.push_with(status, &[], body.as_bytes());
    }

    pub fn push_with(&self, status: u16, headers: &[(&str, &str)], body: &[u8]) {
        self.shared.script.lock().unwrap().push_back(Scripted {
            status,
            headers: headers.iter().map(|(n, v)| (n.to_string(), v.to_string())).collect(),
            body: body.to_vec(),
        });
    }

    /// Forget the answers that were not asked for.
    pub fn clear_script(&self) {
        self.shared.script.lock().unwrap().clear();
    }

    /// The requests since the last call, in the order they arrived.
    pub fn take(&self) -> Vec<Recorded> {
        std::mem::take(&mut *self.shared.requests.lock().unwrap())
    }

    /// Their golden lines.
    pub fn take_lines(&self) -> Vec<String> {
        self.take().iter().map(Recorded::line).collect()
    }
}

impl Drop for TestServer {
    fn drop(&mut self) {
        self.shared.stop.store(true, Ordering::SeqCst);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

fn reason(status: u16) -> &'static str {
    match status {
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        302 => "Found",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        410 => "Gone",
        413 => "Payload Too Large",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        _ => "Status",
    }
}

/// One request and its answer; the connection is closed after it.
fn serve(stream: TcpStream, shared: &Shared) -> std::io::Result<()> {
    stream.set_nonblocking(false)?;
    stream.set_read_timeout(Some(Duration::from_secs(5)))?;
    stream.set_write_timeout(Some(Duration::from_secs(5)))?;
    let mut reader = BufReader::new(stream.try_clone()?);
    let mut first = String::new();
    reader.read_line(&mut first)?;
    let mut parts = first.split_whitespace();
    let (Some(method), Some(target)) = (parts.next(), parts.next()) else { return Ok(()) };
    let mut headers = Vec::new();
    // At most 200 header lines: a test never sends more
    for _ in 0..200 {
        let mut line = String::new();
        reader.read_line(&mut line)?;
        let line = line.trim_end();
        if line.is_empty() {
            break;
        }
        if let Some((name, value)) = line.split_once(':') {
            headers.push((name.trim().to_string(), value.trim().to_string()));
        }
    }
    let length = headers
        .iter()
        .find(|(n, _)| n.eq_ignore_ascii_case("Content-Length"))
        .and_then(|(_, v)| v.parse::<usize>().ok())
        .unwrap_or(0)
        .min(64 * 1024 * 1024);
    let mut body = vec![0u8; length];
    reader.read_exact(&mut body)?;
    shared.requests.lock().unwrap().push(Recorded { method: method.to_string(), target: target.to_string(), headers, body });

    let answer = shared.script.lock().unwrap().pop_front().unwrap_or(Scripted { status: 200, headers: Vec::new(), body: b"{}".to_vec() });
    let mut out = format!("HTTP/1.1 {} {}\r\n", answer.status, reason(answer.status));
    if !answer.headers.iter().any(|(n, _)| n.eq_ignore_ascii_case("Content-Type")) {
        out.push_str("Content-Type: application/json\r\n");
    }
    for (name, value) in &answer.headers {
        out.push_str(&format!("{name}: {value}\r\n"));
    }
    out.push_str(&format!("Content-Length: {}\r\nConnection: close\r\n\r\n", answer.body.len()));
    let mut stream = stream;
    stream.write_all(out.as_bytes())?;
    stream.write_all(&answer.body)?;
    stream.flush()
}
