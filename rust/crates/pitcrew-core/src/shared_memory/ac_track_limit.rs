//! Port of `SharedMemory/AcTrackLimitMessage.cs`.
//!
//! Optional PCA1 extension ("tl"). It describes observations, never a legal-track polygon.
//!
//! The C# `Copy` is `TrackLimitTelemetry::clone` here: the model owns all its data, so a clone is the deep copy.

use super::ac_pages::{unix_seconds, utf16_len};
use crate::models::{TrackLimitTelemetry, WheelTrackTelemetry};
use serde_json::Value;
use std::collections::BTreeMap;

/// The "tl" part of a PCA1 message, `None` when it is absent or not a live, unpaused physics record with its ids.
pub(crate) fn try_parse(root: &Value) -> Option<TrackLimitTelemetry> {
    let tl = root.get("tl").filter(|tl| tl.is_object())?;
    if integer(tl, "v", i32::MIN, i32::MAX) != Some(1)
        || boolean(tl, "physics") != Some(true)
        || boolean(tl, "active") != Some(true)
        || boolean(tl, "paused") != Some(false)
        || boolean(tl, "replay") != Some(false)
    {
        return None;
    }
    let track = id(tl, "track").filter(|track| !track.is_empty())?;
    let layout = id(tl, "layout")?;
    let car = id(tl, "car").filter(|car| !car.is_empty())?;
    let time = number(tl, "time").filter(|&time| time >= 0.0)?;
    let sequence = root.get("s").and_then(Value::as_i64).filter(|&sequence| sequence >= 0)?;

    let mut data = TrackLimitTelemetry {
        source: "AC.CSP".to_owned(),
        source_version: "PCA1-TL1".to_owned(),
        observed_at_utc: unix_seconds(),
        source_time_seconds: Some(time),
        source_sequence: Some(sequence),
        track_id: track,
        layout_id: layout,
        car_id: car,
        wheels_outside: integer(tl, "wheelsOutside", 0, 4),
        allowed_tyres_out: integer(tl, "allowedTyresOut", -1, 4),
        penalties_enabled: boolean(tl, "penaltiesEnabled"),
        lap_valid: boolean(tl, "lapValid"),
        lap_cuts: integer(tl, "lapCuts", 0, i32::MAX),
        last_lap_cuts: integer(tl, "lastLapCuts", 0, i32::MAX),
        penalty_type: integer(tl, "penaltyType", 0, i32::MAX),
        penalty_parameter: number(tl, "penaltyParameter"),
        ai_left_m: nonnegative(tl, "aiLeft"),
        ai_right_m: nonnegative(tl, "aiRight"),
        body_size_m: vector(tl, "bodySize", true).map(|size| size.to_vec()),
        ..Default::default()
    };
    channel(tl, &mut data.channels, "simTimeMs", "ac.csp.sim_time_ms");
    channel(tl, &mut data.channels, "simFrame", "ac.csp.sim_frame");
    channel(tl, &mut data.channels, "lapCount", "ac.csp.lap_count");
    channel(tl, &mut data.channels, "lapTimeMs", "ac.csp.lap_time_ms");
    channel(tl, &mut data.channels, "splinePosition", "ac.csp.spline_position");
    if let Some(last_valid) = boolean(tl, "lastLapValid") {
        data.channels.insert("ac.csp.last_lap_valid".to_owned(), if last_valid { 1.0 } else { 0.0 });
    }
    if let Some(wheels) = tl.get("wheels").and_then(Value::as_array).filter(|wheels| wheels.len() == 4) {
        data.wheels = wheels.iter().map(wheel).collect();
    }
    Some(data)
}

fn wheel(wheel: &Value) -> WheelTrackTelemetry {
    if !wheel.is_object() {
        return WheelTrackTelemetry::default();
    }
    let mut result = WheelTrackTelemetry {
        contact_point: vector(wheel, "contact", false),
        position: vector(wheel, "position", false),
        contact_normal: vector(wheel, "normal", false),
        outside_direction: vector(wheel, "outside", false),
        width_m: positive(wheel, "width"),
        radius_m: positive(wheel, "radius"),
        surface_valid: boolean(wheel, "valid"),
        surface_section: integer(wheel, "section", -1, i32::MAX),
        surface_origin: integer(wheel, "origin", -1, i32::MAX),
        surface_type: integer(wheel, "type", -1, i32::MAX),
        surface_pitlane: boolean(wheel, "pitlane"),
        surface_grip: nonnegative(wheel, "grip"),
        ..Default::default()
    };
    channel(wheel, &mut result.channels, "extendedType", "ac.csp.surface_extended_type");
    result
}

/// An id without the spaces, tabs, line ends and NULs around it.
pub(crate) fn normalize_id(id: &str) -> &str {
    id.trim_matches([' ', '\t', '\r', '\n', '\0'])
}

fn id(element: &Value, name: &str) -> Option<String> {
    let text = element.get(name)?.as_str()?;
    (utf16_len(text) <= 256 && !text.chars().any(char::is_control)).then(|| normalize_id(text).to_owned())
}

fn boolean(element: &Value, name: &str) -> Option<bool> {
    element.get(name)?.as_bool()
}

fn number(element: &Value, name: &str) -> Option<f64> {
    element.get(name)?.as_f64().filter(|number| number.is_finite())
}

fn nonnegative(element: &Value, name: &str) -> Option<f64> {
    number(element, name).filter(|&number| number >= 0.0)
}

fn positive(element: &Value, name: &str) -> Option<f64> {
    number(element, name).filter(|&number| number > 0.0)
}

/// A whole number written without a fraction or an exponent, within `min..=max`.
fn integer(element: &Value, name: &str, min: i32, max: i32) -> Option<i32> {
    let number = element.get(name)?.as_i64()?;
    (number >= min as i64 && number <= max as i64).then_some(number as i32)
}

fn vector(element: &Value, name: &str, positive: bool) -> Option<[f32; 3]> {
    let value = element.get(name)?.as_array().filter(|value| value.len() == 3)?;
    let mut result = [0.0f32; 3];
    for (slot, component) in result.iter_mut().zip(value) {
        let number = component.as_f64()? as f32;
        if !number.is_finite() || positive && number <= 0.0 {
            return None;
        }
        *slot = number;
    }
    Some(result)
}

fn channel(element: &Value, target: &mut BTreeMap<String, f64>, field: &str, name: &str) {
    if let Some(value) = number(element, field) {
        target.insert(name.to_owned(), value);
    }
}

#[cfg(test)]
pub(crate) mod test_messages {
    /// A complete "tl" record of a car at Vallelunga.
    pub fn track_limits(sequence: i64, time: f64) -> serde_json::Value {
        // In pieces: one literal of this size is deeper than the macro may recurse.
        let first_wheel = serde_json::json!({
            "contact": [1.0, 2.0, 3.0], "position": [1.0, 2.3, 3.0], "normal": [0.0, 1.0, 0.0], "outside": [1.0, 0.0, 0.0],
            "width": 0.3, "radius": 0.34, "valid": true, "section": 4, "origin": 0, "type": 2, "pitlane": false,
            "grip": 0.98, "extendedType": 7
        });
        let second_wheel = serde_json::json!({"valid": false, "width": 0, "grip": -1, "section": -5});
        let mut tl = serde_json::json!({
            "v": 1, "physics": true, "active": true, "paused": false, "replay": false,
            "track": " ks_vallelunga ", "layout": "extended_circuit", "car": "ks_ferrari_488_gt3", "time": time,
            "wheelsOutside": 2, "allowedTyresOut": 2, "penaltiesEnabled": true, "lapValid": false,
            "lapCuts": 1, "lastLapCuts": 0, "penaltyType": 0, "penaltyParameter": 1.5
        });
        let more = serde_json::json!({
            "aiLeft": 4.5, "aiRight": 5.25, "bodySize": [1.9, 1.2, 4.6],
            "simTimeMs": 123456.0, "simFrame": 4000, "lapCount": 3, "lapTimeMs": 43500, "splinePosition": 0.5,
            "lastLapValid": true,
            "wheels": [first_wheel, second_wheel, "not a wheel", {}]
        });
        tl.as_object_mut().unwrap().extend(more.as_object().unwrap().clone());
        serde_json::json!({"m": "PCA1", "s": sequence, "tl": tl})
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_complete_record_is_read_field_by_field() {
        let data = try_parse(&test_messages::track_limits(17, 12.5)).unwrap();
        assert_eq!((data.source.as_str(), data.source_version.as_str()), ("AC.CSP", "PCA1-TL1"));
        assert!(data.observed_at_utc > 1.7e9);
        assert_eq!((data.source_time_seconds, data.source_sequence), (Some(12.5), Some(17)));
        // Ids are trimmed.
        assert_eq!((data.track_id.as_str(), data.layout_id.as_str(), data.car_id.as_str()), ("ks_vallelunga", "extended_circuit", "ks_ferrari_488_gt3"));
        assert_eq!((data.wheels_outside, data.allowed_tyres_out, data.penalties_enabled, data.lap_valid), (Some(2), Some(2), Some(true), Some(false)));
        assert_eq!((data.lap_cuts, data.last_lap_cuts, data.penalty_type, data.penalty_parameter), (Some(1), Some(0), Some(0), Some(1.5)));
        assert_eq!((data.ai_left_m, data.ai_right_m, data.body_size_m.as_deref()), (Some(4.5), Some(5.25), Some(&[1.9f32, 1.2, 4.6][..])));
        assert_eq!(data.channels["ac.csp.sim_time_ms"], 123456.0);
        assert_eq!((data.channels["ac.csp.sim_frame"], data.channels["ac.csp.lap_count"]), (4000.0, 3.0));
        assert_eq!((data.channels["ac.csp.lap_time_ms"], data.channels["ac.csp.spline_position"]), (43500.0, 0.5));
        assert_eq!(data.channels["ac.csp.last_lap_valid"], 1.0);
        assert_eq!(data.channels.len(), 6);

        assert_eq!(data.wheels.len(), 4);
        let first = &data.wheels[0];
        assert_eq!((first.contact_point, first.position), (Some([1.0, 2.0, 3.0]), Some([1.0, 2.3, 3.0])));
        assert_eq!((first.contact_normal, first.outside_direction), (Some([0.0, 1.0, 0.0]), Some([1.0, 0.0, 0.0])));
        assert_eq!((first.width_m, first.radius_m, first.surface_valid), (Some(0.3), Some(0.34), Some(true)));
        assert_eq!((first.surface_section, first.surface_origin, first.surface_type), (Some(4), Some(0), Some(2)));
        assert_eq!((first.surface_pitlane, first.surface_grip), (Some(false), Some(0.98)));
        assert_eq!(first.channels["ac.csp.surface_extended_type"], 7.0);
        // What does not read is unknown, never zero: a width of 0, a grip below 0, a section below -1.
        let second = &data.wheels[1];
        assert_eq!((second.surface_valid, second.width_m, second.surface_grip, second.surface_section), (Some(false), None, None, None));
        assert_eq!(data.wheels[2], WheelTrackTelemetry::default());
        assert_eq!(data.wheels[3], WheelTrackTelemetry::default());
    }

    #[test]
    fn only_live_unpaused_physics_with_its_ids_is_taken() {
        let good = test_messages::track_limits(1, 1.0);
        assert!(try_parse(&good).is_some());
        let with = |change: &dyn Fn(&mut Value)| {
            let mut message = good.clone();
            change(&mut message);
            try_parse(&message)
        };
        assert!(with(&|m| m["tl"]["v"] = 2.into()).is_none());
        assert!(with(&|m| m["tl"]["v"] = serde_json::json!(1.0)).is_none());
        assert!(with(&|m| m["tl"]["physics"] = false.into()).is_none());
        assert!(with(&|m| m["tl"]["active"] = Value::Null).is_none());
        assert!(with(&|m| m["tl"]["paused"] = true.into()).is_none());
        assert!(with(&|m| m["tl"]["replay"] = true.into()).is_none());
        assert!(with(&|m| m["tl"].as_object_mut().unwrap().remove("replay").map(|_| ()).unwrap()).is_none());
        assert!(with(&|m| m["tl"]["track"] = "".into()).is_none());
        assert!(with(&|m| m["tl"]["track"] = "a\u{7}b".into()).is_none());
        assert!(with(&|m| m["tl"]["car"] = "x".repeat(257).into()).is_none());
        assert!(with(&|m| m["tl"]["layout"] = 5.into()).is_none());
        assert!(with(&|m| m["tl"]["time"] = (-1.0).into()).is_none());
        assert!(with(&|m| m["s"] = (-1).into()).is_none());
        assert!(with(&|m| m["s"] = serde_json::json!(1.5)).is_none());
        assert!(with(&|m| m["tl"] = "none".into()).is_none());
        assert!(try_parse(&serde_json::json!({"m": "PCA1"})).is_none());
        // An empty layout is a layout: a track with only one.
        assert_eq!(with(&|m| m["tl"]["layout"] = "".into()).unwrap().layout_id, "");
    }

    #[test]
    fn values_outside_their_range_are_unknown() {
        let mut message = test_messages::track_limits(1, 1.0);
        message["tl"]["wheelsOutside"] = 5.into();
        message["tl"]["allowedTyresOut"] = (-1).into();
        message["tl"]["lapCuts"] = (-1).into();
        message["tl"]["bodySize"] = serde_json::json!([1.9, 0.0, 4.6]);
        message["tl"]["aiLeft"] = (-0.5).into();
        message["tl"]["wheels"] = serde_json::json!([{}, {}, {}]);
        message["tl"].as_object_mut().unwrap().remove("lastLapValid");
        let data = try_parse(&message).unwrap();
        assert_eq!((data.wheels_outside, data.allowed_tyres_out, data.lap_cuts), (None, Some(-1), None));
        assert_eq!((data.body_size_m, data.ai_left_m), (None, None));
        assert!(data.wheels.is_empty());
        assert!(!data.channels.contains_key("ac.csp.last_lap_valid"));
    }

    #[test]
    fn ids_lose_only_the_blanks_around_them() {
        assert_eq!(normalize_id(" \t ks vallelunga\r\n\0"), "ks vallelunga");
        assert_eq!(normalize_id(""), "");
    }
}
