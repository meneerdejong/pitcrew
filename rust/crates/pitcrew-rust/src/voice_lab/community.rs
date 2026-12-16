use super::dataset::{atomic, language, LANGS};
use pitcrew_services::api::PitCrewApiClient;
use reqwest::{
    blocking::{
        multipart::{Form, Part},
        Client, RequestBuilder, Response,
    },
    redirect::Policy,
};
use serde::Deserialize;
use std::{
    collections::BTreeMap,
    fs,
    io::{self, Read, Write},
    path::{Path, PathBuf},
    time::Duration,
};

const MODEL: u64 = 130 * 1024 * 1024;
const CONFIG: u64 = 256 * 1024;
const SAMPLE: u64 = 4 * 1024 * 1024;
fn error(s: &str) -> io::Error {
    io::Error::other(s.to_owned())
}
#[derive(Clone, Deserialize)]
pub struct Card {
    pub id: i32,
    pub language: String,
    pub name: String,
    #[serde(default)]
    pub maker: Option<String>,
    #[serde(default)]
    pub description: Option<String>,
    #[serde(default)]
    pub minutes: Option<f64>,
    pub status: String,
    #[serde(default)]
    pub review_note: Option<String>,
    #[serde(default)]
    pub is_mine: bool,
    #[serde(default)]
    pub downloads: u64,
}

impl Card {
    pub fn local_id(&self) -> Option<String> {
        (self.id > 0 && LANGS.iter().any(|l| l.0 == self.language)).then(|| {
            format!(
                "{}-community_{}-medium",
                language(&self.language).2,
                self.id
            )
        })
    }
}
pub type Counts = BTreeMap<String, u32>;

pub struct Remote {
    client: Client,
    base: String,
    token: Option<String>,
}
impl Remote {
    pub fn connect(api: &PitCrewApiClient) -> impl FnOnce() -> io::Result<Self> + Send + 'static {
        let base = api.base_url();
        let auth = api
            .capability_auth()
            .filter(|a| a.base_url == base.trim_end_matches('/') && Some(a.user) == api.user_id());
        move || {
            if std::env::var_os("PITCREW_OFFLINE").is_some() {
                return Err(error(&super::t("community_offline")));
            }
            Self::new(&base, auth.map(|a| a.token.clone()))
        }
    }
    fn new(base: &str, token: Option<String>) -> io::Result<Self> {
        let url = url::Url::parse(base).map_err(|_| error("HTTPS"))?;
        if (url.scheme() != "https"
            && !(cfg!(test) && url.scheme() == "http" && url.host_str() == Some("127.0.0.1")))
            || !url.username().is_empty()
            || url.password().is_some()
        {
            return Err(error("HTTPS"));
        }
        let client = Client::builder()
            .connect_timeout(Duration::from_secs(8))
            .timeout(Duration::from_secs(1200))
            .redirect(Policy::none())
            .build()
            .map_err(|_| error("HTTP"))?;
        Ok(Self {
            client,
            base: format!("{}/api/community-voices", base.trim_end_matches('/')),
            token,
        })
    }
    fn req(&self, method: reqwest::Method, path: &str) -> RequestBuilder {
        let r = self.client.request(method, format!("{}{path}", self.base));
        if let Some(token) = &self.token {
            r.bearer_auth(token)
        } else {
            r
        }
    }
    fn send(&self, r: RequestBuilder) -> io::Result<Response> {
        let response = r.send().map_err(|_| error("HTTP"))?;
        if !response.status().is_success() {
            Err(error(&format!("HTTP {}", response.status().as_u16())))
        } else {
            Ok(response)
        }
    }
    pub fn counts(&self) -> io::Result<Counts> {
        #[derive(Deserialize)]
        struct Summary {
            languages: Counts,
        }
        let reply = self.send(
            self.req(reqwest::Method::GET, "/languages")
                .timeout(Duration::from_secs(12)),
        )?;
        let summary: Summary = serde_json::from_reader(reply.take(65536))?;
        Ok(summary.languages)
    }
    pub fn list(&self, lang: &str, mine: bool) -> io::Result<Vec<Card>> {
        if mine && self.token.is_none() {
            return Err(error("login"));
        }
        let mut r = self.req(reqwest::Method::GET, if mine { "/mine" } else { "" });
        if !mine {
            r = r.query(&[("language", lang)]);
        }
        let reply = self.send(r.timeout(Duration::from_secs(12)))?;
        #[derive(Deserialize)]
        struct List {
            voices: Vec<Card>,
        }
        let list: List = serde_json::from_reader(reply.take(2 * 1024 * 1024))?;
        Ok(list
            .voices
            .into_iter()
            .filter(|v| v.id > 0 && (mine || (v.language == lang && v.status == "approved")))
            .collect())
    }
    fn get(&self, id: i32, kind: &str, limit: u64, out: &mut impl Write) -> io::Result<()> {
        let reply = self.send(self.req(reqwest::Method::GET, &format!("/{id}/{kind}")))?;
        if reply.content_length().is_some_and(|s| s > limit)
            || io::copy(&mut reply.take(limit + 1), out)? > limit
        {
            Err(error("size"))
        } else {
            Ok(())
        }
    }
    pub fn sample(&self, id: i32, dir: &Path) -> io::Result<PathBuf> {
        let mut buf = Vec::new();
        self.get(id, "sample", SAMPLE, &mut buf)?;
        let _ = hound::WavReader::new(std::io::Cursor::new(&buf)).map_err(io::Error::other)?;
        let file = dir.join(format!("community-{id}.wav"));
        atomic(&file, &buf)?;
        Ok(file)
    }
    pub fn install(&self, card: &Card, dir: &Path) -> io::Result<PathBuf> {
        let id = card.local_id().ok_or_else(|| error("language"))?;
        let mut json = Vec::new();
        self.get(card.id, "config", CONFIG, &mut json)?;
        let mut conf: serde_json::Value = serde_json::from_slice(&json)?;
        if !conf["phoneme_id_map"].is_object()
            || !conf["audio"]["sample_rate"].is_number()
            || !conf["espeak"]["voice"].is_string()
        {
            return Err(error("Piper config"));
        }
        conf["pitcrew"] =
            serde_json::json!({"name":card.name,"community_id":card.id,"maker":card.maker});
        fs::create_dir_all(dir)?;
        let mut model = tempfile::NamedTempFile::new_in(dir)?;
        self.get(card.id, "model", MODEL, &mut model)?;
        if model.as_file().metadata()?.len() < 16 {
            return Err(error("ONNX"));
        }
        model.as_file().sync_all()?;
        let path = dir.join(format!("{id}.onnx"));
        atomic(
            &dir.join(format!("{id}.onnx.json")),
            &serde_json::to_vec(&conf)?,
        )?;
        model.persist(&path).map_err(|e| e.error)?;
        Ok(path)
    }
    pub fn delete(&self, id: i32) -> io::Result<()> {
        if self.token.is_none() {
            return Err(error("login"));
        }
        self.send(self.req(reqwest::Method::DELETE, &format!("/{id}")))?;
        Ok(())
    }
    pub fn share(&self, s: Share) -> io::Result<()> {
        if !s.consent || self.token.is_none() {
            return Err(error("consent"));
        }
        let file = |path: &Path, limit: u64, name: &str| {
            let f = fs::File::open(path)?;
            let len = f.metadata()?.len();
            if len == 0 || len > limit {
                return Err(error("size"));
            }
            Ok(Part::reader_with_length(f, len).file_name(name.to_owned()))
        };
        let config = s.model.with_extension("onnx.json");
        let body = Form::new()
            .text("name", s.name)
            .text("description", s.description)
            .text("language", s.language)
            .text("consent", "yes")
            .text("consent_version", "2026-10-29")
            .text("lines", s.lines.to_string())
            .text("minutes", format!("{:.1}", s.minutes))
            .part("model", file(&s.model, MODEL, "voice.onnx")?)
            .part("config", file(&config, CONFIG, "voice.onnx.json")?)
            .part("sample", file(&s.sample, SAMPLE, "sample.wav")?);
        let reply = self.send(self.req(reqwest::Method::POST, "").multipart(body))?;
        let v: serde_json::Value = serde_json::from_reader(reply.take(4096))?;
        if v["id"].as_i64().is_some() {
            Ok(())
        } else {
            Err(error("id"))
        }
    }
}
pub struct Share {
    pub consent: bool,
    pub model: PathBuf,
    pub sample: PathBuf,
    pub name: String,
    pub description: String,
    pub language: String,
    pub lines: usize,
    pub minutes: f64,
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        io::{BufRead, BufReader},
        net::TcpListener,
        thread,
    };
    fn fixture(answer: &'static str) -> (String, thread::JoinHandle<Vec<u8>>) {
        let s = TcpListener::bind("127.0.0.1:0").unwrap();
        s.set_nonblocking(true).unwrap();
        let url = format!("http://{}", s.local_addr().unwrap());
        let handle = thread::spawn(move || {
            let until = std::time::Instant::now() + Duration::from_secs(8);
            let mut socket = loop {
                match s.accept() {
                    Ok((s, _)) => break s,
                    Err(e)
                        if e.kind() == io::ErrorKind::WouldBlock
                            && std::time::Instant::now() < until =>
                    {
                        thread::sleep(Duration::from_millis(5))
                    }
                    Err(e) => panic!("{e}"),
                }
            };
            socket.set_nonblocking(false).unwrap();
            socket
                .set_read_timeout(Some(Duration::from_secs(4)))
                .unwrap();
            let mut input = BufReader::new(socket.try_clone().unwrap());
            let mut raw = Vec::new();
            let mut size = 0;
            loop {
                let mut line = String::new();
                assert_ne!(input.read_line(&mut line).unwrap(), 0);
                if let Some((_, v)) = line
                    .split_once(':')
                    .filter(|(k, _)| k.eq_ignore_ascii_case("content-length"))
                {
                    size = v.trim().parse().unwrap();
                }
                raw.extend(line.as_bytes());
                if line == "\r\n" {
                    break;
                }
                assert!(raw.len() < 16000);
            }
            assert!(size < 32768);
            let mut data = vec![0; size];
            input.read_exact(&mut data).unwrap();
            raw.extend(data);
            write!(socket,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",answer.len(),answer).unwrap();
            raw
        });
        (url, handle)
    }
    #[test]
    fn consent_gates_files_and_loopback_submission_contains_only_release_artifacts() {
        let d = tempfile::tempdir().unwrap();
        let model = d.path().join("own.onnx");
        fs::write(&model, b"model-fixture").unwrap();
        fs::write(model.with_extension("onnx.json"), b"config-fixture").unwrap();
        fs::write(d.path().join("sample.wav"), b"rendered-fixture").unwrap();
        fs::create_dir(d.path().join("takes")).unwrap();
        fs::write(d.path().join("takes/private.wav"), b"private-recording").unwrap();
        let share = |consent| Share {
            consent,
            model: model.clone(),
            sample: d.path().join("sample.wav"),
            name: "Demo".into(),
            description: String::new(),
            language: "en".into(),
            lines: 321,
            minutes: 12.3,
        };
        let (url, server) = fixture(r#"{"success":true,"id":18}"#);
        let client = Remote::new(&url, Some("loopback-fixture".into())).unwrap();
        assert!(client.share(share(false)).is_err());
        assert!(Remote::new(&url, None).unwrap().share(share(true)).is_err());
        client.share(share(true)).unwrap();
        let request = String::from_utf8(server.join().unwrap()).unwrap();
        assert!(request.starts_with("POST /api/community-voices HTTP/1.1"));
        for field in [
            "model",
            "config",
            "sample",
            "consent",
            "consent_version",
            "minutes",
            "lines",
        ] {
            assert!(request.contains(&format!("name=\"{field}\"")));
        }
        for value in [
            "2026-10-29",
            "model-fixture",
            "config-fixture",
            "rendered-fixture",
        ] {
            assert!(request.contains(value));
        }
        assert!(!request.contains("private-recording"));
        assert!(!request.contains("private.wav"));
    }
    #[test]
    fn language_board_and_private_list_use_separate_routes() {
        let (url, server) = fixture(r#"{"languages":{"en":2,"nl":1}}"#);
        let counts = Remote::new(&url, None).unwrap().counts().unwrap();
        assert_eq!(counts.get("nl"), Some(&1));
        assert!(server
            .join()
            .unwrap()
            .starts_with(b"GET /api/community-voices/languages "));
        let (url, server) = fixture(
            r#"{"voices":[{"id":7,"name":"Voice","language":"nl","status":"pending","is_mine":true,"minutes":2.5,"description":"Demo"}]}"#,
        );
        assert!(Remote::new(&url, None).unwrap().list("en", true).is_err());
        let cards = Remote::new(&url, Some("fixture".into()))
            .unwrap()
            .list("en", true)
            .unwrap();
        assert_eq!(
            cards[0].local_id().as_deref(),
            Some("nl_NL-community_7-medium")
        );
        assert_eq!(cards[0].description.as_deref(), Some("Demo"));
        assert_eq!(cards[0].minutes, Some(2.5));
        assert!(server
            .join()
            .unwrap()
            .starts_with(b"GET /api/community-voices/mine "));
    }
    #[test]
    fn community_list_and_own_delete_follow_server_paths() {
        let (url, server) = fixture(
            r#"{"voices":[{"id":7,"name":"Voice","language":"nl","status":"approved","is_mine":true}]}"#,
        );
        let v = Remote::new(&url, None).unwrap().list("nl", false).unwrap();
        assert_eq!(v[0].name, "Voice");
        assert!(server
            .join()
            .unwrap()
            .starts_with(b"GET /api/community-voices?language=nl "));
        let (url, server) = fixture("{}");
        Remote::new(&url, Some("fixture".into()))
            .unwrap()
            .delete(7)
            .unwrap();
        assert!(server
            .join()
            .unwrap()
            .starts_with(b"DELETE /api/community-voices/7 "));
    }
}
