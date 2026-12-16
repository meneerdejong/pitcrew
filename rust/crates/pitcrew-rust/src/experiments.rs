//! The current week's experiment, private participation choice and ordered result outbox.
use pitcrew_core::{
    championship::dotnet::utc_iso,
    experiments::{ExperimentOutcome, ExperimentWeek},
};
use pitcrew_services::{engine::CoachingEngine, phrases::L, storage::LocalTelemetryStore};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::sync::{Arc, Mutex};
use std::time::{SystemTime, UNIX_EPOCH};
mod page;
mod presentation;
pub use page::Page;
use presentation::{Progress, ResultDisplay};
pub type Link = Arc<Mutex<State>>;
const WEEK: &str = "ui_experiment_week";
const JOIN: &str = "ui_experiment_joined";
const SHARE: &str = "ui_experiment_share";
const RESULTS: &str = "rust_experiment_results_v1";

fn now() -> f64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs_f64()
}
fn fmt(key: &str, args: &[String]) -> String {
    let args: Vec<_> = args.iter().map(|arg| arg.as_str().into()).collect();
    L::get_args(key, &args)
}
fn week(v: &Value) -> Option<ExperimentWeek> {
    ExperimentWeek::from_json(v).filter(|w| w.experiment.can_run() && w.is_on(now()))
}
fn first_b(who: &str, w: &ExperimentWeek) -> bool {
    Sha256::digest(format!("{who}|{}|{}", w.week_start, w.experiment.slug).as_bytes())[0] & 1 == 1
}
#[derive(Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
enum Status {
    Private,
    Pending,
    Shared,
    Conflict,
    Refused,
}
#[derive(Clone, Serialize, Deserialize)]
struct Entry {
    payload: Value,
    // Existing profiles have the original rendered text only. New results can
    // be shown in another language without changing the upload payload.
    text: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    display: Option<ResultDisplay>,
    status: Status,
}
pub struct State {
    store: Arc<LocalTelemetryStore>,
    week: Option<ExperimentWeek>,
    joined: String,
    share: bool,
    who: String,
    entries: Vec<Entry>,
    loading_error: Option<String>,
    session: Option<ExperimentWeek>,
    progress: Option<Progress>,
    sending: bool,
}
impl State {
    pub fn open(store: Arc<LocalTelemetryStore>) -> Link {
        let mut state = Self {
            store,
            week: None,
            joined: String::new(),
            share: true,
            who: String::new(),
            entries: vec![],
            loading_error: None,
            session: None,
            progress: None,
            sending: false,
        };
        if let Err(e) = state.load() {
            state.loading_error = Some(e);
        }
        Arc::new(Mutex::new(state))
    }
    fn load(&mut self) -> Result<(), String> {
        let get = |key| {
            self.store
                .get_coach_setting(key)
                .map(|s| s.unwrap_or_default())
                .map_err(|e| e.to_string())
        };
        self.joined = get(JOIN)?;
        self.share = get(SHARE)? != "False";
        self.week = serde_json::from_str(&get(WEEK)?)
            .ok()
            .and_then(|v| week(&v));
        let data = get(RESULTS)?;
        if !data.is_empty() {
            self.entries = serde_json::from_str(&data).map_err(|e| e.to_string())?;
        }
        Ok(())
    }
    fn persist(&mut self, rows: Vec<Entry>, joined: String, share: bool) -> bool {
        let data = match serde_json::to_string(&rows) {
            Ok(data) => data,
            Err(e) => {
                self.loading_error = Some(e.to_string());
                return false;
            }
        };
        if let Err(e) = self.store.save_experiment_settings_atomically(&[
            (RESULTS, &data),
            (JOIN, &joined),
            (SHARE, if share { "True" } else { "False" }),
        ]) {
            self.loading_error = Some(e.to_string());
            return false;
        }
        self.entries = rows;
        self.joined = joined;
        self.share = share;
        true
    }
    fn set_choice(&mut self, join: bool, share: bool) {
        if self.sending || self.loading_error.is_some() {
            return;
        }
        let Some(w) = &self.week else { return };
        let key = if join {
            w.week_start.clone()
        } else {
            String::new()
        };
        let mut entries = self.entries.clone();
        if !share {
            for e in &mut entries {
                if e.status == Status::Pending {
                    e.status = Status::Private;
                }
            }
        }
        if self.persist(entries, key, share) && !join {
            self.finish();
        }
    }

    fn set_week(&mut self, week: Option<ExperimentWeek>) {
        // Refreshing the texts or group totals keeps the same trial running.
        // Never display counts from another trial in the new week.
        if self.session.as_ref().is_some_and(|session| {
            !week.as_ref().is_some_and(|w| {
                session.week_start == w.week_start && session.experiment.slug == w.experiment.slug
            })
        }) {
            self.finish();
        }
        self.week = week;
    }

    pub fn finish(&mut self) {
        self.session = None;
        self.progress = None;
    }

    pub fn prepare(&mut self, engine: &mut CoachingEngine) {
        self.progress = None;
        self.session = self
            .week
            .as_ref()
            .filter(|w| {
                w.is_on(now()) && self.loading_error.is_none() && w.week_start == self.joined
            })
            .cloned();
        engine.set_experiment(
            self.session.clone(),
            self.session.is_some(),
            self.session.as_ref().is_some_and(|w| first_b(&self.who, w)),
        );
    }

    fn active(&self, at: f64) -> Option<&ExperimentWeek> {
        self.session
            .as_ref()
            .filter(|w| self.loading_error.is_none() && self.joined == w.week_start && w.is_on(at))
    }

    pub fn cancel_if_left(&mut self, engine: &mut CoachingEngine) {
        if engine.experiment().is_some() && self.active(now()).is_none() {
            self.finish();
            engine.set_experiment(None, false, false);
        }
    }
    pub fn progress(&mut self, engine: &CoachingEngine) {
        self.progress = engine
            .experiment()
            .filter(|runner| !runner.done() && self.active(now()).is_some())
            .map(Progress::from);
    }
    pub fn done(&mut self, engine: &CoachingEngine, o: &ExperimentOutcome) {
        self.progress = None;
        let Some(w) = self
            .active(o.driven_at_utc)
            .filter(|w| w.experiment.slug == o.slug)
        else {
            return;
        };
        let display = ResultDisplay::new(w, o);
        let text = display.text(w);
        let payload = payload(w, o, engine);
        let entry = Entry {
            payload,
            text,
            display: Some(display),
            status: if self.share {
                Status::Pending
            } else {
                Status::Private
            },
        };
        let mut rows = self.entries.clone();
        if let Some(old) = rows.iter_mut().find(|e| {
            e.payload["week_start"] == entry.payload["week_start"]
                && e.payload["game"] == entry.payload["game"]
        }) {
            if old.payload["driven_at"].as_str() >= entry.payload["driven_at"].as_str() {
                return;
            }
            *old = entry;
        } else {
            rows.push(entry);
        }
        self.persist(rows, self.joined.clone(), self.share);
    }
}
fn payload(w: &ExperimentWeek, o: &ExperimentOutcome, engine: &CoachingEngine) -> Value {
    let p = o.primary.as_ref();
    let clip = |v: &str, limit: usize| v.chars().take(limit).collect::<String>();
    let finite = |n: f32| {
        n.is_finite()
            .then(|| (f64::from(n) * 10000.).round_ties_even() / 10000.)
    };
    let time = utc_iso(o.driven_at_utc as i64, 0);
    json!({"week_start":w.week_start,"slug":o.slug,"game":clip(engine.game_name(),60),"car":clip(engine.car_name_now(),120),"track":clip(engine.track_name_now(),120),
          "corner":engine.experiment().and_then(|r|r.turn()).map(|t|clip(&format!("T{}{}",t.number,t.name.as_ref().filter(|s|!s.is_empty()).map(|s|format!(" ({s})")).unwrap_or_default()),80)),
          "start_variant":(!o.start_variant.is_empty()).then_some(&o.start_variant),"passes_a":o.passes_a,"passes_b":o.passes_b,
          "measure":p.map(|m|m.measure.as_str()).or_else(||w.experiment.measures.first().map(String::as_str)).unwrap_or(""),
          "value_a":p.and_then(|m|finite(m.a)),"value_b":p.and_then(|m|finite(m.b)),"difference":p.and_then(|m|finite(m.difference)),
          "noise":p.and_then(|m|finite(m.noise)),"is_clear":p.is_some_and(|m|m.clear),"score":o.score.and_then(finite),"target_met":o.target_met,
          "measures":o.measures.iter().map(|m|json!({"id":m.measure,"a":finite(m.a),"b":finite(m.b),"diff":finite(m.difference),"noise":finite(m.noise),"clear":m.clear})).collect::<Vec<_>>(),
          "driven_at":format!("{}Z",&time[..19]),"app_version":env!("CARGO_PKG_VERSION")})
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::drive::Drive;
    use pitcrew_core::{
        championship::DotNetRandom,
        models::{GameState, RaceState, SessionState, TelemetryData},
    };
    use pitcrew_services::phrases::ResponseManager;

    fn trial(store: &Arc<LocalTelemetryStore>) -> Link {
        let start = utc_iso(now() as i64 - 86400, 0);
        let week = json!({"week_start":&start[..10],"experiment":{
            "slug":"brake_mark","detector":"brake_point_spread"
        }});
        store.save_coach_setting(WEEK, &week.to_string()).unwrap();
        let link = State::open(store.clone());
        link.lock().unwrap().set_choice(true, false);
        link
    }

    fn practice() -> TelemetryData {
        TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Practice,
            race_state: RaceState::Racing,
            track_name: "Hockenheim_GP".into(),
            car_name: "GT3".into(),
            player_name: "Driver".into(),
            track_length: 1000.,
            speed: 25.,
            ..Default::default()
        }
    }

    #[test]
    fn trial_stops_on_withdrawal_or_replacement_and_restarts_only_next_session() {
        let folder = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(folder.path().to_str()));
        let link = trial(&store);
        let mut drive = Drive::new(
            "Automobilista 2",
            &store,
            Arc::new(ResponseManager::new(DotNetRandom::new(1))),
        );
        drive.experiment = Some(link.clone());
        drive.tick(&practice());
        assert!(drive.engine().experiment().is_some());
        {
            let mut s = link.lock().unwrap();
            s.progress(drive.engine());
            assert!(s.progress.is_some());
            s.set_choice(false, false);
            s.set_choice(true, false);
            assert!(s.progress.is_none());
            assert!(s.session.is_none());
        }
        drive.tick(&practice());
        assert!(drive.engine().experiment().is_none());
        drive.finish();
        drive.tick(&practice());
        assert!(drive.engine().experiment().is_some());
        {
            let mut s = link.lock().unwrap();
            s.progress(drive.engine());
            let mut w = s.week.clone().unwrap();
            w.texts.insert("title".into(), "Andere taal".into());
            s.set_week(Some(w.clone()));
            assert!(s.progress.is_some());
            w.experiment.slug = "other".into();
            s.set_week(Some(w));
            assert!(s.progress.is_none());
        }
        drive.tick(&practice());
        assert!(drive.engine().experiment().is_none());
    }

    #[test]
    fn saved_trial_can_be_reformatted_without_adding_local_corner_counts_to_the_upload() {
        let folder = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(folder.path().to_str()));
        let link = trial(&store);
        let mut drive = Drive::new(
            "Automobilista 2",
            &store,
            Arc::new(ResponseManager::new(DotNetRandom::new(1))),
        );
        drive.experiment = Some(link.clone());
        drive.tick(&practice());
        let mut outcome = ExperimentOutcome {
            slug: "brake_mark".into(),
            score: Some(1.7),
            corners: 5,
            corners_under: 3,
            driven_at_utc: now(),
            ..Default::default()
        };
        link.lock().unwrap().done(drive.engine(), &outcome);
        drive.finish();
        outcome.driven_at_utc += 30.;
        outcome.score = Some(2.);
        link.lock().unwrap().done(drive.engine(), &outcome);
        let reopened = State::open(store.clone());
        let state = reopened.lock().unwrap();
        assert_eq!(state.entries.len(), 1);
        let entry = &state.entries[0];
        assert!(entry.status == Status::Private);
        assert!(entry.payload.get("corners").is_none());
        assert!(entry.payload.get("corners_under").is_none());
        assert!(matches!(
            entry.display,
            Some(ResultDisplay::Score {
                metres: 1.7,
                under: 3,
                corners: 5
            })
        ));
        let old: Entry =
            serde_json::from_value(json!({"text":"old","status":"Private","payload":{}})).unwrap();
        assert!(old.display.is_none());
    }
}
