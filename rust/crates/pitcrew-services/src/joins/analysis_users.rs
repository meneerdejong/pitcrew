//! The analysis and the field tracker for the modules that read them through a cut-down copy: the AI coaches' tools
//! (`ai::host`) and the chat context of the race module (`race::stand_ins`).
//!
//! The copies stay (they are what the tools and the context read, golden-tested as they are); the real results are
//! turned into them here.

use std::sync::Arc;

use crate::ai::host::{
    BrakeTemperatures, FieldCar, FuelAnalysis, RideHeight, SafetyMetrics, SessionAnalysis as ToolAnalysis, SessionAnalyzer, SetupAdjustment,
    SetupAdvice, SetupAdvisor, SetupRecommendation, TyreDegradation, TyreLap, WheelSurface,
};
use crate::analysis::corner_analysis_engine::{CornerAnalysis, CornerAnalysisEngine};
use crate::analysis::local_setup_advisor::{LocalSetupAdvisor, SetupAdviceResult};
use crate::analysis::post_session_analyzer::{PostSessionAnalyzer, SessionAnalysis};
use crate::commentary::stand_ins::Driver;
use crate::joins::texts::AppTexts;
use crate::race::stand_ins::{CornerAnalysis as ChatCornerAnalysis, CornerFinding, TrackCorner};
use crate::storage::corner_models::{Corner, TrackLayout};
use crate::storage::LocalTelemetryStore;

// ── ai: the session analysis and the setup advice ───────────────────────────

impl From<&SessionAnalysis> for ToolAnalysis {
    fn from(a: &SessionAnalysis) -> Self {
        ToolAnalysis {
            has_data: a.has_data,
            track: a.track.clone(),
            car: a.car.clone(),
            session_type: a.session_type.clone(),
            game_name: a.game_name.clone(),
            started_at: a.started_at.clone(),
            setup_wing_front: a.setup_wing_front,
            setup_wing_rear: a.setup_wing_rear,
            setup_anti_lock: a.setup_anti_lock,
            setup_traction_control: a.setup_traction_control,
            ambient_temp: a.ambient_temp,
            track_temp: a.track_temp,
            rain_density: a.rain_density,
            track_length: a.track_length,
            duration_minutes: a.duration_minutes,
            lap_count: a.lap_times.len() as i32,
            best_lap_time: a.best_lap_time,
            avg_lap_time: a.avg_lap_time,
            consistency_laps: a.consistency_laps,
            lap_time_std: a.lap_time_std,
            consistency_rating: a.consistency_rating.clone(),
            lap_time_trend_seconds: a.lap_time_trend_seconds,
            safety_metrics: a.safety_metrics.as_ref().map(|s| SafetyMetrics {
                surface_known: s.surface_known,
                off_track_events: s.off_track_events,
                crash_count: s.crash_count,
            }),
            fuel_analysis: a.fuel_analysis.as_ref().map(|f| FuelAnalysis {
                fuel_start: f.fuel_start,
                fuel_end: f.fuel_end,
                fuel_per_lap: f.fuel_per_lap,
                fuel_used_total: f.fuel_used_total,
            }),
            tyre_degradation: a.tyre_degradation.as_ref().map(|t| TyreDegradation {
                per_lap_data: t
                    .per_lap_data
                    .iter()
                    .map(|l| TyreLap {
                        lap: l.lap,
                        avg_temp: [l.avg_temp_fl, l.avg_temp_fr, l.avg_temp_rl, l.avg_temp_rr],
                        wear: [l.wear_fl, l.wear_fr, l.wear_rl, l.wear_rr],
                    })
                    .collect(),
                temp_trend: t.temp_trend.clone(),
                total_wear: [t.total_wear_fl, t.total_wear_fr, t.total_wear_rl, t.total_wear_rr],
            }),
            tyre_surface_analysis: a.tyre_surface_analysis.as_ref().map(|s| {
                s.wheels
                    .iter()
                    .map(|w| WheelSurface {
                        wheel: w.wheel.clone(),
                        inner_temp: w.inner_temp,
                        center_temp: w.center_temp,
                        outer_temp: w.outer_temp,
                        pressure: w.pressure,
                        diagnosis: w.diagnosis.clone(),
                    })
                    .collect()
            }),
            brake_temperatures: a.brake_temperatures.as_ref().map(|b| BrakeTemperatures {
                avg: [b.avg_fl, b.avg_fr, b.avg_rl, b.avg_rr],
                max: [b.max_fl, b.max_fr, b.max_rl, b.max_rr],
            }),
            ride_height_analysis: a.ride_height_analysis.as_ref().map(|r| RideHeight {
                avg_fl_mm: r.avg_fl_mm,
                min_mm: [r.min_fl_mm, r.min_fr_mm, r.min_rl_mm, r.min_rr_mm],
                bottoming_pct: r.bottoming_pct,
                rake_mm: r.rake_mm,
            }),
        }
    }
}

impl From<&SetupAdviceResult> for SetupAdvice {
    fn from(result: &SetupAdviceResult) -> Self {
        SetupAdvice {
            is_wet: result.is_wet,
            priority_recommendations: result
                .priority_recommendations
                .iter()
                .map(|r| SetupRecommendation {
                    severity: r.severity.clone(),
                    text: r.text.clone(),
                    detail: r.detail.clone(),
                    adjustments: r.adjustments.as_ref().map(|list| {
                        list.iter()
                            .map(|a| SetupAdjustment { setting: a.setting.clone(), direction: a.direction.clone(), label: a.label.clone() })
                            .collect()
                    }),
                })
                .collect(),
            narrative: result.narrative.clone(),
        }
    }
}

/// `PostSessionAnalyzer` and `LocalSetupAdvisor` over the app's store, in the app's language: what the coach tools
/// take as their analyzer and their advisor (`CoachTools::new`).
#[derive(Clone)]
pub struct StoreAnalysis {
    store: Arc<LocalTelemetryStore>,
}

impl StoreAnalysis {
    pub fn new(store: Arc<LocalTelemetryStore>) -> Self {
        Self { store }
    }

    /// The whole analysis, as the report and the setup advisor read it.
    pub fn analyze(&self, session_id: i32) -> Result<SessionAnalysis, String> {
        PostSessionAnalyzer::new(&self.store, &AppTexts).analyze_session(i64::from(session_id)).map_err(|e| e.message())
    }
}

impl SessionAnalyzer for StoreAnalysis {
    fn analyze_session(&self, session_id: i32) -> Result<ToolAnalysis, String> {
        self.analyze(session_id).map(|analysis| ToolAnalysis::from(&analysis))
    }
}

impl SetupAdvisor for StoreAnalysis {
    /// The advisor reads more of the analysis than the tools' copy holds, so the session is analysed again here. A
    /// session that cannot be analysed gets no advice.
    fn diagnose(&self, session_id: i32, _analysis: &ToolAnalysis) -> SetupAdvice {
        match self.analyze(session_id) {
            Ok(analysis) => SetupAdvice::from(&LocalSetupAdvisor::new(&AppTexts).diagnose(&analysis, None)),
            Err(_) => SetupAdvice::default(),
        }
    }
}

// ── ai: the field ───────────────────────────────────────────────────────────

/// A car of `ParticipantTracker.Field` as the race_state tool reads it.
impl From<&Driver> for FieldCar {
    fn from(d: &Driver) -> Self {
        FieldCar {
            name: d.name.clone(),
            position: d.position,
            class_position: d.class_position,
            class: d.class.clone(),
            best_lap: d.best_lap,
            laps_completed: d.laps_completed,
            in_pit: d.in_pit,
            pit_stops: d.pit_stops,
            is_player: d.is_player,
            grid: d.grid,
        }
    }
}

/// `ParticipantTracker.Field` for `CoachLive::field`.
pub fn field_cars(field: &[Driver]) -> Vec<FieldCar> {
    field.iter().map(FieldCar::from).collect()
}

// ── race: the corners of the chat context ───────────────────────────────────

impl From<&Corner> for TrackCorner {
    fn from(c: &Corner) -> Self {
        TrackCorner { corner_number: c.corner_number, corner_type: c.corner_type.clone(), direction: c.direction.clone() }
    }
}

/// `CurrentTrack?.Corners` for the chat context.
pub fn track_corners(layout: &TrackLayout) -> Vec<TrackCorner> {
    layout.corners.iter().map(TrackCorner::from).collect()
}

impl From<&CornerAnalysis> for CornerFinding {
    fn from(a: &CornerAnalysis) -> Self {
        CornerFinding {
            corner_number: a.corner_number,
            primary_issue: a.primary_issue.clone(),
            suggestion: a.suggestion.clone(),
            best_time: a.best_time,
            average_time: a.average_time,
            time_lost_vs_best: a.time_lost_vs_best,
            average_brake_point: a.average_brake_point,
            optimal_brake_point: a.optimal_brake_point,
            brake_point_delta: a.brake_point_delta,
        }
    }
}

/// The state of the corner analysis engine as the chat context reads it (`AnalysisReady`, `FocusCorners`,
/// `CurrentAnalysis`).
pub fn chat_corner_analysis(engine: &CornerAnalysisEngine) -> ChatCornerAnalysis {
    ChatCornerAnalysis {
        analysis_ready: engine.analysis_ready(),
        focus_corners: engine.focus_corners().to_vec(),
        current_analysis: engine.current_analysis().iter().map(CornerFinding::from).collect(),
    }
}

#[cfg(test)]
mod tests {
    use pitcrew_core::models::TelemetryData;

    use super::*;
    use crate::ai::CoachTools;
    use crate::joins::testing::TempFolder;
    use crate::phrases::localization_service::test_guard;
    use crate::race::{NoEvents, ParticipantTracker};
    use crate::storage::corner_models::CornerPassData;

    fn store_with_a_session(folder: &TempFolder) -> (Arc<LocalTelemetryStore>, i32) {
        let store = Arc::new(folder.store());
        let id = store.start_session("Spa", "Car", "Practice", None, Some("GT3"), 7004.0, Some("AMS2"), Some(21.0), Some(30.0), None, None).unwrap();
        store.save_lap_time(1, 141.5, None, None, None, true).unwrap();
        store.save_lap_time(2, 140.25, None, None, None, true).unwrap();
        store.save_lap_time(3, 140.75, None, None, None, true).unwrap();
        store.end_session().unwrap();
        (store, id)
    }

    #[test]
    fn the_coach_tools_get_the_real_analysis_and_the_real_advice() {
        let _guard = test_guard();
        let folder = TempFolder::new("join-analysis");
        let (store, id) = store_with_a_session(&folder);
        let real = StoreAnalysis::new(Arc::clone(&store));

        // The tools' copy says what the real analysis says
        let whole = real.analyze(id).unwrap();
        let copy = SessionAnalyzer::analyze_session(&real, id).unwrap();
        assert_eq!((copy.track.as_str(), copy.car.as_str(), copy.game_name.as_str()), ("Spa", "Car", "AMS2"));
        assert_eq!(copy.lap_count, 3);
        assert_eq!(copy.lap_count as usize, whole.lap_times.len());
        assert_eq!((copy.best_lap_time, copy.avg_lap_time), (whole.best_lap_time, whole.avg_lap_time));
        assert_eq!(copy.best_lap_time, 140.25);
        assert_eq!(copy.has_data, whole.has_data);
        assert_eq!(copy.consistency_rating, whole.consistency_rating);

        // The advice is the real advisor's, for the same session
        let advice = SetupAdvisor::diagnose(&real, id, &copy);
        let direct = LocalSetupAdvisor::new(&AppTexts).diagnose(&whole, None);
        assert_eq!(advice.narrative, direct.narrative);
        assert_eq!(advice.priority_recommendations.len(), direct.priority_recommendations.len());
        assert_eq!(advice.is_wet, direct.is_wet);

        // A session that is not there: both sides say so the same way
        let missing = SessionAnalyzer::analyze_session(&real, 9999);
        assert_eq!(missing.as_ref().ok().map(|a| a.has_data), real.analyze(9999).ok().map(|a| a.has_data));

        // And the tools themselves take them as their analyzer and advisor
        let analyzer: Arc<dyn SessionAnalyzer> = Arc::new(real.clone());
        let advisor: Arc<dyn SetupAdvisor> = Arc::new(real);
        let _tools: CoachTools = CoachTools::new(Arc::clone(&store), None, analyzer, advisor, Arc::new(AppTexts), None);
        drop(_tools);
        store.dispose();
    }

    #[test]
    fn the_field_and_the_corners_are_the_real_ones() {
        // The tracker's field, as the race_state tool reads it
        let tracker = ParticipantTracker::new();
        tracker.update(&TelemetryData::default(), &mut NoEvents);
        let field = tracker.field();
        assert_eq!(field_cars(&field).len(), field.len());
        let driver = Driver { name: "Bos".into(), position: 3, class_position: 2, class: "GT3".into(), best_lap: 101.5, laps_completed: 7, in_pit: true, pit_stops: 1, is_player: true, grid: 5, ..Default::default() };
        let car = FieldCar::from(&driver);
        assert_eq!((car.name.as_str(), car.position, car.class_position, car.class.as_str()), ("Bos", 3, 2, "GT3"));
        assert_eq!((car.best_lap, car.laps_completed, car.in_pit, car.pit_stops, car.is_player, car.grid), (101.5, 7, true, 1, true, 5));

        // The analysis engine over a real store, as the chat context reads it
        let _guard = test_guard();
        let folder = TempFolder::new("join-corners");
        let (store, id) = store_with_a_session(&folder);
        for lap in 1..=3 {
            let pass = CornerPassData { session_id: id, lap_number: lap, corner_number: 1, entry_time: 10.0, exit_time: 14.0 + lap as f32 * 0.1, ..Default::default() };
            store.save_corner_pass(&pass).unwrap();
        }
        let layout = TrackLayout {
            track_name: "Spa".into(),
            track_length: 7004.0,
            corners: vec![Corner { corner_number: 1, direction: "Left".into(), corner_type: "Hairpin".into(), ..Default::default() }],
            ..Default::default()
        };
        assert_eq!(track_corners(&layout), [TrackCorner { corner_number: 1, corner_type: "Hairpin".into(), direction: "Left".into() }]);

        let mut engine = CornerAnalysisEngine::new(&store, &AppTexts);
        let before = chat_corner_analysis(&engine);
        assert!(!before.analysis_ready && before.current_analysis.is_empty());
        engine.analyze_corners(&layout, "Ann").unwrap();
        let after = chat_corner_analysis(&engine);
        assert_eq!(after.analysis_ready, engine.analysis_ready());
        assert_eq!(after.focus_corners, engine.focus_corners());
        assert_eq!(after.current_analysis.len(), engine.current_analysis().len());
        for (ours, real) in after.current_analysis.iter().zip(engine.current_analysis()) {
            assert_eq!((ours.corner_number, ours.best_time, &ours.primary_issue), (real.corner_number, real.best_time, &real.primary_issue));
        }
        drop(engine);
        store.dispose();
    }
}
