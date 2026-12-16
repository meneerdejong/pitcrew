use super::transport::{decode_image, GalleryClient, GAMES, PROJECT_LIMIT};
use serde::Deserialize;
use std::io::{Read, Seek, Write};
use std::path::Path;
use tempfile::NamedTempFile;

#[derive(Clone, Deserialize)]
pub(super) struct Metadata {
    pub title: String,
    pub description: String,
    pub game: String,
    pub car_id: String,
    pub car_name: String,
    pub is_public: bool,
    pub uv_set: Option<i32>,
}
pub(super) struct Package {
    pub meta: Metadata,
    project: NamedTempFile,
    thumb: Vec<u8>,
    pub preview: eframe::egui::ColorImage,
    mesh: Option<NamedTempFile>,
    pub contribute: bool,
}
fn bounded<R: Read>(mut source: R, out: &mut impl Write, limit: u64) -> Option<()> {
    (std::io::copy(&mut source.by_ref().take(limit + 1), out).ok()? <= limit).then_some(())
}
impl Package {
    pub fn open(path: &Path) -> Option<Self> {
        let file = std::fs::File::open(path).ok()?;
        if file.metadata().ok()?.len() > PROJECT_LIMIT {
            return None;
        }
        let mut zip = zip::ZipArchive::new(file).ok()?;
        if !matches!(zip.len(), 3 | 4) {
            return None;
        }
        let mut metadata = Vec::new();
        bounded(zip.by_name("manifest.json").ok()?, &mut metadata, 16 * 1024)?;
        let meta: Metadata = serde_json::from_slice(&metadata).ok()?;
        if !GAMES.iter().any(|g| g.0 == meta.game)
            || meta.car_id.is_empty()
            || meta.car_id.len() > 120
            || !meta
                .car_id
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b"-_.".contains(&b))
            || meta.title.trim().is_empty()
            || meta.title.chars().count() > 200
            || meta.description.chars().count() > 2000
            || meta.car_name.chars().count() > 200
        {
            return None;
        }
        let mut thumb = Vec::new();
        bounded(zip.by_name("thumb.png").ok()?, &mut thumb, 4_000_000)?;
        if !thumb.starts_with(b"\x89PNG\r\n\x1a\n") {
            return None;
        }
        let preview = decode_image(&thumb)?;
        let mut project = NamedTempFile::new().ok()?;
        bounded(
            zip.by_name("project.json").ok()?,
            &mut project,
            PROJECT_LIMIT - 4_000_000,
        )?;
        project.as_file_mut().rewind().ok()?;
        #[derive(Deserialize)]
        struct Header {
            v: u8,
            paint: serde::de::IgnoredAny,
        }
        let header: Header =
            serde_json::from_reader(std::io::BufReader::new(project.as_file())).ok()?;
        if header.v != 1 {
            return None;
        }
        let _ = header.paint;
        let mesh = if zip.len() == 4 {
            if meta.game == "lmu" {
                return None;
            }
            let mut file = NamedTempFile::new().ok()?;
            let spent = project.as_file().metadata().ok()?.len() + thumb.len() as u64;
            bounded(
                zip.by_name("mesh.glb").ok()?,
                &mut file,
                (100 * 1024 * 1024).min(PROJECT_LIMIT.checked_sub(spent)?),
            )?;
            file.as_file_mut().rewind().ok()?;
            let mut header = [0u8; 12];
            file.as_file_mut().read_exact(&mut header).ok()?;
            if &header[..4] != b"glTF"
                || u32::from_le_bytes(header[4..8].try_into().ok()?) != 2
                || u64::from(u32::from_le_bytes(header[8..].try_into().ok()?))
                    != file.as_file().metadata().ok()?.len()
            {
                return None;
            }
            Some(file)
        } else {
            None
        };
        Some(Self {
            meta,
            project,
            thumb,
            preview,
            mesh,
            contribute: false,
        })
    }
    pub fn has_mesh(&self) -> bool {
        self.mesh.is_some()
    }
    pub fn upload(&self, client: &GalleryClient) -> Option<i32> {
        use reqwest::blocking::multipart::{Form, Part};
        let mut form = Form::new()
            .text("title", self.meta.title.clone())
            .text("description", self.meta.description.clone())
            .text("game", self.meta.game.clone())
            .text("car_id", self.meta.car_id.clone())
            .text("car_name", self.meta.car_name.clone())
            .text(
                "is_public",
                if self.meta.is_public { "true" } else { "false" },
            )
            .part(
                "thumb",
                Part::bytes(self.thumb.clone())
                    .file_name("thumb.png")
                    .mime_str("image/png")
                    .ok()?,
            )
            .part(
                "project",
                Part::file(self.project.path())
                    .ok()?
                    .file_name("project.bin")
                    .mime_str("application/octet-stream")
                    .ok()?,
            );
        if let Some(uv) = self.meta.uv_set {
            form = form.text("uv_set", uv.to_string());
        }
        if let Some(mesh) = self.mesh.as_ref().filter(|_| self.contribute) {
            form = form.part(
                "mesh",
                Part::file(mesh.path())
                    .ok()?
                    .file_name("mesh.glb")
                    .mime_str("model/gltf-binary")
                    .ok()?,
            );
        }
        client.publish(form)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, BufReader, Cursor};
    use std::net::TcpListener;
    fn sample(path: &Path) {
        let mut z = zip::ZipWriter::new(std::fs::File::create(path).unwrap());
        let opts = zip::write::SimpleFileOptions::default();
        z.start_file("manifest.json", opts).unwrap();
        z.write_all(br#"{"title":"Two layers","description":"Test","game":"ac","car_id":"car","car_name":"Test car","is_public":false,"uv_set":2}"#).unwrap();
        z.start_file("project.json", opts).unwrap();
        z.write_all(br#"{"v":1,"paint":{"layers":[{},{}]}}"#)
            .unwrap();
        let mut image = Cursor::new(Vec::new());
        image::DynamicImage::new_rgba8(32, 16)
            .write_to(&mut image, image::ImageFormat::Png)
            .unwrap();
        z.start_file("thumb.png", opts).unwrap();
        z.write_all(image.get_ref()).unwrap();
        z.finish().unwrap();
    }
    #[test]
    fn opens_a_livery_package_and_posts_the_reviewed_visibility_with_its_original_paint() {
        let folder = tempfile::tempdir().unwrap();
        let file = folder.path().join("livery.zip");
        sample(&file);
        let path = std::env::var_os("PITCREW_PAINT_FIXTURE")
            .map(std::path::PathBuf::from)
            .unwrap_or(file);
        let mut package = Package::open(&path).unwrap();
        package.meta.is_public = false;
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let task = std::thread::spawn(move || {
            let (mut socket, _) = listener.accept().unwrap();
            socket
                .set_read_timeout(Some(std::time::Duration::from_secs(8)))
                .unwrap();
            let mut reader = BufReader::new(&socket);
            let mut line = String::new();
            reader.read_line(&mut line).unwrap();
            assert!(line.starts_with("POST /api/liveries "));
            let mut length = 0;
            let mut authenticated = false;
            for _ in 0..64 {
                line.clear();
                reader.read_line(&mut line).unwrap();
                if line == "\r\n" {
                    break;
                }
                let header = line.to_ascii_lowercase();
                if let Some(value) = header.strip_prefix("content-length:") {
                    length = value.trim().parse::<usize>().unwrap();
                }
                authenticated |= header.trim() == "authorization: bearer driver";
            }
            assert!(authenticated && (1..=16 * 1024 * 1024).contains(&length));
            let mut body = vec![0; length];
            reader.read_exact(&mut body).unwrap();
            let body = String::from_utf8_lossy(&body);
            assert!(body.contains("name=\"is_public\"\r\n\r\nfalse"));
            assert!(
                body.contains("filename=\"project.bin\"")
                    && body.contains("filename=\"thumb.png\"")
            );
            assert!(!body.contains("filename=\"mesh.glb\""));
            let answer = br#"{"success":true,"id":18}"#;
            write!(
                socket,
                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                answer.len()
            )
            .unwrap();
            socket.write_all(answer).unwrap();
        });
        assert_eq!(
            package.upload(&GalleryClient::new(&url, Some("driver".into())).unwrap()),
            Some(18)
        );
        task.join().unwrap();
    }
}
