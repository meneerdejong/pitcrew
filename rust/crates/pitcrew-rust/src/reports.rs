use eframe::egui;
use pitcrew_core::championship::dotnet::utc_now_iso;
use pitcrew_services::{
    api::{
        bug_report::ContextValue, BugReportAreas, BugReportBuilder as Builder, BugReportInput,
        BugReportKinds, BugReportPayload, BugReportSendError, CrashInfo, PendingCrash,
        PitCrewApiClient,
    },
    logging::{AppLog, LogRedactor},
    phrases::L,
};
use std::sync::{
    atomic::{AtomicBool, AtomicU64, Ordering},
    mpsc, Arc,
};

pub fn install_crash_handler() {
    let old = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |info| {
        let message = info
            .payload()
            .downcast_ref::<&str>()
            .copied()
            .or_else(|| info.payload().downcast_ref::<String>().map(String::as_str))
            .unwrap_or("Rust panic");
        let stack = std::backtrace::Backtrace::force_capture().to_string();
        PendingCrash::save(
            AppLog::folder(),
            "Rust panic",
            message,
            &stack,
            "PitCrew RUST",
            &utc_now_iso(),
            env!("CARGO_PKG_VERSION"),
            &LogRedactor,
        );
        old(info);
    }));
}
/// The active profile and drive remain bound to the report even when settings are hidden.
#[derive(Clone)]
struct Context {
    api: Arc<PitCrewApiClient>,
    owner: Option<i32>,
    origin: String,
    game: Option<&'static str>,
    session: i32,
}

impl Context {
    fn current(&self) -> bool {
        self.api.user_id() == self.owner && self.api.base_url() == self.origin
    }
}

// Screenshot events may arrive several frames later, including after switching profiles.
#[derive(Clone, Copy, PartialEq, Eq, Default, Hash)]
struct ReportId(u64);
impl ReportId {
    fn next() -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(1);
        Self(NEXT.fetch_add(1, Ordering::Relaxed))
    }
}

#[derive(Default)]
pub struct Reports {
    id: ReportId,
    awaiting_shot: bool,
    thumbnail: Option<egui::TextureHandle>,
    /// The report window (the C# BugReportWindow) is open.
    open: bool,
    context: Option<Context>,
    form: BugReportInput,
    crash: Option<CrashInfo>,
    shot: Option<Vec<u8>>,
    include_shot: bool,
    preview: Option<(BugReportPayload, String)>,
    result: String,
    sent: bool,
    job: Option<(
        mpsc::Receiver<pitcrew_services::api::BugReportSendResult>,
        Arc<AtomicBool>,
    )>,
}
impl Drop for Reports {
    fn drop(&mut self) {
        if let Some((_, flag)) = &self.job {
            flag.store(true, Ordering::Release);
        }
    }
}

impl Reports {
    pub fn load() -> Self {
        let mut state = Self::default();
        state.crash = PendingCrash::load(AppLog::folder(), &utc_now_iso());
        state
    }
    /// Replacing the complete draft also drops its receiver and signals cancellation to the sender.
    fn close(&mut self) {
        let context = self.context.take();
        let pending = self.crash.take();
        *self = Self::default();
        self.context = context;
        self.crash = pending;
    }

    fn cancel_or_close(&mut self) {
        if let Some((_, flag)) = self.job.take() {
            flag.store(true, Ordering::Release);
            self.result.clear();
        } else {
            self.close();
        }
    }

    fn begin(&mut self, crash: Option<CrashInfo>) {
        self.close();
        self.id = ReportId::next();
        self.open = true;
        if let Some(crash) = crash {
            let (user, machine) = identifiers();
            self.form.kind = BugReportKinds::CRASH.into();
            self.form.title =
                Builder::crash_title(&crash, &LogRedactor, user.as_deref(), machine.as_deref());
            self.form.crash = Some(crash);
        }
    }

    /// Called every frame by the main window: draws the report window when it
    /// is open, and asks about a crash from the last run. True when the crash is to be reported (the report window
    /// opens and the main window shows the General tab).
    pub fn prompt(&mut self, ctx: &egui::Context) -> bool {
        self.window(ctx);
        let Some(crash) = self.crash.as_ref() else {
            return false;
        };
        let mut action = None;
        egui::Window::new(L::get("bug.window_title"))
            .collapsible(false)
            .resizable(true)
            .show(ctx, |ui| {
                ui.label(
                    L::get("bug.crash_prompt")
                        .replace("{0}", &crash.message.chars().take(200).collect::<String>()),
                );
                ui.horizontal(|ui| {
                    if ui.button(L::get("bug.button")).clicked() {
                        action = Some(true);
                    }
                    if ui.button(L::get("bug.close")).clicked() {
                        action = Some(false);
                    }
                });
            });
        if let Some(report) = action {
            let crash = self.crash.take().unwrap();
            PendingCrash::clear(AppLog::folder());
            if report {
                self.begin(Some(crash));
                return true;
            }
        }
        false
    }
    /// The General tab's Report a bug button: a screenshot of the window as it is, then the report window.
    pub fn open(&mut self, ctx: &egui::Context) {
        if !self.open {
            self.begin(None);
            self.awaiting_shot = true;
            ctx.send_viewport_cmd(egui::ViewportCommand::Screenshot(egui::UserData::new(
                self.id,
            )));
        }
    }

    /// Check the current driver before drawing the report or handling screenshot events.
    pub fn bind(&mut self, api: &Arc<PitCrewApiClient>, game: Option<&'static str>, session: i32) {
        if let Some(c) = &mut self.context {
            if Arc::ptr_eq(&c.api, api) && c.current() {
                c.game = game;
                c.session = session;
                return;
            }
            self.close();
        }
        self.context = Some(Context {
            api: api.clone(),
            owner: api.user_id(),
            origin: api.base_url(),
            game,
            session,
        });
    }

    fn window(&mut self, ctx: &egui::Context) {
        if !self.open {
            return;
        }
        let Some(c) = self.context.clone() else {
            return;
        };
        if !c.current() {
            self.close();
            self.context = None;
            return;
        }
        let title = L::get("bug.window_title");
        let mut close = false;
        ctx.show_viewport_immediate(
            egui::ViewportId::from_hash_of("pitcrew-bug-report"),
            egui::ViewportBuilder::default()
                .with_title(title.clone())
                .with_inner_size([580., 740.])
                .with_min_inner_size([380., 320.]),
            |ctx, class| {
                if class == egui::ViewportClass::Embedded {
                    let mut open = true;
                    egui::Window::new(title.clone())
                        .open(&mut open)
                        .show(ctx, |ui| self.ui(ui, &c));
                    close = !open;
                } else {
                    egui::CentralPanel::default()
                        .frame(
                            egui::Frame::new()
                                .fill(egui::Color32::from_rgb(0x10, 0x18, 0x27))
                                .inner_margin(egui::Margin::same(18)),
                        )
                        .show(ctx, |ui| self.ui(ui, &c));
                    close = ctx.input(|i| i.viewport().close_requested());
                }
            },
        );
        if close {
            self.close();
        }
    }

    pub fn events(&mut self, ctx: &egui::Context) {
        if !self.open || !self.awaiting_shot {
            return;
        }
        let shot = ctx.input(|i| {
            i.events.iter().find_map(|e| match e {
                egui::Event::Screenshot {
                    user_data, image, ..
                } if user_data
                    .data
                    .as_ref()
                    .and_then(|d| d.downcast_ref::<ReportId>())
                    == Some(&self.id) =>
                {
                    Some(image.clone())
                }
                _ => None,
            })
        });
        if let Some(img) = shot {
            self.awaiting_shot = false;
            let (w, h) = (img.width() as u32, img.height() as u32);
            if w == 0 || h == 0 || u64::from(w) * u64::from(h) > 16_777_216 {
                return;
            }
            let rgb = image::RgbImage::from_fn(w, h, |x, y| {
                let color = img[(x as usize, y as usize)];
                image::Rgb([color.r(), color.g(), color.b()])
            });
            let scaled = if w > 1280 {
                image::imageops::resize(
                    &rgb,
                    1280,
                    (1280u64 * u64::from(h) / u64::from(w)).max(1) as u32,
                    image::imageops::FilterType::Triangle,
                )
            } else {
                rgb
            };
            let mut jpg = Vec::new();
            if image::codecs::jpeg::JpegEncoder::new_with_quality(&mut jpg, 75)
                .encode_image(&scaled)
                .is_ok()
                && jpg.len() <= Builder::MAX_SCREENSHOT_BYTES
            {
                let thumb = image::DynamicImage::ImageRgb8(scaled)
                    .thumbnail(240, 80)
                    .to_rgb8();
                self.thumbnail = Some(ctx.load_texture(
                    "report-thumbnail",
                    egui::ColorImage::from_rgb(
                        [thumb.width() as usize, thumb.height() as usize],
                        thumb.as_raw(),
                    ),
                    egui::TextureOptions::LINEAR,
                ));
                self.shot = Some(jpg);
            }
        }
    }
    fn poll(&mut self) {
        if let Some((rx, _)) = &self.job {
            match rx.try_recv() {
                Ok(reply) => {
                    self.job = None;
                    self.sent = reply.success;
                    self.result = if reply.success {
                        L::get_args(
                            "bug.sent",
                            &[if reply.reference.is_empty() {
                                "—"
                            } else {
                                &reply.reference
                            }
                            .into()],
                        )
                    } else if reply.error == BugReportSendError::Cancelled {
                        String::new()
                    } else {
                        L::get(match reply.error {
                            BugReportSendError::NotLoggedIn => "bug.error_not_logged_in",
                            BugReportSendError::NotSupported => "bug.error_not_supported",
                            BugReportSendError::RateLimited => "bug.error_rate_limited",
                            BugReportSendError::TooLarge => "bug.error_too_large",
                            BugReportSendError::Network => "bug.error_network",
                            _ => "bug.error_server",
                        })
                        .replace("{0}", &reply.status_code.to_string())
                    };
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.job = None;
                    self.result = L::get("bug.error_network");
                }
                _ => {}
            }
        }
    }

    fn snapshot(&self, c: &Context) -> BugReportInput {
        let mut input = self.form.clone();
        if input.kind == BugReportKinds::FEATURE {
            input.steps.clear();
        }
        if self.include_shot && input.crash.is_none() {
            input.screenshot = self.shot.clone();
        }
        input.context = vec![
            (
                "app_version".into(),
                ContextValue::Text(env!("CARGO_PKG_VERSION").into()),
            ),
            ("os".into(), ContextValue::Text(std::env::consts::OS.into())),
            ("client".into(), ContextValue::Text(crate::NAME.into())),
            ("ui_language".into(), ContextValue::Text(L::lang())),
            (
                "game".into(),
                ContextValue::Text(c.game.unwrap_or_default().into()),
            ),
            (
                "local_session_id".into(),
                ContextValue::Int(c.session.into()),
            ),
        ];
        input
    }

    fn valid_title(&self) -> bool {
        self.form.title.trim().encode_utf16().take(3).count() >= 3
    }

    fn ui(&mut self, ui: &mut egui::Ui, c: &Context) {
        self.poll();
        if ui.input(|i| i.key_pressed(egui::Key::Escape)) {
            self.cancel_or_close();
            return;
        }
        let mut cancel = false;
        egui::ScrollArea::vertical()
            .id_salt(("bug-report", self.id))
            .show(ui, |ui| {
                let mut changed = false;
                ui.strong(L::get("bug.window_title"));
                ui.add_enabled_ui(self.job.is_none() && !self.sent, |ui| {
                    if let Some(crash) = &self.form.crash {
                        egui::Frame::new()
                            .fill(egui::Color32::from_rgba_unmultiplied(
                                0xe6, 0x39, 0x46, 0x30,
                            ))
                            .inner_margin(8.)
                            .corner_radius(6)
                            .show(ui, |ui| {
                                ui.label(L::get_args(
                                    "bug.crash_intro",
                                    &[crash.r#type.as_str().into()],
                                ));
                            });
                    } else {
                        let before = self.form.kind.clone();
                        ui.horizontal_wrapped(|ui| {
                            ui.label(L::get("bug.field_kind"));
                            for (kind, key) in [
                                (BugReportKinds::BUG, "bug.kind_bug"),
                                (BugReportKinds::FEATURE, "bug.kind_feature"),
                            ] {
                                changed |= ui
                                    .selectable_value(
                                        &mut self.form.kind,
                                        kind.to_owned(),
                                        L::get(key),
                                    )
                                    .changed();
                            }
                        });
                        if before != self.form.kind {
                            self.form.include_diagnostics =
                                self.form.kind != BugReportKinds::FEATURE;
                        }
                    }
                    let feature = self.form.kind == BugReportKinds::FEATURE;
                    ui.label(L::get(if feature {
                        "bug.field_title_feature"
                    } else {
                        "bug.field_title"
                    }));
                    changed |= ui
                        .add(
                            egui::TextEdit::singleline(&mut self.form.title)
                                .id_salt((self.id, "title"))
                                .char_limit(200)
                                .desired_width(f32::INFINITY),
                        )
                        .changed();
                    egui::ComboBox::from_label(L::get(if feature {
                        "bug.field_area_feature"
                    } else {
                        "bug.field_area"
                    }))
                    .selected_text(L::get(&format!("bug.area.{}", self.form.area)))
                    .show_ui(ui, |ui| {
                        for area in BugReportAreas::ALL {
                            changed |= ui
                                .selectable_value(
                                    &mut self.form.area,
                                    area.into(),
                                    L::get(&format!("bug.area.{area}")),
                                )
                                .changed();
                        }
                    });
                    ui.label(L::get(if feature {
                        "bug.field_description_feature"
                    } else {
                        "bug.field_description"
                    }));
                    changed |= ui
                        .add(
                            egui::TextEdit::multiline(&mut self.form.description)
                                .id_salt((self.id, "description"))
                                .char_limit(10_000)
                                .desired_width(f32::INFINITY)
                                .desired_rows(4),
                        )
                        .changed();
                    if !feature {
                        ui.label(L::get("bug.field_steps"));
                        changed |= ui
                            .add(
                                egui::TextEdit::multiline(&mut self.form.steps)
                                    .id_salt((self.id, "steps"))
                                    .char_limit(5000)
                                    .desired_width(f32::INFINITY)
                                    .desired_rows(3),
                            )
                            .changed();
                    }
                    changed |= ui
                        .checkbox(
                            &mut self.form.include_diagnostics,
                            L::get("bug.include_diagnostics"),
                        )
                        .on_hover_text(L::get("bug.include_diagnostics_hint"))
                        .changed();
                    if self.shot.is_some() && self.form.crash.is_none() {
                        changed |= ui
                            .checkbox(&mut self.include_shot, L::get("bug.include_screenshot"))
                            .changed();
                        if self.include_shot {
                            if let Some(thumb) = &self.thumbnail {
                                ui.image(thumb);
                            }
                        }
                    }
                });
                if changed {
                    self.sent = false;
                    self.preview = None;
                    self.result.clear();
                }
                ui.label(L::get("bug.privacy_note"));
                ui.horizontal_wrapped(|ui| {
                    let idle = self.job.is_none();
                    let preview = !self.sent
                        && ui
                            .add_enabled(
                                idle,
                                egui::Button::new(format!(
                                    "{} {}",
                                    if self.preview.is_some() { "▾" } else { "▸" },
                                    L::get("bug.preview_toggle")
                                )),
                            )
                            .clicked();
                    let zip = !self.sent
                        && ui
                            .add_enabled(idle, egui::Button::new(L::get("bug.save_file")))
                            .clicked();
                    let send = !self.sent
                        && ui
                            .add_enabled(
                                idle && self.valid_title(),
                                egui::Button::new(L::get("bug.send"))
                                    .fill(egui::Color32::from_rgb(0xe6, 0x39, 0x46)),
                            )
                            .on_disabled_hover_text(L::get("bug.error_title_required"))
                            .clicked();
                    cancel = ui
                        .button(L::get(if self.sent { "bug.close" } else { "bug.cancel" }))
                        .clicked();
                    if !(preview || zip || send) {
                        return;
                    }
                    if preview && self.preview.is_some() {
                        self.preview = None;
                        return;
                    }

                    // Keep the content the driver reviewed, even if the session changed or logs grew since.
                    let input = self.snapshot(c);
                    let reviewed = self.preview.as_ref().map(|(p, _)| p.clone());
                    let prepare = move || {
                        reviewed.unwrap_or_else(|| {
                            let (user, machine) = identifiers();
                            Builder::build(
                                &input,
                                AppLog::folder(),
                                &LogRedactor,
                                user.as_deref(),
                                machine.as_deref(),
                            )
                        })
                    };
                    if preview {
                        let payload = prepare();
                        let text = Builder::render_text(&payload);
                        self.preview = Some((payload, text));
                    } else if zip {
                        if let Some(path) = zip_dialog().save_file() {
                            self.result = match Builder::write_zip(&prepare(), &path) {
                                Ok(()) => {
                                    L::get("bug.saved").replace("{0}", &path.display().to_string())
                                }
                                Err(e) => L::get("bug.save_failed").replace("{0}", &e.to_string()),
                            };
                        }
                    } else {
                        let Some(auth) = c.api.capability_auth().filter(|auth| {
                            Some(auth.user) == c.owner
                                && auth.base_url == c.origin.trim_end_matches('/')
                        }) else {
                            self.result = L::get("bug.error_not_logged_in");
                            return;
                        };
                        let (tx, rx) = mpsc::sync_channel(1);
                        let api = c.api.clone();
                        let flag = Arc::new(AtomicBool::new(false));
                        self.job = Some((rx, flag.clone()));
                        self.result = L::get("bug.sending");
                        let ctx = ui.ctx().clone();
                        std::thread::spawn(move || {
                            if flag.load(Ordering::Acquire) {
                                return;
                            }
                            let payload = prepare();
                            if flag.load(Ordering::Acquire) {
                                return;
                            }
                            let reply = api.submit_bug_report_as(&auth, &payload, Some(&flag));
                            let _ = tx.send(reply);
                            ctx.request_repaint();
                        });
                    }
                });
                if !self.result.is_empty() {
                    ui.label(&self.result);
                }
                if let Some((_, text)) = &self.preview {
                    ui.add(
                        egui::TextEdit::multiline(&mut text.as_str())
                            .id_salt((self.id, "preview"))
                            .font(egui::TextStyle::Monospace)
                            .desired_width(f32::INFINITY),
                    );
                }
            });
        if cancel {
            self.cancel_or_close();
        }
    }
}

fn zip_filter(localized: &str) -> &str {
    // WPF writes the description and pattern together, rfd takes them separately.
    localized
        .split_once('|')
        .map_or(localized, |(description, _)| description)
}

fn zip_dialog() -> rfd::FileDialog {
    use pitcrew_services::storage::DateTime;
    let now = DateTime::from_unix_seconds(pitcrew_services::ai::text::local_seconds(
        DateTime::utc_now().unix_seconds(),
    ))
    .to_seconds_text();
    let stamp = format!(
        "{}-{}",
        now[..10].replace('-', ""),
        now[11..16].replace(':', "")
    );
    let dialog = rfd::FileDialog::new()
        .add_filter(zip_filter(&L::get("bug.save_filter")), &["zip"])
        .set_file_name(format!("PitCrew-report-{stamp}.zip"));
    if let Some(desktop) = dirs::desktop_dir().filter(|d| d.is_dir()) {
        dialog.set_directory(desktop)
    } else {
        dialog
    }
}

fn identifiers() -> (Option<String>, Option<String>) {
    (
        std::env::var("USERNAME")
            .or_else(|_| std::env::var("USER"))
            .ok(),
        std::env::var("COMPUTERNAME")
            .or_else(|_| std::env::var("HOSTNAME"))
            .ok()
            .or_else(|| {
                std::fs::read_to_string("/etc/hostname")
                    .ok()
                    .map(|s| s.trim().into())
            }),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_services::api::BugReportSendResult;

    fn fixture() -> Reports {
        let api = Arc::new(PitCrewApiClient::new());
        let mut r = Reports::default();
        r.bind(&api, Some("AMS2"), 12);
        r.begin(None);
        r
    }

    fn send_fixture(r: &mut Reports) -> (mpsc::SyncSender<BugReportSendResult>, Arc<AtomicBool>) {
        let (tx, rx) = mpsc::sync_channel(1);
        let flag = Arc::new(AtomicBool::new(false));
        r.job = Some((rx, flag.clone()));
        r.result = L::get("bug.sending");
        (tx, flag)
    }

    #[test]
    fn cancel_during_send_keeps_draft_but_close_discards_every_attachment_and_late_reply() {
        let mut r = fixture();
        r.form.title = "Draft title".into();
        r.form.steps = "private".into();
        r.shot = Some(vec![11, 12]);
        r.include_shot = true;
        r.preview = Some((BugReportPayload::default(), "preview".into()));
        let (tx, flag) = send_fixture(&mut r);
        r.cancel_or_close();
        assert!(flag.load(Ordering::Acquire));
        assert!(r.open && r.job.is_none() && r.result.is_empty());
        assert_eq!(r.form.title, "Draft title");
        assert!(tx.send(BugReportSendResult::ok("old".into(), 200)).is_err());
        let (tx, flag) = send_fixture(&mut r);
        r.close();
        assert!(flag.load(Ordering::Acquire));
        assert!(!r.open && !r.sent && r.preview.is_none() && r.result.is_empty());
        assert!(!r.include_shot && r.shot.is_none() && r.thumbnail.is_none());
        assert_eq!(r.form, BugReportInput::default());
        assert!(tx.send(BugReportSendResult::ok("old".into(), 200)).is_err());
    }

    #[test]
    fn cancelled_reply_is_silent_and_success_cannot_be_submitted_twice() {
        let mut r = fixture();
        let (tx, _) = send_fixture(&mut r);
        tx.send(BugReportSendResult::failed(
            BugReportSendError::Cancelled,
            0,
        ))
        .unwrap();
        r.poll();
        assert!(r.open && !r.sent && r.result.is_empty() && r.job.is_none());
        let (tx, _) = send_fixture(&mut r);
        tx.send(BugReportSendResult::ok("ref-42".into(), 200))
            .unwrap();
        r.poll();
        assert!(r.sent);
        assert_eq!(r.result, L::get_args("bug.sent", &["ref-42".into()]));
        r.cancel_or_close();
        assert!(!r.open && !r.sent && r.result.is_empty());
    }

    #[test]
    fn a_screenshot_only_belongs_to_the_original_report_and_profile() {
        let ctx = egui::Context::default();
        let mut r = fixture();
        r.close();
        r.open(&ctx);
        let old = r.id;
        let (tx, flag) = send_fixture(&mut r);
        r.bind(&Arc::new(PitCrewApiClient::new()), None, 0);
        assert!(flag.load(Ordering::Acquire));
        assert!(!r.open && tx.send(BugReportSendResult::default()).is_err());
        r.open(&ctx);
        let id = r.id;
        let capture = |r: &mut Reports, ticket| {
            let input = egui::RawInput {
                events: vec![egui::Event::Screenshot {
                    viewport_id: egui::ViewportId::ROOT,
                    user_data: egui::UserData::new(ticket),
                    image: Arc::new(egui::ColorImage::new([8, 4], egui::Color32::RED)),
                }],
                ..Default::default()
            };
            let _ = ctx.run(input, |ctx| r.events(ctx));
        };
        capture(&mut r, old);
        assert!(r.shot.is_none() && r.awaiting_shot);
        capture(&mut r, id);
        assert!(r.shot.is_some() && !r.include_shot && r.thumbnail.is_some());
        assert!(r.snapshot(r.context.as_ref().unwrap()).screenshot.is_none());
        r.include_shot = true;
        assert!(r.snapshot(r.context.as_ref().unwrap()).screenshot.is_some());
        let api = r.context.as_ref().unwrap().api.clone();
        api.set_base_url("http://localhost");
        r.bind(&api, None, 0);
        assert!(!r.open && r.shot.is_none() && r.thumbnail.is_none());
    }

    #[test]
    fn feature_zip_omits_problem_steps_and_crash_banner_has_no_screenshot() {
        let mut r = fixture();
        r.form.title = " ab ".into();
        assert!(!r.valid_title());
        r.form.title = " idea ".into();
        assert!(r.valid_title());
        r.form.kind = BugReportKinds::FEATURE.into();
        r.form.include_diagnostics = false;
        r.form.steps = "problem-specific".into();
        let input = r.snapshot(r.context.as_ref().unwrap());
        assert!(input.steps.is_empty());
        let tmp = tempfile::tempdir().unwrap();
        let payload = Builder::build(&input, tmp.path(), &LogRedactor, None, None);
        let path = tmp.path().join("report.zip");
        Builder::write_zip(&payload, &path).unwrap();
        let zip = zip::ZipArchive::new(std::fs::File::open(path).unwrap()).unwrap();
        assert_eq!(
            zip.file_names().collect::<Vec<_>>(),
            ["report.txt", "report.json"]
        );
        assert_eq!(zip_filter("Melding (*.zip)|*.zip"), "Melding (*.zip)");
        r.begin(Some(CrashInfo {
            r#type: "ExampleCrash".into(),
            ..Default::default()
        }));
        assert_eq!(r.form.kind, BugReportKinds::CRASH);
        assert!(!r.awaiting_shot && r.shot.is_none());
        let c = r.context.clone().unwrap();
        let ctx = egui::Context::default();
        let output = ctx.run(Default::default(), |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| r.ui(ui, &c));
        });
        let mut text = String::new();
        for shape in output.shapes {
            if let egui::Shape::Text(t) = shape.shape {
                text.push_str(t.galley.text());
            }
        }
        assert!(text.contains(&L::get_args("bug.crash_intro", &["ExampleCrash".into()])));
        assert!(!text.contains(&L::get("bug.include_screenshot")));
    }
}
