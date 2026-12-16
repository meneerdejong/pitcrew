use eframe::egui;
use reqwest::blocking::{Client, Response};
use serde::Deserialize;
use std::io::{Cursor, Read, Write};
use std::time::Duration;
use url::Url;

pub(super) const GAMES: [(&str, &str); 4] = [
    ("ams2", "Automobilista 2"),
    ("ac", "Assetto Corsa"),
    ("beamng", "BeamNG.drive"),
    ("lmu", "Le Mans Ultimate"),
];
const THUMB_LIMIT: u64 = 4_000_000;
pub(super) const PROJECT_LIMIT: u64 = 150 * 1024 * 1024;

#[derive(Clone, Deserialize)]
pub(super) struct Card {
    pub id: i32,
    pub game: String,
    pub car_id: String,
    pub title: String,
    #[serde(default)]
    pub car_name: Option<String>,
    #[serde(default)]
    pub username: Option<String>,
    #[serde(default)]
    pub is_public: bool,
    #[serde(default)]
    pub has_mesh: bool,
}
impl Card {
    pub fn viewable(&self) -> bool {
        self.id > 0 && self.is_public && self.has_mesh
    }

    pub fn can_apply(&self, car: Option<&(String, String)>, mine: bool) -> bool {
        self.id > 0
            && (self.is_public || mine)
            && car.is_some_and(|(game, id)| *game == self.game && *id == self.car_id)
    }

    pub fn game_badge(&self) -> &str {
        match self.game.as_str() {
            "ams2" => "AMS2",
            "ac" => "AC",
            "beamng" => "BeamNG",
            "lmu" => "LMU",
            game => game,
        }
    }
}
#[derive(Deserialize)]
pub(super) struct Page {
    pub liveries: Vec<Card>,
    pub total: u32,
    pub has_more: bool,
}

pub(super) struct GalleryClient {
    http: Client,
    base: String,
    token: Option<String>,
}

fn base(raw: &str) -> Option<String> {
    let url = Url::parse(raw).ok()?;
    let local = matches!(url.host(), Some(url::Host::Ipv4(ip)) if ip.is_loopback())
        || matches!(url.host(), Some(url::Host::Ipv6(ip)) if ip.is_loopback());
    (url.host().is_some()
        && (url.scheme() == "https" || url.scheme() == "http" && local)
        && url.username().is_empty()
        && url.password().is_none()
        && url.query().is_none()
        && url.fragment().is_none())
    .then(|| url.as_str().trim_end_matches('/').to_owned())
}
fn copy_bounded(response: Response, out: &mut impl Write, limit: u64) -> Option<()> {
    if !response.status().is_success() || response.content_length().is_some_and(|n| n > limit) {
        return None;
    }
    (std::io::copy(&mut response.take(limit + 1), out).ok()? <= limit).then_some(())
}
impl GalleryClient {
    pub fn new(base_url: &str, token: Option<String>) -> Option<Self> {
        Some(Self {
            http: Client::builder()
                .redirect(reqwest::redirect::Policy::none())
                .connect_timeout(Duration::from_secs(5))
                .timeout(Duration::from_secs(35))
                .build()
                .ok()?,
            base: base(base_url)?,
            token,
        })
    }
    fn request(
        &self,
        method: reqwest::Method,
        path: &str,
        auth: bool,
    ) -> reqwest::blocking::RequestBuilder {
        let request = self
            .http
            .request(method, format!("{}{path}", self.base))
            .header("X-Client-Source", "app");
        match self.token.as_ref().filter(|_| auth) {
            Some(t) => request.bearer_auth(t),
            None => request,
        }
    }
    fn bytes(&self, path: &str, auth: bool, limit: u64) -> Option<Vec<u8>> {
        let reply = self.request(reqwest::Method::GET, path, auth).send().ok()?;
        let mut bytes = Vec::new();
        copy_bounded(reply, &mut bytes, limit)?;
        Some(bytes)
    }
    pub fn list(&self, number: u32, game: &str, mine: bool) -> Option<Page> {
        if mine && self.token.is_none() {
            return None;
        }
        let mut path = format!(
            "/api/liveries{}?page={number}&limit=24",
            if mine { "/mine" } else { "" }
        );
        if !mine && GAMES.iter().any(|g| g.0 == game) {
            path.push_str("&game=");
            path.push_str(game);
        }
        let mut page: Page = serde_json::from_slice(&self.bytes(&path, mine, 1024 * 1024)?).ok()?;
        page.liveries.truncate(24);
        page.liveries.retain(|c| c.id > 0 && (mine || c.is_public));
        Some(page)
    }
    pub fn thumbnail(&self, card: &Card) -> Option<egui::ColorImage> {
        let response = self
            .request(
                reqwest::Method::GET,
                &format!("/api/liveries/{}/thumb?w=640", card.id),
                !card.is_public,
            )
            .timeout(Duration::from_secs(10))
            .send()
            .ok()?;
        let mut bytes = Vec::new();
        copy_bounded(response, &mut bytes, THUMB_LIMIT)?;
        decode_image(&bytes)
    }
    pub(super) fn publish(&self, form: reqwest::blocking::multipart::Form) -> Option<i32> {
        self.token.as_ref()?;
        let response = self
            .request(reqwest::Method::POST, "/api/liveries", true)
            .multipart(form)
            .send()
            .ok()?;
        let mut bytes = Vec::new();
        copy_bounded(response, &mut bytes, 64 * 1024)?;
        let result: serde_json::Value = serde_json::from_slice(&bytes).ok()?;
        if result["success"].as_bool() != Some(true) {
            return None;
        }
        i32::try_from(result["id"].as_i64()?)
            .ok()
            .filter(|n| *n > 0)
    }
    pub fn delete(&self, id: i32) -> bool {
        id > 0
            && self.token.is_some()
            && self
                .request(
                    reqwest::Method::DELETE,
                    &format!("/api/liveries/{id}"),
                    true,
                )
                .send()
                .ok()
                .is_some_and(|r| r.status().is_success())
    }
    pub fn project(&self, card: &Card, out: &mut impl Write) -> Option<()> {
        let response = self
            .request(
                reqwest::Method::GET,
                &format!("/api/liveries/{}/project", card.id),
                !card.is_public,
            )
            .send()
            .ok()?;
        copy_bounded(response, out, PROJECT_LIMIT)
    }
    fn confirmed(&self, card: &Card) -> Option<(Vec<u8>, Card)> {
        if card.id <= 0
            || !GAMES.iter().any(|g| g.0 == card.game)
            || card.car_id.is_empty()
            || card.car_id.len() > 120
            || !card
                .car_id
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b"_.-".contains(&b))
        {
            return None;
        }
        let details = self.bytes(
            &format!("/api/liveries/{}", card.id),
            !card.is_public,
            256 * 1024,
        )?;
        let value: serde_json::Value = serde_json::from_slice(&details).ok()?;
        let confirmed: Card = serde_json::from_value(value["livery"].clone()).ok()?;
        if confirmed.id != card.id
            || confirmed.game != card.game
            || confirmed.car_id != card.car_id
            || confirmed.is_public != card.is_public
            || value["success"].as_bool() == Some(false)
        {
            return None;
        }
        Some((details, confirmed))
    }
    pub fn paint_project(&self, card: &Card, mine: bool) -> Option<crate::paint::PaintProject> {
        if !card.is_public && (!mine || self.token.is_none()) {
            return None;
        }
        let (_, confirmed) = self.confirmed(card)?;
        let mut project = tempfile::NamedTempFile::new().ok()?;
        self.project(&confirmed, &mut project)?;
        super::project::validate(project.path())?;
        Some(crate::paint::PaintProject {
            id: confirmed.id,
            game: confirmed.game,
            car_id: confirmed.car_id,
            title: confirmed.title,
            project,
        })
    }
    pub fn viewer(&self, card: &Card) -> Option<crate::paint::SharedLivery> {
        if !card.viewable() {
            return None;
        }
        let (details, confirmed) = self.confirmed(card)?;
        if !confirmed.viewable() {
            return None;
        }
        let mut project = tempfile::NamedTempFile::new().ok()?;
        self.project(card, &mut project)?;
        let mesh_route = format!("/api/car-library/{}/{}.glb", card.game, card.car_id);
        let mut mesh = tempfile::NamedTempFile::new().ok()?;
        let response = self
            .request(reqwest::Method::GET, &mesh_route, false)
            .send()
            .ok()?;
        copy_bounded(response, &mut mesh, 100 * 1024 * 1024)?;
        Some(crate::paint::SharedLivery {
            id: card.id,
            details,
            mesh_route,
            project,
            mesh,
        })
    }
}
pub(super) fn decode_image(bytes: &[u8]) -> Option<egui::ColorImage> {
    if bytes.len() as u64 > THUMB_LIMIT {
        return None;
    }
    let reader = image::ImageReader::new(Cursor::new(bytes))
        .with_guessed_format()
        .ok()?;
    let format = reader.format()?;
    if !matches!(
        format,
        image::ImageFormat::Png | image::ImageFormat::Jpeg | image::ImageFormat::WebP
    ) {
        return None;
    }
    let (w, h) = reader.into_dimensions().ok()?;
    if w == 0 || h == 0 || w > 2048 || h > 2048 || u64::from(w) * u64::from(h) > 4_000_000 {
        return None;
    }
    let pixels = image::load_from_memory_with_format(bytes, format)
        .ok()?
        .thumbnail(320, 180)
        .into_rgba8();
    Some(egui::ColorImage::from_rgba_unmultiplied(
        [pixels.width() as usize, pixels.height() as usize],
        pixels.as_raw(),
    ))
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn thumbnail_dimensions_are_checked_before_decode() {
        let mut data = Cursor::new(Vec::new());
        image::DynamicImage::new_rgba8(2050, 1)
            .write_to(&mut data, image::ImageFormat::Png)
            .unwrap();
        assert!(decode_image(data.get_ref()).is_none());
        let mut good = Cursor::new(Vec::new());
        image::DynamicImage::new_rgb8(120, 60)
            .write_to(&mut good, image::ImageFormat::Jpeg)
            .unwrap();
        assert!(decode_image(good.get_ref()).unwrap().size[0] <= 320);
    }
    #[test]
    fn secure_bases_preserve_prefix_and_allow_isolated_fixture() {
        assert_eq!(
            base("https://example.test:444/pitcrew/").unwrap(),
            "https://example.test:444/pitcrew"
        );
        assert!(base("http://127.0.0.1:1234").is_some());
        for bad in [
            "https://user:test@example.test",
            "http://example.test",
            "https://example.test?host=1",
            "https://example.test/#other",
        ] {
            assert!(base(bad).is_none());
        }
    }
}

#[cfg(test)]
mod contract {
    use super::*;
    use std::io::{BufRead, BufReader};
    use std::net::TcpListener;
    #[test]
    fn public_assets_and_private_library_use_separate_credentials() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let base = format!("http://{}/fixture", listener.local_addr().unwrap());
        let requests = std::thread::spawn(move || {
            let mut observed = Vec::new();
            for _ in 0..7 {
                let (mut socket, _) = listener.accept().unwrap();
                socket
                    .set_read_timeout(Some(Duration::from_secs(3)))
                    .unwrap();
                let mut lines = BufReader::new(&socket).lines();
                let request = lines.next().unwrap().unwrap();
                let headers = lines
                    .map_while(Result::ok)
                    .take_while(|line| !line.is_empty())
                    .collect::<Vec<_>>()
                    .join("\n");
                let path = request.split_whitespace().nth(1).unwrap();
                let card = serde_json::json!({"id":8,"game":"ac","title":"Silver","car_id":"car_12","is_public":true,"has_mesh":true});
                let body = if path.contains('?') || path.ends_with("mine") {
                    serde_json::json!({"liveries":[card],"total":1,"has_more":false})
                        .to_string()
                        .into_bytes()
                } else if path.ends_with("/project") {
                    b"paint".to_vec()
                } else if path.ends_with(".glb") {
                    b"model".to_vec()
                } else {
                    serde_json::json!({"livery":card}).to_string().into_bytes()
                };
                write!(
                    socket,
                    "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {}\r\n\r\n",
                    body.len()
                )
                .unwrap();
                socket.write_all(&body).unwrap();
                observed.push((
                    request,
                    headers
                        .to_ascii_lowercase()
                        .contains("authorization: bearer fixture"),
                ));
            }
            observed
        });
        let api = GalleryClient::new(&base, Some("fixture".into())).unwrap();
        let public = api.list(2, "ac", false).unwrap();
        let card = &public.liveries[0];
        let mine = api.list(1, "ac", true).unwrap();
        assert_eq!(mine.total, 1);
        let view = api.viewer(card).unwrap();
        assert_eq!(std::fs::read(view.project.path()).unwrap(), b"paint");
        assert_eq!(std::fs::read(view.mesh.path()).unwrap(), b"model");
        let mut private = card.clone();
        private.is_public = false;
        assert!(api.viewer(&private).is_none());
        let mut bytes = Vec::new();
        api.project(&private, &mut bytes).unwrap();
        assert_eq!(bytes, b"paint");
        assert!(api.delete(8));
        let requests = requests.join().unwrap();
        assert_eq!(
            requests.iter().map(|r| r.1).collect::<Vec<_>>(),
            [false, true, false, false, false, true, true]
        );
        assert!(requests[0]
            .0
            .contains("/fixture/api/liveries?page=2&limit=24&game=ac "));
        assert!(requests[1]
            .0
            .contains("/fixture/api/liveries/mine?page=1&limit=24 "));
        assert!(requests[6].0.starts_with("DELETE /fixture/api/liveries/8 "));
    }
}
