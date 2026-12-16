//! A single selected car, a single local origin, and a per-opening capability for installations.
//! Closing the editor or switching drivers revokes the capability before a game write can start.
mod apply;
use super::{
    game_ams2, game_bng,
    game_files::{self as fsx, err, Result},
    game_install, Game,
};
pub(crate) use apply::PaintProject;
use pitcrew_services::{
    game_server::paint_booth::{
        ac_library::AcLibrary, ams2_library::Ams2Library, host::PaintBoothHost, CarEntry,
    },
    phrases::L,
};
use serde_json::{json, Value};
use std::{
    fs,
    io::{Read, Write},
    net::{SocketAddr, TcpListener, TcpStream},
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
macro_rules! web {
    ($f:literal) => {
        include_bytes!(concat!("../../../../../tools/PaintBoothHelper/web/", $f))
    };
}
const BODY_MAX: usize = 384 << 20;
const HEADER_MAX: usize = 16 << 10;
const POLICY:&str="default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; connect-src 'self'; worker-src 'self' blob:; font-src 'self' data:; media-src 'self' blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
pub struct Editor {
    pub url: String,
    embedded: String,
    pub selection: Arc<Selection>,
    apply: Arc<apply::Mailbox>,
    addr: SocketAddr,
    live: Arc<AtomicBool>,
    worker: Option<JoinHandle<()>>,
}
impl Drop for Editor {
    fn drop(&mut self) {
        self.live.store(false, Ordering::Release);
        let _ = TcpStream::connect_timeout(&self.addr, Duration::from_millis(100));
        if let Some(h) = self.worker.take() {
            let _ = h.join();
        }
    }
}
#[derive(Clone, PartialEq)]
pub struct Selection {
    pub review: bool,
    pub game: Game,
    pub folder: PathBuf,
    pub car: CarEntry,
    pub profile: PathBuf,
    pub user: Option<PathBuf>,
}
impl Selection {
    fn host(&self) -> PaintBoothHost {
        PaintBoothHost::new(self.profile.to_string_lossy().into())
    }
    pub(super) fn name(&self) -> &'static str {
        match self.game {
            Game::Assetto => "ac",
            Game::Ams2 => "ams2",
            Game::BeamNg => "beamng",
            Game::Lmu => "lmu",
        }
    }
    fn prefix(&self) -> &'static str {
        match self.game {
            Game::Assetto => "/api/ac",
            Game::Ams2 => "/api",
            Game::BeamNg => "/api/bng",
            Game::Lmu => "/api/lmu",
        }
    }
}
struct Model {
    material: Option<String>,
    info: Value,
    glb: PathBuf,
}
struct LmuPending {
    tab: String,
    file: tempfile::NamedTempFile,
    created: Instant,
}
struct App {
    apply: Arc<apply::Mailbox>,
    s: Arc<Selection>,
    lmu_pending: Option<LmuPending>,
    model: Option<Model>,
    token: String,
    boot: String,
    html: super::server::EditorPage,
}
impl Editor {
    pub fn start(selection: Selection) -> Result<Self> {
        use ring::rand::{SecureRandom, SystemRandom};
        if selection.game == Game::Ams2 {
            game_ams2::check_keys(&selection.profile)?;
        }
        fs::create_dir_all(&selection.profile).map_err(err)?;
        let port = selection.profile.join("game-editor-port");
        let p = match fs::read_to_string(&port) {
            Ok(t) => t
                .trim()
                .parse::<u16>()
                .ok()
                .filter(|n| *n >= 1024)
                .ok_or("Invalid editor port")?,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => 0,
            Err(e) => return Err(err(e)),
        };
        let listener = TcpListener::bind(("127.0.0.1", p)).map_err(err)?;
        let addr = listener.local_addr().map_err(err)?;
        if p == 0 {
            fsx::atomic(&port, addr.port().to_string().as_bytes())?;
        }
        let mut bytes = [0u8; 32];
        SystemRandom::new().fill(&mut bytes).map_err(err)?;
        let token = bytes.iter().map(|b| format!("{b:02x}")).collect::<String>();
        SystemRandom::new().fill(&mut bytes).map_err(err)?;
        let key = bytes.iter().map(|b| format!("{b:02x}")).collect::<String>();
        let apply = Arc::new(apply::Mailbox::new(&selection, key));
        let html = String::from_utf8_lossy(web!("index.html"))
            .replace(
                "<head>",
                "<head><script src=\"/game.js\"></script><script defer src=\"/share.js\"></script>",
            )
            .replace(
                "</head>",
                "<style>#helperRow,#helperHelp,#siteBack{display:none!important}</style></head>",
            );
        let mut boot = format!(
            r#"try{{localStorage.setItem("pitcrew_lang",{});localStorage.setItem("lastGame",{});}}catch{{}}
const token=new URLSearchParams(location.hash.slice(1)).get("editor");
const paintTab=crypto.randomUUID();
const fetchLocal=window.fetch.bind(window);
window.fetch=(input,init)=>{{const url=new URL(input instanceof Request?input.url:input,location.href);if(url.origin===location.origin&&init?.method==="POST"){{const h=new Headers(init.headers);h.set("X-PitCrew-Paint",token||"");if(url.pathname.startsWith("/api/lmu/"))h.set("X-PitCrew-Tab",paintTab);return fetchLocal(input,{{...init,headers:h}});}}return fetchLocal(input,init);}};"#,
            json!(L::lang()),
            json!(selection.name())
        );
        boot.push_str(&format!(
            "\nconst paintSelection={};\n",
            json!({
                "game":selection.name(), "id":selection.car.id, "error":L::get("ui.gallery.error"),
                "review": selection.review,
                "reviewLabel": L::get("ui.gallery.review_paint"),
                "reviewHint": L::get("ui.gallery.review_hint")
            })
        ));
        boot.push_str(include_str!("game_editor/apply.js"));
        let selection = Arc::new(selection);
        let mut app = App {
            apply: apply.clone(),
            s: selection.clone(),
            lmu_pending: None,
            model: None,
            token: token.clone(),
            boot,
            html: super::server::EditorPage::new(html),
        };
        let url = format!("http://{addr}/?helper=http://{addr}#editor={token}");
        let live = Arc::new(AtomicBool::new(true));
        let active = live.clone();
        let worker = thread::Builder::new()
            .name("paintbooth-game".into())
            .spawn(move || {
                for stream in listener.incoming() {
                    let Ok(mut client) = stream else { break };
                    if !active.load(Ordering::Acquire) {
                        break;
                    }
                    let _ = app.serve(&mut client, addr, &active);
                }
            })
            .map_err(err)?;
        Ok(Self {
            embedded: format!("{url}&apply={}", apply.key),
            selection,
            apply,
            url,
            addr,
            live,
            worker: Some(worker),
        })
    }
}
enum Payload<'a> {
    Bytes(&'static str, &'a [u8]),
    Owned(&'static str, Vec<u8>),
    File(&'static str, PathBuf),
}
fn json_value(v: Value) -> Payload<'static> {
    Payload::Owned(
        "application/json",
        serde_json::to_vec(&v).unwrap_or_default(),
    )
}
impl App {
    fn model(&mut self, material: Option<&str>) -> Result<&Model> {
        if self
            .model
            .as_ref()
            .is_none_or(|m| m.material.as_deref() != material)
        {
            let root = self.s.folder.to_string_lossy();
            let car = &self.s.car;
            let (path, info) = match self.s.game {
                Game::Assetto => {
                    let (file, info) = AcLibrary::new(self.s.host())
                        .build_car(&root, &car.id, material)
                        .map_err(err)?;
                    (
                        file.into(),
                        serde_json::from_str(&info.to_json_string()).map_err(err)?,
                    )
                }
                Game::BeamNg => {
                    let (glb, info) = game_bng::model(&self.s.folder, car, material)?;
                    let p = self.s.profile.join("bng").join(format!("{}.glb", car.id));
                    fsx::atomic(&p, &glb)?;
                    (p, info)
                }
                Game::Ams2 => game_ams2::model(&self.s.profile, &self.s.folder, car)?,
                Game::Lmu => return Err("Use the LMU PSD template".into()),
            };
            self.model = Some(Model {
                material: material.map(str::to_owned),
                info,
                glb: path,
            });
        }
        Ok(self.model.as_ref().unwrap())
    }
    fn get(&mut self, route: &str) -> Result<Payload<'_>> {
        let (path, query) = route.split_once('?').unwrap_or((route, ""));
        match path {
            "/game.js" => return Ok(Payload::Bytes("text/javascript", self.boot.as_bytes())),
            "/share.js" => {
                return Ok(Payload::Bytes(
                    "text/javascript",
                    include_bytes!("share.js"),
                ))
            }
            _ if !path.starts_with("/api/") => {
                let (kind, bytes) = self.html.asset(route).ok_or("Unknown PaintBooth route")?;
                return Ok(Payload::Bytes(kind, bytes));
            }
            "/api/helper" => {
                return Ok(json_value(
                    json!({"name":"PitCrew PaintBooth helper","games":{self.s.name():{"found":true}}}),
                ))
            }
            _ => {}
        }
        let car = &self.s.car;
        let prefix = self.s.prefix();
        if path == format!("{prefix}/library") {
            return Ok(json_value(
                json!({"found":true,"keysReady":true,"dir":self.s.folder,"userDir":self.s.user,"cars":[{"id":car.id,"name":car.name,"folder":car.folder,"available":true}]}),
            ));
        }
        let base = format!("{prefix}/car/{}", car.id);
        let part = path.strip_prefix(&base).ok_or("Unknown PaintBooth route")?;
        let material = url::form_urlencoded::parse(query.as_bytes())
            .find(|(k, _)| k == "tex")
            .map(|(_, v)| v.into_owned());
        match part {
            "/info" => Ok(json_value(self.model(material.as_deref())?.info.clone())),
            ".glb" => Ok(Payload::File(
                "model/gltf-binary",
                self.model(material.as_deref())?.glb.clone(),
            )),
            "/template" if self.s.game == Game::Lmu => Ok(Payload::File(
                "application/octet-stream",
                fsx::child(
                    &self.s.folder,
                    &Path::new("Support/LiveryTemplates").join(&car.folder),
                )?,
            )),
            "/overrides" if self.s.game == Game::Ams2 => {
                let rows = Ams2Library::new(self.s.host())
                    .get_overrides(&self.s.folder.to_string_lossy(), &car.id)
                    .map_err(err)?
                    .iter()
                    .map(|v| serde_json::from_str(&v.to_json_string()).map_err(err))
                    .collect::<Result<Vec<Value>>>()?;
                Ok(json_value(json!(rows)))
            }
            _ if self.s.game == Game::Assetto && part.starts_with("/texture/") => {
                let n = url::form_urlencoded::parse(format!("n={}", &part[9..]).as_bytes())
                    .next()
                    .map(|(_, v)| v.into_owned())
                    .unwrap_or_default();
                if !fsx::leaf(&n) {
                    return Err("Invalid texture".into());
                }
                let bytes = AcLibrary::new(self.s.host())
                    .default_texture(&self.s.folder.to_string_lossy(), &car.id, &n, None)
                    .map_err(err)?
                    .ok_or("Missing texture")?;
                Ok(Payload::Owned("application/octet-stream", bytes))
            }
            _ if self.s.game == Game::Ams2
                && (part.starts_with("/livery/") || part.starts_with("/tex/")) =>
            {
                let info = self.model(None)?.info.clone();
                Ok(Payload::Owned(
                    "application/octet-stream",
                    game_ams2::texture(&self.s.profile, &self.s.folder, &self.s.car, &info, part)?,
                ))
            }
            _ => Err("Unknown PaintBooth route".into()),
        }
    }
    fn install(&mut self, data: Value, tab: Option<&str>) -> Result<Value> {
        if self.s.game != Game::Lmu {
            let info = self.model.as_ref().map(|m| &m.info).unwrap_or(&Value::Null);
            return game_install::run(
                self.s.game,
                &self.s.profile,
                &self.s.folder,
                &self.s.car,
                self.s.user.as_deref(),
                info,
                &data,
            );
        }
        // The original painter sends these ~64 MB textures as two sequential requests.
        // Keep the first on disk so an interrupted export changes neither showroom file.
        let tab = tab
            .filter(|id| id.len() == 36 && id.bytes().all(|b| b.is_ascii_hexdigit() || b == b'-'))
            .ok_or("Missing paint export tab")?;
        let mut files = fsx::files(&data, 2, &["tga"])?;
        drop(data);
        if files.len() != 1 {
            return Err("Expected one showroom texture per request".into());
        }
        let (name, bytes) = files.pop().unwrap();
        if self
            .lmu_pending
            .as_ref()
            .is_some_and(|p| p.created.elapsed() > Duration::from_secs(120))
        {
            self.lmu_pending = None;
        }
        match name.as_str() {
            "customskin.tga" => {
                if self.lmu_pending.is_some() {
                    return Err("Another showroom export is still pending".into());
                }
                let mut file = tempfile::NamedTempFile::new_in(&self.s.profile).map_err(err)?;
                file.write_all(&bytes).map_err(err)?;
                self.lmu_pending = Some(LmuPending {
                    tab: tab.into(),
                    file,
                    created: Instant::now(),
                });
                Ok(json!({"ok":true,"pending":true}))
            }
            "customskin_region.tga" => {
                if self.lmu_pending.as_ref().is_none_or(|p| p.tab != tab) {
                    return Err("Missing matching showroom texture".into());
                }
                let first = self.lmu_pending.take().unwrap();
                let paint = fsx::read_bounded(first.file.path(), BODY_MAX)?;
                game_install::lmu_pair(
                    &self.s.profile,
                    &self.s.folder,
                    vec![("customskin.tga".into(), paint), (name, bytes)],
                )
            }
            _ => Err("Unknown showroom texture".into()),
        }
    }
    fn serve(&mut self, client: &mut TcpStream, addr: SocketAddr, live: &AtomicBool) -> Result<()> {
        client
            .set_read_timeout(Some(Duration::from_millis(300)))
            .map_err(err)?;
        client
            .set_write_timeout(Some(Duration::from_secs(3)))
            .map_err(err)?;
        let mut buffer = Vec::new();
        let mut temp = [0; 8192];
        let mut until = Instant::now() + Duration::from_secs(3);
        let read = |s: &mut TcpStream, d: &mut [u8], end| -> Result<usize> {
            loop {
                if !live.load(Ordering::Acquire) || Instant::now() >= end {
                    return Err("Closed".into());
                }
                match s.read(d) {
                    Ok(n) => return Ok(n),
                    Err(e)
                        if matches!(
                            e.kind(),
                            std::io::ErrorKind::TimedOut | std::io::ErrorKind::WouldBlock
                        ) => {}
                    Err(e) => return Err(err(e)),
                }
            }
        };
        let end = loop {
            let n = read(client, &mut temp, until)?;
            if n == 0 {
                return Ok(());
            }
            buffer.extend(&temp[..n]);
            if let Some(i) = buffer.windows(4).position(|w| w == b"\r\n\r\n") {
                break i;
            }
            if buffer.len() >= HEADER_MAX {
                return Ok(());
            }
        };
        if end > HEADER_MAX {
            return Ok(());
        }
        let mut headers = std::str::from_utf8(&buffer[..end])
            .map_err(err)?
            .split("\r\n");
        let mut words = headers.next().unwrap_or("").split(' ');
        let method = words.next().unwrap_or("");
        let route = words.next().unwrap_or("").to_owned();
        if !matches!(words.next(), Some("HTTP/1.1" | "HTTP/1.0"))
            || words.next().is_some()
            || !route.starts_with('/')
            || route.starts_with("//")
        {
            return Ok(());
        }
        let mut h = std::collections::HashMap::new();
        for row in headers {
            let (k, v) = row.split_once(':').ok_or("Invalid HTTP header")?;
            if h.insert(k.to_lowercase(), v.trim()).is_some() {
                return Ok(());
            }
        }
        let host = addr.to_string();
        let origin = format!("http://{addr}");
        let allowed = h.get("host") == Some(&host.as_str())
            && h.get("origin").is_none_or(|v| *v == origin)
            && !h.contains_key("transfer-encoding")
            && !matches!(h.get("sec-fetch-site"), Some(&"cross-site" | &"same-site"));
        let unread = h
            .get("content-length")
            .and_then(|v| v.parse::<usize>().ok())
            .unwrap_or_default()
            .saturating_sub(buffer.len() - end - 4);
        if !allowed {
            return denied(client, unread, "Origin");
        }
        let response = match method {
            "GET" => self.get(&route),
            "POST" if route == "/api/gallery/review" => {
                let length = h
                    .get("content-length")
                    .and_then(|v| v.parse::<usize>().ok())
                    .unwrap_or_default();
                let first = &buffer[end + 4..];
                if !self.s.review
                    || !self.apply.accepts_draft()
                    || h.get("origin") != Some(&origin.as_str())
                    || h.get("x-pitcrew-paint") != Some(&self.token.as_str())
                    || h.get("x-pitcrew-apply") != Some(&self.apply.key.as_str())
                    || h.get("content-type") != Some(&"application/zip")
                    || !(22..=150 * 1024 * 1024).contains(&length)
                    || first.len() > length
                {
                    return denied(client, unread, "Invalid livery review");
                }
                // Stream one bounded package into a private, auto-deleted file.
                // The webview receives no account credentials and cannot publish.
                let mut file = tempfile::NamedTempFile::new().map_err(err)?;
                file.write_all(first).map_err(err)?;
                let mut remaining = length - first.len();
                until = Instant::now() + Duration::from_secs(40);
                while remaining > 0 {
                    let limit = remaining.min(temp.len());
                    let n = read(client, &mut temp[..limit], until)?;
                    if n == 0 {
                        return Ok(());
                    }
                    file.write_all(&temp[..n]).map_err(err)?;
                    remaining -= n;
                }
                if !live.load(Ordering::Acquire) {
                    return Ok(());
                }
                self.apply
                    .submit_draft(file)
                    .map(|_| json_value(json!({"ok":true})))
            }
            "POST" if matches!(route.as_str(), "/api/gallery/ready" | "/api/gallery/idle") => {
                if h.get("origin") != Some(&origin.as_str())
                    || h.get("x-pitcrew-paint") != Some(&self.token.as_str())
                    || h.get("x-pitcrew-apply") != Some(&self.apply.key.as_str())
                    || h.get("content-length").is_some_and(|v| *v != "0")
                    || !live.load(Ordering::Acquire)
                {
                    return denied(client, unread, "Invalid editor capability");
                }
                return self.apply.receive(client, route == "/api/gallery/ready");
            }
            "POST"
                if route == format!("{}/car/{}/install", self.s.prefix(), self.s.car.id)
                    && h.get("origin") == Some(&origin.as_str())
                    && h.get("x-pitcrew-paint") == Some(&self.token.as_str())
                    && h.get("content-type")
                        .is_some_and(|s| s.split(';').next() == Some("application/json")) =>
            {
                let length = h
                    .get("content-length")
                    .and_then(|v| v.parse::<usize>().ok())
                    .filter(|n| *n > 0 && *n <= BODY_MAX)
                    .ok_or("Invalid body length")?;
                let tab = h.get("x-pitcrew-tab").map(|v| v.to_string());
                let mut bytes = buffer.split_off(end + 4);
                until = Instant::now() + Duration::from_secs(40);
                while bytes.len() < length {
                    let n = read(client, &mut temp, until)?;
                    if n == 0 {
                        return Ok(());
                    }
                    bytes.extend(&temp[..n]);
                }
                if bytes.len() != length {
                    return Ok(());
                }
                let data = serde_json::from_slice(&bytes).map_err(err)?;
                drop(bytes);
                if !live.load(Ordering::Acquire) {
                    return Ok(());
                }
                self.install(data, tab.as_deref()).map(json_value)
            }
            _ => return denied(client, unread, "No installation selected"),
        };
        match response {
            Ok(payload) => send(client, "200 OK", payload),
            Err(e) => send(client, "400 Bad Request", json_value(json!({"error":e}))),
        }
    }
}
// Give browsers the complete rejection even when the request body was still
// arriving. Dropping a TCP socket with unread data can reset the response.
fn denied(client: &mut TcpStream, unread: usize, why: &str) -> Result<()> {
    send(client, "403 Forbidden", json_value(json!({"error":why})))?;
    client.shutdown(std::net::Shutdown::Write).map_err(err)?;
    if unread != 0 {
        client
            .set_read_timeout(Some(Duration::from_millis(150)))
            .map_err(err)?;
        let mut tail = [0u8; 8192];
        let _ = client.read(&mut tail[..unread.min(8192)]);
    }
    Ok(())
}
fn send(s: &mut TcpStream, status: &str, p: Payload) -> Result<()> {
    let (kind, len) = match &p {
        Payload::Bytes(k, b) => (*k, b.len() as u64),
        Payload::Owned(k, b) => (*k, b.len() as u64),
        Payload::File(k, p) => (*k, p.metadata().map_err(err)?.len()),
    };
    write!(s,"HTTP/1.1 {status}\r\nContent-Type: {kind}\r\nContent-Length: {len}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: {POLICY}\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n").map_err(err)?;
    match p {
        Payload::Bytes(_, b) => s.write_all(b).map_err(err),
        Payload::Owned(_, b) => s.write_all(&b).map_err(err),
        Payload::File(_, p) => std::io::copy(&mut fs::File::open(p).map_err(err)?, s)
            .map(|_| ())
            .map_err(err),
    }
}
