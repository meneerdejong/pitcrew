//! One explicit gallery selection for the loaded local car. Neither the gallery
//! login nor the model leaves its owner. The external editor has no receive key.
use super::{err, Editor, Result, Selection, L, POLICY};
use crate::paint::PaintDraft;
use base64::{engine::general_purpose::STANDARD, Engine};
use serde_json::json;
use std::{
    io::{Seek, Write},
    net::TcpStream,
    sync::{atomic::Ordering, Mutex},
    time::{Duration, Instant},
};

pub(crate) struct PaintProject {
    pub id: i32,
    pub game: String,
    pub car_id: String,
    pub title: String,
    pub project: tempfile::NamedTempFile,
}

#[derive(Default)]
struct State {
    ready: bool,
    draft: Option<PaintDraft>,
    pending: Option<(Instant, PaintProject)>,
}

pub(super) struct Mailbox {
    game: &'static str,
    car: String,
    pub(super) key: String,
    state: Mutex<State>,
}
const EXPIRES: Duration = Duration::from_secs(60);

impl Editor {
    /// This URL is sent only to the retained desktop view over its private pipe.
    pub fn embedded_url(&self) -> &str {
        &self.embedded
    }

    pub fn take_draft(&self) -> Option<PaintDraft> {
        self.apply.state.lock().ok()?.draft.take()
    }

    pub fn car(&self) -> Option<(&str, &str)> {
        let mailbox = &self.apply;
        (self.live.load(Ordering::Acquire) && mailbox.state.lock().ok()?.ready)
            .then_some((mailbox.game, &mailbox.car))
    }

    pub fn apply(&self, project: PaintProject) -> Result<()> {
        let mailbox = &self.apply;
        let mut state = mailbox
            .state
            .lock()
            .map_err(|_| L::get("ui.gallery.error"))?;
        if !self.live.load(Ordering::Acquire)
            || !state.ready
            || project.id <= 0
            || project.game != mailbox.game
            || project.car_id != mailbox.car
            || state
                .pending
                .as_ref()
                .is_some_and(|(t, _)| t.elapsed() < EXPIRES)
        {
            return Err(L::get("ui.gallery.error"));
        }
        state.pending = Some((Instant::now(), project));
        Ok(())
    }
}

impl Mailbox {
    pub(super) fn new(s: &Selection, key: String) -> Self {
        Self {
            game: s.name(),
            car: s.car.id.clone(),
            key,
            state: Mutex::default(),
        }
    }

    pub(super) fn accepts_draft(&self) -> bool {
        self.state
            .lock()
            .is_ok_and(|s| s.ready && s.draft.is_none())
    }

    pub(super) fn submit_draft(&self, file: tempfile::NamedTempFile) -> Result<()> {
        let mut state = self.state.lock().map_err(err)?;
        if !state.ready || state.draft.is_some() {
            return Err(L::get("ui.gallery.draft_pending"));
        }
        state.draft = Some(PaintDraft {
            game: self.game.to_owned(),
            car_id: self.car.clone(),
            file,
        });
        Ok(())
    }

    pub(super) fn receive(&self, stream: &mut TcpStream, ready: bool) -> Result<()> {
        let pending = {
            let mut state = self.state.lock().map_err(err)?;
            state.ready = ready;
            state
                .pending
                .take()
                .filter(|(t, _)| ready && t.elapsed() < EXPIRES)
        };
        let Some((_, mut selected)) = pending else {
            return stream.write_all(b"HTTP/1.1 204 No Content\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n").map_err(err);
        };
        // One response per project. Keep the bounded metadata out of the paint
        // stream and encode it to avoid putting remote text into HTTP headers.
        let details = json!({
            "id":selected.id, "game":self.game, "car_id":self.car, "has_mesh":false,
            "title":selected.title.chars().take(200).collect::<String>(), "username":""
        });
        let info = STANDARD.encode(details.to_string());
        let file = selected.project.as_file_mut();
        file.rewind().map_err(err)?;
        let len = file.metadata().map_err(err)?.len();
        write!(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {len}\r\nX-PitCrew-Livery: {info}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nContent-Security-Policy: {POLICY}\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n").map_err(err)?;
        std::io::copy(file, stream).map(|_| ()).map_err(err)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::paint::Game;
    use pitcrew_services::game_server::paint_booth::CarEntry;
    use std::{fs, path::Path};

    fn editor(root: &Path) -> Editor {
        crate::resources::initialize_tool_language("en");
        let folder = root.join("ac");
        let car = folder.join("content/cars/racer");
        fs::create_dir_all(car.join("skins")).unwrap();
        fs::write(
            car.join("racer.kn5"),
            include_bytes!(
                "../../../../pitcrew-services/src/game_server/paint_booth/testdata/triangle.kn5"
            ),
        )
        .unwrap();
        Editor::start(Selection {
            review: true,
            game: Game::Assetto,
            folder,
            profile: root.join("profile"),
            user: None,
            car: CarEntry {
                id: "racer".into(),
                folder: "racer".into(),
                name: "Racer".into(),
                available: true,
            },
        })
        .unwrap()
    }
    fn project() -> PaintProject {
        let mut project = tempfile::NamedTempFile::new().unwrap();
        let data = "H4sIAAAAAAAC//vPwfEfANDtiRQEAAAA";
        let value = json!({"v":1,"paint":{"v":2,"w":1,"h":1,"activeId":42,"baseFlat":true,"maskUsed":false,"mask":data,
            "layers":[{"id":42,"name":"Fixture layer","visible":true,"opacity":1,"base":true,"data":data}]}});
        serde_json::to_writer(&mut project, &value).unwrap();
        PaintProject {
            id: 7,
            game: "ac".into(),
            car_id: "racer".into(),
            title: "Rood 日本\r\nTest".into(),
            project,
        }
    }

    #[test]
    fn only_the_embedded_view_receives_the_matching_paint_once() {
        let root = tempfile::tempdir().unwrap();
        let e = editor(root.path());
        let ordinary = e.url.split_once("#editor=").unwrap().1;
        assert!(!e.url.contains("apply="));
        let embedded = e.embedded_url();
        let key = embedded.split_once("&apply=").unwrap().1;
        assert_ne!(ordinary, key);
        let origin = format!("http://{}", e.addr);
        let client = reqwest::blocking::Client::builder()
            .no_proxy()
            .timeout(Duration::from_secs(3))
            .build()
            .unwrap();
        let receive = |route: &str, origin_header: &str, capability: &str| {
            client
                .post(format!("{origin}/api/gallery/{route}"))
                .header("Origin", origin_header)
                .header("X-PitCrew-Paint", ordinary)
                .header("X-PitCrew-Apply", capability)
                .send()
                .unwrap()
        };
        assert_eq!(e.car(), None);
        assert!(e.apply(project()).is_err());
        assert_eq!(receive("ready", "http://example.test", key).status(), 403);
        assert_eq!(receive("ready", &origin, ordinary).status(), 403);
        assert_eq!(e.car(), None);
        assert_eq!(receive("ready", &origin, key).status(), 204);
        assert_eq!(e.car(), Some(("ac", "racer")));
        let review = |key: &str, content: &str| {
            client
                .post(format!("{origin}/api/gallery/review"))
                .header("Origin", &origin)
                .header("X-PitCrew-Paint", ordinary)
                .header("X-PitCrew-Apply", key)
                .header("Content-Type", content)
                .body(vec![7u8; 50000])
                .send()
                .unwrap()
                .status()
        };
        assert_eq!(review(ordinary, "application/zip"), 403);
        assert_eq!(review(key, "text/plain"), 403);
        assert!(e.take_draft().is_none());
        assert_eq!(review(key, "application/zip"), 200);
        assert_eq!(review(key, "application/zip"), 403);
        let draft = e.take_draft().unwrap();
        assert_eq!(draft.game, "ac");
        assert_eq!(draft.car_id, "racer");
        let path = draft.file.path().to_owned();
        assert_eq!(fs::read(&path).unwrap(), vec![7u8; 50000]);
        drop(draft);
        assert!(!path.exists());
        let mut other = project();
        other.car_id = "Racer".into();
        assert!(e.apply(other).is_err());
        let mut other = project();
        other.game = "ams2".into();
        assert!(e.apply(other).is_err());
        let p = project();
        let file = p.project.path().to_owned();
        e.apply(p).unwrap();
        assert!(e.apply(project()).is_err());
        assert_eq!(receive("ready", &origin, ordinary).status(), 403);
        let result = receive("ready", &origin, key);
        assert_eq!(result.status(), 200);
        let raw = STANDARD
            .decode(result.headers()["X-PitCrew-Livery"].as_bytes())
            .unwrap();
        let details: serde_json::Value = serde_json::from_slice(&raw).unwrap();
        assert_eq!(details["title"], "Rood 日本\r\nTest");
        assert_eq!(details["has_mesh"], false);
        assert_eq!(
            result.json::<serde_json::Value>().unwrap()["paint"]["layers"][0]["id"],
            42
        );
        assert_eq!(receive("ready", &origin, key).status(), 204);
        assert!(!file.exists());
        e.apply(project()).unwrap();
        assert_eq!(receive("idle", &origin, key).status(), 204);
        assert!(e.car().is_none());
        assert_eq!(receive("ready", &origin, key).status(), 204);
        e.apply(project()).unwrap();
        e.apply.state.lock().unwrap().pending.as_mut().unwrap().0 = Instant::now() - EXPIRES;
        assert_eq!(receive("ready", &origin, key).status(), 204);
    }

    #[test]
    #[ignore = "requires local Playwright and Chromium (software WebGL)"]
    fn embedded_webgl_applies_editable_paint_without_installing_or_downloading_a_model() {
        let temp = tempfile::tempdir().unwrap();
        let e = editor(temp.path());
        let mut browser = std::process::Command::new("node")
            .args(["-e", include_str!("apply_test.cjs")])
            .env("PITCREW_PAINT_FIXTURE_URL", e.embedded_url())
            .spawn()
            .unwrap();
        let deadline = Instant::now() + Duration::from_secs(30);
        while e.car().is_none()
            && Instant::now() < deadline
            && browser.try_wait().unwrap().is_none()
        {
            std::thread::sleep(Duration::from_millis(50));
        }
        let sent = e.apply(project());
        assert!(browser.wait().unwrap().success());
        sent.unwrap();
        assert_eq!(e.car(), Some(("ac", "racer")));
        assert!(
            fs::read_dir(temp.path().join("ac/content/cars/racer/skins"))
                .unwrap()
                .next()
                .is_none()
        );
    }
}
