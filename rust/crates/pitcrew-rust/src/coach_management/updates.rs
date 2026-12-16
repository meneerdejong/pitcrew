//! MainWindow.CoachTexts.cs. Published corrections are shared by all profiles.
//! Personal changes always win and are only sent through the separate review flow.
use super::{Management, PitCrewApiClient, ResponseManager, L};
use pitcrew_services::phrases::CoachTextRow;
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
use std::path::Path;
use std::sync::Arc;
use std::thread::JoinHandle;

#[derive(Deserialize, Serialize)]
struct Row {
    coach: String,
    trigger_type: String,
    variant_index: i32,
    response_text: String,
    updated_unix: i64,
}

fn path(root: &Path, lang: &str) -> std::path::PathBuf {
    root.join("coach_texts_server").join(format!("{lang}.json"))
}

fn apply(r: &ResponseManager, lang: &str, rows: Vec<Row>) -> usize {
    let rows = rows
        .into_iter()
        .map(|row| CoachTextRow {
            coach: row.coach,
            trigger: row.trigger_type,
            index: row.variant_index,
            text: row.response_text,
            updated_unix: row.updated_unix,
        })
        .collect::<Vec<_>>();
    r.apply_server_updates(lang, &rows)
}

pub(crate) fn load(root: &Path, r: &ResponseManager) {
    for &(lang, _) in crate::resources::LANGUAGES {
        if let Ok(data) = std::fs::read(path(root, lang)) {
            if let Ok(rows) = serde_json::from_slice(&data) {
                apply(r, lang, rows);
            }
        }
    }
}

fn download(api: &PitCrewApiClient, lang: &str, since: i64) -> Option<Vec<Row>> {
    let mut data = api.sync_responses(lang, Some(since))?;
    if data["success"] == false {
        return None;
    }
    // Reject partial / pre-timestamp replies as a whole so the offline copy survives.
    serde_json::from_value(data.get_mut("responses")?.take()).ok()
}

fn cache(root: &Path, lang: &str, rows: &[Row]) -> std::io::Result<()> {
    let file = path(root, lang);
    let dir = file.parent().unwrap();
    std::fs::create_dir_all(dir)?;
    let temp = tempfile::NamedTempFile::new_in(dir)?;
    serde_json::to_writer(temp.as_file(), rows)?;
    temp.as_file().sync_all()?;
    temp.persist(file)?;
    Ok(())
}

#[derive(Default)]
pub(super) struct Updates {
    attempted: HashSet<String>,
    task: Option<Refresh>,
}

struct Refresh {
    lang: String,
    manual: bool,
    account: i32,
    work: JoinHandle<Option<Vec<Row>>>,
}

impl Management {
    pub(super) fn request_updates(
        &mut self,
        r: &ResponseManager,
        api: &Arc<PitCrewApiClient>,
        lang: String,
        manual: bool,
    ) {
        let Some(account) = api.user_id().filter(|_| api.is_logged_in()) else {
            return;
        };
        if self.updates.task.is_some()
            || !crate::resources::LANGUAGES.iter().any(|(l, _)| *l == lang)
            || (!self.updates.attempted.insert(lang.clone()) && !manual)
        {
            return;
        }
        let since = r.built_in_generated().unwrap_or(0);
        let api = api.clone();
        let code = lang.clone();
        self.updates.task = Some(Refresh {
            lang,
            manual,
            account,
            work: std::thread::spawn(move || download(&api, &code, since)),
        });
        if manual {
            self.status = L::get("ui.coach.syncing_responses");
        }
    }

    pub fn refresh_lines(&mut self, root: &Path, r: &ResponseManager, api: &Arc<PitCrewApiClient>) {
        if let Some(task) = &self.updates.task {
            if !task.work.is_finished() {
                return;
            }
            let task = self.updates.task.take().unwrap();
            if api.user_id() != Some(task.account) || !api.is_logged_in() {
                return;
            }
            if let Ok(Some(rows)) = task.work.join() {
                let saved = cache(root, &task.lang, &rows);
                let n = apply(r, &task.lang, rows);
                if self.lang == task.lang && self.edited.is_none() {
                    self.select(r);
                }
                if task.manual {
                    self.status = match saved {
                        Ok(()) => {
                            L::get_args("ui.coach.responses_synced", &[n.into(), task.lang.into()])
                        }
                        Err(e) => L::get_args("ui.coach.sync_error", &[e.to_string().into()]),
                    };
                }
            } else if task.manual {
                self.status = L::get("ui.coach.responses_failed");
            }
        }
        self.request_updates(r, api, r.current_language(), false);
    }
}

impl Updates {
    pub(super) fn busy(&self) -> bool {
        self.task.is_some()
    }
}
