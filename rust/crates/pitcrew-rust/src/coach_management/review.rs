use super::data::{self, Result, COACHES};
use pitcrew_services::{
    api::PitCrewApiClient,
    phrases::{ResponseManager, L},
    storage::{dotnet::new_guid_n, LocalTelemetryStore},
};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    collections::BTreeSet,
    fs,
    io::Write,
    path::Path,
    sync::atomic::{AtomicBool, Ordering},
};
const ROUTE: &str = "/api/coaching/responses/submit-idempotent";

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Line {
    pub coach: String,
    pub trigger_type: String,
    pub lang: String,
    pub response_text: String,
}
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Batch {
    pub id: String,
    pub lines: Vec<Line>,
    pub attempted: bool,
}
#[derive(Default, Serialize, Deserialize)]
struct State {
    submitted: BTreeSet<String>,
    pending: Option<Batch>,
}
fn read(profile: &Path) -> Result<State> {
    match fs::read(profile.join("coach_review.json")) {
        Ok(bytes) => serde_json::from_slice(&bytes).map_err(|e| e.to_string()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(State::default()),
        Err(e) => Err(e.to_string()),
    }
}
fn write(profile: &Path, state: &State) -> Result<()> {
    let b = serde_json::to_vec(state).map_err(|e| e.to_string())?;
    let mut t = tempfile::NamedTempFile::new_in(profile).map_err(|e| e.to_string())?;
    t.write_all(&b)
        .and_then(|_| t.as_file().sync_all())
        .map_err(|e| e.to_string())?;
    t.persist(profile.join("coach_review.json"))
        .map_err(|e| e.to_string())?;
    #[cfg(unix)]
    {
        fs::File::open(profile)
            .and_then(|f| f.sync_all())
            .map_err(|e| e.to_string())?;
    }
    Ok(())
}
fn fingerprint(line: &Line) -> String {
    format!(
        "{:x}",
        Sha256::digest(serde_json::to_vec(line).expect("strings"))
    )
}
pub fn prepare(
    profile: &Path,
    store: &LocalTelemetryStore,
    r: &ResponseManager,
) -> Result<Option<Batch>> {
    let mut state = read(profile)?;
    if state.pending.is_some() {
        return Ok(state.pending);
    }
    let mut lines = Vec::new();
    let mut bytes = 128;
    let mut seen = state.submitted.clone();
    'batch: for coach in COACHES {
        for (lang, triggers) in data::read_texts(store, coach)? {
            for (trigger, own) in triggers {
                let defaults = data::defaults(r, coach, &lang, &trigger);
                for text in own {
                    let text = text.trim();
                    if text.is_empty() || defaults.iter().any(|d| d == text) {
                        continue;
                    }
                    if trigger.encode_utf16().count() > 80
                        || lang.len() > 5
                        || text.encode_utf16().count() > 2000
                    {
                        return Err(L::get_args(
                            "ui.coach.responses_refused",
                            &[trigger.as_str().into()],
                        ));
                    }
                    let line = Line {
                        coach: coach.into(),
                        trigger_type: trigger.clone(),
                        lang: lang.clone(),
                        response_text: text.into(),
                    };
                    if !seen.insert(fingerprint(&line)) {
                        continue;
                    }
                    bytes += serde_json::to_vec(&line).expect("strings").len() + 1;
                    if bytes > 512_000 || lines.len() == 10_000 {
                        break 'batch;
                    }
                    lines.push(line);
                }
            }
        }
    }
    if lines.is_empty() {
        return Ok(None);
    }
    state.pending = Some(Batch {
        id: new_guid_n(),
        lines,
        attempted: false,
    });
    write(profile, &state)?;
    Ok(state.pending)
}
pub fn discard(profile: &Path, id: &str) -> Result<bool> {
    let mut state = read(profile)?;
    if !state
        .pending
        .as_ref()
        .is_some_and(|b| b.id == id && !b.attempted)
    {
        return Ok(false);
    }
    state.pending = None;
    write(profile, &state)?;
    Ok(true)
}
pub fn submit(
    profile: &Path,
    id: &str,
    api: &PitCrewApiClient,
    cancel: &AtomicBool,
) -> Result<usize> {
    let mut state = read(profile)?;
    let Some(b) = state.pending.as_ref().filter(|b| b.id == id) else {
        return Err(L::get("ui.coach.review_failed"));
    };
    if !b.attempted {
        let (code, info) = api.get_json_with_status(ROUTE);
        if code != 200
            || info
                .as_ref()
                .and_then(|v| v.get("protocol"))
                .and_then(|v| v.as_str())
                != Some("coach-review-idempotent-v1")
        {
            return Err(L::get(if code == 404 {
                "ui.coach.review_unsupported"
            } else {
                "ui.coach.review_unavailable"
            }));
        }
    }
    if cancel.load(Ordering::Acquire) {
        return Err(L::get("ui.coach.review_unavailable"));
    }
    state.pending.as_mut().unwrap().attempted = true;
    write(profile, &state)?;
    let batch = state.pending.as_ref().unwrap();
    let (status, reply) = api.post_json_with_status(
        ROUTE,
        &serde_json::json!({"request_id":batch.id,"responses":batch.lines}),
    );
    let count = batch.lines.len();
    let ack = status == 200
        && reply.is_some_and(|v| {
            v["success"] == true
                && v["request_id"] == batch.id
                && v["submitted"].as_u64() == Some(count as u64)
        });
    if !ack {
        return Err(L::get("ui.coach.review_failed"));
    }
    state.submitted.extend(batch.lines.iter().map(fingerprint));
    state.pending = None;
    write(profile, &state)?;
    Ok(count)
}
