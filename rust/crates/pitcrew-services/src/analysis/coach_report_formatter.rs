//! Port of `CoachReportFormatter.cs`: a session's analysis written out per coach (Jack the driving coach, Carlo the
//! race engineer, Fred the commentator), as the data summary for the AI prompt, with the coach's system prompt.

use super::post_session_analyzer::SessionAnalysis;
use super::stand_ins::{KnowledgeSource, Texts};
use super::text::{args, custom_f32, first_by, fixed, max, Lines};
use pitcrew_core::championship::dotnet::{eq_ignore_case, to_lower_invariant};
use pitcrew_core::coaching::FindingKind;

/// Formats the post-session analysis into persona-specific coaching reports. Works fully offline; optionally injects
/// KnowledgeBase context.
pub struct CoachReportFormatter<'a> {
    texts: &'a dyn Texts,
    knowledge_base: Option<&'a dyn KnowledgeSource>,
}

impl<'a> CoachReportFormatter<'a> {
    pub fn new(texts: &'a dyn Texts, knowledge_base: Option<&'a dyn KnowledgeSource>) -> Self {
        CoachReportFormatter { texts, knowledge_base }
    }

    /// Format analysis for a specific persona. Returns the formatted text summary and the system prompt for the AI.
    pub fn format_for_persona(&self, persona: &str, analysis: &SessionAnalysis) -> CoachReport {
        let l = self.texts;
        if !analysis.has_data {
            return CoachReport { summary: l.get("coach.report.no_data"), system_prompt: String::new(), persona: String::new() };
        }

        let summary = match persona.to_lowercase().as_str() {
            "carlo" => self.format_carlo(analysis),
            "fred" => self.format_fred(analysis),
            _ => self.format_jack(analysis),
        };

        // Build system prompt with optional knowledge injection
        let mut system_prompt = self.get_system_prompt(persona);
        let knowledge_context = self.build_knowledge_context(persona, analysis);
        if !knowledge_context.is_empty() {
            system_prompt.push_str(&l.get("coach.report.domain_knowledge_header"));
            system_prompt.push_str(&knowledge_context);
        }

        CoachReport { summary, system_prompt, persona: persona.to_string() }
    }

    // ── Jack — Driving Coach ────────────────────────────────────────────────

    fn format_jack(&self, a: &SessionAnalysis) -> String {
        let l = self.texts;
        let mut sb = Lines::new();

        // Header
        sb.line(l.format("coach.report.jack.header", args![&a.track]));
        sb.line(l.format("coach.report.jack.car_session_game", args![&a.car, &a.session_type, &a.game_name]));
        sb.blank();

        // 1. Overview
        sb.line(l.get("coach.report.jack.overview_header"));
        sb.line(l.format("coach.report.jack.total_laps", args![a.valid_laps.len()]));
        sb.line(l.format("coach.report.jack.best_lap", args![format_time(a.best_lap_time)]));
        sb.line(l.format("coach.report.jack.average", args![format_time(a.avg_lap_time), fixed(a.lap_time_mad, 3)]));
        sb.line(l.format("coach.report.jack.consistency", args![&a.consistency_rating]));
        sb.line(l.format("coach.report.jack.trend", args![&a.lap_time_trend]));
        sb.blank();

        // 2. Braking technique
        if let Some(b) = &a.braking_analysis {
            sb.line(l.get("coach.report.jack.braking_header"));
            sb.line(l.format("coach.report.jack.avg_brake_pressure", args![fixed(b.avg_brake_pressure * 100.0, 1)]));
            sb.line(l.format("coach.report.jack.max_brake_pressure", args![fixed(b.max_brake_pressure * 100.0, 1)]));
            sb.line(l.format("coach.report.jack.trail_braking_ratio", args![fixed(b.trail_braking_ratio, 1)]));

            sb.line(l.get(if b.trail_braking_ratio < 30.0 {
                "coach.report.jack.trail_braking_abrupt"
            } else if b.trail_braking_ratio > 60.0 {
                "coach.report.jack.trail_braking_excellent"
            } else {
                "coach.report.jack.trail_braking_decent"
            }));

            sb.line(l.format(
                "coach.report.jack.brake_distribution",
                args![fixed(b.heavy_braking_pct, 1), fixed(b.medium_braking_pct, 1), fixed(b.light_braking_pct, 1)],
            ));
            sb.line(l.format("coach.report.jack.brake_throttle_overlap", args![fixed(b.brake_throttle_overlap_pct, 1)]));

            if b.brake_throttle_overlap_pct > 5.0 {
                sb.line(l.get("coach.report.jack.high_overlap"));
            }
            sb.blank();
        }

        // 3. Throttle application
        if let Some(t) = &a.throttle_analysis {
            sb.line(l.get("coach.report.jack.throttle_header"));
            sb.line(l.format("coach.report.jack.throttle_full", args![fixed(t.full_throttle_pct, 1), fixed(t.partial_throttle_pct, 1)]));
            sb.line(l.format("coach.report.jack.throttle_light", args![fixed(t.light_throttle_pct, 1), fixed(t.coasting_pct, 1)]));
            sb.line(l.format("coach.report.jack.avg_throttle_accel", args![fixed(t.avg_throttle_when_accelerating * 100.0, 1)]));

            if t.coasting_pct > 15.0 {
                sb.line(l.get("coach.report.jack.too_much_coasting"));
            }
            if t.full_throttle_pct < 30.0 {
                sb.line(l.get("coach.report.jack.low_full_throttle"));
            }
            sb.blank();
        }

        // 4. Steering input
        if let Some(s) = &a.steering_analysis {
            sb.line(l.get("coach.report.jack.steering_header"));
            sb.line(l.format("coach.report.jack.max_steering_angle", args![fixed(s.max_steering_angle * 100.0, 1)]));
            sb.line(l.format("coach.report.jack.avg_steering_angle", args![fixed(s.avg_steering_angle * 100.0, 1)]));
            sb.line(l.format(
                "coach.report.jack.steering_distribution",
                args![fixed(s.turning_right_pct, 1), fixed(s.turning_left_pct, 1), fixed(s.straight_pct, 1)],
            ));

            if s.max_steering_angle > 0.8 {
                sb.line(l.get("coach.report.jack.large_corrections"));
            }
            sb.blank();
        }

        // 5. G-forces
        if let Some(g) = &a.g_force_analysis {
            sb.line(l.get("coach.report.jack.gforce_header"));
            sb.line(l.format("coach.report.jack.gforce_lateral", args![fixed(g.max_lateral_g, 2), fixed(g.avg_lateral_g, 2)]));
            sb.line(l.format("coach.report.jack.gforce_long", args![fixed(g.max_braking_g, 2), fixed(g.max_acceleration_g, 2)]));

            if g.max_lateral_g > 3.0 {
                sb.line(l.get("coach.report.jack.high_lateral_g"));
            }
            sb.blank();
        }

        // 6. Sector analysis
        if let Some(s) = a.sector_analysis.as_ref().filter(|s| s.best_sector1 > 0.0) {
            sb.line(l.get("coach.report.jack.sector_header"));
            let sectors = [
                ("1", s.best_sector1, s.avg_sector1, s.time_loss_sector1),
                ("2", s.best_sector2, s.avg_sector2, s.time_loss_sector2),
                ("3", s.best_sector3, s.avg_sector3, s.time_loss_sector3),
            ];
            for (number, best, avg, loss) in sectors {
                sb.line(l.format(
                    "coach.report.jack.sector_line",
                    args![number, format_time(best), format_time(avg), fixed(loss, 3)],
                ));
            }
            sb.line(l.format("coach.report.jack.theoretical_best", args![format_time(s.theoretical_best)]));
            sb.line(l.format("coach.report.jack.time_to_gain", args![format_time(a.best_lap_time - s.theoretical_best)]));
            sb.blank();
        }

        // 7. Corner-by-corner analysis (top 5 worst corners)
        if let Some(corners) = a.corner_analysis.as_ref().filter(|c| !c.worst_corners.is_empty()) {
            sb.line(l.get("coach.report.jack.corner_header"));
            // The session's fastest corners as one lap (CombinedLap): what these laps already show is possible
            if corners.combined_lap_time > 0.0 {
                sb.line(l.format(
                    "coach.report.jack.best_corners_together",
                    args![format_time(corners.combined_lap_time), fixed(corners.combined_gain, 3), corners.combined_laps],
                ));
                if corners.combined_most_corner > 0 {
                    sb.line(l.format(
                        "coach.report.jack.best_corners_most",
                        args![corners.combined_most_corner, fixed(corners.combined_most_gain, 3)],
                    ));
                }
            }
            for c in &corners.worst_corners {
                sb.line(l.format("coach.report.jack.corner_title", args![c.corner_number, fixed(c.time_loss, 3), c.passes]));
                sb.line(l.format(
                    "coach.report.jack.corner_speeds",
                    args![fixed(c.avg_entry_speed, 0), fixed(c.avg_apex_speed, 0), fixed(c.avg_exit_speed, 0), fixed(c.avg_min_speed, 0)],
                ));
                // A corner taken without braking (a fast kink) has no brake point, and no abrupt braking to point at
                let braked = c.avg_brake_distance > 0.0;
                if braked {
                    sb.line(l.format(
                        "coach.report.jack.corner_braking",
                        args![fixed(c.avg_brake_distance, 0), fixed(c.avg_brake_pressure * 100.0, 0), fixed(c.avg_trail_braking * 100.0, 0)],
                    ));
                }

                // Diagnosis: what Jack finds against the best pass here. Not entry against exit speed: Jack measures
                // the entry at the brake point, so every braking corner "lost speed" (Donington 286: under all five
                // corners)
                if braked && c.findings.contains(&FindingKind::ReleaseTooEarly) {
                    sb.line(l.get("coach.report.jack.corner_abrupt_braking"));
                }
                if c.findings.contains(&FindingKind::ExitSlow) || c.findings.contains(&FindingKind::ThrottleLate) {
                    sb.line(l.get("coach.report.jack.corner_speed_loss"));
                }
            }
            sb.blank();
        }

        // 8. Lap-by-lap evolution
        if !a.lap_times_detail.is_empty() {
            sb.line(l.get("coach.report.jack.lap_evolution_header"));
            for lap in &a.lap_times_detail {
                let delta = if lap.delta_to_best == 0.0 {
                    l.get("coach.report.jack.lap_best_marker")
                } else {
                    format!("+{}s", fixed(lap.delta_to_best, 3))
                };
                sb.line(l.format("coach.report.jack.lap_line", args![lap.lap, format_time(lap.time), delta]));
            }
        }

        sb.into_string()
    }

    // ── Carlo — Race Engineer ───────────────────────────────────────────────

    fn format_carlo(&self, a: &SessionAnalysis) -> String {
        let l = self.texts;
        let mut sb = Lines::new();

        sb.line(l.format("coach.report.carlo.header", args![&a.track]));
        sb.line(l.format("coach.report.carlo.car_session", args![&a.car, &a.session_type]));
        let rain = if f64::from(a.rain_density) > 0.01 {
            l.format("coach.report.carlo.conditions_rain", args![fixed(a.rain_density * 100.0, 0)])
        } else {
            String::new()
        };
        sb.line(l.format("coach.report.carlo.conditions", args![fixed(a.track_temp, 0), fixed(a.ambient_temp, 0)]) + &rain);
        sb.blank();

        // 1. Performance overview
        sb.line(l.get("coach.report.carlo.performance_header"));
        sb.line(l.format("coach.report.carlo.best_lap", args![format_time(a.best_lap_time)]));
        sb.line(l.format("coach.report.carlo.consistency_mad", args![fixed(a.lap_time_mad, 3), &a.consistency_rating]));
        sb.line(l.format("coach.report.carlo.trend", args![&a.lap_time_trend]));
        if let Some(d) = &a.driving_metrics {
            sb.line(l.format("coach.report.carlo.max_avg_speed", args![fixed(d.max_speed, 0), fixed(d.avg_speed, 0)]));
        }
        sb.blank();

        // 2. Tyre surface analysis (inner/center/outer)
        if let Some(wheels) = a.tyre_surface_analysis.as_ref().map(|t| &t.wheels).filter(|w| !w.is_empty()) {
            sb.line(l.get("coach.report.carlo.tyre_surface_header"));
            for w in wheels {
                sb.line(l.format(
                    "coach.report.carlo.tyre_wheel_temps",
                    args![&w.wheel, fixed(w.inner_temp, 0), fixed(w.center_temp, 0), fixed(w.outer_temp, 0)],
                ));
                sb.line(l.format("coach.report.carlo.tyre_pressure_diag", args![fixed(w.pressure, 1), &w.diagnosis]));
            }
            sb.blank();
        }

        // 3. Tyre degradation
        if let Some(td) = &a.tyre_degradation {
            sb.line(l.get("coach.report.carlo.degradation_header"));
            sb.line(l.format("coach.report.carlo.temp_trend", args![&td.temp_trend]));
            sb.line(l.format(
                "coach.report.carlo.total_wear",
                args![fixed(td.total_wear_fl, 1), fixed(td.total_wear_fr, 1), fixed(td.total_wear_rl, 1), fixed(td.total_wear_rr, 1)],
            ));

            let max_wear = max(max(td.total_wear_fl, td.total_wear_fr), max(td.total_wear_rl, td.total_wear_rr));
            if max_wear > 0.0 {
                let front_total = (td.total_wear_fl + td.total_wear_fr) / 2.0;
                let rear_total = (td.total_wear_rl + td.total_wear_rr) / 2.0;
                if front_total > rear_total * 1.5 {
                    sb.line(l.get("coach.report.carlo.front_wear_faster"));
                } else if rear_total > front_total * 1.5 {
                    sb.line(l.get("coach.report.carlo.rear_wear_faster"));
                }
            }

            // Per-lap temperature evolution
            if td.per_lap_data.len() > 3 {
                sb.line(l.get("coach.report.carlo.temp_per_lap_header"));
                for lap in &td.per_lap_data {
                    let avg = (lap.avg_temp_fl + lap.avg_temp_fr + lap.avg_temp_rl + lap.avg_temp_rr) / 4.0;
                    let status = l.get(if avg < 70.0 {
                        "coach.report.carlo.temp_status_cold"
                    } else if avg < 80.0 {
                        "coach.report.carlo.temp_status_warming"
                    } else if avg <= 105.0 {
                        "coach.report.carlo.temp_status_optimal"
                    } else if avg <= 125.0 {
                        "coach.report.carlo.temp_status_hot"
                    } else {
                        "coach.report.carlo.temp_status_critical"
                    });
                    sb.line(l.format("coach.report.carlo.temp_lap_line", args![lap.lap, fixed(avg, 0), status]));
                }
            }
            sb.blank();
        }

        // 4. Ride height & suspension
        if let Some(rh) = &a.ride_height_analysis {
            sb.line(l.get("coach.report.carlo.ride_height_header"));
            sb.line(l.format(
                "coach.report.carlo.ride_avg",
                args![fixed(rh.avg_fl_mm, 1), fixed(rh.avg_fr_mm, 1), fixed(rh.avg_rl_mm, 1), fixed(rh.avg_rr_mm, 1)],
            ));
            sb.line(l.format(
                "coach.report.carlo.ride_min",
                args![fixed(rh.min_fl_mm, 1), fixed(rh.min_fr_mm, 1), fixed(rh.min_rl_mm, 1), fixed(rh.min_rr_mm, 1)],
            ));
            sb.line(l.format("coach.report.carlo.ride_rake_bottoming", args![fixed(rh.rake_mm, 1), fixed(rh.bottoming_pct, 1)]));

            if rh.bottoming_pct > 5.0 {
                sb.line(l.get("coach.report.carlo.significant_bottoming"));
            }
            if rh.rake_mm < 0.0 {
                sb.line(l.get("coach.report.carlo.negative_rake"));
            }
            sb.blank();
        }

        // 5. G-forces (setup context)
        if let Some(g) = &a.g_force_analysis {
            sb.line(l.get("coach.report.carlo.gforce_header"));
            sb.line(l.format("coach.report.carlo.gforce_lateral", args![fixed(g.max_lateral_g, 2)]));
            sb.line(l.format("coach.report.carlo.gforce_long", args![fixed(g.max_braking_g, 2), fixed(g.max_acceleration_g, 2)]));

            let brake_force_ratio = if g.max_braking_g > 0.0 { g.max_braking_g / g.max_lateral_g } else { 0.0 };
            if brake_force_ratio > 1.5 {
                sb.line(l.get("coach.report.carlo.brake_force_ratio"));
            }
            sb.blank();
        }

        // 6. Braking data (engineering perspective)
        if let Some(b) = &a.braking_analysis {
            sb.line(l.get("coach.report.carlo.brake_data_header"));
            sb.line(l.format("coach.report.carlo.brake_overlap", args![fixed(b.brake_throttle_overlap_pct, 1)]));
            sb.line(l.format("coach.report.carlo.trail_braking", args![fixed(b.trail_braking_ratio, 1)]));
            sb.line(l.format("coach.report.carlo.setup_brake_bias", args![fixed(a.setup_brake_bias * 100.0, 0)]));
            sb.line(l.format("coach.report.carlo.wings", args![fixed(a.setup_wing_front, 0), fixed(a.setup_wing_rear, 0)]));
            sb.blank();
        }

        // 7. Setup recommendations
        sb.line(l.get("coach.report.carlo.setup_header"));
        self.generate_setup_recommendations(&mut sb, a);

        sb.into_string()
    }

    fn generate_setup_recommendations(&self, sb: &mut Lines, a: &SessionAnalysis) {
        let l = self.texts;
        let mut count = 0;

        // Tyre surface recommendations. The diagnosis is looked at as the text the driver reads: the word "camber",
        // or the Dutch word for pressure ("druk"), as in the C#.
        if let Some(surface) = &a.tyre_surface_analysis {
            for w in &surface.wheels {
                if w.diagnosis.contains("camber") || w.diagnosis.contains("druk") {
                    count += 1;
                    sb.line(format!("  {count}. {}: {}", w.wheel, w.diagnosis));
                }
            }
        }

        // Bottoming
        if let Some(rh) = a.ride_height_analysis.as_ref().filter(|rh| rh.bottoming_pct > 3.0) {
            count += 1;
            sb.line(l.format("coach.report.carlo.setup_ride_height", args![count, fixed(rh.bottoming_pct, 1)]));
        }

        // Degradation balance
        if let Some(td) = &a.tyre_degradation {
            let front_wear = (td.total_wear_fl + td.total_wear_fr) / 2.0;
            let rear_wear = (td.total_wear_rl + td.total_wear_rr) / 2.0;
            if front_wear > rear_wear * 1.3 && front_wear > 1.0 {
                count += 1;
                sb.line(l.format("coach.report.carlo.setup_front_wear", args![count]));
            }
            if rear_wear > front_wear * 1.3 && rear_wear > 1.0 {
                count += 1;
                sb.line(l.format("coach.report.carlo.setup_rear_wear", args![count]));
            }
        }

        if count == 0 {
            sb.line(l.get("coach.report.carlo.setup_balanced"));
        }
    }

    // ── Fred — Commentator ──────────────────────────────────────────────────

    fn format_fred(&self, a: &SessionAnalysis) -> String {
        let l = self.texts;
        let mut sb = Lines::new();

        sb.line(l.format("coach.report.fred.header", args![&a.track]));
        sb.line(l.format("coach.report.fred.car", args![&a.car]));
        sb.blank();

        // Intro paragraph
        sb.line(l.get("coach.report.fred.story_header"));
        sb.line(l.format("coach.report.fred.intro_session", args![&a.session_type, &a.track]));
        sb.line(l.format("coach.report.fred.intro_laps", args![&a.car, a.valid_laps.len()]));
        sb.line(l.format("coach.report.fred.intro_fastest", args![format_time(a.best_lap_time)]));
        sb.line(l.format(
            "coach.report.fred.intro_consistency",
            args![a.consistency_rating.to_lowercase(), fixed(a.lap_time_mad, 3)],
        ));
        sb.blank();

        // Driving style paragraph
        if let Some(d) = &a.driving_metrics {
            sb.line(l.get("coach.report.fred.style_header"));
            sb.line(l.format("coach.report.fred.top_speed", args![fixed(d.max_speed, 0)]));
            sb.line(l.format(
                "coach.report.fred.style_pcts",
                args![fixed(d.full_throttle_pct, 0), fixed(d.braking_pct, 0), fixed(d.coasting_pct, 0)],
            ));
        }

        // Ed's data analysis insert (ALINEA 2.5)
        if let (Some(b), Some(g)) = (&a.braking_analysis, &a.g_force_analysis) {
            sb.blank();
            sb.line(l.get("coach.report.fred.data_header"));
            sb.line(l.format("coach.report.fred.trail_braking", args![fixed(b.trail_braking_ratio, 1)]));
            sb.line(l.format("coach.report.fred.max_lateral_g", args![fixed(g.max_lateral_g, 2)]));
            sb.line(l.format("coach.report.fred.brake_overlap", args![fixed(b.brake_throttle_overlap_pct, 1)]));
        }

        // Sector story
        if let Some(s) = a.sector_analysis.as_ref().filter(|s| s.best_sector1 > 0.0) {
            sb.blank();
            sb.line(l.get("coach.report.fred.sector_header"));

            // Find weakest sector
            let max_loss = max(s.time_loss_sector1, max(s.time_loss_sector2, s.time_loss_sector3));
            let weak_sector = if max_loss == s.time_loss_sector1 {
                "1"
            } else if max_loss == s.time_loss_sector2 {
                "2"
            } else {
                "3"
            };

            sb.line(l.format("coach.report.fred.sector_time_loss", args![weak_sector, fixed(max_loss, 3)]));
            sb.line(l.format("coach.report.fred.sector_theoretical", args![format_time(s.theoretical_best)]));
        }

        // Lap evolution narrative
        if a.lap_times_detail.len() >= 3 {
            sb.blank();
            sb.line(l.get("coach.report.fred.evolution_header"));
            if let Some(best) = first_by(a.lap_times_detail.iter(), |lap| lap.time) {
                sb.line(l.format("coach.report.fred.best_lap_narrative", args![best.lap, format_time(best.time)]));
            }
            sb.line(l.format("coach.report.fred.session_trend", args![a.lap_time_trend.to_lowercase()]));
        }

        sb.into_string()
    }

    // ── Knowledge Base Context ──────────────────────────────────────────────

    fn build_knowledge_context(&self, persona: &str, analysis: &SessionAnalysis) -> String {
        let Some(knowledge_base) = self.knowledge_base else { return String::new() };

        let mut topics: Vec<&str> = Vec::new();

        match persona.to_lowercase().as_str() {
            "jack" => {
                topics.extend(["braking", "racing_line", "consistency"]);
                // Add car_control if crashes or off-track (matches server logic)
                let safety = analysis.safety_metrics.as_ref();
                if safety.map_or(0, |s| s.crash_count) > 0 || safety.map_or(0.0, |s| s.off_track_pct) > 3.0 {
                    topics.push("car_control");
                }
                // Add mental if poor improvement trend
                if analysis.trend_deteriorating() {
                    topics.push("mental_framework");
                }
                topics.push("telemetry_analysis");
                topics.extend(["ams2_specifics", "assetto_corsa_specifics"]);
            }
            "carlo" => {
                topics.extend(["dampers", "springs", "anti_roll_bars", "aero_balance", "brake_setup"]);
                // Add tire_management if extreme temps
                if let Some(surface) = &analysis.tyre_surface_analysis {
                    let (mut max_temp, mut min_temp) = (0f32, f32::MAX);
                    for w in &surface.wheels {
                        let avg = (w.inner_temp + w.center_temp + w.outer_temp) / 3.0;
                        if avg > max_temp {
                            max_temp = avg;
                        }
                        if avg < min_temp {
                            min_temp = avg;
                        }
                    }
                    if max_temp > 100.0 || min_temp < 60.0 {
                        topics.push("tire_management");
                    }
                }
                // Add endurance_strategy if fuel data available
                if analysis.fuel_analysis.as_ref().is_some_and(|f| f.fuel_per_lap > 0.0) {
                    topics.push("endurance_strategy");
                }
                topics.extend(["telemetry_analysis", "ams2_specifics", "assetto_corsa_specifics"]);
            }
            "fred" => {
                topics.extend(["track_guides", "ams2_specifics", "assetto_corsa_specifics", "telemetry_analysis"]);
            }
            _ => {}
        }

        // Rally and drift sessions (9 October 2026): their own topics, from Docs/research/rally-drift-notes.md
        let (game, track) = (to_lower_invariant(&analysis.game_name), to_lower_invariant(&analysis.track));
        let (jack, carlo) = (eq_ignore_case(persona, "jack"), eq_ignore_case(persona, "carlo"));
        if game.contains("rally") {
            if jack {
                topics.push("rally");
            }
            if carlo {
                topics.push("rally_setup");
            }
        } else if game.contains("beamng") || track.contains("drift") {
            if jack {
                topics.push("drifting");
            }
            if carlo {
                topics.push("drift_setup");
            }
        }

        let topics: Vec<String> = topics.into_iter().map(str::to_string).collect();
        knowledge_base.multi_topic_context(persona, &topics)
    }

    // ── System Prompts ──────────────────────────────────────────────────────

    fn get_system_prompt(&self, persona: &str) -> String {
        self.texts.get(match persona.to_lowercase().as_str() {
            "carlo" => "coach.report.carlo.system_prompt",
            "fred" => "coach.report.fred.system_prompt",
            _ => "coach.report.jack.system_prompt",
        })
    }
}

/// A lap or sector time: "1:35.124", "35.124" under a minute, "--:--.---" for none.
pub fn format_time(seconds: f32) -> String {
    if seconds <= 0.0 {
        return "--:--.---".to_string();
    }
    let mins = (seconds / 60.0) as i32;
    let secs = seconds % 60.0;
    if mins > 0 {
        format!("{mins}:{}", custom_f32(secs, 2, 3, 3))
    } else {
        custom_f32(secs, 1, 3, 3)
    }
}

/// Output from formatting session analysis for a specific coach persona.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CoachReport {
    /// Formatted data summary for the AI prompt.
    pub summary: String,
    /// System prompt (with optional knowledge injection).
    pub system_prompt: String,
    /// Persona name.
    pub persona: String,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_time_is_written_in_minutes_and_thousandths() {
        assert_eq!(format_time(95.1235), "1:35.124");
        assert_eq!(format_time(65.0), "1:05.000");
        assert_eq!(format_time(35.5), "35.500");
        assert_eq!(format_time(0.0), "--:--.---");
        assert_eq!(format_time(-1.0), "--:--.---");
        assert!(format_time(f32::NAN).contains("NaN"));
    }
}
