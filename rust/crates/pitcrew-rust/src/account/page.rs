//! TAB 0 of the C# settings drawer (MainWindow.xaml "TAB 0: Account & Sync"): LOGIN on the left (the account form,
//! or who is logged in with the display name, Steam, recovery codes, the data export and deleting the account) and
//! SYNC STATUS on the right (the database, what still waits for the server, automatic sync, the sync buttons, the
//! sessions in the cloud and the driver ratings).
use super::{client, look, Account, L};
use eframe::egui::{self, Color32, RichText};
use pitcrew_services::analysis::{LocalDriverRatings, LocalRatingCalculator};
use pitcrew_services::api::PitCrewApiClient;
use pitcrew_services::joins::texts::AppTexts;
use pitcrew_services::storage::LocalTelemetryStore;
use std::sync::{mpsc, Arc};
use std::thread;
use std::time::{Duration, Instant};

fn recovery_url(page: &str, language: &str) -> String {
    let language = crate::resources::LANGUAGES.iter().find(|(code, _)| *code == language).map_or("en", |(code, _)| *code);
    format!("https://pit.pitcrewdrive.nl/gate/main/{page}.html?lang={language}")
}

/// What the sync column shows: counted away from egui, every five seconds while the page is open.
#[derive(Default)]
pub(super) struct Page {
    registration_email: String,
    recovery_address: Option<String>,
    launching: Option<thread::JoinHandle<std::io::Result<()>>>,
    launch_failure: Option<String>,
    counts: Option<Counts>,
    store: usize,
    next: Option<Instant>,
    pending: Option<mpsc::Receiver<Counts>>,
    coach: Option<mpsc::Receiver<String>>,
    details: ServerDetails,
    details_due: Option<Instant>,
    details_request: Option<mpsc::Receiver<ServerDetails>>,
}

#[derive(Default)]
struct ServerDetails {
    ratings: Option<LocalDriverRatings>,
    remaining: Option<i32>,
}

impl ServerDetails {
    fn read(api: &PitCrewApiClient) -> Self {
        let Some(profile) = api.capability_auth() else { return Self::default() };
        let current = || api.capability_auth().is_some_and(|p| Arc::ptr_eq(&p, &profile));
        let ratings = api.get_ratings().map(|r| LocalDriverRatings {
            safety_rating: r.safety_rating as f32,
            safety_class: r.safety_class,
            total_xp: r.total_xp,
            xp_level: r.xp_level,
            sessions_completed: r.sessions_completed,
            total_laps: r.total_laps,
            total_drive_time_hours: r.total_drive_time_hours as f32,
            tracks_driven: r.tracks_driven,
            cars_driven: r.cars_driven,
            ..Default::default()
        });
        if !current() { return Self::default(); }
        let remaining = api.get_recovery_codes_left();
        if current() { Self { ratings, remaining } } else { Self::default() }
    }

    fn ratings<'a>(&'a self, local: &'a Counts) -> Option<&'a LocalDriverRatings> {
        self.ratings.as_ref().or(local.ratings.as_ref())
    }
}

#[derive(Clone, Default)]
struct Counts {
    path: String,
    size: i64,
    records: i32,
    sessions: i32,
    telemetry: i32,
    laps: i32,
    coach: i32,
    ratings: Option<LocalDriverRatings>,
}

/// The C# UpdateSettingsInfo, with the local driver ratings the C# falls back to.
fn count(store: &LocalTelemetryStore) -> Counts {
    let stats = store.get_sync_stats().unwrap_or_default();
    Counts {
        path: store.get_database_path(),
        size: store.get_database_size(),
        records: store.total_records(),
        sessions: stats.unsynced_sessions,
        telemetry: stats.unsynced_telemetry,
        laps: stats.unsynced_lap_times,
        coach: store.get_unsynced_coach_settings_count().unwrap_or(0),
        ratings: LocalRatingCalculator::new(store, &AppTexts)
            .get_current_ratings()
            .filter(|r| r.sessions_completed > 0),
    }
}

/// The C# SyncCoachButton_Click: the coach prompts changed here go up (the server only takes them from an admin), the
/// server's prompts come down where they differ. The coach lines are not part of it.
pub(super) fn sync_coach(store: &LocalTelemetryStore, api: &PitCrewApiClient) -> String {
    let mut pushed = Vec::new();
    for (key, value) in store.get_unsynced_coach_settings().unwrap_or_default() {
        if let Some(persona) = key.strip_suffix("_system_prompt") {
            if api.save_coach_prompt(persona, &value) {
                pushed.push(key.clone());
            }
        }
    }
    if !pushed.is_empty() {
        let _ = store.mark_coach_settings_synced(&pushed);
    }
    let mut pulled = 0;
    for persona in ["jack", "carlo", "fred"] {
        let Some(reply) = api.get_coach_prompt(persona) else { continue };
        let server = reply.get("prompt").and_then(|p| p.as_str()).unwrap_or_default();
        if server.is_empty() {
            continue;
        }
        let key = format!("{persona}_system_prompt");
        if store.get_coach_setting(&key).ok().flatten().as_deref() != Some(server)
            && store.save_coach_setting(&key, server).is_ok()
            && store.mark_coach_settings_synced(std::slice::from_ref(&key)).is_ok()
        {
            pulled += 1;
        }
    }
    match (pushed.len() as i32, pulled) {
        (0, 0) => L::get("ui.coach.sync_up_to_date"),
        (up, 0) => L::get_args("ui.coach.sync_uploaded", &[up.into()]),
        (0, down) => L::get_args("ui.coach.sync_downloaded", &[down.into()]),
        (up, down) => L::get_args("ui.coach.sync_uploaded_downloaded", &[up.into(), down.into()]),
    }
}

impl Page {
    fn poll_browser(&mut self) {
        if self.launching.as_ref().is_some_and(|job| job.is_finished()) {
            let Some(job) = self.launching.take() else { return };
            if !matches!(job.join(), Ok(Ok(()))) {
                // The reset text names the password page, never send a code user there.
                let key = if self.recovery_address.as_deref().is_some_and(|url| url.contains("/recover-code.html")) {
                    "ui.recovery.use_code"
                } else {
                    "ui.account.reset_browser_failed"
                };
                self.launch_failure = Some(L::get_args("ui.lang.error", &[L::get(key).into()]));
            }
        }
    }

    // The local count remains responsive while the server is unreachable. The page and
    // both receivers are dropped together on a profile change.
    fn poll_details(&mut self, api: &Arc<PitCrewApiClient>, ctx: &egui::Context) {
        if let Some(rx) = &self.details_request {
            match rx.try_recv() {
                Ok(info) => {
                    self.details = info;
                    self.details_request = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => self.details_request = None,
                Err(mpsc::TryRecvError::Empty) => (),
            }
        }
        if self.details_request.is_none() && self.details_due.is_none_or(|t| t <= Instant::now()) {
            self.details_due = Some(Instant::now() + Duration::from_secs(30));
            let (tx, rx) = mpsc::sync_channel(1);
            self.details_request = Some(rx);
            let api = api.clone();
            let ctx = ctx.clone();
            thread::spawn(move || {
                if tx.send(ServerDetails::read(&api)).is_ok() { ctx.request_repaint(); }
            });
        }
    }

    fn poll(&mut self, store: &Arc<LocalTelemetryStore>, ctx: &egui::Context) {
        let id = Arc::as_ptr(store) as usize;
        if id != self.store {
            self.store = id;
            self.counts = None;
            self.pending = None;
            self.next = None;
        }
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(counts) => {
                    self.counts = Some(counts);
                    self.pending = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => self.pending = None,
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        if self.pending.is_none() && self.next.is_none_or(|t| Instant::now() >= t) {
            self.next = Some(Instant::now() + Duration::from_secs(5));
            let store = store.clone();
            let (tx, rx) = mpsc::sync_channel(1);
            self.pending = Some(rx);
            thread::spawn(move || {
                let _ = tx.send(count(&store));
            });
        }
        ctx.request_repaint_after(Duration::from_secs(5));
    }
    pub(super) fn refresh(&mut self) {
        self.details_due = None;
        self.next = None;
    }
}

impl Account {
    pub fn ui(&mut self, ui: &mut egui::Ui, store: &Arc<LocalTelemetryStore>) {
        if self.api.is_logged_in() && self.pending.is_none() && !self.manage.busy() && !self.cloud.busy() {
            if let Some(n) = self.manage.take_recovery_count() {
                // A background response started before regeneration can still contain the old count.
                self.page.details_request = None;
                self.page.details.remaining = Some(n);
                self.page.details_due = Some(Instant::now() + Duration::from_secs(30));
            }
            self.page.poll_details(&self.api, ui.ctx());
        }
        look::columns(ui, |ui, column| {
            if column == 0 {
                self.login_ui(ui, store);
            } else {
                self.sync_ui(ui, store);
            }
        });
    }

    fn available(&self) -> bool {
        self.request.is_none() && self.pending.is_none() && !self.cloud.busy()
    }

    fn login_ui(&mut self, ui: &mut egui::Ui, store: &Arc<LocalTelemetryStore>) {
        look::header(ui, L::get("x.login"), look::RED);
        let available = self.available();
        if self.manage.active_ui(ui, &self.api, available) {
            self.manage.status_ui(ui);
            return;
        }
        if self.pending.is_some() {
            let key = if self.recording { "ui.account.finish_recording" } else { "ui.dashboard.loading" };
            look::text(ui, L::get(key), 10., 0xB0);
            return;
        }
        ui.add_enabled_ui(!self.manage.busy(), |ui| {
            if self.api.is_logged_in() {
                self.logged_in_ui(ui, store, available);
            } else {
                self.logged_out_ui(ui, available);
            }
        });
        self.manage.status_ui(ui);
    }

    fn logged_out_ui(&mut self, ui: &mut egui::Ui, available: bool) {
        look::text(ui, L::get("ui.account.local_first"), 10., 0xB0);
        ui.add_space(5.);
        look::text(ui, L::get("ui.account.name_label"), 10., 0xB0);
        ui.add(look::field(&mut self.name).char_limit(50));
        look::text(ui, L::get("ui.account.name_public"), 9., 0x80);
        ui.add_space(3.);
        look::text(ui, L::get("ui.account.password_label"), 10., 0xB0);
        let field = ui.add(
            look::field(&mut self.password)
                .password(true)
                .id(crate::desktop::vr_password_id(ui)),
        );
        let enter = field.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
        ui.add_space(3.);
        let email_hint = format!("{} · {}", L::get("ui.linux.email"), L::get("x.register"));
        look::text(ui, email_hint, 11., 0xCC);
        ui.add(look::field(&mut self.page.registration_email).char_limit(254));
        ui.add_enabled_ui(available, |ui| {
            ui.horizontal(|ui| {
                let login = look::button(ui, L::get("x.log_in"), look::RED, Color32::WHITE).clicked()
                    || (enter && available);
                let register =
                    look::button(ui, L::get("x.register"), look::white(0x40), Color32::WHITE).clicked();
                if self.request.is_some() {
                    ui.spinner();
                }
                if !(login || register) {
                    return;
                }
                let name = self.name.trim().to_owned();
                if name.is_empty() || self.password.is_empty() {
                    self.status = Some(L::get("ui.account.enter_credentials"));
                    return;
                }
                let password = std::mem::take(&mut self.password);
                self.status = None;
                if register {
                    self.manage.register(&self.api, name, &self.page.registration_email, password);
                } else {
                    self.login(name, password);
                }
            });
        });
        self.page.poll_browser();
        ui.horizontal_wrapped(|ui| {
            if self.page.launching.is_some() {
                ui.disable();
            }
            for (key, page, color) in [
                ("ui.account.forgot_password", "forgot-password", look::RED),
                ("ui.recovery.use_code", "recover-code", look::white(0x80)),
            ] {
                if look::link(ui, L::get(key), 11., color).clicked() {
                    let address = recovery_url(page, &L::lang());
                    self.page.recovery_address = Some(address.clone());
                    self.page.launch_failure = None;
                    let ctx = ui.ctx().clone();
                    self.page.launching = Some(thread::spawn(move || {
                        let result = webbrowser::open(&address);
                        ctx.request_repaint();
                        result
                    }));
                }
            }
        });
        if let Some(message) = &self.page.launch_failure {
            look::text(ui, message, 10., 0xCC);
        }
        // Keep the correct localized link selectable even if there is no browser.
        if let Some(address) = &self.page.recovery_address {
            ui.add(egui::Label::new(RichText::new(address).size(10.).color(look::TEAL)).wrap().selectable(true));
        }
        if let Some(message) = &self.status {
            look::text(ui, message, 10., 0xCC);
        }
    }

    fn login(&mut self, name: String, password: String) {
        let (tx, rx) = mpsc::sync_channel(1);
        self.request = Some(rx);
        thread::spawn(move || {
            let api = client();
            let result = api.login(&name, &password, None);
            let _ = tx.send(if result.success && api.user_id().is_some_and(|id| id > 0) {
                Ok(api)
            } else {
                Err(result.error.unwrap_or_else(|| L::get("ui.account.login_failed")))
            });
        });
    }

    fn logged_in_ui(&mut self, ui: &mut egui::Ui, _store: &Arc<LocalTelemetryStore>, available: bool) {
        ui.horizontal_wrapped(|ui| {
            ui.label(
                RichText::new(L::get_args(
                    "ui.account.logged_in_as",
                    &[self.api.username().unwrap_or_default().into()],
                ))
                .size(11.)
                .color(Color32::WHITE),
            );
            // The C# asks for a new account name in a dialog when the old one is an email address; here it can be
            // changed at any time.
            if ui
                .add_enabled_ui(available, |ui| {
                    look::link(ui, L::get("ui.account.rename_title"), 10., look::white(0x80))
                })
                .inner
                .clicked()
            {
                self.manage.rename(&self.api);
            }
        });
        ui.add_space(3.);
        ui.horizontal_wrapped(|ui| {
            if look::button(ui, L::get("x.log_out"), look::white(0x40), Color32::WHITE).clicked() {
                self.pending = Some(client());
                self.status = None;
            }
            if look::link(ui, format!("{} ↗", L::get("x.account_sync")), 10., look::TEAL).clicked() {
                ui.ctx().open_url(egui::OpenUrl::new_tab("https://pitcrewdrive.nl/account.html"));
            }
        });
        self.manage.display_ui(ui, &self.api, available);
        self.steam.ui(ui, &self.api);
        self.manage.recovery_ui(ui, &self.api, available, self.page.details.remaining);
        self.manage.privacy_ui(ui, &self.api, available, self.recording);
    }

    fn sync_ui(&mut self, ui: &mut egui::Ui, store: &Arc<LocalTelemetryStore>) {
        look::header(ui, L::get("x.sync_status"), look::RED);
        self.page.poll(store, ui.ctx());
        if let Some(rx) = &self.page.coach {
            match rx.try_recv() {
                Ok(message) => {
                    self.status = Some(message);
                    self.page.coach = None;
                    self.page.refresh();
                }
                Err(mpsc::TryRecvError::Disconnected) => self.page.coach = None,
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        let c = self.page.counts.clone().unwrap_or_else(|| Counts {
            path: store.get_database_path(),
            ..Default::default()
        });
        look::text(ui, L::get_args("ui.settings.db_path", &[c.path.as_str().into()]), 10., 0x60);
        look::text(
            ui,
            L::get_args("ui.settings.db_size", &[(c.size as f64 / 1024.).into(), c.records.into()]),
            10.,
            0x80,
        );
        ui.add_space(4.);
        look::panel(ui, look::white(0x15), |ui| {
            ui.spacing_mut().item_spacing.y = 3.;
            for (key, n) in [
                ("ui.settings.sessions_waiting", c.sessions),
                ("ui.settings.telemetry_records", c.telemetry),
                ("ui.settings.lap_times", c.laps),
                ("ui.settings.coach_settings", c.coach),
            ] {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 6.;
                    look::dot(ui, 6., look::YELLOW);
                    look::text(ui, L::get_args(key, &[n.into()]), 10., 0xCC);
                });
            }
        });
        ui.add_space(4.);
        let logged_in = self.api.is_logged_in() && self.pending.is_none();
        if logged_in {
            if let Err(e) = self.auto.ui(ui, store) {
                self.status = Some(e);
            }
            ui.add_space(4.);
            if let Some(message) = &self.status {
                look::text(ui, message, 11., 0xCC);
                ui.add_space(4.);
            }
        }
        let user = self.api.user_id().filter(|id| *id > 0);
        let reset_ok = user.is_some() && self.session_deletion_available() && store.current_session_id() == 0;
        if !reset_ok || self.reset_for != user {
            self.reset_for = None;
        }
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = egui::vec2(8., 6.);
            if ui
                .add_enabled_ui(logged_in && !self.cloud.busy() && !self.manage.busy(), |ui| {
                    look::button_sized(ui, L::get("x.sync_now"), look::TEAL, Color32::BLACK, 11., egui::vec2(14., 6.))
                })
                .inner
                .clicked()
            {
                self.cloud.synchronize(store, &self.api, &self.corner_reports);
                self.status = None;
                self.page.refresh();
            }
            if ui
                .add_enabled_ui(reset_ok && self.reset_for.is_none(), |ui| {
                    look::button_sized(ui, L::get("x.reset_sync"), look::CORAL, Color32::WHITE, 10., egui::vec2(10., 6.))
                })
                .inner
                .on_hover_text(L::get("x.mark_all_data_as_unsynced_so_it_can_be_u"))
                .clicked()
            {
                self.reset_for = user;
            }
            if ui
                .add_enabled_ui(logged_in && self.page.coach.is_none(), |ui| {
                    look::button_sized(ui, L::get("x.sync_coach"), look::white(0x40), Color32::WHITE, 10., egui::vec2(10., 6.))
                })
                .inner
                .on_hover_text(L::get("x.send_customised_coach_prompts_and_respon"))
                .clicked()
            {
                let (tx, rx) = mpsc::sync_channel(1);
                let (store, api) = (store.clone(), self.api.clone());
                self.page.coach = Some(rx);
                self.status = None;
                thread::spawn(move || {
                    let _ = tx.send(sync_coach(&store, &api));
                });
            }
            if self.page.coach.is_some() {
                ui.spinner();
            }
        });
        if self.reset_for.is_some() {
            look::panel(ui, look::white(0x10), |ui| {
                ui.label(RichText::new(L::get("ui.sync.reset_title")).size(11.).strong().color(Color32::WHITE));
                look::text(ui, L::get("ui.sync.reset_confirm"), 10., 0xCC);
                ui.horizontal(|ui| {
                    if look::button_sized(ui, L::get("x.reset_sync"), look::CORAL, Color32::WHITE, 10., egui::vec2(10., 6.))
                        .clicked()
                    {
                        if let Some(id) = self.reset_for.take() {
                            self.status = Some(
                                crate::profile_sync::reset_at(&self.root, store, &self.api, id)
                                    .map(|done| {
                                        L::get(if done { "ui.sync.reset_done" } else { "ui.account.finish_recording" })
                                    })
                                    .unwrap_or_else(|e| e),
                            );
                            self.page.refresh();
                        }
                    }
                    if look::button_sized(ui, L::get("x.cancel"), look::white(0x40), Color32::WHITE, 10., egui::vec2(10., 6.))
                        .clicked()
                    {
                        self.reset_for = None;
                    }
                });
            });
        }
        ui.add_space(10.);
        look::text(ui, L::get("ui.sync.on_demand_hint"), 10., 0x99);
        ui.add_space(4.);
        if logged_in && !self.manage.busy() {
            self.cloud.ui(ui, store, &self.api);
        }
        let available = self.available();
        self.manage.local_export_ui(ui, &self.api, store, available);
        if let (true, Some(r)) = (logged_in, self.page.details.ratings(&c)) {
            ui.add_space(10.);
            ratings(ui, r);
        }
    }
}

/// The C# RatingsPanel: safety rating and class, XP and level, and what was driven.
fn ratings(ui: &mut egui::Ui, r: &LocalDriverRatings) {
    look::panel(ui, look::white(0x10), |ui| {
        ui.spacing_mut().item_spacing.y = 3.;
        ui.label(RichText::new(L::get("x.ratings")).size(10.).strong().color(look::YELLOW));
        let row = |ui: &mut egui::Ui, label: String, value: String, extra: String| {
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 0.;
                ui.label(RichText::new(label).size(10.).color(look::white(0x80)));
                ui.label(RichText::new(value).size(10.).strong().color(look::TEAL));
                if !extra.is_empty() {
                    ui.add_space(6.);
                    ui.label(RichText::new(extra).size(10.).strong().color(look::YELLOW));
                }
            });
        };
        row(ui, L::get("x.safety_3"), format!("{:.2}", r.safety_rating), format!("[{}]", r.safety_class));
        row(ui, "⭐ XP: ".into(), r.total_xp.to_string(), r.xp_level.clone());
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 0.;
            look::text(ui, "📊 ", 10., 0x80);
            look::text(
                ui,
                L::get_args(
                    "ui.ratings.stats",
                    &[
                        r.sessions_completed.into(),
                        r.total_laps.into(),
                        r.tracks_driven.into(),
                        r.cars_driven.into(),
                    ],
                ),
                10.,
                0x80,
            );
        });
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;

    #[test]
    fn failed_browser_keeps_the_correct_recovery_address_selectable() {
        for route in ["forgot-password", "recover-code"] {
            let address = recovery_url(route, "nl");
            let mut page = Page {
                recovery_address: Some(address.clone()),
                launching: Some(thread::spawn(|| Err(std::io::Error::other("no handler")))),
                ..Default::default()
            };
            let end = Instant::now() + Duration::from_secs(3);
            while page.launching.is_some() && Instant::now() < end {
                page.poll_browser();
                thread::sleep(Duration::from_millis(5));
            }
            assert!(page.launch_failure.is_some());
            assert_eq!(page.recovery_address.as_deref(), Some(address.as_str()));
        }
    }

    #[test]
    fn both_recovery_links_use_a_supported_site_language() {
        assert_eq!(super::recovery_url("forgot-password", "nl"), "https://pit.pitcrewdrive.nl/gate/main/forgot-password.html?lang=nl");
        assert_eq!(super::recovery_url("recover-code", "unknown"), "https://pit.pitcrewdrive.nl/gate/main/recover-code.html?lang=en");
    }

    #[test]
    fn ratings_prefer_the_active_profile_and_keep_local_values_when_the_service_is_down() {
        let server = TestServer::start();
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        let local = Counts {
            ratings: Some(LocalDriverRatings { total_xp: 7, ..Default::default() }),
            ..Default::default()
        };
        assert_eq!(ServerDetails::read(&api).ratings(&local).unwrap().total_xp, 7);
        assert!(server.take().is_empty());
        server.push(200, r#"{"user_id":42,"username":"A","token":"test-only"}"#);
        assert!(api.login("A", "test", None).success);
        server.take();
        server.push(200, r#"{"success":true,"ratings":{"total_xp":554,"sessions_completed":9}}"#);
        server.push(200, r#"{"remaining":3}"#);
        let info = ServerDetails::read(&api);
        let calls = server.take();
        assert_eq!(calls[0].target, "/api/ratings");
        assert_eq!(calls[1].target, "/api/account/recovery-codes");
        assert_eq!(info.remaining, Some(3));
        assert_eq!(info.ratings(&local).unwrap().total_xp, 554);
        server.push(503, "{}");
        server.push(200, r#"{"remaining":0}"#);
        let info = ServerDetails::read(&api);
        assert_eq!(info.remaining, Some(0));
        assert_eq!(info.ratings(&local).unwrap().total_xp, 7);
    }

    #[test]
    fn sync_coach_pushes_changed_prompts_and_takes_the_servers_prompts() {
        let server = TestServer::start();
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        let temp = tempfile::tempdir().unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(Some(temp.path().to_str().unwrap())));
        store.save_coach_setting("jack_system_prompt", "local prompt").unwrap();
        store.save_coach_setting("ui_text_size", "115").unwrap();
        server.push(200, "{}");
        server.push(200, r#"{"prompt":"local prompt"}"#);
        server.push(200, r#"{"prompt":"server prompt"}"#);
        server.push(200, "{}");
        let message = sync_coach(&store, &api);
        let requests = server.take();
        assert_eq!(requests[0].target, "/api/coach/jack/prompt");
        assert_eq!(requests.len(), 4);
        assert_eq!(message, L::get_args("ui.coach.sync_uploaded_downloaded", &[1.into(), 1.into()]));
        assert_eq!(store.get_coach_setting("carlo_system_prompt").unwrap().as_deref(), Some("server prompt"));
        // Both prompts are in step with the server now; local preferences were never part of the sync.
        assert!(store.get_unsynced_coach_settings().unwrap().is_empty());
        assert_eq!(store.get_coach_setting("ui_text_size").unwrap().as_deref(), Some("115"));
    }
}
