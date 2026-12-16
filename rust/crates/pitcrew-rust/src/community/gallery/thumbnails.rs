//! WPF keeps the public previews. Like Avalonia we limit concurrent requests
//! and discard private pictures and late replies when the page is no longer visible.
use super::{Card, GalleryClient, Tile};
use eframe::egui;
use std::{collections::VecDeque, sync::Arc, thread, time::Duration};

const CONCURRENCY: usize = 4;
const CACHE_SIZE: usize = 48; // Two pages, each picture at most 320 x 180.

/// WPF Stretch.UniformToFill. The landscape preview keeps its proportions.
pub(super) fn preview_crop(image: egui::Vec2, tile: egui::Vec2) -> egui::Rect {
    let fraction = tile / image;
    egui::Rect::from_center_size(egui::pos2(0.5, 0.5), fraction / fraction.max_elem())
}

struct Fetch {
    page: u64,
    index: usize,
    job: thread::JoinHandle<Option<egui::ColorImage>>,
}

#[derive(Default)]
pub(super) struct Thumbnails {
    cache: VecDeque<(i32, egui::TextureHandle)>,
    page: u64,
    active: Vec<Fetch>,
    client: Option<Arc<GalleryClient>>,
    next: usize,
}

impl Thumbnails {
    pub fn clear_cache(&mut self) {
        self.cache.clear();
    }

    pub fn remove(&mut self, id: i32) {
        self.cache.retain(|(cached, _)| *cached != id);
    }

    pub fn cancel(&mut self) {
        if self.client.take().is_some() || !self.active.is_empty() {
            self.page = self.page.wrapping_add(1);
            // Keep counting active fetches against the limit while they finish.
            self.active.retain(|fetch| !fetch.job.is_finished());
        }
    }

    fn tile(&mut self, card: Card) -> Tile {
        let texture = if card.is_public {
            self.cache
                .iter()
                .find(|(id, _)| *id == card.id)
                .map(|(_, texture)| texture.clone())
        } else {
            self.remove(card.id);
            None
        };
        Tile {
            card,
            texture,
            failed: false,
        }
    }

    pub fn load(&mut self, cards: Vec<Card>, client: GalleryClient) -> Vec<Tile> {
        self.cancel();
        self.client = Some(Arc::new(client));
        self.next = 0;
        cards.into_iter().map(|card| self.tile(card)).collect()
    }

    fn received(&mut self, ctx: &egui::Context, tile: &mut Tile, image: Option<egui::ColorImage>) {
        let Some(image) = image else {
            tile.failed = true;
            return;
        };
        let id = tile.card.id;
        let texture = ctx.load_texture(format!("gallery-{id}"), image, Default::default());
        if tile.card.is_public {
            self.remove(id);
            if self.cache.len() == CACHE_SIZE {
                self.cache.pop_front();
            }
            self.cache.push_back((id, texture.clone()));
        }
        tile.texture = Some(texture);
    }

    pub fn poll(&mut self, ctx: &egui::Context, tiles: &mut [Tile]) {
        for i in (0..self.active.len()).rev() {
            if self.active[i].job.is_finished() {
                let fetch = self.active.swap_remove(i);
                if fetch.page == self.page {
                    if let Some(tile) = tiles.get_mut(fetch.index) {
                        self.received(ctx, tile, fetch.job.join().ok().flatten());
                    }
                }
            }
        }
        if let Some(client) = &self.client {
            while self.active.len() < CONCURRENCY && self.next < tiles.len() {
                let index = self.next;
                self.next += 1;
                if tiles[index].texture.is_some() {
                    continue;
                }
                let client = client.clone();
                let card = tiles[index].card.clone();
                self.active.push(Fetch {
                    page: self.page,
                    index,
                    job: thread::spawn(move || client.thumbnail(&card)),
                });
            }
            if self.next >= tiles.len() {
                self.client = None;
            }
        }
        if !self.active.is_empty() {
            ctx.request_repaint_after(Duration::from_millis(70));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    use std::io::Cursor;

    fn card(id: i32, public: bool) -> Card {
        Card {
            id,
            game: "beamng".into(),
            car_id: "demo".into(),
            title: "Night".into(),
            car_name: None,
            username: None,
            is_public: public,
            has_mesh: true,
        }
    }

    fn image() -> egui::ColorImage {
        egui::ColorImage::new([2, 1], egui::Color32::WHITE)
    }

    #[test]
    fn previews_are_center_cropped_without_stretching_the_car() {
        let dst = egui::vec2(236., 124.);
        for src in [egui::vec2(2048., 600.), egui::vec2(64., 128.), dst] {
            let uv = preview_crop(src, dst);
            let visible = src * uv.size();
            assert!((visible.x / visible.y - dst.x / dst.y).abs() < 0.0001);
            assert_eq!(uv.center(), egui::pos2(0.5, 0.5));
            assert!(uv.min.x >= 0. && uv.min.y >= 0. && uv.max.x <= 1. && uv.max.y <= 1.);
        }
    }

    #[test]
    fn only_public_previews_survive_navigation_and_cache_size_is_bounded() {
        let ctx = egui::Context::default();
        let mut thumbs = Thumbnails::default();
        for n in 1..=64 {
            let mut tile = thumbs.tile(card(n, true));
            thumbs.received(&ctx, &mut tile, Some(image()));
        }
        assert_eq!(thumbs.cache.len(), CACHE_SIZE);
        thumbs.cancel();
        assert!(thumbs.tile(card(1, true)).texture.is_none());
        assert!(thumbs.tile(card(64, true)).texture.is_some());
        // A card which has become private never inherits or populates a reusable preview.
        let mut private = thumbs.tile(card(64, false));
        assert!(private.texture.is_none());
        thumbs.received(&ctx, &mut private, Some(image()));
        assert!(private.texture.is_some());
        assert!(thumbs.tile(card(64, true)).texture.is_none());
        thumbs.remove(63);
        assert!(thumbs.tile(card(63, true)).texture.is_none());
    }

    #[test]
    fn four_requests_at_a_time_ignore_the_previous_page_and_keep_private_auth_local() {
        let ctx = egui::Context::default();
        let server = TestServer::start();
        let client = || GalleryClient::new(&server.url(), Some("mine".into())).unwrap();
        let mut png = Cursor::new(Vec::new());
        image::DynamicImage::new_rgba8(16, 8)
            .write_to(&mut png, image::ImageFormat::Png)
            .unwrap();
        for _ in 0..4 {
            server.push_with(200, &[], png.get_ref());
        }
        server.push(404, "");
        let mut thumbs = Thumbnails::default();
        let mut previous = thumbs.load((1..=24).map(|id| card(id, true)).collect(), client());
        thumbs.poll(&ctx, &mut previous);
        assert_eq!(thumbs.active.len(), 4);
        thumbs.cancel();
        let mut tiles = thumbs.load(vec![card(77, false)], client());
        // Join the cancelled jobs so the fixture consumes the first four valid responses
        // before the second page receives its missing preview.
        for _ in 0..500 {
            if thumbs.active.iter().all(|job| job.job.is_finished()) {
                break;
            }
            thread::sleep(Duration::from_millis(5));
        }
        assert!(thumbs.active.iter().all(|job| job.job.is_finished()));
        for _ in 0..500 {
            thumbs.poll(&ctx, &mut tiles);
            if thumbs.active.is_empty() {
                break;
            }
            thread::sleep(Duration::from_millis(5));
        }
        assert!(thumbs.active.is_empty());
        assert!(tiles[0].failed && tiles[0].texture.is_none() && thumbs.cache.is_empty());
        let requests = server.take();
        assert_eq!(requests.len(), 5);
        assert!(requests[..4]
            .iter()
            .all(|r| r.header("Authorization").is_none()));
        assert_eq!(requests[4].target, "/api/liveries/77/thumb?w=640");
        assert_eq!(requests[4].header("Authorization"), Some("Bearer mine"));
    }
}
