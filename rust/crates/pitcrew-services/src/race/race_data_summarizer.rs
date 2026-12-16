//! Port of `RaceDataSummarizer.cs`.
//!
//! The live snapshot is kept by value (the C# keeps references to the live objects and reads them when asked): the
//! frame, the track's corners, the corner analysis, and the coaching engine behind [`LiveCoaching`]. The date of a
//! session (`{s.StartedAt:g}`) is written as the invariant culture writes it, from the time as the store keeps it
//! (the C# writes it in the PC's culture and time zone). A failing read of the store is an empty list.

use std::rc::Rc;
use std::sync::Arc;

use pitcrew_core::models::TelemetryData;

use crate::commentary::text::fixed_f32;
use crate::race::stand_ins::{CornerAnalysis, LiveCoaching, Localizer, TrackCorner};
use crate::storage::telemetry_models::{SessionInfo, SyncLapTime};
use crate::storage::{DateTime, LocalTelemetryStore};

/// Extracts summary statistics from the local SQLite database for use as AI context in chat and analysis. Enhanced
/// with live telemetry snapshot for real-time coaching context.
pub struct RaceDataSummarizer {
    store: Arc<LocalTelemetryStore>,
    l: Rc<dyn Localizer>,
    // Live session snapshot (updated every ~5 seconds)
    live_telemetry: Option<TelemetryData>,
    live_corners: Option<Vec<TrackCorner>>,
    live_corner_analysis: Option<CornerAnalysis>,
    live_coaching: Option<Rc<dyn LiveCoaching>>,
}

/// `AppendLine`.
fn line(sb: &mut String, text: &str) {
    sb.push_str(text);
    sb.push_str(if cfg!(windows) { "\r\n" } else { "\n" });
}

fn f(value: f32, decimals: usize) -> String {
    fixed_f32(value, decimals, 1)
}

fn format_time(seconds: f32) -> String {
    if seconds <= 0.0 {
        return "--:--.---".to_string();
    }
    let mins = (seconds / 60.0) as i32;
    let secs = seconds % 60.0;
    if mins > 0 {
        format!("{mins}:{}", fixed_f32(secs, 3, 2))
    } else {
        fixed_f32(secs, 3, 1)
    }
}

/// `$"{date:g}"` in the invariant culture: "10/22/2026 18:00".
fn general_date(at: &DateTime) -> String {
    let text = at.to_seconds_text();
    match (text.get(0..4), text.get(5..7), text.get(8..10), text.get(11..16)) {
        (Some(year), Some(month), Some(day), Some(time)) => format!("{month}/{day}/{year} {time}"),
        _ => text,
    }
}

/// `Enumerable.Average` of floats: summed as doubles, given back as a float.
fn average(values: impl Iterator<Item = f32>) -> f32 {
    let (mut sum, mut count) = (0.0f64, 0u32);
    for v in values {
        sum += f64::from(v);
        count += 1;
    }
    (sum / f64::from(count)) as f32
}

fn min(values: &[&SyncLapTime]) -> f32 {
    values.iter().map(|l| l.lap_time).fold(f32::INFINITY, f32::min)
}

fn max(values: &[&SyncLapTime]) -> f32 {
    values.iter().map(|l| l.lap_time).fold(f32::NEG_INFINITY, f32::max)
}

impl RaceDataSummarizer {
    pub fn new(store: Arc<LocalTelemetryStore>, localizer: Rc<dyn Localizer>) -> Self {
        RaceDataSummarizer {
            store,
            l: localizer,
            live_telemetry: None,
            live_corners: None,
            live_corner_analysis: None,
            live_coaching: None,
        }
    }

    fn get(&self, key: &str) -> String {
        self.l.get(key, &[])
    }

    fn get_with(&self, key: &str, args: &[String]) -> String {
        self.l.get(key, args)
    }

    fn sessions(&self) -> Vec<SessionInfo> {
        self.store.get_all_sessions().unwrap_or_default()
    }

    fn laps(&self, session: i32) -> Vec<SyncLapTime> {
        self.store.get_lap_times_for_session(session).unwrap_or_default()
    }

    /// Update the live session snapshot for AI chat context. Called every ~5 seconds.
    pub fn set_live_session(
        &mut self,
        telemetry: &TelemetryData,
        corners: Option<Vec<TrackCorner>>,
        analysis: Option<CornerAnalysis>,
        coaching: Option<Rc<dyn LiveCoaching>>,
    ) {
        self.live_telemetry = Some(telemetry.clone());
        self.live_corners = corners;
        self.live_corner_analysis = analysis;
        self.live_coaching = coaching;
    }

    /// Generate a concise text summary of the driver's recent performance.
    pub fn get_driver_summary(&self) -> String {
        if !self.store.is_initialized() {
            return self.get("race.no_data");
        }

        let mut sb = String::new();
        let sessions = self.sessions();

        line(&mut sb, &self.get("race.driver_profile_header"));
        line(&mut sb, &self.get_with("race.total_sessions", &[sessions.len().to_string()]));

        // Group by track for overview
        let mut by_track: Vec<(String, Vec<&SessionInfo>)> = Vec::new();
        for s in &sessions {
            match by_track.iter_mut().find(|(track, _)| *track == s.track) {
                Some(group) => group.1.push(s),
                None => by_track.push((s.track.clone(), vec![s])),
            }
        }
        line(&mut sb, &self.get_with("race.tracks_driven", &[by_track.len().to_string()]));

        if !sessions.is_empty() {
            // Show last 5 sessions with lap data
            line(&mut sb, &self.get("race.recent_sessions_header"));
            for s in sessions.iter().take(5) {
                line(&mut sb, &format!("- {} / {} / {}", s.track, s.car, s.session_type));
                line(&mut sb, &self.get_with("race.session_date", &[general_date(&s.started_at)]));

                let laps = self.laps(s.id);
                let valid: Vec<&SyncLapTime> =
                    laps.iter().filter(|l| l.valid && l.lap_time > 0.0).collect();
                if !valid.is_empty() {
                    let best = min(&valid);
                    let avg = average(valid.iter().map(|l| l.lap_time));
                    line(
                        &mut sb,
                        &self.get_with(
                            "race.laps_best_avg",
                            &[laps.len().to_string(), format_time(best), format_time(avg)],
                        ),
                    );
                }
            }

            // Per-track best times
            line(&mut sb, &self.get("race.best_times_header"));
            for (track, group) in &by_track {
                let all: Vec<SyncLapTime> = group
                    .iter()
                    .flat_map(|s| self.laps(s.id))
                    .filter(|l| l.valid && l.lap_time > 0.0)
                    .collect();
                if !all.is_empty() {
                    let best = all.iter().map(|l| l.lap_time).fold(f32::INFINITY, f32::min);
                    line(
                        &mut sb,
                        &self.get_with(
                            "race.track_best_time",
                            &[track.clone(), format_time(best), all.len().to_string()],
                        ),
                    );
                }
            }
        }

        sb
    }

    /// Generate a summary filtered to a specific track.
    pub fn get_driver_summary_for_track(&self, track_name: &str) -> String {
        if !self.store.is_initialized() {
            return self.get("race.no_data");
        }

        let sessions: Vec<SessionInfo> = self
            .sessions()
            .into_iter()
            .filter(|s| s.track == track_name)
            .collect();

        if sessions.is_empty() {
            return self.get_with("race.no_sessions_for_track", &[track_name.to_string()]);
        }

        let mut sb = String::new();
        line(&mut sb, &self.get_with("race.track_analysis_header", &[track_name.to_string()]));
        line(&mut sb, &self.get_with("race.session_count", &[sessions.len().to_string()]));

        for s in &sessions {
            line(&mut sb, &format!("\n- {} / {}", s.car, s.session_type));
            line(&mut sb, &self.get_with("race.session_date", &[general_date(&s.started_at)]));

            let laps = self.laps(s.id);
            let valid: Vec<&SyncLapTime> =
                laps.iter().filter(|l| l.valid && l.lap_time > 0.0).collect();
            if !valid.is_empty() {
                let best = min(&valid);
                let avg = average(valid.iter().map(|l| l.lap_time));
                let worst = max(&valid);
                let consistency = if valid.len() > 1 {
                    average(valid.iter().map(|l| (l.lap_time - avg).abs()))
                } else {
                    0.0
                };
                line(
                    &mut sb,
                    &self.get_with(
                        "race.laps_total_valid",
                        &[laps.len().to_string(), valid.len().to_string()],
                    ),
                );
                line(
                    &mut sb,
                    &self.get_with(
                        "race.best_avg_worst",
                        &[format_time(best), format_time(avg), format_time(worst)],
                    ),
                );
                line(&mut sb, &self.get_with("race.consistency_mad", &[f(consistency, 3)]));
            }
        }

        sb
    }

    /// Get context for a specific persona based on what data is relevant to them.
    pub fn get_persona_context(&self, persona: &str) -> String {
        if !self.store.is_initialized() {
            return String::new();
        }

        match persona {
            "Jack" => self.driving_context(),
            "Carlo" => self.engineer_context(),
            "Fred" => self.commentator_context(),
            _ => self.get_driver_summary(),
        }
    }

    fn driving_context(&self) -> String {
        let mut sb = String::new();
        line(&mut sb, &self.get("race.driving_style_header"));

        // Live session data (real-time)
        if let Some(t) = &self.live_telemetry {
            line(
                &mut sb,
                &self.get_with("race.current_session", &[t.track_name.clone(), t.car_name.clone()]),
            );
            line(&mut sb, &self.get_with("race.session_type", &[format!("{:?}", t.session_state)]));
            line(
                &mut sb,
                &self.get_with("race.lap_speed", &[t.current_lap.to_string(), f(t.speed_kph(), 0)]),
            );
            line(
                &mut sb,
                &self.get_with(
                    "race.best_lap_last_lap",
                    &[format_time(t.best_lap_time), format_time(t.last_lap_time)],
                ),
            );

            if t.session_time_remaining > 0.0 {
                line(
                    &mut sb,
                    &self.get_with("race.session_time_remaining", &[f(t.session_time_remaining / 60.0, 0)]),
                );
            }
            if t.laps_in_event > 0 {
                line(
                    &mut sb,
                    &self.get_with(
                        "race.session_laps",
                        &[t.current_lap.to_string(), t.laps_in_event.to_string()],
                    ),
                );
            }
        }

        // Corner analysis data
        if let Some(corners) = self.live_corners.as_ref().filter(|c| !c.is_empty()) {
            line(
                &mut sb,
                &self.get_with("race.corners_analysis_header", &[corners.len().to_string()]),
            );

            match self.live_corner_analysis.as_ref().filter(|a| a.analysis_ready) {
                Some(analysis) => {
                    // Focus corners first
                    for number in &analysis.focus_corners {
                        let finding = analysis
                            .current_analysis
                            .iter()
                            .find(|a| a.corner_number == *number);
                        let corner = corners.iter().find(|c| c.corner_number == *number);
                        if let (Some(a), Some(corner)) = (finding, corner) {
                            line(
                                &mut sb,
                                &self.get_with(
                                    "race.focus_corner",
                                    &[
                                        number.to_string(),
                                        corner.corner_type.clone(),
                                        corner.direction.clone(),
                                    ],
                                ),
                            );
                            line(&mut sb, &self.get_with("race.corner_issue", &[a.primary_issue.clone()]));
                            line(&mut sb, &self.get_with("race.corner_advice", &[a.suggestion.clone()]));
                            line(
                                &mut sb,
                                &self.get_with(
                                    "race.corner_times",
                                    &[f(a.best_time, 3), f(a.average_time, 3), f(a.time_lost_vs_best, 3)],
                                ),
                            );
                            line(
                                &mut sb,
                                &self.get_with(
                                    "race.corner_braking",
                                    &[
                                        f(a.average_brake_point, 0),
                                        f(a.optimal_brake_point, 0),
                                        f(a.brake_point_delta, 0),
                                    ],
                                ),
                            );
                        }
                    }

                    // Other corners summary
                    let mut others: Vec<_> = analysis
                        .current_analysis
                        .iter()
                        .filter(|a| !analysis.focus_corners.contains(&a.corner_number))
                        .collect();
                    others.sort_by_key(|a| a.corner_number);
                    if !others.is_empty() {
                        line(&mut sb, &self.get("race.other_corners"));
                        for a in others {
                            line(
                                &mut sb,
                                &self.get_with(
                                    "race.corner_summary",
                                    &[
                                        a.corner_number.to_string(),
                                        a.primary_issue.clone(),
                                        f(a.time_lost_vs_best, 3),
                                    ],
                                ),
                            );
                        }
                    }
                }
                None => line(&mut sb, &self.get("race.corner_analysis_loading")),
            }
        }

        // Historical data (last 3 sessions) with research-tuned consistency analysis
        let sessions = self.sessions();
        if !sessions.is_empty() {
            line(&mut sb, &self.get("race.recent_sessions_driving_header"));
            for s in sessions.iter().take(3) {
                let laps = self.laps(s.id);
                if laps.len() < 2 {
                    continue;
                }

                let valid: Vec<&SyncLapTime> =
                    laps.iter().filter(|l| l.valid && l.lap_time > 0.0).collect();
                if valid.is_empty() {
                    continue;
                }

                let best = min(&valid);
                let worst = max(&valid);
                let avg = average(valid.iter().map(|l| l.lap_time));
                let mad = average(valid.iter().map(|l| (l.lap_time - avg).abs()));
                // Research-tuned consistency rating
                let rating = self.get(if mad < 0.10 {
                    "race.consistency_elite"
                } else if mad < 0.30 {
                    "race.consistency_good"
                } else if mad < 0.50 {
                    "race.consistency_average"
                } else if mad < 1.0 {
                    "race.consistency_weak"
                } else {
                    "race.consistency_very_weak"
                });

                line(&mut sb, &format!("\n{} ({}):", s.track, s.session_type));
                line(
                    &mut sb,
                    &self.get_with(
                        "race.laps_best_worst",
                        &[valid.len().to_string(), format_time(best), format_time(worst)],
                    ),
                );
                line(
                    &mut sb,
                    &self.get_with("race.avg_mad_consistency", &[format_time(avg), f(mad, 3), rating]),
                );
            }
        }

        sb
    }

    fn engineer_context(&self) -> String {
        let mut sb = String::new();
        line(&mut sb, &self.get("race.technical_data_header"));

        let Some(t) = &self.live_telemetry else {
            line(&mut sb, &self.get("race.no_active_session"));
            line(&mut sb, &self.get_driver_summary());
            return sb;
        };
        let coaching = self.live_coaching.as_deref();

        // Session context
        line(
            &mut sb,
            &self.get_with("race.current_session", &[t.track_name.clone(), t.car_name.clone()]),
        );
        line(
            &mut sb,
            &self.get_with("race.engineer_session_type", &[format!("{:?}", t.session_state)]),
        );
        line(&mut sb, &self.get_with("race.engineer_lap", &[t.current_lap.to_string()]));

        if t.session_time_remaining > 0.0 {
            line(
                &mut sb,
                &self.get_with("race.remaining_session_time", &[f(t.session_time_remaining / 60.0, 1)]),
            );
        }
        if t.laps_in_event > 0 {
            line(
                &mut sb,
                &self.get_with(
                    "race.laps_in_event",
                    &[t.current_lap.to_string(), t.laps_in_event.to_string()],
                ),
            );
        }

        // Carlo's own strategy (race plan, consumption, stops): the same numbers he gives over the radio, so the
        // chat does not say something else.
        if let Some(strategy) = coaching
            .and_then(|c| c.carlo_strategy_context())
            .filter(|s| !s.is_empty())
        {
            line(&mut sb, "Race strategy (your own calculation, use these numbers):");
            line(&mut sb, &strategy);
        }

        // Tyre temperatures (research-tuned windows: cold <70, optimal 80-105, hot >110, critical >125)
        line(&mut sb, &self.get("race.tyre_temps_header"));
        let tyre_pos = [
            self.get("race.tyre_pos_fl"),
            self.get("race.tyre_pos_fr"),
            self.get("race.tyre_pos_rl"),
            self.get("race.tyre_pos_rr"),
        ];
        for i in 0..4 {
            let temp = t.tyre_temp[i];
            let status = self.get(if temp < 70.0 {
                "race.tyre_cold"
            } else if temp < 80.0 {
                "race.tyre_warming"
            } else if temp <= 105.0 {
                "race.tyre_optimal"
            } else if temp <= 110.0 {
                "race.tyre_warm"
            } else if temp <= 125.0 {
                "race.tyre_overheated"
            } else {
                "race.tyre_critical_overheated"
            });
            line(
                &mut sb,
                &self.get_with("race.tyre_temp_value", &[tyre_pos[i].clone(), f(temp, 0), status]),
            );
        }
        // Left-right temperature analysis per axle
        let front_delta = (t.tyre_temp[0] - t.tyre_temp[1]).abs();
        let rear_delta = (t.tyre_temp[2] - t.tyre_temp[3]).abs();
        if front_delta > 8.0 || rear_delta > 8.0 {
            line(
                &mut sb,
                &self.get_with("race.temp_asymmetry", &[f(front_delta, 0), f(rear_delta, 0)]),
            );
            if front_delta > 15.0 || rear_delta > 15.0 {
                line(&mut sb, &self.get("race.camber_pressure_issue"));
            }
        }

        // Tyre wear (research: cliff at 55-65% soft, 65-75% medium)
        line(&mut sb, &self.get("race.tyre_wear_header"));
        for i in 0..4 {
            let wear_pct = (1.0 - t.tyre_wear[i]) * 100.0;
            let condition = self.get(if wear_pct < 20.0 {
                "race.wear_new"
            } else if wear_pct < 40.0 {
                "race.wear_good"
            } else if wear_pct < 55.0 {
                "race.wear_monitor"
            } else if wear_pct < 65.0 {
                "race.wear_cliff_zone"
            } else if wear_pct < 80.0 {
                "race.wear_past_cliff"
            } else {
                "race.wear_dangerous"
            });
            line(
                &mut sb,
                &self.get_with(
                    "race.tyre_wear_value",
                    &[tyre_pos[i].clone(), f(wear_pct, 0), condition],
                ),
            );
        }
        // Uneven wear check
        let front_wear_delta = ((1.0 - t.tyre_wear[0]) - (1.0 - t.tyre_wear[1])).abs() * 100.0;
        let rear_wear_delta = ((1.0 - t.tyre_wear[2]) - (1.0 - t.tyre_wear[3])).abs() * 100.0;
        if front_wear_delta > 10.0 || rear_wear_delta > 10.0 {
            line(
                &mut sb,
                &self.get_with("race.uneven_wear", &[f(front_wear_delta, 0), f(rear_wear_delta, 0)]),
            );
        }

        // Tyre wear per lap (from coaching engine)
        if let Some(wear) = coaching.and_then(|c| c.tyre_wear_per_lap()) {
            if wear.iter().any(|w| *w > 0.0) {
                line(&mut sb, &self.get("race.wear_per_lap"));
                for (i, w) in wear.iter().enumerate().take(4) {
                    if *w > 0.0 {
                        line(
                            &mut sb,
                            &self.get_with(
                                "race.wear_per_lap_value",
                                &[tyre_pos[i].clone(), f(w * 100.0, 2)],
                            ),
                        );
                    }
                }
            }
        }

        // Brake temperatures (research: optimal 350-500, fade 600, critical 700, failure 800)
        line(&mut sb, &self.get("race.brake_temps_header"));
        for i in 0..4 {
            let temp = t.brake_temp[i];
            let status = self.get(if temp < 200.0 {
                "race.brake_cold"
            } else if temp < 350.0 {
                "race.brake_warming"
            } else if temp <= 500.0 {
                "race.brake_optimal"
            } else if temp <= 600.0 {
                "race.brake_warm"
            } else if temp <= 700.0 {
                "race.brake_high"
            } else if temp <= 800.0 {
                "race.brake_critical"
            } else {
                "race.brake_danger"
            });
            line(
                &mut sb,
                &self.get_with("race.brake_temp_value", &[tyre_pos[i].clone(), f(temp, 0), status]),
            );
        }
        // Front-rear bias analysis
        let front_brake_avg = (t.brake_temp[0] + t.brake_temp[1]) / 2.0;
        let rear_brake_avg = (t.brake_temp[2] + t.brake_temp[3]) / 2.0;
        if (front_brake_avg - rear_brake_avg).abs() > 50.0 {
            let bias_note = self.get(if rear_brake_avg > front_brake_avg {
                "race.brake_bias_rear"
            } else {
                "race.brake_bias_front"
            });
            line(
                &mut sb,
                &self.get_with(
                    "race.brake_bias_analysis",
                    &[f(front_brake_avg, 0), f(rear_brake_avg, 0), bias_note],
                ),
            );
        }

        // Fuel
        line(&mut sb, &self.get("race.fuel_header"));
        line(
            &mut sb,
            &self.get_with(
                "race.fuel_current_level",
                &[f(t.fuel_liters(), 1), f(t.fuel_level * 100.0, 0)],
            ),
        );
        line(&mut sb, &self.get_with("race.fuel_tank_capacity", &[f(t.fuel_capacity, 0)]));

        let fuel_per_lap = coaching.map(|c| c.fuel_per_lap()).unwrap_or(0.0);
        if fuel_per_lap > 0.0 {
            let fuel_per_lap_liters = fuel_per_lap * t.fuel_capacity;
            let remaining_laps = t.fuel_level / fuel_per_lap;
            line(
                &mut sb,
                &self.get_with(
                    "race.fuel_per_lap",
                    &[f(fuel_per_lap_liters, 2), f(fuel_per_lap * 100.0, 2)],
                ),
            );
            line(&mut sb, &self.get_with("race.fuel_remaining_laps", &[f(remaining_laps, 1)]));

            // Compare with session remaining
            if t.laps_in_event > 0 && t.current_lap > 0 {
                // (uint minus int: a long in the C#, then a float)
                let session_remaining_laps =
                    (i64::from(t.laps_in_event) - i64::from(t.current_lap)) as f32;
                let can_finish = remaining_laps >= session_remaining_laps;
                line(
                    &mut sb,
                    &self.get_with("race.session_remaining_laps", &[f(session_remaining_laps, 0)]),
                );
                line(
                    &mut sb,
                    &self.get(if can_finish {
                        "race.can_finish_yes"
                    } else {
                        "race.can_finish_no"
                    }),
                );
            }
        }

        // Ride heights & suspension
        line(&mut sb, &self.get("race.ride_height_header"));
        for i in 0..4 {
            line(
                &mut sb,
                &self.get_with(
                    "race.ride_height_value",
                    &[tyre_pos[i].clone(), f(t.ride_height[i] * 1000.0, 1)],
                ),
            );
        }

        // Setup data
        line(&mut sb, &self.get("race.setup_header"));
        line(&mut sb, &self.get_with("race.brake_distribution", &[f(t.brake_bias * 100.0, 0)]));
        line(&mut sb, &self.get_with("race.wings", &[f(t.wings[0], 0), f(t.wings[1], 0)]));
        line(
            &mut sb,
            &self.get_with(
                "race.abs_tc",
                &[t.anti_lock_setting.to_string(), t.traction_control_setting.to_string()],
            ),
        );

        // Weather with grip impact analysis
        line(&mut sb, &self.get("race.conditions_header"));
        line(&mut sb, &self.get_with("race.ambient_temp", &[f(t.ambient_temp, 0)]));
        line(&mut sb, &self.get_with("race.track_temp", &[f(t.track_temp, 0)]));
        if t.rain_density > 0.01 {
            let rain_level = self.get(if t.rain_density < 0.15 {
                "race.rain_light"
            } else if t.rain_density < 0.40 {
                "race.rain_wet"
            } else if t.rain_density < 0.70 {
                "race.rain_heavy"
            } else {
                "race.rain_extreme"
            });
            line(
                &mut sb,
                &self.get_with("race.rain_value", &[f(t.rain_density * 100.0, 0), rain_level]),
            );
        }
        if t.wind_speed > 0.0 {
            let mut text = self.get_with("race.wind_value", &[f(t.wind_speed, 0)]);
            if t.wind_speed > 5.0 {
                text.push_str(&self.get("race.wind_noticeable"));
            }
            line(&mut sb, &text);
        }

        sb
    }

    fn commentator_context(&self) -> String {
        let mut sb = String::new();
        line(&mut sb, &self.get("race.race_overview_header"));

        // Live session context
        if let Some(t) = &self.live_telemetry {
            line(
                &mut sb,
                &self.get_with("race.live_session", &[t.track_name.clone(), t.car_name.clone()]),
            );
            line(
                &mut sb,
                &self.get_with(
                    "race.position",
                    &[t.position.to_string(), t.num_participants.to_string()],
                ),
            );
            line(
                &mut sb,
                &self.get_with(
                    "race.commentator_lap_speed",
                    &[t.current_lap.to_string(), f(t.speed_kph(), 0)],
                ),
            );
            line(
                &mut sb,
                &self.get_with("race.commentator_best_lap", &[format_time(t.best_lap_time)]),
            );

            let mut active: Vec<_> = t.participants.iter().filter(|p| p.is_active).collect();
            active.sort_by_key(|p| p.race_position);
            if active.len() > 1 {
                line(&mut sb, &self.get_with("race.driver_count", &[active.len().to_string()]));
                let top3: Vec<String> = active
                    .iter()
                    .take(3)
                    .map(|p| format!("P{} {}", p.race_position, p.name))
                    .collect();
                line(&mut sb, &self.get_with("race.top_3", &[top3.join(", ")]));
            }
        }

        let sessions = self.sessions();
        line(
            &mut sb,
            &self.get_with("race.commentator_total_sessions", &[sessions.len().to_string()]),
        );

        let mut tracks: Vec<String> = Vec::new();
        let mut cars: Vec<String> = Vec::new();
        for s in &sessions {
            if !tracks.contains(&s.track) {
                tracks.push(s.track.clone());
            }
            if !cars.contains(&s.car) {
                cars.push(s.car.clone());
            }
        }
        line(&mut sb, &self.get_with("race.tracks_list", &[tracks.join(", ")]));
        line(&mut sb, &self.get_with("race.cars_list", &[cars.join(", ")]));

        sb
    }
}
