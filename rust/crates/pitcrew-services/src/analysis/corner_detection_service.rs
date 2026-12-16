//! Port of `CornerDetectionService.cs`: the old corner detection, which learns a track's corners from where the
//! driver brakes and steers and saves every pass (`corner_passes`, `track_layouts`).
//!
//! The C# raises `OnCornerCompleted` and `OnTrackLearned`; here [`CornerDetectionService::process_telemetry`] returns
//! the pass it completed and [`CornerDetectionService::on_lap_completed`] the layout it learned. The four screenshots
//! per corner are switched off in the C# (`CaptureScreenshots = false`: nothing ever read them back), so their ids
//! are always `None` and there is no screenshot service here.

use super::text::{average, compare, max};
use crate::storage::corner_models::{Corner, CornerPassData, TrackLayout};
use crate::storage::{DateTime, LocalTelemetryStore, StoreResult};
use pitcrew_core::models::TelemetryData;

// Detection thresholds
const BRAKE_THRESHOLD: f32 = 0.1; // 10% brake = braking
const STEERING_THRESHOLD: f32 = 0.15; // 15% steering = turning
const CORNER_EXIT_THROTTLE: f32 = 0.5; // 50% throttle = corner exit
const MIN_CORNER_DURATION: f32 = 0.5; // Min 0.5 seconds to be a corner
const TURN_IN_STEERING_MIN: f32 = 0.20; // 20% steering = turn-in moment

/// Detects and learns track corners from telemetry data.
pub struct CornerDetectionService<'a> {
    store: &'a LocalTelemetryStore,

    // Current state
    current_track: Option<TrackLayout>,
    current_lap_corners: Vec<CornerPassData>,
    current_corner_index: i32,
    in_corner: bool,
    braking: bool,
    corner_entry_time: f32,
    brake_start_distance: f32,
    max_brake_this_corner: f32,
    min_speed_this_corner: f32,
    max_steering_this_corner: f32,
    trail_braking_detected: bool,
    coasting_duration_this_corner: f32,
    coasting_start_time: f32,
    was_coasting: bool,

    // Gear tracking
    last_valid_gear: i32,
    entry_gear_this_corner: i32,
    apex_gear_this_corner: i32,
    exit_gear_this_corner: i32,

    // The two phases a screenshot was taken at (the captures are off; the state is kept as the C# keeps it)
    turn_in_captured: bool,
    throttle_captured: bool,

    // Learning state
    detected_brake_points: Vec<f32>,
    learning_lap: i32,
}

impl<'a> CornerDetectionService<'a> {
    pub fn new(store: &'a LocalTelemetryStore) -> Self {
        CornerDetectionService {
            store,
            current_track: None,
            current_lap_corners: Vec::new(),
            current_corner_index: -1,
            in_corner: false,
            braking: false,
            corner_entry_time: 0.0,
            brake_start_distance: 0.0,
            max_brake_this_corner: 0.0,
            min_speed_this_corner: f32::MAX,
            max_steering_this_corner: 0.0,
            trail_braking_detected: false,
            coasting_duration_this_corner: 0.0,
            coasting_start_time: 0.0,
            was_coasting: false,
            last_valid_gear: 0,
            entry_gear_this_corner: 0,
            apex_gear_this_corner: 0,
            exit_gear_this_corner: 0,
            turn_in_captured: false,
            throttle_captured: false,
            detected_brake_points: Vec::new(),
            learning_lap: 0,
        }
    }

    pub fn current_track(&self) -> Option<&TrackLayout> {
        self.current_track.as_ref()
    }

    pub fn is_learning(&self) -> bool {
        self.learning_lap < 3
    }

    /// The brake points of the passes completed while learning.
    pub fn detected_brake_points(&self) -> &[f32] {
        &self.detected_brake_points
    }

    /// Start tracking a new session on a track
    pub fn start_session(&mut self, track_name: &str, track_variation: &str, track_length: f32) -> StoreResult<()> {
        self.current_track = self.store.load_track_layout(track_name, track_variation)?;

        if self.current_track.is_none() {
            self.current_track = Some(TrackLayout {
                track_name: track_name.to_string(),
                track_variation: track_variation.to_string(),
                track_length,
                last_updated: DateTime::utc_now(),
                ..TrackLayout::default()
            });
            self.learning_lap = 0;
        } else {
            self.learning_lap = 3; // Already learned
        }

        self.reset_lap_state();
        Ok(())
    }

    /// Process telemetry data for corner detection (call at 20Hz). Returns the corner pass this frame completed
    /// (the C# `OnCornerCompleted`).
    pub fn process_telemetry(&mut self, t: &TelemetryData) -> Option<CornerPassData> {
        if self.current_track.is_none() || !t.is_racing() {
            return None;
        }

        // Track last valid gear (ignore 0=neutral, -1=reverse during shifts)
        if t.gear > 0 {
            self.last_valid_gear = t.gear;
        }

        let is_braking = t.brake > BRAKE_THRESHOLD;
        let is_turning = t.steering.abs() > STEERING_THRESHOLD;
        let is_accelerating = t.throttle > CORNER_EXIT_THROTTLE;

        // ── Phase 1: Detect brake point ────────────────────────────
        if is_braking && !self.braking {
            self.braking = true;
            self.brake_start_distance = t.lap_distance;
        }
        if !is_braking && self.braking {
            self.braking = false;
        }

        // ── Corner entry: braking + turning ────────────────────────
        if !self.in_corner && is_braking && is_turning {
            self.in_corner = true;
            self.corner_entry_time = t.current_lap_time;
            self.max_brake_this_corner = t.brake;
            self.min_speed_this_corner = t.speed;
            self.max_steering_this_corner = t.steering.abs();
            self.trail_braking_detected = false;
            self.coasting_duration_this_corner = 0.0;
            self.was_coasting = false;
            self.turn_in_captured = false;
            self.throttle_captured = false;
            self.entry_gear_this_corner = self.last_valid_gear;
            self.current_corner_index += 1;
        }

        // ── While in corner: track data ────────────────────────────
        if self.in_corner {
            self.max_brake_this_corner = max(self.max_brake_this_corner, t.brake);
            if t.speed <= self.min_speed_this_corner {
                self.min_speed_this_corner = t.speed;
                self.apex_gear_this_corner = self.last_valid_gear;
            }
            self.max_steering_this_corner = max(self.max_steering_this_corner, t.steering.abs());

            // Trail braking detection
            if is_braking && t.steering.abs() > 0.3 {
                self.trail_braking_detected = true;
            }

            // Coasting detection: neither braking (>5%) nor on throttle (>5%)
            let is_coasting = t.brake < 0.05 && t.throttle < 0.05;
            if is_coasting && !self.was_coasting {
                self.coasting_start_time = t.current_lap_time;
                self.was_coasting = true;
            } else if !is_coasting && self.was_coasting {
                self.coasting_duration_this_corner += t.current_lap_time - self.coasting_start_time;
                self.was_coasting = false;
            }

            // Phase 2: Turn-in — first significant steering input in corner
            if !self.turn_in_captured && t.steering.abs() >= TURN_IN_STEERING_MIN {
                self.turn_in_captured = true;
            }

            // Phase 3: Throttle application — first meaningful gas in corner
            if !self.throttle_captured && t.throttle >= CORNER_EXIT_THROTTLE {
                self.throttle_captured = true;
            }
        }

        // ── Corner exit: accelerating + straightening ──────────────
        let mut completed = None;
        if self.in_corner && is_accelerating && !is_turning {
            let corner_duration = t.current_lap_time - self.corner_entry_time;

            if corner_duration >= MIN_CORNER_DURATION {
                // Close any active coasting at corner exit
                if self.was_coasting {
                    self.coasting_duration_this_corner += t.current_lap_time - self.coasting_start_time;
                    self.was_coasting = false;
                }

                self.exit_gear_this_corner = self.last_valid_gear;

                let corner_data = CornerPassData {
                    lap_number: t.laps_completed + 1,
                    corner_number: self.current_corner_index + 1,
                    entry_time: self.corner_entry_time,
                    exit_time: t.current_lap_time,
                    brake_point_distance: self.brake_start_distance,
                    max_brake_pressure: self.max_brake_this_corner,
                    entry_speed: t.speed,
                    min_speed: self.min_speed_this_corner,
                    exit_speed: t.speed,
                    max_steering: self.max_steering_this_corner,
                    trail_braking: self.trail_braking_detected,
                    throttle_on_apex: t.throttle,
                    coasting_duration: self.coasting_duration_this_corner,
                    entry_gear: self.entry_gear_this_corner,
                    apex_gear: self.apex_gear_this_corner,
                    exit_gear: self.exit_gear_this_corner,
                    timestamp: DateTime::utc_now(),
                    ..CornerPassData::default()
                };

                self.current_lap_corners.push(corner_data.clone());

                if self.is_learning() {
                    self.detected_brake_points.push(self.brake_start_distance);
                }
                completed = Some(corner_data);
            }

            self.in_corner = false;
        }
        completed
    }

    /// Called when a lap is completed. Returns the track layout when this lap finished the learning (the C#
    /// `OnTrackLearned`).
    pub fn on_lap_completed(&mut self, lap_number: i32) -> StoreResult<Option<TrackLayout>> {
        if self.current_track.is_none() {
            return Ok(None);
        }

        for corner in &mut self.current_lap_corners {
            corner.lap_number = lap_number;
            self.store.save_corner_pass(corner)?;
        }

        let mut learned = None;
        if self.is_learning() {
            self.learning_lap += 1;
            if self.learning_lap >= 3 {
                learned = self.finalize_track_layout()?;
            }
        }

        self.reset_lap_state();
        Ok(learned)
    }

    fn finalize_track_layout(&mut self) -> StoreResult<Option<TrackLayout>> {
        let Some(track) = self.current_track.as_mut() else { return Ok(None) };

        let all_corners = self.store.get_corner_passes_for_session(&track.track_name, 3)?;
        let mut corner_groups = group_corners_by_position(all_corners);

        track.corners.clear();
        let mut corner_num = 1;

        // Numbered in the order of the track, not in the order the corners were discovered. The group key was a
        // discovery index, so corner 1 became "the first corner you braked for in this session" - not the first
        // corner after start/finish. By brake point distance (lap_distance from 0 = the line) corner 1 does match the
        // first corner on the track.
        let brake_point = |passes: &Vec<CornerPassData>| average(passes.iter().map(|p| p.brake_point_distance)).unwrap_or(0.0);
        corner_groups.sort_by(|a, b| compare(brake_point(a), brake_point(b)));

        for passes in &corner_groups {
            let avg_brake_point = brake_point(passes);
            let avg_entry_dist = average(passes.iter().map(|p| p.brake_point_distance + 50.0)).unwrap_or(0.0);
            let avg_steering = average(passes.iter().map(|p| p.max_steering)).unwrap_or(0.0);

            track.corners.push(Corner {
                corner_number: corner_num,
                entry_distance: avg_entry_dist,
                typical_brake_point: avg_brake_point,
                direction: if avg_steering > 0.0 { "Right" } else { "Left" }.to_string(),
                corner_type: classify_corner(passes).to_string(),
                ..Corner::default()
            });
            corner_num += 1;
        }

        track.laps_analyzed = 3;
        track.last_updated = DateTime::utc_now();
        self.store.save_track_layout(track)?;
        Ok(Some(track.clone()))
    }

    fn reset_lap_state(&mut self) {
        self.current_lap_corners.clear();
        self.current_corner_index = -1;
        self.in_corner = false;
        self.braking = false;
        self.turn_in_captured = false;
        self.throttle_captured = false;
        self.min_speed_this_corner = f32::MAX;
        self.coasting_duration_this_corner = 0.0;
        self.was_coasting = false;
        self.entry_gear_this_corner = 0;
        self.apex_gear_this_corner = 0;
        self.exit_gear_this_corner = 0;
    }
}

/// The passes in groups of one corner: a pass joins the first group whose mean brake point is within 50 m of its
/// own. The groups in the order they were found.
fn group_corners_by_position(passes: Vec<CornerPassData>) -> Vec<Vec<CornerPassData>> {
    let mut groups: Vec<Vec<CornerPassData>> = Vec::new();
    const POSITION_TOLERANCE: f32 = 50.0;

    for pass in passes {
        let found = groups.iter().position(|group| {
            let avg_pos = average(group.iter().map(|p| p.brake_point_distance)).unwrap_or(0.0);
            (pass.brake_point_distance - avg_pos).abs() < POSITION_TOLERANCE
        });
        match found {
            Some(at) => groups[at].push(pass),
            None => groups.push(vec![pass]),
        }
    }

    groups
}

fn classify_corner(passes: &[CornerPassData]) -> &'static str {
    // Research-based classification using speed ratio (Vmin / Ventry)
    let avg_min_speed = average(passes.iter().map(|p| p.min_speed)).unwrap_or(0.0);
    let avg_entry_speed = average(passes.iter().map(|p| p.entry_speed)).unwrap_or(0.0);

    if avg_entry_speed > 0.0 {
        let speed_ratio = avg_min_speed / avg_entry_speed;
        return if speed_ratio < 0.20 {
            "Hairpin"
        } else if speed_ratio < 0.35 {
            "Slow"
        } else if speed_ratio < 0.50 {
            "Medium"
        } else if speed_ratio < 0.65 {
            "Fast"
        } else {
            "Kink"
        };
    }

    // Fallback to absolute speed if no entry speed data
    let avg_min_kph = avg_min_speed * 3.6;
    if avg_min_kph < 60.0 {
        "Hairpin"
    } else if avg_min_kph < 100.0 {
        "Slow"
    } else if avg_min_kph < 150.0 {
        "Medium"
    } else {
        "Fast"
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pass(brake_point: f32, min_speed: f32, entry_speed: f32) -> CornerPassData {
        CornerPassData { brake_point_distance: brake_point, min_speed, entry_speed, ..CornerPassData::default() }
    }

    #[test]
    fn passes_within_fifty_metres_are_one_corner() {
        let groups = group_corners_by_position(vec![
            pass(900.0, 20.0, 40.0),
            pass(300.0, 30.0, 40.0),
            pass(930.0, 22.0, 40.0),
            pass(349.0, 31.0, 40.0),
            pass(380.0, 31.0, 40.0),
        ]);
        let sizes: Vec<usize> = groups.iter().map(Vec::len).collect();
        // (380 is 55.5 m from the mean of 300 and 349: a corner of its own)
        assert_eq!(sizes, [2, 2, 1]);
        assert_eq!(groups[0][1].brake_point_distance, 930.0);
    }

    #[test]
    fn a_corner_is_classified_by_how_much_speed_it_takes() {
        assert_eq!(classify_corner(&[pass(0.0, 7.0, 40.0)]), "Hairpin");
        assert_eq!(classify_corner(&[pass(0.0, 13.0, 40.0)]), "Slow");
        assert_eq!(classify_corner(&[pass(0.0, 19.0, 40.0)]), "Medium");
        assert_eq!(classify_corner(&[pass(0.0, 25.0, 40.0)]), "Fast");
        assert_eq!(classify_corner(&[pass(0.0, 30.0, 40.0)]), "Kink");
        assert_eq!(classify_corner(&[pass(0.0, 30.0, 0.0)]), "Medium");
    }
}
