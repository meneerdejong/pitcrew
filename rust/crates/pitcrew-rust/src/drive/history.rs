//! Replay up to eight earlier sessions on a worker, without stalling live telemetry.
use pitcrew_core::{
    coaching::{CoachReplay, CornerNameCatalog, CornerRun, GridLap, SessionRecall, TrackCornerMap},
    models::TelemetryData,
};
use pitcrew_services::{engine::CoachingEngine, storage::LocalTelemetryStore};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc,
};

struct Measured {
    map: Option<TrackCornerMap>,
    runs: Vec<CornerRun>,
    laps: Vec<GridLap>,
    recall: SessionRecall,
    focus: Option<i32>,
    bests: Vec<f32>,
}
pub(super) struct History {
    pub wet: bool,
    cancel: Arc<AtomicBool>,
    pending: Option<mpsc::Receiver<Measured>>,
}
impl Drop for History {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}
impl History {
    pub fn start(
        store: &Arc<LocalTelemetryStore>,
        game: &'static str,
        frame: &TelemetryData,
        id: i32,
        engine: &mut CoachingEngine,
    ) -> Self {
        let wet = frame.rain_density > 0.05;
        let (track, variation, car) = (&frame.track_name, &frame.track_variation, &frame.car_name);
        engine.set_corner_wet(wet);
        let store = store.clone();
        let (track, variation, car, length) = (
            track.clone(),
            variation.clone(),
            car.clone(),
            frame.track_length,
        );
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = cancel.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        std::thread::spawn(move || {
            let focus = store.get_coach_focus_turn(game, &track, &variation, &car, id);
            let bests =
                store.get_recent_practice_bests(game, &track, &variation, &car, id, 3, Some(wet));
            let mut recall = SessionRecall::new(
                store.get_session_memories(game, &track, &variation, id, 8),
                &car,
                wet,
            );
            recall.other_games =
                store.get_other_game_memories(game, &track, &variation, length, id, 8);
            if flag.load(Ordering::Acquire) {
                return;
            }
            let map = store
                .load_coach_track_map(game, &track, &variation)
                .or_else(|| {
                    store.load_coach_track_map_same_length(game, &track, &variation, length)
                });
            let ids = store.get_coach_history_sessions(
                game,
                &track,
                &variation,
                Some(&car),
                id,
                8,
                Some(wet),
            );
            let replay = |id| CoachReplay::replay(&store.read_coach_samples(id), length);
            let mut map = map;
            if map.is_none() && length >= 500. {
                let mut fastest = None;
                for &session in &ids {
                    if flag.load(Ordering::Acquire) {
                        return;
                    }
                    if let Some((window, time)) = CoachReplay::fastest_clean_lap(&replay(session)) {
                        if fastest.as_ref().is_none_or(|(_, t)| time < *t) {
                            fastest = Some((window, time));
                        }
                    }
                }
                map = fastest.and_then(|(window, _)| TrackCornerMap::build(&window, length));
            }
            if let Some(m) = map.as_mut() {
                m.clear_names();
                let (names, exact) = CornerNameCatalog::names_for(game, &track, &variation);
                m.apply_names(&names, exact);
            }
            let mut measured = Measured {
                map,
                runs: Vec::new(),
                laps: Vec::new(),
                recall,
                focus,
                bests,
            };
            for session in ids {
                if flag.load(Ordering::Acquire) {
                    return;
                }
                let trace = replay(session);
                let source = format!("history:{session}");
                if let Some(m) = &measured.map {
                    measured.runs.extend(CoachReplay::top_per_turn(
                        CoachReplay::measure_all(&trace, m, &source),
                        3,
                    ));
                }
                measured
                    .laps
                    .extend(CoachReplay::grid_laps(&trace, &source));
            }
            let _ = tx.send(measured);
        });
        Self {
            wet,
            cancel,
            pending: Some(rx),
        }
    }
    pub fn reload_for_weather(&mut self, wet: bool, engine: &mut CoachingEngine) -> bool {
        if self.wet != wet {
            self.wet = wet;
            engine.set_corner_wet(wet);
            engine.reset_corner_bests();
            self.cancel.store(true, Ordering::Release);
        }
        if !self.cancel.load(Ordering::Acquire) {
            return false;
        }
        if let Some(rx) = self.pending.as_ref() {
            if matches!(rx.try_recv(), Err(mpsc::TryRecvError::Empty)) {
                return false;
            }
            self.pending = None;
        }
        true
    }
    pub fn poll(
        &mut self,
        engine: &mut CoachingEngine,
        store: &LocalTelemetryStore,
        game: &str,
        track: &str,
        variation: &str,
    ) {
        if self.cancel.load(Ordering::Acquire) {
            return;
        }
        let Some(rx) = &self.pending else {
            return;
        };
        match rx.try_recv() {
            Ok(data) => {
                if let Some(map) = data.map.as_ref() {
                    store.save_coach_track_map(game, track, variation, map);
                }
                engine.apply_corner_data(data.map, data.runs);
                engine.add_corner_history_laps(data.laps);
                engine.set_practice_context(data.focus, &data.bests);
                engine.set_session_recall(Some(data.recall));
                self.pending = None;
            }
            Err(mpsc::TryRecvError::Disconnected) => self.pending = None,
            Err(mpsc::TryRecvError::Empty) => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_core::{
        championship::DotNetRandom,
        models::{GameState, RaceState, SessionState},
    };
    use pitcrew_services::{phrases::ResponseManager, storage::focus_point::FocusPoint};
    use std::time::{Duration, Instant};
    #[test]
    fn jacks_saved_plan_and_two_recordings_reach_the_next_live_engine() {
        let folder = tempfile::tempdir().unwrap();
        let compressed = std::fs::File::open(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/../pitcrew-services/src/analysis/testdata/analysis.db.gz"
        ))
        .unwrap();
        let mut target = std::fs::File::create(folder.path().join("telemetry.db")).unwrap();
        std::io::copy(&mut flate2::read::GzDecoder::new(compressed), &mut target).unwrap();
        drop(target);
        let db = Arc::new(LocalTelemetryStore::new());
        assert!(db.initialize(folder.path().to_str()));
        assert_eq!(
            db.save_coach_focus_plan(&[FocusPoint::new(6, 2, "brake_point", None)]),
            None
        );
        let game = "Automobilista 2";
        let frame = TelemetryData {
            track_name: "Testring".into(),
            track_variation: "GP".into(),
            car_name: "Formula Test".into(),
            track_length: 1156.3053,
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Practice,
            race_state: RaceState::Racing,
            ..Default::default()
        };
        let id = db
            .start_session(
                &frame.track_name,
                &frame.car_name,
                "Practice",
                Some("GP"),
                None,
                frame.track_length,
                Some(game),
                None,
                None,
                None,
                None,
            )
            .unwrap();
        let mut drive = crate::drive::Drive::new(
            game,
            &db,
            Arc::new(ResponseManager::new(DotNetRandom::new(1))),
        );
        let engine = drive.engine_mut();
        engine.on_session_start(&frame, game);
        let mut history = History::start(&db, game, &frame, id, engine);
        let start = Instant::now();
        while history.pending.is_some() && start.elapsed() < Duration::from_secs(8) {
            history.poll(engine, &db, game, &frame.track_name, &frame.track_variation);
            std::thread::sleep(Duration::from_millis(5));
        }
        assert!(history.pending.is_none());
        let coach = engine.corner_coach().unwrap();
        assert_eq!(coach.preferred_turn, Some(2));
        assert!(coach.has_history());
        assert!(engine.own_combined_lap(false).is_some());
        assert!(engine.own_combined_lap(true).is_none());
    }
}
