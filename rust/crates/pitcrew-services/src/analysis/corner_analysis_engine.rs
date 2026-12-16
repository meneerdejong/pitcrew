//! Port of `CornerAnalysisEngine.cs`, and of `CornerAnalysis` from `CornerModels.cs` (the storage types of that file
//! are in `storage::corner_models`).
//!
//! The C# raises `OnAnalysisMessage` per coaching message and `OnAnalysisComplete` at the end; here
//! [`CornerAnalysisEngine::analyze_corners`] returns the messages in order and the analysis is read from
//! [`CornerAnalysisEngine::current_analysis`]. The C# engine also holds a `ResponseManager` it never uses.

use super::stand_ins::Texts;
use super::text::{args, average, compare, first_by, fixed};
use crate::storage::corner_models::{CornerPassData, TrackLayout};
use crate::storage::{LocalTelemetryStore, StoreResult};

/// Analysis result for a corner
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CornerAnalysis {
    pub corner_number: i32,
    pub average_time: f32,
    pub best_time: f32,
    pub worst_time: f32,
    pub time_variance: f32,
    /// How much slower than theoretical best
    pub time_lost_vs_best: f32,

    // Brake analysis
    pub average_brake_point: f32,
    pub brake_point_variance: f32,
    /// From best lap
    pub optimal_brake_point: f32,
    /// How early/late vs optimal
    pub brake_point_delta: f32,

    // Technique suggestions
    pub primary_issue: String,
    pub suggestion: String,
    pub screenshot_ids: Vec<String>,

    // Gear analysis (vs best lap)
    /// Apex gear from fastest pass
    pub best_lap_apex_gear: i32,
    /// Current avg gear differs from best
    pub gear_mismatch: bool,
    /// Computed gear suggestion
    pub gear_advice: String,

    // Speed comparison (vs best lap)
    pub best_lap_entry_speed: f32,
    pub best_lap_min_speed: f32,
    pub best_lap_exit_speed: f32,
    /// Avg exit speed minus best exit speed
    pub exit_speed_delta_vs_best: f32,
    /// Positive = improving over recent laps
    pub exit_speed_trend: f32,
}

/// Analyzes corner data and generates coaching feedback
pub struct CornerAnalysisEngine<'a> {
    store: &'a LocalTelemetryStore,
    texts: &'a dyn Texts,

    // Analysis state
    current_analysis: Vec<CornerAnalysis>,
    /// Top 3 corners needing work
    focus_corners: Vec<i32>,
    baseline_times: Vec<(i32, f32)>,
    analysis_ready: bool,
}

impl<'a> CornerAnalysisEngine<'a> {
    pub fn new(store: &'a LocalTelemetryStore, texts: &'a dyn Texts) -> Self {
        CornerAnalysisEngine {
            store,
            texts,
            current_analysis: Vec::new(),
            focus_corners: Vec::new(),
            baseline_times: Vec::new(),
            analysis_ready: false,
        }
    }

    pub fn analysis_ready(&self) -> bool {
        self.analysis_ready
    }

    pub fn focus_corners(&self) -> &[i32] {
        &self.focus_corners
    }

    pub fn current_analysis(&self) -> &[CornerAnalysis] {
        &self.current_analysis
    }

    /// The average corner time per corner number at the time of the analysis.
    pub fn baseline_times(&self) -> &[(i32, f32)] {
        &self.baseline_times
    }

    /// Analyze corner data after learning laps complete. Returns the coaching messages, in the order the C# raises
    /// them.
    pub fn analyze_corners(&mut self, track: &TrackLayout, player_name: &str) -> StoreResult<Vec<String>> {
        self.current_analysis.clear();
        self.focus_corners.clear();
        self.baseline_times.clear();

        for corner in &track.corners {
            let passes = self.store.get_corner_passes(corner.corner_number, 3)?;
            if passes.is_empty() {
                continue;
            }
            let times = || passes.iter().map(CornerPassData::corner_time);

            let mut analysis = CornerAnalysis {
                corner_number: corner.corner_number,
                average_time: average(times()).unwrap_or(0.0),
                best_time: times().fold(f32::INFINITY, |a, b| if b < a { b } else { a }),
                worst_time: times().fold(f32::NEG_INFINITY, |a, b| if b > a { b } else { a }),
                time_variance: calculate_variance(times()),
                average_brake_point: average(passes.iter().map(|p| p.brake_point_distance)).unwrap_or(0.0),
                brake_point_variance: calculate_variance(passes.iter().map(|p| p.brake_point_distance)),
                screenshot_ids: passes.iter().filter_map(|p| p.screenshot_brake_id.clone()).collect(),
                ..CornerAnalysis::default()
            };

            // Find optimal brake point from fastest pass
            let Some(fastest_pass) = first_by(passes.iter(), |p| p.corner_time()) else { continue };
            analysis.optimal_brake_point = fastest_pass.brake_point_distance;
            analysis.brake_point_delta = analysis.average_brake_point - analysis.optimal_brake_point;
            analysis.time_lost_vs_best = analysis.average_time - analysis.best_time;

            // Best lap reference data (speed + gear)
            analysis.best_lap_entry_speed = fastest_pass.entry_speed;
            analysis.best_lap_min_speed = fastest_pass.min_speed;
            analysis.best_lap_exit_speed = fastest_pass.exit_speed;
            analysis.best_lap_apex_gear = fastest_pass.apex_gear;

            // Determine primary issue and suggestion
            (analysis.primary_issue, analysis.suggestion) = self.analyze_issue(&analysis, &passes);

            // Supplementary gear analysis
            analyze_gear(&mut analysis, &passes);

            // Exit speed trend
            analyze_exit_speed_trend(&mut analysis, &passes);

            match self.baseline_times.iter_mut().find(|(number, _)| *number == corner.corner_number) {
                Some(entry) => entry.1 = analysis.average_time,
                None => self.baseline_times.push((corner.corner_number, analysis.average_time)),
            }
            self.current_analysis.push(analysis);
        }

        // Identify top 3 corners with most time loss
        let mut by_loss: Vec<&CornerAnalysis> = self.current_analysis.iter().collect();
        by_loss.sort_by(|a, b| compare(b.time_lost_vs_best, a.time_lost_vs_best));
        self.focus_corners = by_loss.iter().take(3).map(|a| a.corner_number).collect();

        self.analysis_ready = true;

        // Generate coaching message
        Ok(self.generate_initial_feedback(player_name))
    }

    /// Analyze the issue for a corner and generate suggestion.
    /// Priority: braking consistency → braking point → trail braking → throttle → speed variance → coasting.
    /// Thresholds tuned from motorsport telemetry analysis research.
    fn analyze_issue(&self, analysis: &CornerAnalysis, passes: &[CornerPassData]) -> (String, String) {
        let l = self.texts;
        let set = |issue: &str, suggestion: String| (issue.to_string(), suggestion);

        // === 1. Brake point consistency (StdDev thresholds from research) ===
        if analysis.brake_point_variance > 20.0 {
            // >20m = very inconsistent (beginner)
            return set("Very inconsistent braking", l.get("corner.suggestion.brake_consistency_very"));
        }
        if analysis.brake_point_variance > 10.0 {
            // >10m = inconsistent (intermediate)
            return set("Inconsistent braking", l.get("corner.suggestion.brake_consistency"));
        }

        // === 2. Braking too early (with estimated time cost) ===
        let delta = analysis.brake_point_delta;
        if delta < -20.0 {
            // >20m early = significant
            let est_time_loss = delta.abs() * 0.015; // ~0.015s per meter at typical speeds
            return set(
                "Braking too early",
                l.format("corner.suggestion.braking_early_major", args![fixed(delta.abs(), 0), fixed(est_time_loss, 2)]),
            );
        }
        if delta < -10.0 {
            return set("Braking too early", l.format("corner.suggestion.braking_early_minor", args![fixed(delta.abs(), 0)]));
        }

        // === 3. Trail braking ===
        let trail_braking_usage = passes.iter().filter(|p| p.trail_braking).count() as f32 / passes.len() as f32;
        if trail_braking_usage < 0.2 {
            // Less than 20% of passes had trail braking
            return set("No trail braking", l.get("corner.suggestion.no_trail_braking"));
        }
        if trail_braking_usage < 0.5 {
            // Less than 50% = minimal
            return set("Minimal trail braking", l.get("corner.suggestion.minimal_trail_braking"));
        }

        // === 4. Throttle application timing ===
        let avg_throttle_on_apex = average(passes.iter().map(|p| p.throttle_on_apex)).unwrap_or(0.0);
        if avg_throttle_on_apex < 0.10 {
            return set("Very late throttle application", l.get("corner.suggestion.very_late_throttle"));
        }
        if avg_throttle_on_apex < 0.25 {
            return set("Late throttle application", l.get("corner.suggestion.late_throttle"));
        }

        // === 5. Minimum speed variance ===
        let speed_variance = calculate_variance(passes.iter().map(|p| p.min_speed));
        if speed_variance > 8.0 {
            // >8 km/h StdDev = very inconsistent
            return set("Very inconsistent corner speed", l.get("corner.suggestion.speed_very_inconsistent"));
        }
        if speed_variance > 4.0 {
            return set("Inconsistent corner speed", l.get("corner.suggestion.speed_inconsistent"));
        }

        // === 6. Check for over-braking (very low min speed vs entry speed) ===
        let avg_entry_speed = average(passes.iter().map(|p| p.entry_speed)).unwrap_or(0.0);
        let avg_min_speed = average(passes.iter().map(|p| p.min_speed)).unwrap_or(0.0);
        if avg_entry_speed > 0.0 && avg_min_speed / avg_entry_speed < 0.35 && avg_min_speed * 3.6 < 60.0 {
            return set("Over-braking", l.get("corner.suggestion.over_braking"));
        }

        // === Default: corner technique is good ===
        set("Good technique", l.get("corner.suggestion.good_technique"))
    }

    /// Generate initial coaching feedback after analysis
    fn generate_initial_feedback(&self, player_name: &str) -> Vec<String> {
        let l = self.texts;
        let mut messages = Vec::new();
        if self.focus_corners.is_empty() {
            return messages;
        }

        // Opening message
        let name = if player_name.is_empty() { "driver" } else { player_name };
        messages.push(l.format("corner.coaching.analyzed_laps", args![name]));

        // Focus corners
        let corner_list = self
            .focus_corners
            .iter()
            .take(2)
            .map(|c| l.format("corner.coaching.corner_label", args![*c]))
            .collect::<Vec<_>>()
            .join(", ");
        let last_corner = match self.focus_corners.get(2) {
            Some(c) => l.format("corner.coaching.and_corner", args![*c]),
            None => String::new(),
        };
        messages.push(l.format("corner.coaching.focus_corners", args![corner_list + &last_corner]));

        // Specific advice for first focus corner
        if let Some(first) = self.current_analysis.iter().find(|a| a.corner_number == self.focus_corners[0]) {
            messages.push(l.format("corner.coaching.in_corner", args![first.corner_number, &first.suggestion]));
        }

        messages
    }
}

/// Supplementary gear analysis: compare current gear usage to the fastest pass.
/// Only flags mismatch if 2+ consecutive passes use the wrong gear.
fn analyze_gear(analysis: &mut CornerAnalysis, passes: &[CornerPassData]) {
    if analysis.best_lap_apex_gear <= 0 || passes.len() < 2 {
        return;
    }

    // Find mode apex gear (most common) from recent passes, ignoring 0 (unknown/neutral)
    let valid_gears: Vec<i32> = passes.iter().filter(|p| p.apex_gear > 0).map(|p| p.apex_gear).collect();
    if valid_gears.len() < 2 {
        return;
    }

    // (The gears in the order they first appear; of the most common ones the first)
    let mut counts: Vec<(i32, usize)> = Vec::new();
    for gear in &valid_gears {
        match counts.iter_mut().find(|(g, _)| g == gear) {
            Some(entry) => entry.1 += 1,
            None => counts.push((*gear, 1)),
        }
    }
    let mut mode_gear = counts[0];
    for entry in &counts[1..] {
        if entry.1 > mode_gear.1 {
            mode_gear = *entry;
        }
    }
    let mode_gear = mode_gear.0;
    let best_gear = analysis.best_lap_apex_gear;

    if mode_gear == best_gear {
        return;
    }

    // Check that at least the last 2 passes used the wrong gear (not a one-off)
    let recent_gears: Vec<i32> = passes.iter().take(2).filter(|p| p.apex_gear > 0).map(|p| p.apex_gear).collect();
    if recent_gears.len() < 2 || recent_gears.contains(&best_gear) {
        return;
    }

    analysis.gear_mismatch = true;
    analysis.gear_advice = if mode_gear > best_gear { "Wrong gear (too high)" } else { "Wrong gear (too low)" }.to_string();
}

/// Calculate exit speed trend over recent passes using simple linear regression.
/// Also computes delta vs best exit speed.
fn analyze_exit_speed_trend(analysis: &mut CornerAnalysis, passes: &[CornerPassData]) {
    if passes.len() < 3 {
        return;
    }

    // Take up to 8 most recent passes (already ordered by recency), oldest first for regression
    let recent: Vec<&CornerPassData> = passes.iter().take(8).rev().collect();

    // Exit speed delta vs best pass
    let avg_exit_speed = average(recent.iter().map(|p| p.exit_speed)).unwrap_or(0.0);
    analysis.exit_speed_delta_vs_best = (avg_exit_speed - analysis.best_lap_exit_speed) * 3.6; // convert to km/h

    // Linear regression: y = exit speed, x = sequential index
    if recent.len() >= 3 {
        let n = recent.len() as f32;
        let (mut sum_x, mut sum_y, mut sum_xy, mut sum_x2) = (0f32, 0f32, 0f32, 0f32);
        for (i, pass) in recent.iter().enumerate() {
            let x = i as f32;
            let y = pass.exit_speed * 3.6; // km/h
            sum_x += x;
            sum_y += y;
            sum_xy += x * y;
            sum_x2 += x * x;
        }
        let slope = (n * sum_xy - sum_x * sum_y) / (n * sum_x2 - sum_x * sum_x);
        analysis.exit_speed_trend = slope; // km/h per lap, positive = improving
    }
}

/// The standard deviation of the values (the C# calls it a variance); 0 for fewer than two.
fn calculate_variance(values: impl IntoIterator<Item = f32>) -> f32 {
    let list: Vec<f32> = values.into_iter().collect();
    if list.len() < 2 {
        return 0.0;
    }
    let avg = average(list.iter().copied()).unwrap_or(0.0);
    let sum: f64 = list.iter().map(|v| f64::from(v - avg).powf(2.0)).sum();
    (sum / list.len() as f64).sqrt() as f32
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pass(apex_gear: i32, exit_speed: f32) -> CornerPassData {
        CornerPassData { apex_gear, exit_speed, ..CornerPassData::default() }
    }

    #[test]
    fn the_spread_is_a_standard_deviation() {
        assert_eq!(calculate_variance([5.0]), 0.0);
        assert_eq!(calculate_variance([2.0, 4.0, 4.0, 4.0, 5.0, 5.0, 7.0, 9.0]), 2.0);
    }

    #[test]
    fn a_gear_is_wrong_when_the_last_two_passes_and_most_passes_differ_from_the_best() {
        let mut analysis = CornerAnalysis { best_lap_apex_gear: 3, ..CornerAnalysis::default() };
        analyze_gear(&mut analysis, &[pass(4, 0.0), pass(4, 0.0), pass(3, 0.0)]);
        assert!(analysis.gear_mismatch);
        assert_eq!(analysis.gear_advice, "Wrong gear (too high)");

        let mut one_off = CornerAnalysis { best_lap_apex_gear: 3, ..CornerAnalysis::default() };
        analyze_gear(&mut one_off, &[pass(2, 0.0), pass(3, 0.0), pass(2, 0.0)]);
        assert!(!one_off.gear_mismatch);
    }

    #[test]
    fn the_exit_speed_trend_is_the_slope_over_the_passes_oldest_first() {
        let mut analysis = CornerAnalysis { best_lap_exit_speed: 40.0, ..CornerAnalysis::default() };
        // newest first: 42, 41, 40 m/s
        analyze_exit_speed_trend(&mut analysis, &[pass(0, 42.0), pass(0, 41.0), pass(0, 40.0)]);
        assert!((analysis.exit_speed_trend - 3.6).abs() < 1e-3);
        assert!((analysis.exit_speed_delta_vs_best - 3.6).abs() < 1e-3);
    }
}
