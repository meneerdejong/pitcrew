//! Account operations run away from egui, bound to the identity that opened the form.
use super::{look, Account, PitCrewApiClient, L};
use eframe::egui::{self, Color32, RichText};
use pitcrew_services::storage::LocalTelemetryStore;
use serde_json::json;
use std::{
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, AtomicU64, Ordering},
        Arc,
    },
    thread,
};

#[derive(Default, PartialEq, Eq)]
enum Form {
    #[default]
    None,
    Rename,
    Recovery,
    Delete,
}
enum Action {
    Register(String, String, String),
    Rename(String),
    Display(String),
    Count,
    Codes(String),
    Export(PathBuf),
    Local(PathBuf, String),
    Delete(String, i32),
    DeleteSession(SessionTarget),
}
struct SessionTarget {
    root: PathBuf,
    owner: Option<i32>,
    store: Arc<LocalTelemetryStore>,
    local_id: i32,
}
enum Effect {
    Status(String),
    Credential(String),
    Codes(Vec<String>),
    Count(i32),
    Deleted(i32, bool),
}

struct Job {
    cancellable: bool,
    session_deletion: bool,
    profile: Option<i32>,
    cancel: Arc<AtomicBool>,
    progress: Arc<AtomicU64>,
    handle: thread::JoinHandle<Result<Effect, String>>,
}
#[derive(Default)]
pub(super) struct Manage {
    form: Form,
    job: Option<Job>,
    username: String,
    password: String,
    display: String,
    codes: Vec<String>,
    remaining: Option<i32>,
    bound: Option<i32>,
    status: Option<String>,
    requested: Option<(i32, String)>,
    session_request: Option<SessionTarget>,
    pub(super) session_result: Option<(String, bool)>,
    held: bool,
    pub(super) deleted: Option<(i32, bool)>,
}
impl Manage {
    pub fn busy(&self) -> bool {
        self.job.is_some() || self.requested() || self.held
    }
    pub fn requested(&self) -> bool {
        self.requested.is_some() || self.session_request.is_some()
    }
    pub fn held(&self) -> bool {
        self.held
    }
    pub fn request_session(
        &mut self,
        root: &Path,
        owner: Option<i32>,
        store: Arc<LocalTelemetryStore>,
        local_id: i32,
    ) {
        self.session_request = Some(SessionTarget {
            root: root.into(),
            owner,
            store,
            local_id,
        });
    }

    pub fn begin_delete(&mut self, api: &Arc<PitCrewApiClient>, idle: bool) {
        if let Some(target) = self.session_request.take() {
            if !idle || target.owner != api.user_id() || target.store.current_session_id() > 0 {
                self.session_result = Some((L::get("ui.account.delete_session_active"), false));
            } else {
                self.held = true;
                self.start(api, Action::DeleteSession(target));
            }
            return;
        }
        let Some((id, password)) = self.requested.take() else {
            return;
        };
        if !idle || !api.is_logged_in() || api.user_id() != Some(id) {
            self.status = Some(L::get("ui.account.delete_session_active"));
            return;
        }
        self.held = true;
        self.start(api, Action::Delete(password, id));
    }
    pub fn resume_after_failure(&mut self) -> bool {
        if self.held && self.job.is_none() && self.deleted.is_none() {
            self.held = false;
            true
        } else {
            false
        }
    }
    fn start(&mut self, api: &Arc<PitCrewApiClient>, action: Action) {
        if self.job.is_some() {
            return;
        }
        self.status = None;
        let cancel = Arc::new(AtomicBool::new(false));
        let progress = Arc::new(AtomicU64::new(0));
        let api = api.clone();
        let profile = api.user_id();
        let flag = cancel.clone();
        let counts = progress.clone();
        let session_deletion = matches!(&action, Action::DeleteSession(_));
        let cancellable = matches!(&action, Action::Export(_) | Action::Local(..));
        let handle = thread::spawn(move || perform(&api, action, &flag, &counts));
        self.job = Some(Job {
            profile,
            cancel,
            progress,
            handle,
            session_deletion,
            cancellable,
        });
    }
    pub fn poll(&mut self, root: &Path, api: &Arc<PitCrewApiClient>) {
        if self.job.as_ref().is_none_or(|j| !j.handle.is_finished()) {
            return;
        }
        let j = self.job.take().unwrap();
        let result = j
            .handle
            .join()
            .unwrap_or_else(|_| Err(L::get("ui.dashboard.server_unavailable")));
        if j.session_deletion {
            self.session_result = Some(match result {
                Ok(Effect::Status(done)) => (done, true),
                Err(message) => (message, false),
                _ => (L::get("ui.session_delete.not_found"), false),
            });
            return;
        }
        if j.profile != api.user_id() && !matches!(&result, Ok(Effect::Deleted(..))) {
            return;
        }
        match result {
            Ok(Effect::Deleted(id, completed)) => {
                self.deleted = Some((id, completed));
                self.form = Form::None;
                if let Err(e) = fs::write(marker(root, id), b"") {
                    self.status = Some(e.to_string());
                }
            }
            Ok(Effect::Credential(message)) => {
                self.status =
                    Some(Account::persist(root, api).map_or_else(|e| e.to_string(), |_| message));
                self.display = api.display_name();
                self.form = Form::None;
            }
            Ok(Effect::Codes(codes)) => {
                self.remaining = Some(codes.len() as i32);
                self.codes = codes;
                self.form = Form::None;
            }
            Ok(Effect::Count(remaining)) => {
                self.remaining = Some(remaining);
            }
            Ok(Effect::Status(message)) => {
                self.status = Some(message);
                self.form = Form::None;
            }
            Err(message) => self.status = Some(message),
        }
    }

    pub fn shutdown(&mut self, root: &Path, api: &Arc<PitCrewApiClient>) {
        if let Some(job) = self.job.as_ref().filter(|j| j.cancellable) {
            job.cancel.store(true, Ordering::Release);
        }
        if let Some(job) = self.job.take() {
            let result = job.handle.join();
            if let Ok(Ok(Effect::Deleted(id, _))) = result {
                let _ = fs::write(marker(root, id), b"");
                api.logout();
                let _ = Account::persist(root, api);
            } else if matches!(result, Ok(Ok(Effect::Credential(_))))
                && job.profile == api.user_id()
            {
                let _ = Account::persist(root, api);
            }
        }
    }

    /// A new identity starts with a clean form; an email address as account name asks for a new name first.
    fn bind(&mut self, api: &Arc<PitCrewApiClient>) {
        if self.bound != api.user_id() && !self.busy() {
            *self = Self {
                bound: api.user_id(),
                display: api.display_name(),
                ..Self::default()
            };
            if api.username().is_some_and(|s| s.contains('@')) {
                self.form = Form::Rename;
            }
        }
    }

    pub(super) fn can_prompt(&mut self, api: &Arc<PitCrewApiClient>) -> bool {
        self.bind(api);
        !self.busy() && self.form == Form::None && self.codes.is_empty()
    }

    /// Progress, new recovery codes or an open form take the place of the account controls. True when one is shown.
    pub fn active_ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, available: bool) -> bool {
        self.bind(api);
        if let Some(j) = &self.job {
            ui.horizontal_wrapped(|ui| {
                ui.spinner();
                if self.held && !j.session_deletion {
                    look::text(ui, L::get("ui.account.delete_busy"), 10., 0xCC);
                }
                let counts = j.progress.load(Ordering::Acquire);
                if counts > 0 {
                    look::text(
                        ui,
                        L::get_args(
                            "ui.account.export_busy",
                            &[((counts >> 32) as i32).into(), ((counts as u32) as i32).into()],
                        ),
                        10.,
                        0xCC,
                    );
                }
                if j.cancellable
                    && look::button(ui, L::get("x.cancel"), look::white(0x40), Color32::WHITE).clicked()
                {
                    j.cancel.store(true, Ordering::Release);
                }
            });
            return true;
        }
        if !self.codes.is_empty() {
            ui.label(RichText::new(L::get("ui.recovery.codes_title")).size(11.).strong().color(look::TEAL));
            look::text(
                ui,
                L::get_args("ui.recovery.codes_text", &[api.username().unwrap_or_default().into()]),
                10.,
                0xCC,
            );
            let codes = self.codes.join("\n");
            ui.monospace(&codes);
            ui.horizontal_wrapped(|ui| {
                if look::button(ui, L::get("ui.recovery.copy"), look::white(0x40), Color32::WHITE).clicked() {
                    ui.ctx().copy_text(codes.clone());
                    self.status = Some(L::get("ui.recovery.copied"));
                }
                if look::button(ui, L::get("ui.recovery.save"), look::white(0x40), Color32::WHITE).clicked() {
                    if let Some(path) = rfd::FileDialog::new().set_file_name("PitCrew-recovery.txt").save_file() {
                        let name = api.username().unwrap_or_default();
                        let content = recovery_file(&name, &self.codes);
                        self.status = Some(write_private(&path, content.as_bytes()).map_or_else(
                            |e| e.to_string(),
                            |()| L::get_args("ui.recovery.saved", &[path.display().to_string().into()]),
                        ));
                    }
                }
                if look::button(ui, L::get("ui.recovery.done"), look::RED, Color32::WHITE).clicked() {
                    self.codes.clear();
                    self.status = None;
                }
            });
            return true;
        }
        if self.form != Form::None {
            ui.add_enabled_ui(available && !self.busy(), |ui| self.form_ui(ui, api));
            return true;
        }
        false
    }

    /// Avalonia accepts a recovery address. Keep WPF's local address when left blank.
    pub fn register(&mut self, api: &Arc<PitCrewApiClient>, name: String, email: &str, password: String) {
        let email = match email.trim() {
            "" => format!("{name}@pitcrew.local"),
            address => address.to_owned(),
        };
        self.start(api, Action::Register(name, email, password));
    }

    pub fn rename(&mut self, api: &Arc<PitCrewApiClient>) {
        self.username = api.username().unwrap_or_default();
        self.form = Form::Rename;
    }

    /// The display name (DisplayNameBox): saved with Enter, as the C# KeyDown.
    pub fn display_ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, available: bool) {
        ui.add_space(10.);
        ui.label(RichText::new(L::get("ui.account.display_name_label")).size(10.).strong().color(look::TEAL));
        look::text(ui, L::get("ui.account.display_name_hint"), 9., 0x80);
        ui.add_space(2.);
        let field = ui.add_enabled(
            available,
            look::field(&mut self.display)
                .char_limit(40)
                .background_color(look::white(0x15))
                .desired_width(180.),
        );
        if field.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)) {
            self.start(api, Action::Display(self.display.trim().into()));
        }
    }

    /// Keep a freshly fetched count in the password form. Once the form closes,
    /// hand it to the account page so later server refreshes can update it again.
    pub(super) fn take_recovery_count(&mut self) -> Option<i32> {
        if self.form == Form::Recovery { None } else { self.remaining.take() }
    }

    /// Recovery codes: why, the button and how many are left (RecoveryStatusText).
    pub fn recovery_ui(
        &mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, available: bool,
        server_remaining: Option<i32>,
    ) {
        ui.add_space(10.);
        look::text(ui, L::get("ui.recovery.why"), 9., 0x80);
        ui.add_space(2.);
        ui.horizontal(|ui| {
            if ui
                .add_enabled_ui(available, |ui| {
                    look::button(ui, L::get("ui.recovery.make"), look::white(0x40), Color32::WHITE)
                })
                .inner
                .clicked()
            {
                self.form = Form::Recovery;
                self.start(api, Action::Count);
            }
            if let Some(n) = server_remaining {
                look::text(
                    ui,
                    if n == 0 {
                        L::get("ui.recovery.status_none")
                    } else {
                        L::get_args("ui.recovery.status_left", &[n.into()])
                    },
                    10.,
                    0x80,
                );
            }
        });
    }

    /// The data export and deleting the account, as on the account page of the website.
    pub fn privacy_ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, available: bool, recording: bool) {
        ui.add_space(10.);
        ui.add_enabled_ui(available, |ui| {
            if look::button(ui, L::get("ui.account.export_button"), look::white(0x40), Color32::WHITE).clicked() {
                if let Some(dir) = rfd::FileDialog::new()
                    .set_title(L::get("ui.account.export_pick_folder"))
                    .pick_folder()
                {
                    self.start(api, Action::Export(dir));
                }
            }
            ui.add_space(3.);
            let delete = ui.scope(|ui| {
                ui.spacing_mut().button_padding = egui::vec2(12., 4.);
                ui.add_enabled(
                    !recording,
                    egui::Button::new(RichText::new(L::get("ui.account.delete_button")).size(11.).color(look::RED))
                        .fill(Color32::TRANSPARENT)
                        .stroke(egui::Stroke::new(1_f32, look::RED))
                        .corner_radius(2),
                )
            });
            if delete
                .inner
                .on_disabled_hover_text(L::get("ui.account.delete_session_active"))
                .clicked()
            {
                self.form = Form::Delete;
            }
        });
    }

    /// PitCrew RUST only: the local sessions as files, with or without an account.
    pub fn local_export_ui(
        &mut self,
        ui: &mut egui::Ui,
        api: &Arc<PitCrewApiClient>,
        store: &Arc<LocalTelemetryStore>,
        available: bool,
    ) {
        if self.busy() || self.form != Form::None || !self.codes.is_empty() {
            return;
        }
        if ui
            .add_enabled_ui(available, |ui| {
                look::button_sized(
                    ui,
                    L::get("ui.linux.export_local"),
                    look::white(0x40),
                    Color32::WHITE,
                    10.,
                    egui::vec2(10., 6.),
                )
            })
            .inner
            .clicked()
        {
            if let Some(dir) = rfd::FileDialog::new().pick_folder() {
                self.start(api, Action::Local(dir, store.get_database_path()));
            }
        }
    }

    pub fn status_ui(&self, ui: &mut egui::Ui) {
        if let Some(message) = &self.status {
            ui.add_space(4.);
            look::text(ui, message, 10., 0xCC);
        }
    }

    fn form_ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>) {
        let title = |ui: &mut egui::Ui, text: String| {
            ui.label(RichText::new(text).size(11.).strong().color(look::TEAL));
        };
        let key = match self.form {
            Form::Rename => {
                title(ui, L::get("ui.account.rename_title"));
                if api.username().is_some_and(|n| n.contains('@')) {
                    look::text(ui, L::get("ui.account.rename_text"), 10., 0xB0);
                }
                ui.add(look::field(&mut self.username).char_limit(50));
                "ui.account.rename_save"
            }
            Form::Delete => {
                title(ui, L::get("ui.account.delete_title"));
                look::text(ui, L::get_args("ui.account.logged_in_as", &[api.username().unwrap_or_default().into()]), 11., 0xFF);
                look::text(ui, L::get("ui.account.delete_explain"), 10., 0xB0);
                look::text(ui, L::get("ui.account.delete_password"), 10., 0xB0);
                "ui.account.delete_confirm"
            }
            Form::Recovery => {
                if let Some(n) = self.remaining {
                    look::text(
                        ui,
                        if n == 0 {
                            L::get("ui.recovery.status_none")
                        } else {
                            L::get_args("ui.recovery.status_left", &[n.into()])
                        },
                        10.,
                        0x80,
                    );
                }
                look::text(ui, L::get("ui.recovery.ask_password"), 10., 0xB0);
                "ui.recovery.make_ok"
            }
            Form::None => return,
        };
        let pass = self.form != Form::Rename;
        if pass {
            ui.add(
                look::field(&mut self.password)
                    .password(true)
                    .id(crate::desktop::vr_password_id(ui)),
            );
        }
        ui.add_space(3.);
        ui.horizontal_wrapped(|ui| {
            let cancel = match self.form {
                Form::Rename => "ui.account.rename_later",
                Form::Delete => "ui.account.delete_cancel",
                _ => "x.cancel",
            };
            if look::button(ui, L::get(cancel), look::white(0x40), Color32::WHITE).clicked()
                || (ui.is_enabled() && ui.input(|input| input.key_pressed(egui::Key::Escape)))
            {
                self.form = Form::None;
                self.password.clear();
                return;
            }
            let fill = if self.form == Form::Delete { look::RED } else { look::TEAL };
            let text = if self.form == Form::Delete { Color32::WHITE } else { Color32::BLACK };
            if ui
                .add_enabled_ui(if pass { !self.password.is_empty() } else { !self.username.trim().is_empty() }, |ui| look::button(ui, L::get(key), fill, text))
                .inner
                .clicked()
            {
                let name = self.username.trim().to_owned();
                match self.form {
                    Form::Rename if !name.is_empty() => self.start(api, Action::Rename(name)),
                    Form::Recovery => {
                        let password = std::mem::take(&mut self.password);
                        self.start(api, Action::Codes(password));
                    }
                    Form::Delete => {
                        if let Some(id) = api.user_id().filter(|id| *id > 0) {
                            self.requested = Some((id, std::mem::take(&mut self.password)));
                        }
                    }
                    _ => {}
                }
            }
        });
    }
}

fn perform(
    api: &PitCrewApiClient,
    action: Action,
    cancel: &AtomicBool,
    progress: &AtomicU64,
) -> Result<Effect, String> {
    match action {
        Action::Register(name, email, password) => {
            if name.contains('@') {
                return Err(L::get("ui.account.err.username_email"));
            }
            let r = api.register(&name, &email, &password);
            if r.success {
                Ok(Effect::Status(L::get("ui.account.created")))
            } else {
                Err(r
                    .error
                    .unwrap_or_else(|| L::get("ui.account.register_failed")))
            }
        }
        Action::Rename(name) => {
            if name.contains('@') {
                return Err(L::get("ui.account.err.username_email"));
            }
            let (ok, code, message) = api.change_username(&name);
            if ok {
                Ok(Effect::Credential(L::get_args(
                    "ui.account.rename_done",
                    &[name.into()],
                )))
            } else {
                Err(name_error(code, message))
            }
        }
        Action::Display(name) => {
            if name.contains('@') {
                return Err(L::get("ui.account.err.display_name_email"));
            }
            let (ok, code, message) = api.set_display_name(&name);
            if ok {
                Ok(Effect::Credential(L::get(if name.is_empty() {
                    "ui.account.display_name_cleared"
                } else {
                    "ui.account.display_name_saved"
                })))
            } else {
                Err(name_error(code, message))
            }
        }
        Action::Count => api
            .get_recovery_codes_left()
            .map(Effect::Count)
            .ok_or_else(|| L::get("ui.recovery.failed")),
        Action::Codes(password) => {
            let (codes, error) = api.make_recovery_codes(&password);
            codes
                .filter(|c| !c.is_empty())
                .map(Effect::Codes)
                .ok_or_else(|| {
                    L::get(if error.as_deref() == Some("recovery_password_wrong") {
                        "ui.recovery.password_wrong"
                    } else {
                        "ui.recovery.failed"
                    })
                })
        }
        Action::DeleteSession(target) => {
            use pitcrew_services::storage::{session_deletion, StoreError};
            let store = &target.store;
            let belongs = || {
                target.owner == api.user_id()
                    && super::profile_dir(&target.root, api).is_ok_and(|p| {
                        p.join("telemetry.db") == Path::new(&store.get_database_path())
                    })
            };
            if !store.is_initialized() || !belongs() {
                return Err(L::get("ui.session_delete.needs_login"));
            }
            if store.current_session_id() > 0 {
                return Err(L::get("ui.account.delete_session_active"));
            }
            if !store
                .get_all_sessions()
                .map_err(|e| e.to_string())?
                .iter()
                .any(|s| s.id == target.local_id)
            {
                return Err(L::get("ui.session_delete.not_found"));
            }
            let result = session_deletion::delete(
                api,
                &|use_db| {
                    if !belongs() || cancel.load(Ordering::Acquire) {
                        return Err(StoreError::Cancelled);
                    }
                    use_db(store)
                },
                target.local_id,
                0,
                &|| cancel.load(Ordering::Acquire) || !belongs(),
            )
            .map_err(|e| e.to_string())?;
            let (key, reason) = result.message_key();
            let message = match reason {
                Some(reason) => L::get_args(key, &[reason.into()]),
                None => L::get(key),
            };
            if result.success() {
                Ok(Effect::Status(message))
            } else {
                Err(message)
            }
        }
        Action::Delete(password, id) => {
            if id <= 0 || api.user_id() != Some(id) || !api.is_logged_in() {
                return Err(L::get("ui.account.delete_session_active"));
            }
            let result = api.delete_account(&password);
            if result.success {
                Ok(Effect::Deleted(id, result.completed))
            } else if result.wrong_password {
                Err(L::get("ui.account.delete_wrong_password"))
            } else {
                Err(L::get_args(
                    "ui.account.delete_failed",
                    &[result.error.unwrap_or_default().into()],
                ))
            }
        }
        Action::Export(dir) => {
            use pitcrew_services::ai::text::{local_seconds, local_ymd};
            let now = pitcrew_services::storage::dotnet::DateTime::utc_now().unix_seconds();
            let minute = (local_seconds(now) as i64).rem_euclid(86400) / 60;
            let stamp = format!("{}-{:02}{:02}", local_ymd(now).replace('-', ""), minute / 60, minute % 60);
            // Keep the unique suffix so repeated exports cannot overwrite a previous one.
            let folder = L::get("ui.account.export_folder").replace("{0:yyyyMMdd-HHmm}", &stamp);
            let temp = tempfile::Builder::new()
                .prefix(&format!("{folder}-"))
                .tempdir_in(dir)
                .map_err(|e| L::get_args("ui.account.export_failed", &[e.to_string().into()]))?;
            let report = |done: i32, total: i32| {
                progress.store(
                    ((done as u64) << 32) | u64::from(total as u32),
                    Ordering::Release,
                )
            };
            let result = api
                .export_my_data(temp.path(), Some(&report), Some(cancel))
                .map_err(|_| L::get("ui.sync.cancelled"))?;
            if !result.success {
                return Err(L::get_args(
                    "ui.account.export_failed",
                    &[result.error.unwrap_or_default().into()],
                ));
            }
            let path = temp.keep();
            Ok(Effect::Status(L::get_args(
                "ui.account.export_done",
                &[path.display().to_string().into(), result.sessions.into()],
            )))
        }
        Action::Local(dir, db) => {
            let store = LocalTelemetryStore::open_for_reading(&db).map_err(|e| e.to_string())?;
            let mut out = tempfile::Builder::new()
                .prefix("pitcrew-sessions-")
                .suffix(".json")
                .tempfile_in(dir)
                .map_err(|e| e.to_string())?;
            let mut writer = io::BufWriter::new(out.as_file_mut());
            writer.write_all(b"[\n").map_err(|e| e.to_string())?;
            let mut connection = store.create_read_connection().map_err(|e| e.to_string())?;
            let read = connection.transaction().map_err(|e| e.to_string())?;
            let sessions = LocalTelemetryStore::sessions_from(&read).map_err(|e| e.to_string())?;
            for (index, s) in sessions.iter().enumerate() {
                if cancel.load(Ordering::Acquire) {
                    return Err(L::get("ui.sync.cancelled"));
                }
                let laps =
                    LocalTelemetryStore::lap_times_from(&read, s.id).map_err(|e| e.to_string())?;
                let row = json!({"Session":{"Id":s.id,"Game":s.game,"Track":s.track,"TrackVariation":s.track_variation,"Car":s.car,
                    "SessionType":s.session_type,"StartedAt":s.started_at.to_o(),"EndedAt":s.ended_at.map(|d|d.to_o()),"Synced":s.synced,"RecordCount":s.record_count},
                    "Laps":laps.iter().map(|l|json!({"LocalId":l.local_id,"LapNumber":l.lap_number,"LapTime":l.lap_time,"Sector1":l.sector1,
                        "Sector2":l.sector2,"Sector3":l.sector3,"Valid":l.valid,"Timestamp":l.timestamp})).collect::<Vec<_>>()});
                if index > 0 {
                    writer.write_all(b",\n").map_err(|e| e.to_string())?;
                }
                serde_json::to_writer(&mut writer, &row).map_err(|e| e.to_string())?;
            }
            writer
                .write_all(b"\n]\n")
                .and_then(|_| writer.flush())
                .map_err(|e| e.to_string())?;
            drop(writer);
            let (_, path) = out.keep().map_err(|e| e.to_string())?;
            Ok(Effect::Status(L::get_args(
                "ui.linux.export_local_done",
                &[path.display().to_string().into()],
            )))
        }
    }
}

fn name_error(code: Option<String>, message: Option<String>) -> String {
    match code.as_deref() {
        Some(
            key @ ("username_email"
            | "username_taken"
            | "username_invalid"
            | "display_name_email"
            | "display_name_invalid"),
        ) => L::get(&format!("ui.account.err.{key}")),
        _ => message.unwrap_or_else(|| L::get("ui.account.rename_offline")),
    }
}

fn recovery_file(name: &str, codes: &[String]) -> String {
    let line = if cfg!(windows) { "\r\n" } else { "\n" };
    format!("PitCrew - {name}{line}{}{line}", codes.join(line))
}

fn write_private(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let mut tmp = tempfile::NamedTempFile::new_in(
        path.parent()
            .ok_or_else(|| io::Error::from(io::ErrorKind::InvalidInput))?,
    )?;
    tmp.write_all(bytes)?;
    tmp.as_file().sync_all()?;
    tmp.persist(path)?;
    Ok(())
}

fn marker(root: &Path, id: i32) -> PathBuf {
    root.join(format!("deleted-profile-{id}.pending"))
}

/// Only the numeric profile directory belonging to the acknowledged account can be removed.
/// The guest database, other profiles and symlink targets are never deletion candidates.
pub(super) fn clean(root: &Path, id: i32) -> io::Result<()> {
    if id <= 0 {
        return Err(io::ErrorKind::InvalidInput.into());
    }
    let users = root.join("Users");
    let dir = users.join(id.to_string());
    for path in [&users, &dir] {
        match fs::symlink_metadata(path) {
            Ok(meta) if !meta.file_type().is_dir() || meta.file_type().is_symlink() => {
                return Err(io::ErrorKind::InvalidInput.into())
            }
            Ok(_) => {}
            Err(e) if e.kind() == io::ErrorKind::NotFound => break,
            Err(e) => return Err(e),
        }
    }
    if dir.try_exists()? {
        let expected = root.canonicalize()?.join("Users").join(id.to_string());
        if dir.canonicalize()? != expected {
            return Err(io::ErrorKind::InvalidInput.into());
        }
        let screenshots = root.join("Screenshots");
        let db = dir.join("Data").join("telemetry.db");
        if screenshots.try_exists()? && db.try_exists()? {
            if screenshots.canonicalize()? != root.canonicalize()?.join("Screenshots")
                || db.canonicalize()? != expected.join("Data").join("telemetry.db")
            {
                return Err(io::ErrorKind::InvalidInput.into());
            }
            let reader = LocalTelemetryStore::open_for_reading(
                db.to_str().ok_or(io::ErrorKind::InvalidData)?,
            )
            .map_err(io::Error::other)?;
            let conn = reader.create_read_connection().map_err(io::Error::other)?;
            for id in LocalTelemetryStore::screenshot_ids_from(&conn).map_err(io::Error::other)? {
                let uuid = id.len() == 32 && id.bytes().all(|c| c.is_ascii_hexdigit())
                    || id.len() == 36
                        && id.bytes().enumerate().all(|(i, c)| {
                            if [8, 13, 18, 23].contains(&i) {
                                c == b'-'
                            } else {
                                c.is_ascii_hexdigit()
                            }
                        });
                if uuid {
                    match fs::remove_file(screenshots.join(format!("{id}.jpg"))) {
                        Err(e) if e.kind() == io::ErrorKind::NotFound => {}
                        r => r?,
                    }
                }
            }
        }
        fs::remove_dir_all(&dir)?;
    }
    match fs::remove_file(marker(root, id)) {
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(()),
        result => result,
    }
}

pub(super) fn recover_deletions(root: &Path, api: &PitCrewApiClient) -> Option<String> {
    let entries = fs::read_dir(root).ok()?;
    let mut error = None;
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(name) = name.to_str() else { continue };
        let Some(id) = name
            .strip_prefix("deleted-profile-")
            .and_then(|s| s.strip_suffix(".pending"))
            .and_then(|s| s.parse::<i32>().ok())
            .filter(|n| *n > 0)
        else {
            continue;
        };
        if api.user_id() == Some(id) {
            api.logout();
            if let Err(e) = Account::persist(root, api) {
                error = Some(e.to_string());
                continue;
            }
        }
        if let Err(e) = clean(root, id) {
            error = Some(L::get_args(
                "ui.account.local_cleanup_incomplete",
                &[e.to_string().into()],
            ));
        }
    }
    error
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    use std::time::{Duration, Instant};
    fn api(s: &TestServer) -> Arc<PitCrewApiClient> {
        let a = Arc::new(PitCrewApiClient::new());
        a.set_base_url(&s.url());
        a
    }
    fn login(a: &PitCrewApiClient, s: &TestServer) {
        s.push(
            200,
            r#"{"user_id":42,"username":"driver","token":"fixture-session"}"#,
        );
        assert!(a.login("driver", "fixture", None).success);
        s.take();
    }
    fn wait(m: &mut Manage, root: &Path, a: &Arc<PitCrewApiClient>) {
        let end = Instant::now() + Duration::from_secs(3);
        while m.job.is_some() && Instant::now() < end {
            m.poll(root, a);
            thread::sleep(Duration::from_millis(5));
        }
        assert!(m.job.is_none());
    }
    #[test]
    fn registration_sends_entered_address_or_the_wpf_fallback() {
        let s = TestServer::start();
        let a = api(&s);
        let temp = tempfile::tempdir().unwrap();
        let mut m = Manage::default();
        for (input, expected) in [
            (" driver@example.invalid ", "driver@example.invalid"),
            (" ", "driver@pitcrew.local"),
        ] {
            s.push(201, r#"{"user_id":42,"message":"ok"}"#);
            m.register(&a, "driver".into(), input, "fixture".into());
            wait(&mut m, temp.path(), &a);
            let requests = s.take();
            assert_eq!(requests.len(), 1);
            let body: serde_json::Value = serde_json::from_slice(&requests[0].body).unwrap();
            assert_eq!(body["email"], expected);
            assert!(!a.is_logged_in());
        }
    }

    #[test]
    fn recovery_count_returns_to_the_periodic_profile_refresh_after_the_form_closes() {
        let mut m = Manage { form: Form::Recovery, remaining: Some(3), ..Default::default() };
        assert_eq!(m.take_recovery_count(), None);
        m.form = Form::None;
        assert_eq!(m.take_recovery_count(), Some(3));
        assert_eq!(m.take_recovery_count(), None);
    }

    #[test]
    fn saved_recovery_codes_identify_the_driver_but_never_include_credentials() {
        let text = recovery_file("driver", &["first".into(), "second".into()]);
        assert_eq!(text.lines().collect::<Vec<_>>(), ["PitCrew - driver", "first", "second"]);
        assert!(text.ends_with('\n'));
        let dir = tempfile::tempdir().unwrap();
        let file = dir.path().join("recovery.txt");
        write_private(&file, text.as_bytes()).unwrap();
        assert_eq!(fs::read_to_string(&file).unwrap(), text);
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            assert_eq!(fs::metadata(file).unwrap().permissions().mode() & 0o077, 0);
        }
    }

    #[test]
    fn registration_rename_display_recovery_and_both_exports_use_profile_scoped_data() {
        let s = TestServer::start();
        let a = api(&s);
        let temp = tempfile::tempdir().unwrap();
        let run = |op| perform(&a, op, &AtomicBool::new(false), &AtomicU64::default());
        assert!(run(Action::Register(
            "d@example.invalid".into(),
            String::new(),
            "fixture".into()
        ))
        .is_err());
        assert!(s.take().is_empty());
        s.push(201, r#"{"user_id":42,"message":"ok"}"#);
        assert!(matches!(
            run(Action::Register(
                "driver".into(),
                "d@example.invalid".into(),
                "fixture".into()
            )),
            Ok(Effect::Status(_))
        ));
        assert_eq!(s.take()[0].target, "/api/register");
        assert!(!a.is_logged_in());
        login(&a, &s);
        let store = super::super::store_for(temp.path(), &a).unwrap();
        let original = store.get_database_path();
        s.push(
            200,
            r#"{"username":"renamed","token":"fixture-replacement"}"#,
        );
        assert!(matches!(
            run(Action::Rename("renamed".into())),
            Ok(Effect::Credential(_))
        ));
        assert_eq!(a.username().as_deref(), Some("renamed"));
        assert_eq!(
            super::super::profile_dir(temp.path(), &a)
                .unwrap()
                .join("telemetry.db"),
            Path::new(&original)
        );
        s.push(200, r#"{"display_name":"Pilot"}"#);
        assert!(matches!(
            run(Action::Display("Pilot".into())),
            Ok(Effect::Credential(_))
        ));
        assert_eq!(a.display_name(), "Pilot");
        s.push(200, r#"{"remaining":5}"#);
        assert!(matches!(run(Action::Count), Ok(Effect::Count(5))));
        s.push(403, r#"{"code":"recovery_password_wrong"}"#);
        assert!(run(Action::Codes("wrong".into())).is_err());
        s.push(200, r#"{"codes":["sample-a","sample-b"]}"#);
        assert!(
            matches!(run(Action::Codes("fixture".into())),Ok(Effect::Codes(c)) if c==["sample-a","sample-b"])
        );
        store
            .start_session(
                "Fixture circuit",
                "Car",
                "Race",
                None,
                None,
                1000.,
                Some("AMS2"),
                None,
                None,
                None,
                None,
            )
            .unwrap();
        store
            .save_telemetry(
                &pitcrew_services::storage::telemetry_models::TelemetryRecord::default(),
            )
            .unwrap();
        store
            .save_lap_time(1, 90.0, None, None, None, true)
            .unwrap();
        store.end_session().unwrap();
        let out = tempfile::tempdir().unwrap();
        assert!(matches!(
            run(Action::Local(out.path().into(), original)),
            Ok(Effect::Status(_))
        ));
        let file = fs::read_dir(out.path())
            .unwrap()
            .next()
            .unwrap()
            .unwrap()
            .path();
        let rows: serde_json::Value = serde_json::from_slice(&fs::read(file).unwrap()).unwrap();
        assert_eq!(rows[0]["Session"]["Track"], "Fixture circuit");
        assert!(rows[0]["Laps"].is_array());
        s.push(200, r#"{"rijden":{"sessies":[]}}"#);
        assert!(matches!(
            run(Action::Export(out.path().into())),
            Ok(Effect::Status(_))
        ));
        assert!(fs::read_dir(out.path())
            .unwrap()
            .flatten()
            .any(|e| e.path().join("pitcrew-gegevens.json").is_file()));
    }

    #[test]
    fn deletion_requires_acknowledged_idle_recorder_and_server_success_before_cleanup() {
        let s = TestServer::start();
        let a = api(&s);
        login(&a, &s);
        let temp = tempfile::tempdir().unwrap();
        let mine = temp.path().join("Users/42");
        let theirs = temp.path().join("Users/47");
        fs::create_dir_all(&mine).unwrap();
        fs::create_dir_all(&theirs).unwrap();
        fs::write(mine.join("fixture"), "mine").unwrap();
        fs::write(theirs.join("fixture"), "other").unwrap();
        let mut m = Manage::default();
        m.requested = Some((42, "fixture".into()));
        m.begin_delete(&a, false);
        assert!(!m.held && m.job.is_none() && s.take().is_empty());
        m.requested = Some((47, "fixture".into()));
        m.begin_delete(&a, true);
        assert!(!m.held && s.take().is_empty());
        s.push(403, r#"{"error":"wrong password"}"#);
        m.requested = Some((42, "wrong".into()));
        m.begin_delete(&a, true);
        wait(&mut m, temp.path(), &a);
        assert!(
            m.deleted.is_none() && m.resume_after_failure() && mine.exists() && theirs.exists()
        );
        s.push(202, r#"{"completed":false}"#);
        m.requested = Some((42, "fixture".into()));
        m.begin_delete(&a, true);
        wait(&mut m, temp.path(), &a);
        assert_eq!(m.deleted, Some((42, false)));
        assert!(m.held && mine.exists() && marker(temp.path(), 42).is_file());
        assert!(recover_deletions(temp.path(), &a).is_none());
        assert!(!a.is_logged_in() && !mine.exists() && theirs.join("fixture").exists());
    }
    #[test]
    fn selected_session_requires_an_idle_matching_profile_and_deletes_locally_only_after_server_ack(
    ) {
        let server = TestServer::start();
        let api = api(&server);
        login(&api, &server);
        let root = tempfile::tempdir().unwrap();
        let db = super::super::store_for(root.path(), &api).unwrap();
        let record = |track| {
            let id = db
                .start_session(
                    track,
                    "Fixture",
                    "Practice",
                    None,
                    None,
                    1000.,
                    Some("AMS2"),
                    None,
                    None,
                    None,
                    None,
                )
                .unwrap();
            db.save_lap_time(1, 90., None, None, None, true).unwrap();
            id
        };
        let local = record("Saved track");
        let run = |id, owner| {
            perform(
                &api,
                Action::DeleteSession(SessionTarget {
                    root: root.path().into(),
                    owner,
                    store: db.clone(),
                    local_id: id,
                }),
                &AtomicBool::new(false),
                &AtomicU64::default(),
            )
        };
        assert!(run(local, Some(42)).is_err());
        assert!(server.take().is_empty());
        db.end_session().unwrap();
        db.mark_session_synced(local, 77).unwrap();
        let second = record("Keep");
        db.end_session().unwrap();
        assert!(run(local, Some(99)).is_err());
        let mut manager = Manage::default();
        manager.request_session(root.path(), Some(42), db.clone(), local);
        manager.begin_delete(&api, false);
        assert!(manager
            .session_result
            .as_ref()
            .is_some_and(|(_, success)| !*success));
        assert!(server.take().is_empty());
        server.push(503, r#"{"error":"unavailable"}"#);
        assert!(run(local, Some(42)).is_err());
        assert_eq!(db.get_all_sessions().unwrap().len(), 2);
        assert_eq!(db.get_lap_times_for_session(local).unwrap().len(), 1);
        server.push(404, r#"{"error":"gone"}"#);
        manager.request_session(root.path(), Some(42), db.clone(), local);
        manager.begin_delete(&api, true);
        wait(&mut manager, root.path(), &api);
        assert!(manager
            .session_result
            .as_ref()
            .is_some_and(|(_, success)| *success));
        assert!(manager.resume_after_failure());
        let requests = server.take();
        assert_eq!(requests.len(), 2);
        assert!(requests.iter().all(|r| r.target == "/api/sessions/77"));
        assert!(db.get_lap_times_for_session(local).unwrap().is_empty());
        assert_eq!(
            db.get_all_sessions()
                .unwrap()
                .iter()
                .map(|s| s.id)
                .collect::<Vec<_>>(),
            [second]
        );
        assert!(run(second, Some(42)).is_ok());
        assert!(server.take().is_empty());
    }
    #[cfg(unix)]
    #[test]
    fn cleanup_rejects_a_profile_redirect() {
        let root = tempfile::tempdir().unwrap();
        let outside = tempfile::tempdir().unwrap();
        fs::create_dir_all(root.path().join("Users")).unwrap();
        std::os::unix::fs::symlink(outside.path(), root.path().join("Users/42")).unwrap();
        fs::write(outside.path().join("keep"), "keep").unwrap();
        assert!(clean(root.path(), 42).is_err());
        assert!(outside.path().join("keep").is_file());
    }
}
