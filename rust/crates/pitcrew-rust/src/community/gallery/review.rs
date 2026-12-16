//! A local review belongs to one signed-in gallery. Reading a file needs no
//! network client. Only the Share button can start a separate upload job.
use super::{package::Package, GalleryClient};
use crate::{community::style, paint::PaintDraft};
use eframe::egui;
use pitcrew_services::phrases::L;
use std::{path::PathBuf, thread::JoinHandle, time::Duration};

enum Outcome {
    Opened(Option<Package>),
    Published,
    Retry(Package),
}

#[derive(Default)]
pub(super) struct Review {
    draft: Option<Package>,
    worker: Option<JoinHandle<Outcome>>,
    preview: Option<egui::TextureHandle>,
    notice: Option<&'static str>,
}

impl Review {
    pub fn active(&self) -> bool {
        self.worker.is_some() || self.draft.is_some() || self.notice.is_some()
    }

    pub fn receive(&mut self, draft: PaintDraft) {
        self.open(move || {
            let package = Package::open(draft.file.path())?;
            (package.meta.game == draft.game && package.meta.car_id == draft.car_id)
                .then_some(package)
        });
    }

    pub fn import(&mut self, path: PathBuf) {
        self.open(move || Package::open(&path));
    }

    fn open(&mut self, read: impl FnOnce() -> Option<Package> + Send + 'static) {
        if self.worker.is_some() || self.draft.is_some() {
            self.notice = Some("ui.gallery.draft_pending");
            return;
        }
        self.notice = None;
        self.worker = Some(std::thread::spawn(move || Outcome::Opened(read())));
    }

    pub fn publish(&mut self, base: String, token: String) {
        if std::env::var_os("PITCREW_OFFLINE").is_some() {
            self.notice = Some("ui.setup.community.failed");
            return;
        }
        let Some(package) = self.draft.take() else {
            return;
        };
        self.notice = None;
        self.worker = Some(std::thread::spawn(move || {
            let posted =
                GalleryClient::new(&base, Some(token)).and_then(|client| package.upload(&client));
            if posted.is_some() {
                Outcome::Published
            } else {
                Outcome::Retry(package)
            }
        }));
    }

    /// Keep a failed upload available for review. A hidden gallery can resume
    /// on the same account without sending the package a second time.
    pub fn published(&mut self) -> bool {
        if !self.worker.as_ref().is_some_and(|job| job.is_finished()) {
            return false;
        }
        let result = self.worker.take().unwrap().join();
        match result {
            Ok(Outcome::Opened(Some(package))) => self.draft = Some(package),
            Ok(Outcome::Retry(package)) => {
                self.notice = Some("ui.setup.community.failed");
                self.draft = Some(package);
            }
            Ok(Outcome::Published) => {
                *self = Self::default();
                return true;
            }
            _ => self.notice = Some("ui.gallery.invalid_package"),
        }
        false
    }

    /// Returning true means the user explicitly clicked Share this frame.
    pub fn show(&mut self, ui: &mut egui::Ui) -> bool {
        use egui::Color32;
        use style::{white, RED, YELLOW};
        style::bold(ui, L::get("ui.gallery.title"), 14., YELLOW);
        ui.add_space(10.);
        if let Some(key) = self.notice {
            style::label(ui, L::get(key), 12., YELLOW);
            ui.add_space(6.);
        }
        if self.worker.is_some() {
            ui.horizontal(|ui| {
                ui.spinner();
                style::label(ui, L::get("ui.gallery.loading"), 11., white(0xC0));
            });
            ui.ctx().request_repaint_after(Duration::from_millis(70));
            return false;
        }
        if let Some(package) = self.draft.as_mut() {
            let preview = self.preview.get_or_insert_with(|| {
                ui.ctx().load_texture(
                    "paint-draft",
                    package.preview.clone(),
                    egui::TextureOptions::LINEAR,
                )
            });
            egui::ScrollArea::vertical()
                .id_salt("gallery-review")
                .max_height((ui.available_height() - 115.).max(60.))
                .show(ui, |ui| {
                    style::card(white(0x14), 8, 10, 8).show(ui, |ui| {
                        ui.add(
                            egui::Image::new(&*preview).max_width(ui.available_width().min(320.)),
                        );
                        style::bold(ui, package.meta.title.clone(), 12., Color32::WHITE);
                        style::label(
                            ui,
                            format!("{} · {}", package.meta.game, package.meta.car_name),
                            10.,
                            white(0x90),
                        );
                        style::label(ui, package.meta.description.clone(), 10., white(0x90));
                    });
                });
            ui.add_space(8.);
            if package.has_mesh() {
                ui.checkbox(&mut package.contribute, L::get("ui.gallery.include_model"));
            }
            let mut private = !package.meta.is_public;
            if ui
                .checkbox(&mut private, L::get("ui.gallery.private"))
                .changed()
            {
                package.meta.is_public = !private;
            }
        }
        ui.add_space(8.);
        let mut publish = false;
        ui.horizontal_wrapped(|ui| {
            if self.draft.is_some() {
                publish = style::button(
                    ui,
                    L::get("ui.voicelab.share_button"),
                    10.,
                    style::alpha(RED, 0x30),
                    (10., 4.),
                )
                .clicked();
            }
            if style::button(ui, L::get("x.cancel"), 10., white(0x20), (10., 4.)).clicked() {
                *self = Self::default();
                ui.ctx().request_repaint();
            }
        });
        publish
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::community::{tests::signed, Community, Tab};
    use std::io::{Cursor, Write};

    fn draft(title: &str) -> PaintDraft {
        let mut file = tempfile::NamedTempFile::new().unwrap();
        let mut zip = zip::ZipWriter::new(&mut file);
        let opts = zip::write::SimpleFileOptions::default();
        zip.start_file("manifest.json", opts).unwrap();
        serde_json::to_writer(
            &mut zip,
            &serde_json::json!({
                "title":title,"description":"Test","game":"ac","car_id":"racer",
                "car_name":"Test car","is_public":false,"uv_set":2
            }),
        )
        .unwrap();
        zip.start_file("project.json", opts).unwrap();
        zip.write_all(br#"{"v":1,"paint":{"layers":[{},{}]}}"#)
            .unwrap();
        let mut image = Cursor::new(Vec::new());
        image::DynamicImage::new_rgba8(32, 16)
            .write_to(&mut image, image::ImageFormat::Png)
            .unwrap();
        zip.start_file("thumb.png", opts).unwrap();
        zip.write_all(image.get_ref()).unwrap();
        zip.start_file("mesh.glb", opts).unwrap();
        zip.write_all(b"glTF\x02\0\0\0\x0c\0\0\0").unwrap();
        zip.finish().unwrap();
        PaintDraft {
            game: "ac".into(),
            car_id: "racer".into(),
            file,
        }
    }

    fn finish(review: &mut Review) -> bool {
        for _ in 0..1000 {
            if review.published() {
                return true;
            }
            if review.worker.is_none() {
                return false;
            }
            std::thread::sleep(Duration::from_millis(5));
        }
        panic!("PaintBooth review timed out");
    }

    #[test]
    fn editor_review_preserves_the_first_draft_and_never_fetches_or_uploads_on_open() {
        crate::resources::initialize_tool_language("en");
        let (server, api) = signed();
        let mut page = Community::default();
        let original = draft("Silver");
        let path = original.file.path().to_owned();
        page.review_paint(original, &api);
        assert_eq!(page.tab, Tab::Gallery);
        page.review_paint(draft("Blue"), &api);
        assert!(!finish(&mut page.gallery.review));
        assert!(!path.exists());
        page.hide_gallery();
        page.review_paint(draft("Red"), &api);
        let ctx = egui::Context::default();
        let _ = ctx.run(Default::default(), |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| page.gallery.ui(ui, &api));
        });
        let review = &page.gallery.review;
        let package = review.draft.as_ref().unwrap();
        assert_eq!(package.meta.title, "Silver");
        assert!(!package.meta.is_public);
        assert!(package.has_mesh() && !package.contribute);
        assert!(review.preview.is_some());
        assert_eq!(review.notice, Some("ui.gallery.draft_pending"));
        assert!(page.gallery.pending.is_none());
        assert!(server.take().is_empty());
        api.logout();
        assert!(!page.gallery.bind(&api));
        assert!(!page.gallery.reviewing());
        page.review_paint(draft("Guest"), &api);
        assert!(!page.gallery.reviewing());
        assert!(server.take().is_empty());
    }

    #[test]
    fn mismatched_car_and_endpoint_change_cannot_reuse_private_paint() {
        let (server, api) = signed();
        let mut page = Community::default();
        for (game, id) in [("ac", "Racer"), ("ams2", "racer")] {
            let mut item = draft("Wrong");
            item.game = game.into();
            item.car_id = id.into();
            page.review_paint(item, &api);
            assert!(!finish(&mut page.gallery.review));
            assert!(page.gallery.review.draft.is_none());
            assert_eq!(
                page.gallery.review.notice,
                Some("ui.gallery.invalid_package")
            );
        }
        page.review_paint(draft("Working"), &api);
        api.set_base_url(&format!("{}/other", server.url()));
        page.gallery.bind(&api);
        assert!(!page.gallery.reviewing());
        assert!(server.take().is_empty());
    }

    #[test]
    fn only_a_confirmed_share_uploads_and_a_failed_post_keeps_the_review() {
        let (server, api) = signed();
        let mut page = Community::default();
        page.review_paint(draft("Silver"), &api);
        let review = &mut page.gallery.review;
        assert!(!finish(review));
        assert!(server.take().is_empty());
        server.push(500, "{}");
        review.publish(server.url(), api.auth_token().unwrap());
        assert!(!finish(review));
        assert_eq!(review.draft.as_ref().unwrap().meta.title, "Silver");
        assert_eq!(review.notice, Some("ui.setup.community.failed"));
        if std::env::var_os("PITCREW_OFFLINE").is_some() {
            assert!(server.take().is_empty());
            return;
        }
        let requests = server.take();
        assert_eq!(requests.len(), 1);
        assert_eq!(requests[0].method, "POST");
        assert_eq!(requests[0].target, "/api/liveries");
        assert_eq!(
            requests[0].header("Authorization"),
            Some("Bearer first-fixture")
        );
        assert!(requests[0]
            .text()
            .contains("name=\"is_public\"\r\n\r\nfalse"));
        assert!(!requests[0].text().contains("mesh.glb"));
        server.push(200, r#"{"success":true,"id":18}"#);
        review.publish(server.url(), api.auth_token().unwrap());
        assert!(finish(review));
        assert!(!review.active());
        assert_eq!(server.take().len(), 1);
    }
}
