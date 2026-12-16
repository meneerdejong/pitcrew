//! An online profile owns its own API client and local session database. A pending
//! sign-in is only adopted at a recording boundary, so an open session stays with its driver.
mod cloud;
mod manage;
mod steam;
mod automatic;
pub(crate) mod look;
mod page;

use crate::profile_sync::corners::CornerReports;
use pitcrew_services::api::{ApiEvent, PitCrewApiClient};
use pitcrew_services::joins::texts::AppTexts;
use pitcrew_services::phrases::L;
use pitcrew_services::storage::LocalTelemetryStore;
use std::io;
use std::path::{Path, PathBuf};
use std::sync::{mpsc, Arc};

fn client() -> Arc<PitCrewApiClient> {
    Arc::new(PitCrewApiClient::with_host(Arc::new(AppTexts)))
}

pub(crate) fn profile_dir(root: &Path, api: &PitCrewApiClient) -> Result<PathBuf, String> {
    if !api.is_logged_in() {
        return Ok(root.join("Data"));
    }
    let id = api
        .user_id()
        .filter(|n| *n > 0)
        .ok_or_else(|| L::get("ui.account.login_failed"))?;
    // The server's numeric ID survives a rename, including a change in display name.
    Ok(root.join("Users").join(id.to_string()).join("Data"))
}

pub fn store_for(root: &Path, api: &PitCrewApiClient) -> Result<Arc<LocalTelemetryStore>, String> {
    let path = profile_dir(root, api)?;
    let store = Arc::new(LocalTelemetryStore::new());
    let name = path
        .to_str()
        .ok_or_else(|| format!("{}: {}", L::get("x.telemetry"), path.display()))?;
    if !store.initialize(Some(name)) {
        return Err(format!("{}: {}", L::get("x.telemetry"), path.display()));
    }
    Ok(store)
}

// The client already clears the token. Preserve the reason across the
// recorder's deferred switch to local storage, scoped to this client only.
fn watch_sign_out(api: &PitCrewApiClient) -> mpsc::Receiver<&'static str> {
    let (tx, rx) = mpsc::sync_channel(1);
    api.on_event(move |event| {
        let key = match event {
            ApiEvent::AccountGone => "ui.account.gone",
            ApiEvent::TokenExpired => "ui.sync.session_expired",
            _ => return,
        };
        let _ = tx.try_send(key);
    });
    rx
}

pub struct Account {
    sign_out: mpsc::Receiver<&'static str>,

    reset_for:Option<i32>,
    root: PathBuf,
    auto:automatic::Automatic,
    steam: steam::Steam,
    manage: manage::Manage,
    pub recording: bool,
    pub api: Arc<PitCrewApiClient>,
    pub(crate) corner_reports: Arc<CornerReports>,
    cloud: cloud::CloudPage,
    pub pending: Option<Arc<PitCrewApiClient>>,
    request: Option<mpsc::Receiver<Result<Arc<PitCrewApiClient>, String>>>,
    name: String,
    password: String,
    pub status: Option<String>,
    page: page::Page,
}

impl Account {
    pub fn load(root: &Path) -> Self {
        let api = client();
        let sign_out = watch_sign_out(&api);
        if api.load_credentials(&root.join("account.json"))
            && api.user_id().is_none_or(|id| id <= 0)
        {
            api.logout();
        }
        let recovered = manage::recover_deletions(root, &api);
        Self {
            sign_out,

            reset_for:None,
            root: root.to_owned(),
            auto:Default::default(),
            steam: Default::default(),
            manage: Default::default(),
            recording: false,
            corner_reports: Arc::new(CornerReports::new(root, api.user_id())),
            api,
            cloud: cloud::CloudPage::new(root),
            pending: None,
            request: None,
            name: String::new(),
            password: String::new(),
            status: recovered,
            page: Default::default(),
        }
    }

    pub fn poll(&mut self) {
        self.manage.poll(&self.root, &self.api);
        if self.manage.deleted.is_some() && self.pending.is_none() {
            self.pending = Some(client());
        }
        if let Some(rx) = &self.request {
            match rx.try_recv() {
                Ok(Ok(api)) => {
                    self.pending = Some(api);
                    self.request = None;
                }
                Ok(Err(message)) => {
                    self.status = Some(message);
                    self.request = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.status = Some(L::get("ui.account.login_failed"));
                    self.request = None;
                }
                Err(mpsc::TryRecvError::Empty) => (),
            }
        }
        self.cloud.poll(&self.api, self.pending.is_some());
    }

    pub fn tick_auto_upload(&mut self, store: &Arc<LocalTelemetryStore>, session: i32) {
        let Some(id) = self.api.user_id().filter(|_| self.api.is_logged_in() && self.pending.is_none()) else { return };
        let allowed = self.can_switch() && !self.manage.busy() && self.request.is_none()
            && std::env::var_os("PITCREW_OFFLINE").is_none();
        if self.auto.tick(store, id, session, allowed) {
            self.cloud.synchronize(store, &self.api, &self.corner_reports);
        }
    }

    pub fn can_switch(&self) -> bool {
        !self.cloud.busy() && (!self.manage.busy() || self.manage.deleted.is_some())
    }

    pub fn session_deletion_available(&self) -> bool {
        self.idle()
    }

    fn idle(&self) -> bool {
        !self.recording
            && self.pending.is_none()
            && self.request.is_none()
            && self.can_switch()
            && !self.manage.busy()
    }

    pub fn request_session_deletion(&mut self, id: i32, store: Arc<LocalTelemetryStore>) {
        if self.session_deletion_available() {
            self.manage
                .request_session(&self.root, self.api.user_id(), store, id);
        } else {
            self.manage.session_result = Some((L::get("ui.account.delete_session_active"), false));
        }
    }
    pub fn take_session_deletion(&mut self) -> Option<(String, bool)> {
        self.manage.session_result.take()
    }

    pub fn delete_requested(&self) -> bool {
        self.manage.requested()
    }

    pub fn start_delete(&mut self, idle: bool) {
        let ready = idle
            && !self.cloud.busy()
            && self.pending.is_none()
            && self.request.is_none();
        self.manage.begin_delete(&self.api, ready);
    }
    pub fn delete_paused_worker(&self) -> bool {
        self.manage.held()
    }
    pub fn resume_after_delete_failure(&mut self) -> bool {
        self.manage.resume_after_failure()
    }
    pub fn changed_profile(&mut self) -> Option<String> {
        self.corner_reports = Arc::new(CornerReports::new(&self.root, self.api.user_id()));
        let deleted = self.manage.deleted.take();
        let reason = self.sign_out.try_recv().ok();
        self.sign_out = watch_sign_out(&self.api);

        self.manage = Default::default();
        self.steam=Default::default();
        self.auto=Default::default();
        self.reset_for=None;
        self.page=Default::default();
        self.name.clear();
        self.password.clear();
        deleted.map(|(id, complete)| match manage::clean(&self.root, id) {
            Ok(()) => L::get(if complete {
                "ui.account.deleted"
            } else {
                "ui.account.deleted_pending"
            }),
            Err(e) => L::get_args(
                "ui.account.local_cleanup_incomplete",
                &[e.to_string().into()],
            ),
        }).or_else(|| {
            Some(if self.api.is_logged_in() {
                L::get_args("ui.account.welcome_back", &[self.api.username().unwrap_or_default().into()])
            } else {
                L::get(reason.unwrap_or("ui.account.logged_out"))
            })
        })
    }

    /// Share the account's cancellable transfer with all three coach tabs.
    pub(crate) fn open_dashboard_session(
        &mut self,
        ui: &mut eframe::egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        server_id: i32,
    ) {
        if !self.api.is_logged_in() || std::env::var_os("PITCREW_OFFLINE").is_some() {
            ui.label(L::get("ui.sync.login_first"));
            return;
        }
        let allowed = self.pending.is_none() && self.request.is_none() && !self.manage.busy();
        self.cloud.dashboard(ui, store, &self.api, server_id, allowed);
    }

    pub fn take_cloud_changes(&mut self) -> bool {
        let changed = self.cloud.take_changes();
        if changed { self.page.refresh(); }
        changed
    }

    pub fn persist(root: &Path, api: &PitCrewApiClient) -> io::Result<()> {
        let path = root.join("account.json");
        if !api.is_logged_in() {
            return match std::fs::remove_file(path) {
                Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(()),
                result => result,
            };
        }
        let temp = tempfile::NamedTempFile::new_in(root)?;
        api.save_credentials(temp.path())?;
        temp.persist(path)?;
        Ok(())
    }
}

impl Drop for Account {
    fn drop(&mut self) {
        self.manage.shutdown(&self.root, &self.api);
    }
}

#[cfg(test)]
mod notices {
    use super::*;
    use crate::profile_sync::test_server::TestServer;

    #[test]
    fn only_a_forced_sign_out_reports_expiry_or_a_removed_account() {
        crate::resources::initialize_tool_language("en");
        let dir = tempfile::tempdir().unwrap();
        let mut account = Account::load(dir.path());
        let server = TestServer::start();
        for (code, key) in [
            ("account_gone", "ui.account.gone"),
            ("expired", "ui.sync.session_expired"),
            ("", "ui.account.logged_out"),
        ] {
            account.api = client();
            account.api.set_base_url(&server.url());
            server.push(200, r#"{"user_id":42,"username":"driver","token":"test-only"}"#);
            assert!(account.api.login("driver","test",None).success);
            assert_eq!(account.changed_profile(),Some(L::get_args("ui.account.welcome_back",&["driver".into()])));
            if code.is_empty() {
                account.api = client();
            } else {
                server.push(401,&serde_json::json!({"code":code}).to_string());
                assert!(account.api.get_profile().is_none());
                assert!(!account.api.is_logged_in());
            }
            assert_eq!(account.changed_profile(),Some(L::get(key)));
        }
    }
}
