//! The native showroom is public. Private previews and deletion use the account
//! that opened the page. A changed filter or hidden page drops pending results.
mod package;
mod project;
mod review;
mod transport;
mod thumbnails;
#[cfg(test)]
mod tests;
use eframe::egui;
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use std::sync::{mpsc, Arc};
use std::time::Duration;
use transport::{Card, GalleryClient, Page, GAMES};

#[derive(Clone, Copy, PartialEq, Eq)]
enum Destination {
    PaintBooth,
    Browser,
}

enum Action {
    List,
    Delete(i32),
    View(Card, Destination),
    Apply(Card),
    Save(Card, std::path::PathBuf),
}
enum Event {
    Page(Page, GalleryClient),
    Viewer(crate::paint::SharedLivery, Destination),
    Project(crate::paint::PaintProject),
    Deleted(i32),
    Saved(std::path::PathBuf),
    Failed(&'static str),
}
struct Tile {
    card: Card,
    texture: Option<egui::TextureHandle>,
    failed: bool,
}

#[derive(Default)]
pub(super) struct Gallery {
    review: review::Review,
    game: usize,
    mine: bool,
    number: u32,
    total: u32,
    more: bool,
    tiles: Vec<Tile>,
    thumbnails: thumbnails::Thumbnails,
    owner: Option<(String, Option<i32>)>,
    pub(super) paint_car: Option<(String, String)>,
    pub(super) open_project: Option<crate::paint::PaintProject>,
    pub(super) open_in_paint: Option<crate::paint::SharedLivery>,
    pending: Option<mpsc::Receiver<Event>>,
    confirm: Option<i32>,
    apply_prompt: Option<i32>,
    status: Option<&'static str>,
    loaded: bool,
    worker: Option<std::thread::JoinHandle<()>>,
    queued: Option<Action>,
    saved: Option<std::path::PathBuf>,
    busy: bool,
}

fn work(
    client: GalleryClient,
    job: Action,
    send: &mpsc::SyncSender<Event>,
    number: u32,
    game: &str,
    mine: bool,
) -> Option<()> {
    match job {
        Action::List => {
            let page = client.list(number, game, mine)?;
            send.send(Event::Page(page, client)).ok()?;
        }
        Action::Delete(id) => {
            if !mine || !client.delete(id) {
                return None;
            }
            send.send(Event::Deleted(id)).ok()?;
        }
        Action::Save(card, path) => {
            let mut file = tempfile::NamedTempFile::new_in(path.parent()?).ok()?;
            client.project(&card, &mut file)?;
            file.as_file().sync_all().ok()?;
            file.persist(&path).ok()?;
            send.send(Event::Saved(path)).ok()?;
        }
        Action::Apply(card) => {
            send.send(Event::Project(client.paint_project(&card, mine)?)).ok()?;
        }
        Action::View(card, destination) => {
            send.send(Event::Viewer(client.viewer(&card)?, destination)).ok()?;
        }
    }
    Some(())
}
impl Gallery {
    pub fn refresh(&mut self) {
        self.thumbnails.clear_cache();
        self.hide();
    }
    pub fn hide(&mut self) {
        self.open_in_paint = None;
        self.open_project = None;
        self.thumbnails.cancel();
        self.pending = None;
        self.queued = None;
        self.saved = None;
        self.tiles.clear();
        self.confirm = None;
        self.apply_prompt = None;
        self.loaded = false;
        self.busy = false;
        self.status = None;
    }
    /// Never reuse a private page, a queued action or a viewer result when the
    /// driver logs out or the API endpoint changes, even mid-request.
    fn bind(&mut self, api: &PitCrewApiClient) -> bool {
        let base = api.base_url();
        let user = api.capability_auth()
            .filter(|a| a.base_url == base.trim_end_matches('/'))
            .map(|a| a.user);
        let owner = (base, user);
        if self.owner.as_ref() != Some(&owner) {
            self.review = review::Review::default();
            self.refresh();
            self.number = 1;
            self.mine = false;
            self.game = 0;
            self.owner = Some(owner);
        }
        user.is_some()
    }

    pub(super) fn review_paint(&mut self, draft: crate::paint::PaintDraft, api: &PitCrewApiClient) -> bool {
        if !self.bind(api) {
            return false;
        }
        // Discard pending list/preview results, but keep any current local review.
        self.hide();
        self.review.receive(draft);
        true
    }

    pub(super) fn reviewing(&self) -> bool {
        self.review.active()
    }

    fn start(&mut self, api: &PitCrewApiClient, job: Action) {
        let number = self.number.max(1);
        self.number = number;
        let game = GAMES.get(self.game.wrapping_sub(1)).map_or("", |g| g.0);
        let Some((base, owner)) = self.owner.clone() else { return };
        let auth = api.capability_auth().filter(|a| a.base_url == base.trim_end_matches('/'));
        if auth.as_ref().map(|a| a.user) != owner || api.base_url() != base {
            self.hide();
            return;
        }
        let mine = self.mine && owner.is_some();
        let token = auth.map(|a| a.token.clone());
        self.queued = None;
        self.open_in_paint = None;
        self.open_project = None;
        self.apply_prompt = None;
        if matches!(job, Action::List) {
            self.thumbnails.cancel();
            self.tiles.clear();
            self.more = false;
            self.total = 0;
            self.confirm = None;
        }
        let error = if matches!(job, Action::Delete(_)) {
            "ui.gallery.delete_failed"
        } else {
            "ui.gallery.error"
        };
        self.loaded = true;
        self.status = None;
        self.pending = None;
        self.saved = None;
        if std::env::var_os("PITCREW_OFFLINE").is_some() {
            self.busy = false;
            self.status = Some("ui.gallery.error");
            return;
        }
        if self
            .worker
            .as_ref()
            .is_some_and(|thread| !thread.is_finished())
        {
            self.queued = Some(job);
            self.busy = true;
            return;
        }
        let (send, receive) = mpsc::sync_channel(2);
        self.pending = Some(receive);
        self.busy = true;
        self.worker = Some(std::thread::spawn(move || {
            if GalleryClient::new(&base, token)
                .and_then(|client| work(client, job, &send, number, game, mine))
                .is_none()
            {
                let _ = send.send(Event::Failed(error));
            }
        }));
    }
    fn poll(&mut self, ui: &egui::Ui, api: &PitCrewApiClient) {
        if self.queued.is_some() {
            if self.worker.as_ref().is_none_or(|t| t.is_finished()) {
                if let Some(job) = self.queued.take() {
                    self.start(api, job);
                }
            } else {
                ui.ctx().request_repaint_after(Duration::from_millis(70));
            }
        }
        // Each action produces one result, followed by channel closure.
        for _ in 0..2 {
            let Some(rx) = &self.pending else {
                break;
            };
            match rx.try_recv() {
                Ok(Event::Page(page, client)) => {
                    let pages = page.total.div_ceil(24).max(1);
                    if self.number > pages {
                        // Deleting the only card on the last page can remove that page.
                        self.number = pages;
                        self.start(api, Action::List);
                        break;
                    }
                    self.total = page.total;
                    self.more = page.has_more && self.number < pages;
                    self.tiles = self.thumbnails.load(page.liveries, client);
                    self.busy = false;
                }
                Ok(Event::Deleted(id)) => {
                    self.thumbnails.remove(id);
                    self.start(api, Action::List);
                    break;
                }
                Ok(Event::Saved(path)) => {
                    self.saved = Some(path);
                }
                Ok(Event::Project(project)) => {
                    if self.paint_car.as_ref().is_some_and(|(game, id)| *game == project.game && *id == project.car_id) {
                        self.open_project = Some(project);
                    } else {
                        self.status = Some("ui.gallery.error");
                    }
                }
                Ok(Event::Viewer(item, Destination::PaintBooth)) => {
                    self.open_in_paint = Some(item);
                }
                Ok(Event::Viewer(item, Destination::Browser)) => match crate::paint::view_shared(item, api.user_id()) {
                    Ok(url) => ui.ctx().open_url(egui::OpenUrl::new_tab(url)),
                    Err(_) => self.status = Some("ui.gallery.error"),
                },
                Ok(Event::Failed(k)) => self.status = Some(k),
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.pending = None;
                    self.busy = false;
                    break;
                }
                Err(mpsc::TryRecvError::Empty) => {
                    ui.ctx().request_repaint_after(Duration::from_millis(70));
                    break;
                }
            }
        }
    }
    pub fn ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>) {
        use super::style::{self, white, YELLOW};
        use egui::Color32;
        let signed_in = self.bind(api);
        if self.review.published() {
            self.mine = true;
            self.number = 1;
            self.loaded = false;
        }
        if self.review.active() {
            // Do not fetch a page or thumbnails while the driver reviews the
            // local file. Recheck both the user and API at the point of upload.
            if self.review.show(ui) {
                if let Some((base, Some(owner))) = &self.owner {
                    if let Some(auth) = api.capability_auth().filter(|a| {
                        a.user == *owner && a.base_url == base.trim_end_matches('/') && api.base_url() == *base
                    }) {
                        self.review.publish(base.clone(), auth.token.clone());
                        ui.ctx().request_repaint();
                    }
                }
            }
            return;
        }
        if !self.loaded {
            self.start(api, Action::List);
        }
        self.poll(ui, api);
        self.thumbnails.poll(ui.ctx(), &mut self.tiles);
        let mut job = None;
        let mut filter_changed = false;
        // The title, the game, "Only mine" and Refresh (a WrapPanel)
        ui.horizontal_wrapped(|ui| {
            style::bold(ui, L::get("ui.gallery.title"), 14., YELLOW);
            ui.add_space(18.);
            if !self.mine {
                let current = self.game;
                let all = L::get("ui.gallery.all_games");
                egui::ComboBox::from_id_salt("gallery-game")
                    .width(170.)
                    .selected_text(style::text(
                        GAMES.get(current.wrapping_sub(1)).map_or(all.as_str(), |g| g.1),
                        11.,
                        Color32::WHITE,
                    ))
                    .show_ui(ui, |ui| {
                        ui.selectable_value(&mut self.game, 0, &all);
                        for (n, (_, label)) in GAMES.iter().enumerate() {
                            ui.selectable_value(&mut self.game, n + 1, *label);
                        }
                    });
                filter_changed |= current != self.game;
                ui.add_space(12.);
            }
            if signed_in {
                filter_changed |= ui
                    .checkbox(&mut self.mine, style::text(L::get("ui.gallery.mine"), 11., white(0xC0)))
                    .on_hover_text(L::get("ui.gallery.mine_tip"))
                    .changed();
                ui.add_space(12.);
            }
            if style::button(ui, L::get("ui.gallery.refresh"), 10., white(0x20), (12., 4.)).clicked() {
                self.thumbnails.clear_cache();
                job = Some(Action::List);
            }
            if self.busy {
                ui.spinner();
            }
        });
        ui.add_space(10.);
        if signed_in {
            if !self.busy
                && style::button(ui, L::get("ui.gallery.import_package"), 10., white(0x20), (12., 4.)).clicked()
            {
                if let Some(path) = rfd::FileDialog::new().add_filter("ZIP", &["zip"]).pick_file() {
                    self.hide();
                    self.review.import(path);
                    ui.ctx().request_repaint();
                    return;
                }
            }
            ui.add_space(6.);
        }
        if filter_changed {
            self.number = 1;
            job = Some(Action::List);
        }

        // Keep the filters and pager visible while scrolling through up to 24 designs.
        let reset_scroll = matches!(job, Some(Action::List)) || self.tiles.is_empty();
        let mut scroll = egui::ScrollArea::vertical()
            .id_salt("gallery-cards")
            .auto_shrink([false, true])
            .max_height((ui.available_height() - 42.).max(60.));
        if reset_scroll {
            scroll = scroll.vertical_scroll_offset(0.);
        }
        scroll.show(ui, |ui| self.cards(ui, &mut job));

        // The pager (only with more than one page) and the status
        ui.add_space(8.);
        ui.horizontal_wrapped(|ui| {
            let pages = self.total.div_ceil(24).max(1);
            if pages > 1 {
                let fill = white(0x20);
                let back = style::button_colored(ui, "◀", 10., fill, white(if self.number > 1 { 0xFF } else { 0x4D }), (10., 3.), true);
                if back.clicked() && self.number > 1 {
                    self.number -= 1;
                    job = Some(Action::List);
                }
                ui.add_space(6.);
                style::label(
                    ui,
                    L::get_args("ui.gallery.page", &[self.number.to_string().as_str().into(), pages.to_string().as_str().into()]),
                    11.,
                    white(0x80),
                );
                ui.add_space(6.);
                let next = style::button_colored(ui, "▶", 10., fill, white(if self.more { 0xFF } else { 0x4D }), (10., 3.), true);
                if next.clicked() && self.more {
                    self.number = self.number.saturating_add(1);
                    job = Some(Action::List);
                }
                ui.add_space(16.);
            }
            if let Some(path) = &self.saved {
                style::label(ui, L::get_args("ui.recovery.saved", &[path.to_string_lossy().as_ref().into()]), 11., white(0x80));
            } else if let Some(status) = self.status {
                style::label(ui, L::get(status), 11., white(0x80));
            } else if self.busy && self.tiles.is_empty() {
                style::label(ui, L::get("ui.gallery.loading"), 11., white(0x80));
            } else if !self.busy && self.tiles.is_empty() {
                style::label(ui, L::get(if self.mine { "ui.gallery.empty_mine" } else { "ui.gallery.empty" }), 11., white(0x80));
            }
        });
        if let Some(job) = job.or_else(|| self.confirm_apply(ui.ctx())) {
            self.start(api, job);
        }
    }

    // Keep the warning and both choices together, independent of the card's
    // scroll position. A changed car or page invalidates the pending choice.
    fn confirm_apply(&mut self, ctx: &egui::Context) -> Option<Action> {
        use super::style::{self, white, RED};
        let id = self.apply_prompt.take()?;
        let card = self.tiles.iter().map(|tile| &tile.card).find(|card| {
            card.id == id && card.can_apply(self.paint_car.as_ref(), self.mine)
        })?;
        let dialog = egui::Modal::new(egui::Id::new("gallery-apply")).show(ctx, |ui| {
            let screen = ctx.screen_rect();
            ui.set_width((screen.width() - 48.).clamp(120., 380.));
            ui.spacing_mut().item_spacing.y = 8.;
            let car = card.car_name.as_deref().filter(|n| !n.is_empty()).unwrap_or(&card.car_id);
            let heading = format!("{} · {} · {}", card.game_badge(), car, card.title);
            ui.add(egui::Label::new(style::text(heading, 13., white(0xFF)).strong()).truncate());
            egui::ScrollArea::vertical()
                .max_height((screen.height() - 130.).max(40.))
                .show(ui, |ui| {
                    style::label(ui, L::get("ui.gallery.apply_confirm"), 12., white(0xE0));
                });
            ui.horizontal_wrapped(|ui| {
                let cancel = style::button(ui, L::get("x.cancel"), 11., white(0x20), (10., 5.));
                let apply = style::button(ui, L::get("ui.gallery.apply"), 11., RED, (10., 5.));
                (cancel.clicked(), apply.clicked())
            }).inner
        });
        let (cancel, apply) = dialog.inner;
        if cancel || dialog.should_close() {
            return None;
        }
        if apply {
            return Some(Action::Apply(card.clone()));
        }
        self.apply_prompt = Some(id);
        None
    }

    fn cards(&mut self, ui: &mut egui::Ui, job: &mut Option<Action>) {
        use super::style::{self, white, RED};
        use egui::Color32;
        // The cards (Width 236, #14FFFFFF with a #20FFFFFF rim), as many on a row as fit
        let cols = ((ui.available_width() / 248.).floor() as usize).max(1);
        for row in self.tiles.chunks(cols) {
            ui.horizontal_top(|ui| {
                ui.spacing_mut().item_spacing.x = 12.;
                for tile in row {
                    let c = &tile.card;
                    egui::Frame::new()
                        .fill(white(0x14))
                        .stroke(egui::Stroke::new(1.0_f32, white(0x20)))
                        .corner_radius(8)
                        .show(ui, |ui| {
                            ui.set_width(236.);
                            ui.spacing_mut().item_spacing.y = 0.;
                            let picture = egui::vec2(236., 124.);
                            match &tile.texture {
                                Some(t) => {
                                    let image = ui.add(
                                        egui::Image::new(t)
                                            .uv(thumbnails::preview_crop(t.size_vec2(), picture))
                                            .fit_to_exact_size(picture)
                                            .maintain_aspect_ratio(false)
                                            .corner_radius(egui::CornerRadius { nw: 8, ne: 8, sw: 0, se: 0 })
                                            .sense(egui::Sense::click()),
                                    );
                                    if c.viewable() {
                                        let image = image.on_hover_text(L::get("ui.gallery.view_hint")).on_hover_cursor(egui::CursorIcon::PointingHand);
                                        if image.clicked() && !self.busy {
                                            *job = Some(Action::View(c.clone(), Destination::PaintBooth));
                                        }
                                    }
                                }
                                None => {
                                    ui.allocate_ui_with_layout(picture, egui::Layout::top_down(egui::Align::Center), |ui| {
                                        ui.set_width(picture.x);
                                        ui.add_space(picture.y * 0.3);
                                        if tile.failed {
                                            style::label(ui, L::get("ui.gallery.error"), 10., white(0x90));
                                        } else {
                                            ui.spinner();
                                        }
                                    });
                                }
                            }
                            egui::Frame::new().inner_margin(egui::Margin { left: 10, right: 10, top: 8, bottom: 10 }).show(ui, |ui| {
                                ui.set_width(216.);
                                ui.add(egui::Label::new(style::text(c.title.clone(), 12., Color32::WHITE).strong()).truncate().selectable(false));
                                ui.add_space(2.);
                                let mut meta = L::get_args(
                                    "ui.gallery.meta",
                                    &[
                                        c.game_badge().into(),
                                        c.car_name.as_deref().filter(|n|!n.is_empty()).unwrap_or(&c.car_id).into(),
                                        c.username.as_deref().unwrap_or("").into(),
                                    ],
                                );
                                if !c.is_public {
                                    meta.push_str(&format!(" · {}", L::get("ui.gallery.private")));
                                }
                                ui.add(egui::Label::new(style::text(meta, 10., white(0x90))).truncate().selectable(false));
                                let can_apply = c.can_apply(self.paint_car.as_ref(), self.mine);
                                if !c.has_mesh && !can_apply {
                                    ui.add_space(6.);
                                    style::label(ui, L::get("ui.gallery.no_model"), 10., white(0x70));
                                }
                                ui.add_space(8.);
                                ui.horizontal_wrapped(|ui| {
                                    ui.spacing_mut().item_spacing = egui::vec2(6., 4.);
                                    let red = style::alpha(RED, 0x30);
                                    let enabled = !self.busy;
                                    if c.viewable()
                                        && style::button_colored(ui, L::get("ui.gallery.open"), 10., red, Color32::WHITE, (10., 4.), enabled).clicked()
                                    {
                                        *job = Some(Action::View(c.clone(), Destination::PaintBooth));
                                    }
                                    if can_apply
                                        && style::button_colored(ui, L::get("ui.gallery.apply"), 10., red, Color32::WHITE, (10., 4.), enabled).clicked()
                                    {
                                        self.confirm = None;
                                        self.apply_prompt = Some(c.id);
                                    }
                                    if c.viewable()
                                        && style::button_colored(ui, L::get("ui.paintbooth.browser"), 10., white(0x20), Color32::WHITE, (10., 4.), enabled).clicked()
                                    {
                                        *job = Some(Action::View(c.clone(), Destination::Browser));
                                    }
                                    if style::button_colored(ui, L::get("ui.recovery.save"), 10., red, Color32::WHITE, (10., 4.), enabled).clicked() {
                                        if let Some(path) = rfd::FileDialog::new()
                                            .set_file_name(format!("livery-{}.json", c.id))
                                            .save_file()
                                        {
                                            *job = Some(Action::Save(c.clone(), path));
                                        }
                                    }
                                    if self.mine && self.confirm == Some(c.id) {
                                        style::label(ui, L::get_args("ui.gallery.delete_confirm", &[c.title.as_str().into()]), 10., white(0xC0));
                                        if style::button_colored(ui, L::get("ui.linux.continue"), 10., red, Color32::WHITE, (10., 4.), enabled).clicked() {
                                            *job = Some(Action::Delete(c.id));
                                            self.confirm = None;
                                        }
                                        if style::button_colored(ui, L::get("x.cancel"), 10., white(0x20), Color32::WHITE, (10., 4.), enabled).clicked() {
                                            self.confirm = None;
                                        }
                                    } else if self.mine
                                        && style::button_colored(ui, L::get("ui.gallery.delete"), 10., red, Color32::WHITE, (10., 4.), enabled).clicked()
                                    {
                                        self.confirm = Some(c.id);
                                    }
                                });
                            });
                        });
                }
            });
            ui.add_space(12.);
        }
    }
}
