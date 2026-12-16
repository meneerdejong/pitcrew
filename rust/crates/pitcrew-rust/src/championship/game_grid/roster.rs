use pitcrew_core::championship::{
    seed_data,
    server_ai_files::{self, Entry},
};
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use serde_json::{json, Value};
use std::{
    fs,
    path::Path,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

/// Different PitCrew processes and driver profiles share the simulator's single custom AI folder.
pub(super) fn with_folder<T>(
    folder: &Path,
    change: impl FnOnce() -> Result<T, String>,
) -> Result<T, String> {
    fs::create_dir_all(folder).map_err(|e| e.to_string())?;
    let guard = fs::OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .open(folder.join(".pitcrew-grid.lock"))
        .map_err(|e| e.to_string())?;
    guard.lock().map_err(|e| e.to_string())?;
    change()
}

fn parse(body: &Value) -> Result<Vec<(String, Vec<Entry>)>, String> {
    let invalid = || L::get("ui.sync.cancelled");
    let classes = body["classes"].as_object().ok_or_else(invalid)?;
    let mut result = Vec::new();
    for (class, items) in classes {
        let mut entries = Vec::new();
        for row in items.as_array().ok_or_else(invalid)? {
            let livery = row["livery_name"]
                .as_str()
                .filter(|s| !s.trim().is_empty())
                .ok_or_else(invalid)?;
            let skills = row["skills"]
                .as_object()
                .into_iter()
                .flatten()
                .filter_map(|(k, v)| v.as_f64().filter(|x| x.is_finite()).map(|x| (k.clone(), x)))
                .collect();
            entries.push(Entry {
                name: row["name"].as_str().unwrap_or("").into(),
                country: row["country"].as_str().unwrap_or("").into(),
                livery_name: livery.into(),
                skills,
            });
        }
        result.push((class.clone(), entries));
    }
    Ok(result)
}
fn sync(api: &PitCrewApiClient, dir: &Path, current: impl Fn() -> bool) -> Result<String, String> {
    if !current() {
        return Err(L::get("ui.sync.cancelled"));
    }
    let (status, body) = api.get_json_with_status("/api/ams2/ai-roster");
    if status != 200 {
        return Err(format!("HTTP {status}"));
    }
    let classes = parse(&body.unwrap_or(Value::Null))?;
    let result = with_folder(dir, || {
        if !current() {
            return Err(L::get("ui.sync.cancelled"));
        }
        server_ai_files::write(dir, &classes).map_err(|e| e.to_string())
    })?;
    Ok(L::get_args(
        "ui.champ.server_ai_result",
        &[
            result.written.len().into(),
            result.unchanged.len().into(),
            result.kept_own.len().into(),
            result.removed.len().into(),
        ],
    ))
}

fn push(api: &PitCrewApiClient, lang: &str) -> Result<(), String> {
    let drivers:Vec<_>=seed_data::get_initial_drivers(Some(lang)).iter().map(|d|json!({
        "name":d.name(),"country":d.country(),"language":seed_data::language_of_country(Some(d.country())).unwrap_or(lang),
        "title_role":d.title_role(),"backstory":d.backstory()
    })).collect();
    if drivers.is_empty() {
        return Ok(());
    }
    let (status, _) =
        api.post_json_with_status("/api/championship/roster", &json!({"drivers":drivers}));
    if (200..300).contains(&status) {
        Ok(())
    } else {
        Err(format!("HTTP {status}"))
    }
}

#[derive(Default)]
pub(super) struct Roster {
    pub push: Option<String>,
    job: Option<JoinHandle<Result<Option<String>, String>>>,
    cancel: Arc<AtomicBool>,
    next: Option<Instant>,
    pub message: Option<String>,
}
impl Roster {
    pub fn schedule_now(&mut self) {
        self.next = None;
    }
    pub fn cancel(&self) {
        self.cancel.store(true, Ordering::Release);
    }
    fn poll(&mut self) {
        if self.job.as_ref().is_some_and(|j| j.is_finished()) {
            let result = self
                .job
                .take()
                .unwrap()
                .join()
                .unwrap_or_else(|_| Err(L::get("ui.sync.cancelled")));
            match result {
                Ok(Some(m)) => self.message = Some(m),
                Err(e) => self.message = Some(L::get_args("ui.coach.sync_error", &[e.into()])),
                _ => {}
            }
        }
    }
    pub fn suspend(&mut self) -> bool {
        self.cancel();
        self.push = None;
        self.poll();
        self.job.is_none()
    }
    pub fn tick(
        &mut self,
        profile: &Path,
        api: &Arc<PitCrewApiClient>,
        folder: Option<&Path>,
        recording: bool,
    ) {
        self.poll();
        if self.job.is_some() || recording {
            return;
        }
        let Some(id) = api.user_id().filter(|id| {
            *id > 0
                && api.is_logged_in()
                && profile.ends_with(Path::new("Users").join(id.to_string()))
        }) else {
            self.push = None;
            return;
        };
        let now = Instant::now();
        let folder = folder
            .filter(|_| self.next.is_none_or(|t| now >= t))
            .map(Path::to_owned);
        let lang = self.push.take();
        if folder.is_none() && lang.is_none() {
            return;
        }
        if folder.is_some() {
            self.next = Some(now + Duration::from_secs(30 * 60));
        }
        self.cancel = Default::default();
        let cancel = self.cancel.clone();
        let api = api.clone();
        self.job = Some(thread::spawn(move || {
            let current = || {
                !cancel.load(Ordering::Acquire) && api.user_id() == Some(id) && api.is_logged_in()
            };
            if !current() {
                return Err(L::get("ui.sync.cancelled"));
            }
            if let Some(lang) = lang {
                push(&api, &lang)?;
            }
            folder.map(|dir| sync(&api, &dir, current)).transpose()
        }));
    }
}
impl Drop for Roster {
    fn drop(&mut self) {
        self.cancel();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    #[test]
    fn roster_round_trip_preserves_own_files_and_only_removes_previously_managed_files() {
        let t = tempfile::tempdir().unwrap();
        let dir = t.path().join("CustomAIDrivers");
        fs::create_dir(&dir).unwrap();
        fs::write(dir.join("GTE.xml"), "own grid").unwrap();
        let server = TestServer::start();
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"driver","token":"fake-local"}"#,
        );
        assert!(api.login("driver", "test", None).success);
        server.take();
        let response = r##"{"classes":{"GT3":[{"name":"Ann","country":"NLD","livery_name":"#12","skills":{"race_skill":0.84}}],"GTE":[{"livery_name":"B"}]}}"##;
        for _ in 0..2 {
            server.push(200, response);
            sync(&api, &dir, || true).unwrap();
        }
        let before = fs::read_to_string(dir.join("GT3.xml")).unwrap();
        assert!(before.contains("Ann") && before.contains("0.8400"));
        server.push(200, r#"{"classes":{"GT3":"incomplete"}}"#);
        assert!(sync(&api, &dir, || true).is_err());
        assert_eq!(fs::read_to_string(dir.join("GT3.xml")).unwrap(), before);
        server.push(200, r#"{"classes":{}}"#);
        sync(&api, &dir, || true).unwrap();
        assert!(!dir.join("GT3.xml").exists());
        assert_eq!(fs::read_to_string(dir.join("GTE.xml")).unwrap(), "own grid");
        assert!(server
            .take()
            .iter()
            .all(|r| r.target == "/api/ams2/ai-roster"));
        server.push(200, "{}");
        push(&api, "nl").unwrap();
        let sent = server.take();
        assert_eq!(sent[0].target, "/api/championship/roster");
        let body: Value = serde_json::from_slice(&sent[0].body).unwrap();
        let roster = body["drivers"].as_array().unwrap();
        assert_eq!(
            roster.len(),
            seed_data::get_initial_drivers(Some("nl")).len()
        );
        assert!(roster
            .iter()
            .all(|r| r["language"] == "nl" && r["backstory"].as_str().is_some()));
        assert!(sync(&api, &dir, || false).is_err());
        assert!(server.take().is_empty());
    }
}
