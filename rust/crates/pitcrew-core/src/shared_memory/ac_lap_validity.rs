//! Port of `SharedMemory/AcLapValidityJoiner.cs`.

use super::ac_pages::eq_ignore_case;
use super::ac_track_limit::normalize_id;
use crate::models::{TelemetryData, TrackLimitTelemetry};

/// Source associations only; these values do not establish an atomic physics verdict.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct AcLapValidityObservation {
    pub current_valid: Option<bool>,
    pub completed_lap_valid: Option<bool>,
}

/// Joins already freshness/identity-checked CSP observations to the native AC lap count.
/// A seen invalid verdict is retained for that native lap, including CSP's early valid reset.
/// The caller must pass `None` when CSP is missing/stale, and must not feed live CSP into replay.
#[derive(Debug, Default)]
pub struct AcLapValidityJoiner {
    has_native_lap: bool,
    track: String,
    layout: String,
    car: String,
    lap: i32,
    invalid_seen: bool,
}

impl AcLapValidityJoiner {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn reset(&mut self) {
        *self = Self::default();
    }

    // The C# also refuses a frame or a CSP record whose layout is null; here a layout is always a string ("" for a
    // track with one layout), so that case does not exist.
    pub fn apply(&mut self, frame: &TelemetryData, csp: Option<&TrackLimitTelemetry>) -> AcLapValidityObservation {
        let (track, layout, car) = (normalize_id(&frame.track_name), normalize_id(&frame.track_variation), normalize_id(&frame.car_name));
        if track.is_empty() || car.is_empty() || frame.laps_completed < 0 {
            self.reset();
            return AcLapValidityObservation { current_valid: None, completed_lap_valid: None };
        }
        let same_identity =
            self.has_native_lap && eq_ignore_case(track, &self.track) && eq_ignore_case(layout, &self.layout) && eq_ignore_case(car, &self.car);
        // A skipped/reset counter cannot identify the previous observed lap unambiguously.
        let completed_one_lap = same_identity && frame.laps_completed as i64 == self.lap as i64 + 1;
        if !same_identity || frame.laps_completed != self.lap {
            self.invalid_seen = false;
        }
        self.has_native_lap = true;
        self.track = track.to_owned();
        self.layout = layout.to_owned();
        self.car = car.to_owned();
        self.lap = frame.laps_completed;

        let matching = csp.filter(|csp| {
            eq_ignore_case(track, normalize_id(&csp.track_id))
                && eq_ignore_case(layout, normalize_id(&csp.layout_id))
                && eq_ignore_case(car, normalize_id(&csp.car_id))
                && channel(csp, "ac.csp.lap_count").is_some_and(|count| count == count.trunc() && count == self.lap as f64)
        });
        let mut current = matching.and_then(|csp| csp.lap_valid);
        if current == Some(false) {
            self.invalid_seen = true;
        }
        if self.invalid_seen {
            current = Some(false); // neither true nor unknown clears a witnessed invalid lap
        }
        let completed = matching.filter(|_| completed_one_lap).and_then(|csp| boolean_channel(csp, "ac.csp.last_lap_valid"));
        AcLapValidityObservation { current_valid: current, completed_lap_valid: completed }
    }
}

fn channel(data: &TrackLimitTelemetry, name: &str) -> Option<f64> {
    data.channels.get(name).copied().filter(|value| value.is_finite())
}

fn boolean_channel(data: &TrackLimitTelemetry, name: &str) -> Option<bool> {
    match channel(data, name) {
        Some(value) if value == 0.0 => Some(false),
        Some(value) if value == 1.0 => Some(true),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn frame(laps: i32) -> TelemetryData {
        TelemetryData {
            track_name: "ks_vallelunga".to_owned(),
            track_variation: "extended_circuit".to_owned(),
            car_name: "ks_ferrari_488_gt3".to_owned(),
            laps_completed: laps,
            ..Default::default()
        }
    }

    fn csp(lap_count: f64, valid: Option<bool>, last_valid: Option<f64>) -> TrackLimitTelemetry {
        let mut data = TrackLimitTelemetry {
            track_id: " KS_Vallelunga ".to_owned(),
            layout_id: "extended_circuit".to_owned(),
            car_id: "ks_ferrari_488_gt3".to_owned(),
            lap_valid: valid,
            ..Default::default()
        };
        data.channels.insert("ac.csp.lap_count".to_owned(), lap_count);
        if let Some(last) = last_valid {
            data.channels.insert("ac.csp.last_lap_valid".to_owned(), last);
        }
        data
    }

    fn seen(current: Option<bool>, completed: Option<bool>) -> AcLapValidityObservation {
        AcLapValidityObservation { current_valid: current, completed_lap_valid: completed }
    }

    #[test]
    fn a_witnessed_invalid_lap_stays_invalid_until_the_native_lap_changes() {
        let mut joiner = AcLapValidityJoiner::new();
        assert_eq!(joiner.apply(&frame(3), Some(&csp(3.0, Some(true), None))), seen(Some(true), None));
        assert_eq!(joiner.apply(&frame(3), Some(&csp(3.0, Some(false), None))), seen(Some(false), None));
        // CSP resets to valid early, or goes missing: the lap stays invalid.
        assert_eq!(joiner.apply(&frame(3), Some(&csp(3.0, Some(true), None))), seen(Some(false), None));
        assert_eq!(joiner.apply(&frame(3), None), seen(Some(false), None));
        // The native lap count goes up by one: a new lap, and CSP's verdict on the one that ended.
        assert_eq!(joiner.apply(&frame(4), Some(&csp(4.0, Some(true), Some(0.0)))), seen(Some(true), Some(false)));
        // Only on the frame the lap ended.
        assert_eq!(joiner.apply(&frame(4), Some(&csp(4.0, Some(true), Some(0.0)))), seen(Some(true), None));
        assert_eq!(joiner.apply(&frame(5), Some(&csp(5.0, None, Some(1.0)))), seen(None, Some(true)));
    }

    #[test]
    fn csp_must_be_about_this_lap_this_track_and_this_car() {
        let mut joiner = AcLapValidityJoiner::new();
        joiner.apply(&frame(3), None);
        // CSP still counts the old lap, or counts in halves: no verdict.
        assert_eq!(joiner.apply(&frame(4), Some(&csp(3.0, Some(false), Some(0.0)))), seen(None, None));
        assert_eq!(joiner.apply(&frame(4), Some(&csp(4.5, Some(false), None))), seen(None, None));
        let mut other = csp(4.0, Some(false), None);
        other.car_id = "ks_lamborghini_huracan_gt3".to_owned();
        assert_eq!(joiner.apply(&frame(4), Some(&other)), seen(None, None));
        let mut other = csp(4.0, Some(false), None);
        other.channels.clear();
        assert_eq!(joiner.apply(&frame(4), Some(&other)), seen(None, None));
        // A verdict on the last lap that is neither 0 nor 1 is none.
        assert_eq!(joiner.apply(&frame(5), Some(&csp(5.0, Some(true), Some(0.5)))), seen(Some(true), None));
    }

    #[test]
    fn a_skipped_or_reset_counter_or_another_car_names_no_completed_lap() {
        let mut joiner = AcLapValidityJoiner::new();
        joiner.apply(&frame(3), Some(&csp(3.0, Some(false), None)));
        // Two laps at once: the invalid lap is gone, but which lap "last" was is not known.
        assert_eq!(joiner.apply(&frame(5), Some(&csp(5.0, Some(true), Some(0.0)))), seen(Some(true), None));
        // Back to zero (a restart).
        assert_eq!(joiner.apply(&frame(0), Some(&csp(0.0, Some(true), Some(0.0)))), seen(Some(true), None));
        // Another car on the same lap count plus one.
        let mut other_car = frame(1);
        other_car.car_name = "ks_porsche_911_gt3_r".to_owned();
        let mut record = csp(1.0, Some(true), Some(1.0));
        record.car_id = "ks_porsche_911_gt3_r".to_owned();
        assert_eq!(joiner.apply(&other_car, Some(&record)), seen(Some(true), None));
        // No track, no car or a lap count below zero: everything is forgotten.
        joiner.apply(&other_car, Some(&csp(1.0, Some(false), None)));
        let mut nameless = frame(1);
        nameless.track_name = " \0".to_owned();
        assert_eq!(joiner.apply(&nameless, Some(&csp(1.0, Some(false), None))), seen(None, None));
        assert!(!joiner.has_native_lap);
        assert_eq!(joiner.apply(&frame(-1), None), seen(None, None));
    }
}
