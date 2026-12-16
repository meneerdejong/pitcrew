use eframe::egui;
use pitcrew_services::{phrases::L, storage::LocalTelemetryStore};
use std::time::{Duration, Instant};
const ENABLED: &str = "ui_auto_sync";
const ASKED: &str = "ui_auto_sync_asked";
#[derive(Default)]
pub(super) struct Automatic {
    user: Option<i32>,
    enabled: bool,
    ask: bool,
    ready: Option<Instant>,
    last: i32,
    queued: bool,
}
impl Automatic {
    pub fn reset(&mut self, store: &LocalTelemetryStore, id: i32) {
        self.user = Some(id);
        self.enabled = store
            .get_coach_setting(ENABLED)
            .ok()
            .flatten()
            .is_some_and(|s| s.eq_ignore_ascii_case("true"));
        self.ask = !self.enabled && matches!(store.get_coach_setting(ASKED), Ok(None));
        self.ready = None;
        self.last = 0;
        self.queued = self.enabled;
    }
    pub fn tick(
        &mut self,
        store: &LocalTelemetryStore,
        id: i32,
        session: i32,
        allowed: bool,
    ) -> bool {
        if self.user != Some(id) {
            self.reset(store, id);
        }
        // Preserve the final sync when a manual job is still using the store. Like
        // SessionRecorder.TelemetrySaved, periodic checks only run during a drive.
        if self.enabled && self.last > 0 && self.last != session {
            self.queued = true;
        }
        self.last = session;
        let due = session > 0 && self.ready.is_none_or(|t| t <= Instant::now());
        if !self.enabled || !allowed || !(self.queued || due) {
            return false;
        }
        self.queued = false;
        self.ready = Some(Instant::now() + Duration::from_secs(5 * 60));
        true
    }
    fn choose(&mut self, store: &LocalTelemetryStore, on: bool) -> Result<(), String> {
        store
            .save_experiment_settings_atomically(&[
                (ENABLED, if on { "True" } else { "False" }),
                (ASKED, "True"),
            ])
            .map_err(|e| e.to_string())?;
        self.enabled = on;
        self.queued = on;
        self.ask = false;
        self.ready = None;
        Ok(())
    }
    pub fn ui(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) -> Result<(), String> {
        let title = L::get("x.auto_sync_during_session");
        let mut on = self.enabled;
        if ui
            .checkbox(
                &mut on,
                egui::RichText::new(title)
                    .size(11.)
                    .color(egui::Color32::WHITE),
            )
            .changed()
        {
            self.choose(store, on)?;
        }
        Ok(())
    }

    fn should_ask(&self, user: Option<i32>, idle: bool) -> bool {
        idle && self.ask && !self.enabled && user.is_some_and(|id| id > 0) && self.user == user
    }
}

impl super::Account {
    /// Ask once on an idle frame after login. The recorder can still be finishing
    /// the previous driver's session while the account is changing.
    pub(crate) fn auto_prompt(
        &mut self,
        ctx: &egui::Context,
        store: &LocalTelemetryStore,
        idle: bool,
    ) -> Option<String> {
        let user = self.api.user_id();
        if !self.auto.should_ask(user, idle)
            || !self.api.is_logged_in()
            || std::env::var_os("PITCREW_OFFLINE").is_some()
            || !self.idle()
            || !self.manage.can_prompt(&self.api)
        {
            return None;
        }
        let title = L::get("ui.sync.ask_title");
        let answer = ctx.show_viewport_immediate(
            egui::ViewportId::from_hash_of(("pitcrew-sync", user)),
            egui::ViewportBuilder::default()
                .with_title(title.clone())
                .with_inner_size([460., 252.])
                .with_min_inner_size([320., 180.])
                .with_window_level(egui::WindowLevel::AlwaysOnTop),
            |ctx, class| {
                let mut picked = None;
                let mut draw = |ui: &mut egui::Ui| {
                    egui::ScrollArea::vertical().show(ui, |ui| {
                        super::look::header(ui, title.clone(), super::look::RED);
                        let setting = L::get("x.auto_sync_during_session");
                        super::look::text(
                            ui,
                            L::get_args("ui.sync.ask_text", &[setting.into()]),
                            13.,
                            0xCC,
                        );
                        ui.add_space(12.);
                        ui.horizontal_wrapped(|ui| {
                            if ui.button(L::get("ui.sync.ask_no")).clicked() {
                                picked = Some(false);
                            }
                            if super::look::button(
                                ui,
                                L::get("ui.sync.ask_yes"),
                                super::look::RED,
                                egui::Color32::WHITE,
                            )
                            .clicked()
                            {
                                picked = Some(true);
                            }
                        });
                    });
                };
                let closed = if class == egui::ViewportClass::Embedded {
                    let mut open = true;
                    egui::Window::new(title.clone())
                        .open(&mut open)
                        .default_size([444., 230.])
                        .show(ctx, &mut draw);
                    !open
                } else {
                    egui::CentralPanel::default()
                        .frame(
                            egui::Frame::new()
                                .fill(egui::Color32::from_rgb(20, 24, 34))
                                .inner_margin(16),
                        )
                        .show(ctx, &mut draw);
                    ctx.input(|i| i.viewport().close_requested())
                };
                if closed || ctx.input(|i| i.key_pressed(egui::Key::Escape)) {
                    Some(false)
                } else {
                    picked
                }
            },
        )?;
        let message = match self.auto.choose(store, answer) {
            Ok(()) if answer => L::get("ui.sync.ask_done_yes"),
            Ok(()) => L::get_args("ui.sync.ask_done_no", &[L::get("x.sync_now").into()]),
            Err(message) => {
                // Don't trap the driver in a dialog when the database is read-only.
                self.auto.ask = false;
                message
            }
        };
        ctx.request_repaint();
        Some(message)
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn closing_prompt_keeps_recordings_local_and_only_answers_for_that_driver() {
        use super::*;
        let folder = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(folder.path().to_str()));
        let mut a = Automatic::default();
        a.reset(&db, 5);
        assert!(a.should_ask(Some(5), true));
        assert!(!a.should_ask(None, true));
        assert!(!a.should_ask(Some(5), false));
        assert!(!a.should_ask(Some(6), true));
        a.choose(&db, false).unwrap();
        a.reset(&db, 5);
        assert!(!a.should_ask(Some(5), true));
        assert!(!a.tick(&db, 5, 33, true));
        assert!(!a.tick(&db, 5, 0, true));
        let other = tempfile::tempdir().unwrap();
        let driver = LocalTelemetryStore::new();
        assert!(driver.initialize(other.path().to_str()));
        a.reset(&driver, 6);
        assert!(a.should_ask(Some(6), true));
    }

    #[test]
    fn remembers_explicit_choice_per_driver_and_syncs_after_closing_a_recording() {
        use super::*;
        let folder = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(folder.path().to_str()));
        let mut a = Automatic::default();
        assert!(!a.tick(&db, 5, 0, true));
        assert!(a.ask);
        a.choose(&db, true).unwrap();
        assert!(a.tick(&db, 5, 88, true));
        assert!(!a.tick(&db, 5, 88, true));
        assert!(a.tick(&db, 5, 0, true));
        assert!(!a.tick(&db, 5, 0, false));
        let mut b = Automatic::default();
        b.reset(&db, 5);
        assert!(b.enabled && !b.ask);
        assert!(b.tick(&db, 5, 0, true));
        b.ready = Some(Instant::now());
        assert!(!b.tick(&db, 5, 0, true));
        assert!(b.tick(&db, 5, 89, true));
        assert!(!b.tick(&db, 5, 0, false));
        assert!(b.tick(&db, 5, 0, true));
        assert!(!b.tick(&db, 5, 0, true));
        b.choose(&db, false).unwrap();
        assert!(!b.tick(&db, 5, 102, true));
        assert!(!b.tick(&db, 5, 0, true));
    }
}
