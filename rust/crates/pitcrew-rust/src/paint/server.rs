//! The demo and shared-livery viewer serve bundled assets and the selected public
//! project on loopback. The game editor manages installations in its own host.
use std::{
    io::{self, Read, Write},
    net::{SocketAddr, TcpListener, TcpStream},
    path::PathBuf,
    sync::{Arc, Mutex, RwLock},
    thread,
    time::{Duration, Instant},
};

macro_rules! web_asset {
    ($path:literal) => {
        include_bytes!(concat!("../../../../../tools/PaintBoothHelper/web/", $path))
    };
}

enum PainterModel {
    Demo,
    Shared(super::SharedLivery),
}

pub(super) struct Painter {
    url: String,
}

struct View {
    model: PainterModel,
    html: EditorPage,
}

struct Host {
    root: PathBuf,
    closed: Arc<std::sync::atomic::AtomicBool>,
    address: SocketAddr,
    view: Arc<RwLock<Arc<View>>>,
}

impl Drop for Host {
    fn drop(&mut self) {
        self.closed
            .store(true, std::sync::atomic::Ordering::Release);
        // Wake the blocking listener after the originating profile closes.
        let _ = TcpStream::connect_timeout(&self.address, Duration::from_millis(100));
    }
}
// Visiting a community reference should not replace the live demo's model,
// origin or language. Both listeners belong to the current driver profile.
static DEMO: Mutex<Option<Host>> = Mutex::new(None);
static SHOWROOM: Mutex<Option<Host>> = Mutex::new(None);

pub(crate) fn close_viewer() {
    for slot in [&DEMO, &SHOWROOM] {
        let _ = slot
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .take();
    }
}

/// The desktop asks for a local layout and a load signal. A normal browser
/// still gets the original page, without extra scripts, requests or styles.
pub(super) struct EditorPage {
    browser: String,
    embedded: String,
}

impl EditorPage {
    pub(super) fn new(browser: String) -> Self {
        let text = |key| {
            pitcrew_services::phrases::L::get(key)
                .replace('&', "&amp;")
                .replace('"', "&quot;")
                .replace('<', "&lt;")
                .replace('>', "&gt;")
        };
        let message = text("ui.paintbooth.no_webgl");
        let demo = text("ui.paintbooth.demo_notice");
        let save_error = text("bug.save_failed");
        let error = text("ui.paintbooth.renderer_error");
        let embedded = browser.replace(
            "</head>",
            &format!(
                r#"<link rel="stylesheet" href="/embedded.css"><script src="/embedded.js" data-unavailable="{message}" data-demo="{demo}" data-save-error="{save_error}" data-error="{error}"></script></head>"#
            ),
        );
        Self { browser, embedded }
    }

    pub(super) fn asset(&self, route: &str) -> Option<(&'static str, &[u8])> {
        let (path, query) = route.split_once('?').unwrap_or((route, ""));
        Some(match path {
            "/" => {
                let html = if query.split('&').any(|pair| pair == "embedded=1") {
                    &self.embedded
                } else {
                    &self.browser
                };
                ("text/html; charset=utf-8", html.as_bytes())
            }
            concat!("/assets/", env!("PITCREW_PAINT_JS")) => (
                "text/javascript",
                include_bytes!(concat!(env!("OUT_DIR"), "/paint-entry.js")),
            ),
            concat!("/assets/", env!("PITCREW_PAINT_CSS")) => (
                "text/css",
                include_bytes!(concat!(
                    env!("CARGO_MANIFEST_DIR"),
                    "/../../../tools/PaintBoothHelper/web/assets/",
                    env!("PITCREW_PAINT_CSS")
                )),
            ),
            "/embedded.css" => ("text/css; charset=utf-8", include_bytes!("embedded.css")),
            "/embedded.js" => (
                "text/javascript; charset=utf-8",
                include_bytes!("embedded.js"),
            ),
            _ => return None,
        })
    }
}

/// Browsers associate their saved paint layers with the host and port. Reuse the
/// port from this Rust profile across app restarts, while keeping C#'s origin separate.
fn profile_listener(root: &std::path::Path) -> io::Result<TcpListener> {
    use std::fs;
    let file = root.join("preview-port");
    match fs::read_to_string(&file) {
        Ok(value) => {
            let port = value
                .trim()
                .parse::<u16>()
                .ok()
                .filter(|p| *p >= 1024)
                .ok_or_else(|| {
                    io::Error::new(
                        io::ErrorKind::InvalidData,
                        "Invalid PaintBooth preview port",
                    )
                })?;
            TcpListener::bind(("127.0.0.1", port))
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => {
            fs::create_dir_all(root)?;
            let listener = TcpListener::bind(("127.0.0.1", 0))?;
            let mut out = fs::OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(file)?;
            write!(out, "{}", listener.local_addr()?.port())?;
            Ok(listener)
        }
        Err(e) => Err(e),
    }
}

const POLICY: &str = "default-src 'none'; base-uri 'none'; object-src 'none'; frame-src 'none'; form-action 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; connect-src 'self'; worker-src 'self' blob:; font-src 'self' data:; media-src 'self' blob:";
const OFFLINE_STYLE: &str = "<style>#helperRow,#helperHelp,#acTexRow,#acTexHint,#slotInfo,#openGallery,#galleryOverlay,#siteBack,details:has(#galleryAccount){display:none!important}</style>";

impl Painter {
    pub(super) fn demo(language: &str, root: &std::path::Path) -> io::Result<Self> {
        Self::start(PainterModel::Demo, language, root)
    }

    pub(super) fn shared(
        livery: super::SharedLivery,
        language: &str,
        root: &std::path::Path,
    ) -> io::Result<Self> {
        Self::start(PainterModel::Shared(livery), language, root)
    }
    fn start(model: PainterModel, language: &str, root: &std::path::Path) -> io::Result<Self> {
        let language = match language {
            "nl" | "en" | "de" | "fr" | "it" | "es" | "pl" | "pt" | "ja" | "ko" | "ru" => language,
            _ => "en",
        };
        let html = include_str!("../../../../../tools/PaintBoothHelper/web/index.html")
            .replace(
                "<head>",
                &format!("<head><script src=\"/offline.js?lang={language}\"></script>"),
            )
            .replace("</head>", &format!("{OFFLINE_STYLE}</head>"));
        let shared_id = match &model {
            PainterModel::Shared(s) => Some(s.id),
            _ => None,
        };
        let view = Arc::new(View {
            model,
            html: EditorPage::new(html),
        });
        let slot = if shared_id.is_some() {
            &SHOWROOM
        } else {
            &DEMO
        };
        let mut host = slot
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        if host.as_ref().is_some_and(|h| h.root != root) {
            host.take();
        }
        let address = if let Some(host) = host.as_ref() {
            *host
                .view
                .write()
                .unwrap_or_else(std::sync::PoisonError::into_inner) = view;
            host.address
        } else {
            let listener = profile_listener(root)?;
            let address = listener.local_addr()?;
            let authority = address.to_string();
            let state = Arc::new(RwLock::new(view));
            let source = Arc::clone(&state);
            let closed = Arc::new(std::sync::atomic::AtomicBool::new(false));
            let stopped = closed.clone();
            thread::Builder::new()
                .name("paintbooth-preview".into())
                .spawn(move || {
                    for incoming in listener.incoming() {
                        let Ok(mut client) = incoming else {
                            break;
                        };
                        if stopped.load(std::sync::atomic::Ordering::Acquire) {
                            break;
                        }
                        let snapshot = Arc::clone(
                            &source
                                .read()
                                .unwrap_or_else(std::sync::PoisonError::into_inner),
                        );
                        let _ = serve(&mut client, &authority, &snapshot.model, &snapshot.html);
                    }
                })?;
            *host = Some(Host {
                root: root.to_path_buf(),
                closed,
                address,
                view: state,
            });
            address
        };
        let url = if let Some(id) = shared_id {
            format!("http://{address}/?nolib&livery={id}")
        } else {
            format!("http://{address}/?nolib")
        };
        Ok(Self { url })
    }

    pub(super) fn url(&self) -> String {
        self.url.clone()
    }
}

fn asset_path<'a>(head: &'a str, authority: &str) -> Option<&'a str> {
    let mut lines = head.split("\r\n");
    let mut request = lines.next()?.split(' ');
    if request.next()? != "GET" {
        return None;
    }
    let path = request.next()?;
    if !matches!(request.next()?, "HTTP/1.1" | "HTTP/1.0") || request.next().is_some() {
        return None;
    }
    let mut host_seen = false;
    for line in lines {
        if line.is_empty() {
            break;
        }
        let (name, value) = line.split_once(':')?;
        let value = value.trim();
        if name.eq_ignore_ascii_case("Host") {
            if host_seen || value != authority {
                return None;
            }
            host_seen = true;
        } else if name.eq_ignore_ascii_case("Origin") && value != format!("http://{authority}")
            || name.eq_ignore_ascii_case("Sec-Fetch-Site")
                && matches!(value, "cross-site" | "same-site")
            || name.eq_ignore_ascii_case("Transfer-Encoding")
            || name.eq_ignore_ascii_case("Content-Length") && value != "0"
        {
            return None;
        }
    }
    host_seen.then_some(path)
}

fn headers(client: &mut TcpStream, status: &str, kind: &str, len: u64) -> io::Result<()> {
    write!(client, "HTTP/1.1 {status}\r\nContent-Type: {kind}\r\nContent-Length: {len}\r\nContent-Security-Policy: {POLICY}\r\nX-Content-Type-Options: nosniff\r\nCross-Origin-Resource-Policy: same-origin\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n")
}

fn serve(
    client: &mut TcpStream,
    authority: &str,
    model: &PainterModel,
    html: &EditorPage,
) -> io::Result<()> {
    let deadline = Instant::now() + Duration::from_secs(2);
    client.set_write_timeout(Some(Duration::from_secs(3)))?;
    let mut head = [0; 16 * 1024];
    let mut n = 0;
    while n < head.len() {
        let Some(left) = deadline.checked_duration_since(Instant::now()) else {
            return Ok(());
        };
        client.set_read_timeout(Some(left))?;
        let got = client.read(&mut head[n..])?;
        if got == 0 {
            return Ok(());
        }
        n += got;
        if let Some(end) = head[..n].windows(4).position(|w| w == b"\r\n\r\n") {
            let Some(route) = std::str::from_utf8(&head[..end])
                .ok()
                .and_then(|h| asset_path(h, authority))
            else {
                return headers(client, "404 Not Found", "text/plain", 0);
            };
            if let Some((kind, bytes)) = html.asset(route) {
                headers(client, "200 OK", kind, bytes.len() as u64)?;
                return client.write_all(bytes);
            }
            let (kind, bytes): (&str, &[u8]) = match route.split('?').next() {
                Some("/offline.js") => ("text/javascript", include_bytes!("offline.js")),
                Some("/demo/paintbooth_demo_car.json") => (
                    "application/json",
                    web_asset!("demo/paintbooth_demo_car.json"),
                ),
                Some("/demo/paintbooth_demo_car.glb") => (
                    "model/gltf-binary",
                    web_asset!("demo/paintbooth_demo_car.glb"),
                ),
                Some(route) => {
                    if let PainterModel::Shared(s) = model {
                        if route == format!("/api/liveries/{}", s.id) {
                            headers(client, "200 OK", "application/json", s.details.len() as u64)?;
                            return client.write_all(&s.details);
                        }
                        let (file, kind) = if route == s.mesh_route {
                            (s.mesh.reopen()?, "model/gltf-binary")
                        } else if route == format!("/api/liveries/{}/project", s.id) {
                            (s.project.reopen()?, "application/octet-stream")
                        } else {
                            return headers(client, "404 Not Found", "text/plain", 0);
                        };
                        headers(client, "200 OK", kind, file.metadata()?.len())?;
                        io::copy(&mut std::io::BufReader::new(file), client)?;
                        return Ok(());
                    }
                    return headers(client, "404 Not Found", "text/plain", 0);
                }
                _ => return headers(client, "404 Not Found", "text/plain", 0),
            };
            headers(client, "200 OK", kind, bytes.len() as u64)?;
            return client.write_all(bytes);
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_desktop_request_enables_the_webview_controls() {
        let page = EditorPage::new("<head></head>".into());
        for path in [
            "/",
            "/?nolib",
            "/?embedded=0",
            "/?helper=embedded=1",
            "/?embedded=10",
        ] {
            assert_eq!(page.asset(path).unwrap().1, b"<head></head>");
        }
        for path in [
            "/?nolib&embedded=1",
            "/?nolib&livery=35&embedded=1",
            "/?helper=http://127.0.0.1:1234&embedded=1",
        ] {
            let html = std::str::from_utf8(page.asset(path).unwrap().1).unwrap();
            assert!(html.contains("src=\"/embedded.js\""));
            assert!(html.contains("href=\"/embedded.css\""));
        }
        assert_eq!(
            page.asset("/embedded.js").unwrap().1,
            include_bytes!("embedded.js")
        );
        assert_eq!(
            page.asset("/embedded.css").unwrap().1,
            include_bytes!("embedded.css")
        );
        assert!(page.asset("/../embedded.js").is_none());
    }

    fn get(address: &str, path: &str) -> (String, Vec<u8>) {
        let mut client = TcpStream::connect(address).unwrap();
        client
            .set_read_timeout(Some(Duration::from_secs(3)))
            .unwrap();
        write!(client, "GET {path} HTTP/1.1\r\nHost: {address}\r\n\r\n").unwrap();
        let mut bytes = Vec::new();
        client.read_to_end(&mut bytes).unwrap();
        let end = bytes.windows(4).position(|w| w == b"\r\n\r\n").unwrap();
        let body = bytes.split_off(end + 4);
        (String::from_utf8(bytes).unwrap(), body)
    }

    #[test]
    fn showroom_keeps_the_demo_open_with_separate_assets_until_the_profile_closes() {
        let dir = tempfile::tempdir().unwrap();
        let demo = Painter::demo("nl", dir.path()).unwrap();
        let again = Painter::demo("en", dir.path()).unwrap();
        assert_eq!(demo.url(), again.url());
        let room = dir.path().join("Showroom");
        let project = super::super::SharedLivery {
            id: 35,
            details: b"{}".to_vec(),
            mesh_route: "/api/ac/car/fixture.glb".into(),
            project: tempfile::NamedTempFile::new_in(&dir).unwrap(),
            mesh: tempfile::NamedTempFile::new_in(&dir).unwrap(),
        };
        let shared = Painter::shared(project, "en", &room).unwrap();
        let address = |root: &std::path::Path| {
            let port = std::fs::read_to_string(root.join("preview-port")).unwrap();
            format!("127.0.0.1:{port}")
        };
        let (demo_addr, shared_addr) = (address(dir.path()), address(&room));
        assert_ne!(demo_addr, shared_addr);
        assert!(shared.url().contains("livery=35"));
        let (head, bytes) = get(&demo_addr, "/demo/paintbooth_demo_car.glb");
        assert!(head.starts_with("HTTP/1.1 200 OK"));
        assert_eq!(bytes, web_asset!("demo/paintbooth_demo_car.glb"));
        assert_eq!(get(&shared_addr, "/api/liveries/35").1, b"{}");
        assert!(get(&demo_addr, "/api/liveries/35")
            .0
            .starts_with("HTTP/1.1 404"));
        let (head, bytes) = get(&demo_addr, "/?nolib&embedded=1");
        assert!(head.contains("script-src 'self'"));
        assert!(String::from_utf8(bytes).unwrap().contains("/embedded.js"));
        close_viewer();
        assert!(DEMO.lock().unwrap().is_none());
        assert!(SHOWROOM.lock().unwrap().is_none());
    }
}
