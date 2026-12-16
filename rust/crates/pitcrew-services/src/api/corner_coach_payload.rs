//! Port of `CornerCoachPayload.cs`: Jack's corner work for the website (10 Oct 2026): the control figures, the rung
//! of the skill ladder and a table per corner, measured in the app (the server cannot measure corners) and sent with
//! the session. Since 22 November 2026 also the corners as the Jack tab draws them (turn-in, apex, exit) and the
//! car's temperature windows, so the website's map, chart and car picture match the app. One builder for Windows
//! and Linux.
//!
//! The result goes to the server with the client's `post_json_payload("/api/session/{id}/corner-coach", ..)`; a
//! figure that is not there is written as null, as the C# does.

use serde::Serialize;

use pitcrew_core::coaching::{CarLimits, CoachReplay, CoachSample, CornerNameCatalog, SkillLadder, SkillRung, TrackCornerMap};
use pitcrew_core::setup::{BrakeWindow, TyreWindow};

use super::dto::SyncLapTime;

/// What this builder uses of `LocalTelemetryStore` (ported elsewhere, in `storage`).
pub trait CornerCoachStore {
    /// `GetSessionTrackInfo`: (game, track, variation, track length).
    fn get_session_track_info(&self, session_id: i32) -> Option<(String, String, String, f32)>;
    /// `LoadCoachTrackMap`.
    fn load_coach_track_map(&self, game: &str, track: &str, variation: &str) -> Option<TrackCornerMap>;
    /// `ReadCoachSamples`.
    fn read_coach_samples(&self, session_id: i32) -> Vec<CoachSample>;
    /// `GetLapTimesForSession`.
    fn get_lap_times_for_session(&self, session_id: i32) -> Vec<SyncLapTime>;
    /// `GetSessionCar`: (car, car class).
    fn get_session_car(&self, session_id: i32) -> Option<(String, String)>;
}

#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct CornerCoachCorner {
    /// The circuit's number, as Jack says it.
    pub turn: i32,
    pub name: Option<String>,
    pub passes: i32,
    pub brake_spread_m: Option<f32>,
    pub best_min_kph: f32,
    pub median_min_kph: f32,
    pub time_left_s: f32,
}

#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct CornerCoachTurn {
    pub turn: i32,
    pub name: String,
    pub start_m: f32,
    pub apex_m: f32,
    pub end_m: f32,
}

#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct CornerCoachHeat {
    pub tyre_cold: f32,
    pub tyre_hot: f32,
    pub tyre_over: f32,
    pub brake_cold: f32,
    pub brake_hot: f32,
    pub brake_danger: f32,
}

/// The figures of one session, with the names and in the order the C# writes them.
#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct CornerCoachFigures {
    pub version: i32,
    pub brake_point_spread_m: Option<f32>,
    pub lap_spread_s: Option<f32>,
    pub min_speed_delta_kph: Option<f32>,
    pub corners_counted: i32,
    pub rung: &'static str,
    pub corners: Vec<CornerCoachCorner>,
    pub turns: Vec<CornerCoachTurn>,
    pub heat: CornerCoachHeat,
}

/// `MathF.Round(value, digits)`: in single precision, halves to the even side.
fn round(value: f32, digits: i32) -> f32 {
    if value.abs() < 1e8 {
        let power = 10f32.powi(digits);
        (value * power).round_ties_even() / power
    } else {
        value
    }
}

pub struct CornerCoachPayload;

impl CornerCoachPayload {
    /// The figures of one recorded session, or `None` when it has no corner map or no samples (nothing to say).
    pub fn build(store: &dyn CornerCoachStore, local_id: i32) -> Option<CornerCoachFigures> {
        let (game, track, variation, length) = store.get_session_track_info(local_id).filter(|info| info.3 > 0.0)?;
        let mut map = store.load_coach_track_map(&game, &track, &variation)?;
        let samples = store.read_coach_samples(local_id);
        if samples.is_empty() {
            return None;
        }

        // The real corner names (La Source, Eau Rouge...), as the coach uses them while driving
        map.clear_names();
        let (catalog, exact) = CornerNameCatalog::names_for(&game, &track, &variation);
        map.apply_names(&catalog, exact);

        let laps: Vec<f32> =
            store.get_lap_times_for_session(local_id).iter().filter(|l| l.valid && l.lap_time > 0.0).map(|l| l.lap_time).collect();
        let runs = CoachReplay::measure_all(&CoachReplay::replay(&samples, length), &map, &format!("upload:{local_id}"));
        if runs.is_empty() {
            return None;
        }
        let score = SkillLadder::score(&runs, &map, &laps);
        let rung = SkillLadder::weakest_rung(&score);
        let n = |v: f32| if v.is_nan() { None } else { Some(round(v, 2)) };

        Some(CornerCoachFigures {
            version: 1,
            brake_point_spread_m: n(score.brake_point_spread),
            lap_spread_s: n(score.lap_spread),
            min_speed_delta_kph: n(score.min_speed_delta),
            corners_counted: score.corners,
            rung: match rung {
                SkillRung::Consistency => "consistency",
                SkillRung::Rotation => "rotation",
                SkillRung::Line => "line",
                SkillRung::TrailBraking => "trail",
                _ => "brake_point",
            },
            corners: SkillLadder::corner_table(&runs, &map)
                .into_iter()
                .map(|c| CornerCoachCorner {
                    turn: map.turn_by_number(c.turn).map_or(c.turn, |t| t.label()),
                    name: c.name,
                    passes: c.passes,
                    brake_spread_m: c.brake_spread.map(|b| round(b, 1)),
                    best_min_kph: round(c.best_min_kph, 1),
                    median_min_kph: round(c.median_min_kph, 1),
                    time_left_s: round(c.time_left, 3),
                })
                .collect(),
            turns: map
                .drawn_corners()
                .into_iter()
                .map(|c| CornerCoachTurn {
                    turn: c.label,
                    name: c.name,
                    start_m: round(c.start, 1),
                    apex_m: round(c.apex, 1),
                    end_m: round(c.end, 1),
                })
                .collect(),
            heat: Self::heat_windows(store, &game, local_id),
        })
    }

    /// The car's temperature windows, so the website colours tyres and brakes as the app does: this car's measured
    /// window where there is one, else the general slick, and the brake material by class. A window RaceRoom gives
    /// live is not kept with the session, so there the measured or general one is sent.
    fn heat_windows(store: &dyn CornerCoachStore, game: &str, local_id: i32) -> CornerCoachHeat {
        let car = store.get_session_car(local_id);
        let (name, class) = car.as_ref().map_or(("", ""), |(name, class)| (name.as_str(), class.as_str()));
        let limit = CarLimits::find(game, name, class);
        let tyres = TyreWindow::from_limit(limit.as_deref()).unwrap_or(TyreWindow::DEFAULT);
        let brakes = BrakeWindow::for_class(game, class);
        CornerCoachHeat {
            tyre_cold: round(tyres.cold, 1),
            tyre_hot: round(tyres.axle_hot, 1),
            tyre_over: round(tyres.overheating, 1),
            brake_cold: brakes.cold,
            brake_hot: brakes.hot,
            brake_danger: brakes.danger,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::api::wire;

    struct Empty;

    impl CornerCoachStore for Empty {
        fn get_session_track_info(&self, session_id: i32) -> Option<(String, String, String, f32)> {
            match session_id {
                1 => None,
                2 => Some(("AMS2".into(), "Spa".into(), "GP".into(), 0.0)),
                _ => Some(("AMS2".into(), "Spa".into(), "GP".into(), 7004.0)),
            }
        }
        fn load_coach_track_map(&self, _: &str, _: &str, _: &str) -> Option<TrackCornerMap> {
            None
        }
        fn read_coach_samples(&self, _: i32) -> Vec<CoachSample> {
            Vec::new()
        }
        fn get_lap_times_for_session(&self, _: i32) -> Vec<SyncLapTime> {
            Vec::new()
        }
        fn get_session_car(&self, _: i32) -> Option<(String, String)> {
            None
        }
    }

    #[test]
    fn nothing_to_say_without_a_track_or_a_map() {
        assert_eq!(CornerCoachPayload::build(&Empty, 1), None);
        assert_eq!(CornerCoachPayload::build(&Empty, 2), None);
        assert_eq!(CornerCoachPayload::build(&Empty, 3), None);
    }

    #[test]
    fn figures_are_written_as_the_website_reads_them() {
        assert_eq!(round(0.25, 1), 0.2);
        assert_eq!(round(0.35, 1), 0.4);
        assert_eq!(round(12.3456, 1), 12.3);
        let figures = CornerCoachFigures {
            version: 1,
            brake_point_spread_m: Some(4.25),
            lap_spread_s: None,
            min_speed_delta_kph: Some(1.5),
            corners_counted: 2,
            rung: "rotation",
            corners: vec![CornerCoachCorner {
                turn: 1,
                name: None,
                passes: 5,
                brake_spread_m: None,
                best_min_kph: 71.5,
                median_min_kph: 69.0,
                time_left_s: 0.125,
            }],
            turns: vec![CornerCoachTurn { turn: 1, name: "La Source".into(), start_m: 310.0, apex_m: 395.5, end_m: 450.0 }],
            heat: CornerCoachHeat { tyre_cold: 70.0, tyre_hot: 102.0, tyre_over: 125.0, brake_cold: 300.0, brake_hot: 850.0, brake_danger: 950.0 },
        };
        assert_eq!(
            wire::to_json(&figures).unwrap(),
            concat!(
                r#"{"version":1,"brake_point_spread_m":4.25,"lap_spread_s":null,"min_speed_delta_kph":1.5,"corners_counted":2,"rung":"rotation","#,
                r#""corners":[{"turn":1,"name":null,"passes":5,"brake_spread_m":null,"best_min_kph":71.5,"median_min_kph":69,"time_left_s":0.125}],"#,
                r#""turns":[{"turn":1,"name":"La Source","start_m":310,"apex_m":395.5,"end_m":450}],"#,
                r#""heat":{"tyre_cold":70,"tyre_hot":102,"tyre_over":125,"brake_cold":300,"brake_hot":850,"brake_danger":950}}"#
            )
        );
    }
}
