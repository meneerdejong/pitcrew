//! Housekeeping runs once per profile and only starts while the simulator is idle.
use super::Snapshot;
use pitcrew_services::{
    logging::AppLog,
    storage::{telemetry_retention, LocalTelemetryStore},
};
use std::{
    collections::HashSet,
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    thread,
    time::{Duration, Instant, SystemTime},
};
const CURSOR: &str = "local_ratings_checked_upto";
pub(super) struct Retention {
    completed: HashSet<PathBuf>,
    next: Instant,
    job: Option<thread::JoinHandle<()>>,
    cancel: Arc<AtomicBool>,
}
impl Default for Retention {
    fn default() -> Self {
        Self {
            completed: HashSet::new(),
            next: Instant::now() + Duration::from_secs(20),
            job: None,
            cancel: Default::default(),
        }
    }
}
impl Retention {
    pub fn tick(
        &mut self,
        changing: bool,
        store: &Arc<LocalTelemetryStore>,
        profile: PathBuf,
        state: &Arc<Mutex<Snapshot>>,
    ) -> bool {
        if self.job.as_ref().is_some_and(|j| j.is_finished()) {
            let _ = self.job.take().unwrap().join();
        }
        if changing {
            self.cancel.store(true, Ordering::Release);
            self.next = Instant::now() + Duration::from_secs(20);
            return self.job.is_none();
        }
        if self.job.is_some() || self.completed.contains(&profile) || Instant::now() < self.next {
            return true;
        }
        let idle = |s: &Snapshot| !s.live.connected && s.session_id == 0;
        if !idle(
            &state
                .lock()
                .unwrap_or_else(std::sync::PoisonError::into_inner),
        ) {
            return true;
        }
        self.completed.insert(profile.clone());
        let cancel = Arc::new(AtomicBool::new(false));
        self.cancel = cancel.clone();
        let store = store.clone();
        let state = state.clone();
        self.job = Some(thread::spawn(move || {
            let available = || {
                !cancel.load(Ordering::Acquire)
                    && idle(
                        &state
                            .lock()
                            .unwrap_or_else(std::sync::PoisonError::into_inner),
                    )
                    && store.current_session_id() == 0
            };
            if !available() {
                return;
            }
            let progress = || -> Result<(), String> {
                let mut cursor = store
                    .get_coach_setting(CURSOR)
                    .map_err(|e| e.to_string())?
                    .and_then(|s| s.parse::<i32>().ok())
                    .unwrap_or_default();
                let mut sessions = store.get_all_sessions().map_err(|e| e.to_string())?;
                sessions.sort_unstable_by_key(|s| s.id);
                for session in sessions {
                    if session.id <= cursor {
                        continue;
                    }
                    if session.ended_at.is_none() || !available() {
                        break;
                    }
                    crate::sessions::overview::rated_finish(&store, session.id)
                        .map_err(|e| e.to_string())?;
                    cursor = session.id;
                    store
                        .save_coach_setting(CURSOR, &cursor.to_string())
                        .map_err(|e| e.to_string())?;
                }
                if !available() {
                    return Ok(());
                }
                let path = store.get_database_path();
                if !Path::new(&path).is_file() {
                    return Ok(());
                }
                let result = telemetry_retention::run(
                    &path,
                    true,
                    telemetry_retention::KEEP_DAYS,
                    true,
                    None,
                    Some(&available),
                )
                .map_err(|e| e.to_string())?;
                if result.rows > 0 {
                    AppLog::sync().append(&format!(
                        "Retention: {} rows across {} sessions\n",
                        result.rows, result.sessions
                    ));
                }
                if available() {
                    purge_pictures(&profile.join("Screenshots"), SystemTime::now());
                }
                Ok(())
            };
            if let Err(e) = progress() {
                AppLog::sync().append(&format!("Retention: {e}\n"));
            }
        }));
        true
    }
}
impl Drop for Retention {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
        if let Some(job) = self.job.take() {
            let _ = job.join();
        }
    }
}
fn screenshot(path: &Path) -> bool {
    if !path
        .extension()
        .is_some_and(|ex| ex.eq_ignore_ascii_case("jpg"))
    {
        return false;
    }
    let Some(stem) = path.file_stem().and_then(|v| v.to_str()) else {
        return false;
    };
    (stem.len() == 36
        && stem.bytes().enumerate().all(|(i, c)| {
            if [8, 13, 18, 23].contains(&i) {
                c == b'-'
            } else {
                c.is_ascii_hexdigit()
            }
        }))
        || (stem.len() == 32 && stem.bytes().all(|c| c.is_ascii_hexdigit()))
}
fn purge_pictures(folder: &Path, now: SystemTime) {
    let Ok(items) = std::fs::read_dir(folder) else {
        return;
    };
    for item in items.flatten() {
        let p = item.path();
        if screenshot(&p)
            && item.file_type().is_ok_and(|t| t.is_file())
            && item
                .metadata()
                .ok()
                .and_then(|m| m.modified().ok())
                .and_then(|when| now.duration_since(when).ok())
                .is_some_and(|age| age > Duration::from_secs(86400))
        {
            let _ = std::fs::remove_file(p);
        }
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn keeps_recent_screenshots_and_unrelated_images() {
        let folder = tempfile::tempdir().unwrap();
        let game = folder
            .path()
            .join("ae21a559-58e0-4dd7-bb66-940b7c8a3789.jpg");
        let own = folder.path().join("setup.jpg");
        std::fs::write(&game, b"a").unwrap();
        std::fs::write(&own, b"b").unwrap();
        super::purge_pictures(folder.path(), std::time::SystemTime::now());
        assert!(game.exists());
        super::purge_pictures(
            folder.path(),
            std::time::SystemTime::now() + std::time::Duration::from_secs(90000),
        );
        assert!(!game.exists());
        assert!(own.exists());
    }
}
