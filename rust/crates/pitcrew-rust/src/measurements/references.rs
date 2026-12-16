//! Jack reads a local reference archive without writing to it. Only the Rust cache receives API downloads.
use pitcrew_core::{
    coaching::{CoachSample, FieldLap, IdealLap, ReferenceFiles, TrackVerdicts},
    models::TelemetryData,
};
use pitcrew_services::{
    analysis::RivalLap,
    api::{PitCrewApiClient, ReferenceLapStore},
    engine::CoachingEngine,
};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc, OnceLock,
};
use std::{path::PathBuf, thread};

struct Lap {
    name: String,
    time: f32,
    points: Vec<CoachSample>,
    own: bool,
    group: bool,
}
#[derive(Default)]
struct ResultData {
    lap: Option<Lap>,
    ideal: Option<IdealLap>,
    field: Option<FieldLap>,
    verdicts: Option<TrackVerdicts>,
}
#[derive(Clone, PartialEq)]
struct Key {
    game: String,
    track: String,
    layout: String,
    car: String,
    wet: bool,
    session: i32,
    owner: Option<i32>,
}
impl ResultData {
    fn read(&mut self, store: &ReferenceLapStore, key: &Key, length: f32) {
        if self.verdicts.is_none() {
            self.verdicts = store.load_track_verdicts(&key.game, &key.track, &key.layout);
        }
        if key.wet || self.lap.is_some() {
            return;
        }
        let Some(info) = store.find(&key.game, &key.track, &key.layout, &key.car) else {
            return;
        };
        if !ReferenceFiles::safe_relative(&info.file) {
            return;
        }
        let Some(reference) = store.load(&info) else {
            return;
        };
        if let Some(points) = RivalLap::samples(&reference.points, info.lap_time, length) {
            self.lap = Some(Lap {
                name: "reference".into(),
                time: info.lap_time,
                points,
                own: false,
                group: true,
            });
            self.field = store.load_combined(&info);
            self.ideal = store.load_ideal(&info);
        }
    }
    fn apply(self, coach: &mut CoachingEngine) {
        coach.set_corner_track_verdicts(self.verdicts);
        if let Some(lap) = self.lap {
            coach.set_corner_rival(&lap.name, lap.time, &lap.points, lap.own, lap.group);
        } else {
            coach.set_corner_rival("", 0., &[], false, false);
        }
        coach.set_corner_car_lap(self.ideal);
        coach.set_corner_field_lap(self.field);
    }
}
fn local_archive() -> Option<PathBuf> {
    #[cfg(windows)]
    {
        let path = PathBuf::from(std::env::var_os("LOCALAPPDATA")?)
            .join("PitCrew")
            .join("Reference");
        return ReferenceFiles::is_linked(&path).then_some(path);
    }
    #[cfg(not(windows))]
    {
        None
    }
}
fn cache() -> Option<&'static ReferenceLapStore> {
    static STORE: OnceLock<ReferenceLapStore> = OnceLock::new();
    let path = crate::resources::data_root().ok()?.join("Reference");
    Some(STORE.get_or_init(|| ReferenceLapStore::new(Some(&path))))
}
fn lookup(
    key: &Key,
    length: f32,
    api: Option<Arc<PitCrewApiClient>>,
    cancel: &AtomicBool,
) -> Option<ResultData> {
    lookup_in(key, length, api, cancel, local_archive(), cache())
}
fn lookup_in(
    key: &Key,
    length: f32,
    api: Option<Arc<PitCrewApiClient>>,
    cancel: &AtomicBool,
    archive: Option<PathBuf>,
    store: Option<&ReferenceLapStore>,
) -> Option<ResultData> {
    let active = || !cancel.load(Ordering::Acquire);
    let logged = api
        .as_ref()
        .filter(|a| key.owner.is_some() && a.is_logged_in() && a.user_id() == key.owner);
    let mut result = ResultData::default();

    if let Some(path) = &archive {
        result.read(&ReferenceLapStore::new(Some(path)), key, length);
    }
    if !active() {
        return None;
    }
    if let Some(store) = store {
        if archive.is_none() && !ReferenceFiles::is_linked(store.folder()) {
            if let Some(api) = logged {
                if !key.wet {
                    store.sync(api, &key.game, &key.track, &key.layout, &key.car);
                }
                if active() {
                    store.sync_car_limits(api);
                }
                if active() {
                    store.sync_track_limits(api);
                }
            }
        }
        if active() {
            result.read(store, key, length);
        }
    }
    if !active() {
        return None;
    }
    if result.lap.is_none() {
        if let Some(api) = logged {
            if let Some(doc) = api.get_global_fastest_lap(
                &key.track,
                Some(&key.car),
                Some(&key.game),
                Some(&key.layout),
                false,
                Some(key.wet),
            ) {
                let time = doc
                    .get("lap_time")
                    .and_then(|v| v.as_f64())
                    .unwrap_or_default() as f32;
                if let Some(points) = doc
                    .get("points")
                    .and_then(|v| v.as_array())
                    .and_then(|v| RivalLap::samples(v, time, length))
                {
                    result.lap = Some(Lap {
                        name: doc
                            .get("username")
                            .and_then(|v| v.as_str())
                            .unwrap_or_default()
                            .into(),
                        time,
                        points,
                        own: doc.get("user_id").and_then(|v| v.as_i64())
                            == key.owner.map(i64::from),
                        group: false,
                    });
                }
            }
        }
    }
    active().then_some(result)
}
struct Job {
    cancel: Arc<AtomicBool>,
    handle: thread::JoinHandle<Option<ResultData>>,
}
#[derive(Default)]
pub struct CoachReferences {
    key: Option<Key>,
    job: Option<Job>,
    finished: bool,
}
impl CoachReferences {
    pub fn reset(&mut self) {
        if let Some(job) = &self.job {
            job.cancel.store(true, Ordering::Release);
        }
        self.key = None;
        self.finished = false;
    }
    pub fn observe(
        &mut self,
        coach: &mut CoachingEngine,
        api: Option<&Arc<PitCrewApiClient>>,
        session: i32,
        game: &str,
        f: &TelemetryData,
    ) {
        if session <= 0
            || f.track_name.trim().is_empty()
            || f.car_name.trim().is_empty()
            || !f.track_length.is_finite()
            || f.track_length <= 0.
        {
            return;
        }
        // AMS2 and RaceRoom receive the selected layout after the first frames.
        let key = Key {
            game: game.into(),
            session,
            track: f.track_name.clone(),
            layout: f.track_variation.clone(),
            car: f.car_name.clone(),
            wet: f.rain_density > 0.05,
            owner: api.and_then(|a| a.user_id()),
        };
        if self.key.as_ref() != Some(&key) {
            self.reset();
            ResultData::default().apply(coach);
            coach.set_corner_wet(key.wet);
            self.key = Some(key.clone());
        }
        if let Some(job) = &self.job {
            if !job.handle.is_finished() {
                return;
            }
            let job = self.job.take().unwrap();
            let valid = !job.cancel.load(Ordering::Acquire);
            if let Ok(Some(out)) = job.handle.join() {
                if valid {
                    out.apply(coach);
                }
            }
        }
        if self.finished {
            return;
        }
        self.finished = true;
        let length = f.track_length;
        let api = api.cloned();
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = cancel.clone();
        let handle = thread::spawn(move || lookup(&key, length, api, &flag));
        self.job = Some(Job { cancel, handle });
    }
}
impl Drop for CoachReferences {
    fn drop(&mut self) {
        self.reset();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn authorized_public_references_are_cached_and_reused_offline() {
        use crate::profile_sync::test_server::TestServer;
        let server = TestServer::start();
        let api = Arc::new(PitCrewApiClient::new());
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"test","token":"test-only"}"#,
        );
        assert!(api.login("test", "test", None).success);
        server.take();
        let data = tempfile::tempdir().unwrap();
        let cache = ReferenceLapStore::new(Some(data.path()));
        let flag = AtomicBool::new(false);
        let k = Key {
            game: "AMS2".into(),
            session: 1,
            track: "Ring".into(),
            layout: "GP".into(),
            car: "GT".into(),
            wet: false,
            owner: Some(42),
        };
        let points = (0..=100)
            .map(|i| json!({"dist":i*10,"x":i*10,"z":2,"speed":120,"lt":i as f32*0.3}))
            .collect::<Vec<_>>();
        let answer = json!({"entry":{"game":"AMS2","track":"Ring","variation":"GP","car":"GT","file":"AMS2/gp.json","lap_time":30},"lap":{"points":points}});
        server.push(200, &answer.to_string());
        server.push(404, "{}");
        server.push(404, "{}");
        let synced = lookup_in(&k, 1000., Some(api), &flag, None, Some(&cache)).unwrap();
        assert!(synced.lap.is_some());
        assert!(data.path().join("laps/AMS2/gp.json").is_file());
        assert_eq!(server.take().len(), 3);
        assert!(lookup_in(&k, 1000., None, &flag, None, Some(&cache))
            .unwrap()
            .lap
            .is_some());
        // When an archive is mounted, its files are the only reads outside the Rust cache.
        let archive = tempfile::tempdir().unwrap();
        assert!(lookup_in(
            &k,
            1000.,
            None,
            &flag,
            Some(archive.path().into()),
            Some(&cache)
        )
        .unwrap()
        .lap
        .is_some());
        assert_eq!(std::fs::read_dir(archive.path()).unwrap().count(), 0);
    }
    #[test]
    fn archive_samples_and_verdicts_attach_to_the_layout_and_dry_laps_are_ignored_in_rain() {
        let dir = tempfile::tempdir().unwrap();
        for sub in ["laps", "ideal", "combined", "track-limits"] {
            std::fs::create_dir(dir.path().join(sub)).unwrap();
        }
        let write = |rel: &str, body: serde_json::Value| {
            std::fs::write(dir.path().join(rel), body.to_string()).unwrap()
        };
        let points = (0..=100)
            .map(|i| json!({"dist":i*10,"x":i*10,"z":2,"speed":120,"lt":i as f32*0.3}))
            .collect::<Vec<_>>();
        let mut k = Key {
            game: "AMS2".into(),
            session: 1,
            track: "Ring".into(),
            layout: "GP".into(),
            car: "GT".into(),
            wet: false,
            owner: None,
        };
        write(
            "laps/index.json",
            json!({"laps":[{"game":"AMS2","track":"Ring","variation":"GP","car":"GT","file":"lap.json","lap_time":30}]}),
        );
        write("laps/lap.json", json!({"points":points}));
        write(
            "ideal/lap.json",
            json!({"version":1,"ideal_lap":28,"driven_lap":30,"points":points}),
        );
        write(
            "combined/lap.json",
            json!({"version":1,"combined_lap":29,"best_lap":30,"points":points}),
        );
        write(
            "track-limits/index.json",
            json!({"layouts":[{"game":"AMS2","track":"Ring","variation":"GP","file":"ring.json"}]}),
        );
        write(
            "track-limits/ring.json",
            json!({"version":1,"verdict_known":true,"track_length":1000,"lost_at":[[120,2],[124,3]]}),
        );
        let local = ReferenceLapStore::new(Some(dir.path()));
        let mut dry = ResultData::default();
        dry.read(&local, &k, 1000.);
        assert!(dry
            .lap
            .as_ref()
            .is_some_and(|l| l.group && !l.own && l.points.len() >= 50));
        assert!(dry.ideal.is_some());
        assert!(dry.field.is_some());
        assert!(dry.verdicts.is_some());
        k.wet = true;
        let mut wet = ResultData::default();
        wet.read(&local, &k, 1000.);
        assert!(wet.lap.is_none() && wet.ideal.is_none() && wet.field.is_none());
        assert!(wet.verdicts.is_some());
    }
}
