//! Port of `Models/TrackLimitTelemetryCodec.cs`: the track-limit observations of a frame as the JSON text the
//! recording keeps.
//!
//! The wire format is what `System.Text.Json` makes of the C# class: the C# property names in their order, a value
//! that is not there left out (`WhenWritingNull`), numbers in .NET's shortest form, text escaped as .NET escapes it,
//! and the time as a .NET `DateTime` ("2026-11-13T18:17:00.5Z"; "0001-01-01T00:00:00" when never set). So a
//! recording written by either app reads in the other.
//!
//! Where the Rust model is narrower than the C# class:
//! - the named channels are a sorted map here and a `Dictionary` (in the order they were added) there: the same
//!   members, written in the order of their names;
//! - a wheel's vectors are three numbers here and a `float[]` of any length there: text with a vector of another
//!   length is not taken (the C# readers only ever write three);
//! - text that is `null` in the JSON reads as empty.

use super::{TrackLimitTelemetry, WheelTrackTelemetry};
use crate::championship::dotnet::{parse_utc_iso, utc_iso};
use crate::championship::json;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

/// Optional observations must never prevent a drive being recorded.
pub struct TrackLimitTelemetryCodec;

/// Longer text than this (UTF-16 units, as the C# counts) is not written and not read.
const MAX_LENGTH: usize = 131_072;
/// `JsonSerializerOptions.MaxDepth`.
const MAX_DEPTH: usize = 16;
/// A `DateTime` that was never set, as `System.Text.Json` writes it.
const NO_DATE_TIME: &str = "0001-01-01T00:00:00";

impl TrackLimitTelemetryCodec {
    /// The observations as JSON; `None` when there are none, when a list is longer than a car has wheels or a source
    /// has channels, when a number is not finite (a non-finite or otherwise invalid optional source is unknown in
    /// this frame) or when the text would be too long.
    pub fn serialize(data: Option<&TrackLimitTelemetry>) -> Option<String> {
        let data = data?;
        if !valid_collections(data) || !all_finite(data) {
            return None;
        }
        let text = json::to_string(&Wire::from_model(data)?);
        // The writer escapes everything outside ASCII, so bytes are UTF-16 units here.
        (text.len() <= MAX_LENGTH).then_some(text)
    }

    /// The observations a recording holds; `None` for no text, text that is too long or not this JSON, and for
    /// anything [`serialize`](Self::serialize) would not have written (JSON numeric overflow, for example 1e999, can
    /// read as infinity: the strict writer validates every numeric property, vector and named channel).
    pub fn deserialize(text: Option<&str>) -> Option<TrackLimitTelemetry> {
        let text = text?;
        if text.trim().is_empty() || text.encode_utf16().take(MAX_LENGTH + 1).count() > MAX_LENGTH || too_deep(text) {
            return None;
        }
        // The C# reads an object and nothing else (serde would also take a list of the values in order).
        if !text.trim_start().starts_with('{') {
            return None;
        }
        let data = serde_json::from_str::<Wire>(text).ok()?.into_model()?;
        Self::serialize(Some(&data)).map(|_| data)
    }
}

fn valid_collections(data: &TrackLimitTelemetry) -> bool {
    data.wheels.len() <= 4 && data.channels.len() <= 128 && data.wheels.iter().all(|w| w.channels.len() <= 128)
}

fn all_finite(data: &TrackLimitTelemetry) -> bool {
    let number = |v: &Option<f64>| v.is_none_or(|v| v.is_finite());
    let vector = |v: &Option<[f32; 3]>| v.is_none_or(|v| v.iter().all(|x| x.is_finite()));
    let channels = |c: &BTreeMap<String, f64>| c.values().all(|v| v.is_finite());
    data.observed_at_utc.is_finite()
        && [
            &data.source_time_seconds,
            &data.penalty_parameter,
            &data.limit_steps,
            &data.path_lateral_m,
            &data.track_edge_m,
            &data.ai_left_m,
            &data.ai_right_m,
            &data.geometry_left_m,
            &data.geometry_right_m,
            &data.geometry_lateral_m,
        ]
        .into_iter()
        .all(number)
        && data.body_size_m.as_ref().is_none_or(|v| v.iter().all(|x| x.is_finite()))
        && channels(&data.channels)
        && data.wheels.iter().all(|w| {
            [&w.contact_point, &w.position, &w.contact_normal, &w.outside_direction].into_iter().all(vector)
                && [&w.width_m, &w.radius_m, &w.surface_grip].into_iter().all(number)
                && channels(&w.channels)
        })
}

/// Arrays and objects nested deeper than the C# reader allows.
fn too_deep(text: &str) -> bool {
    let (mut depth, mut in_string, mut escaped) = (0usize, false, false);
    for c in text.bytes() {
        if in_string {
            match c {
                _ if escaped => escaped = false,
                b'\\' => escaped = true,
                b'"' => in_string = false,
                _ => {}
            }
            continue;
        }
        match c {
            b'"' => in_string = true,
            b'{' | b'[' => {
                depth += 1;
                if depth > MAX_DEPTH {
                    return true;
                }
            }
            b'}' | b']' => depth = depth.saturating_sub(1),
            _ => {}
        }
    }
    false
}

/// Seconds since the Unix epoch as .NET writes a UTC `DateTime`; 0 is a time that was never set. `None` outside the
/// years a `DateTime` holds.
fn date_time_text(unix_seconds: f64) -> Option<String> {
    if unix_seconds == 0.0 {
        return Some(NO_DATE_TIME.to_owned());
    }
    // 0001-01-01 to 9999-12-31, in seconds from 1970
    if !(-62_135_596_800.0..253_402_300_800.0).contains(&unix_seconds) {
        return None;
    }
    let mut whole = unix_seconds.floor();
    let mut ticks = ((unix_seconds - whole) * 1e7).round();
    if ticks >= 1e7 {
        whole += 1.0;
        ticks = 0.0;
    }
    Some(utc_iso(whole as i64, ticks as u32))
}

/// A .NET `DateTime` in JSON as seconds since the Unix epoch; a time that was never set is 0. A time without a zone
/// counts as UTC, which is what the recorder writes.
fn date_time_seconds(text: &str) -> Option<f64> {
    let never_set = text.strip_prefix(NO_DATE_TIME).is_some_and(|rest| {
        let rest = rest.strip_prefix('.').map_or(rest, |fraction| fraction.trim_start_matches('0'));
        rest.is_empty() || rest == "Z"
    });
    if never_set {
        Some(0.0)
    } else {
        parse_utc_iso(text)
    }
}

/// The C# `TrackLimitTelemetry` as `System.Text.Json` sees it. Text and lists are never null when written; read as
/// null they are told apart from missing (missing keeps the C# initialiser).
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct Wire {
    #[serde(skip_serializing_if = "Option::is_none")]
    source: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    source_version: Option<String>,
    observed_at_utc: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    source_time_seconds: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    source_sequence: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    track_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    layout_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    car_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    wheels_outside: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    allowed_tyres_out: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    penalties_enabled: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    lap_valid: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    joined_lap_validity_known: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    joined_previous_lap_valid: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    lap_cuts: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    last_lap_cuts: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    penalty_type: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    penalty_parameter: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    limit_steps: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    steps_per_penalty: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    steps_per_point: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    num_penalties: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    path_lateral_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    track_edge_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    ai_left_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    ai_right_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    body_size_m: Option<Vec<f32>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    geometry_source: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    geometry_kind: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    geometry_left_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    geometry_right_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    geometry_lateral_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    geometry_flag: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    wheels: Option<Vec<Option<WireWheel>>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    channels: Option<BTreeMap<String, f64>>,
}

impl Default for Wire {
    fn default() -> Self {
        let text = || Some(String::new());
        Wire {
            source: text(),
            source_version: text(),
            observed_at_utc: NO_DATE_TIME.to_owned(),
            source_time_seconds: None,
            source_sequence: None,
            track_id: text(),
            layout_id: text(),
            car_id: text(),
            wheels_outside: None,
            allowed_tyres_out: None,
            penalties_enabled: None,
            lap_valid: None,
            joined_lap_validity_known: None,
            joined_previous_lap_valid: None,
            lap_cuts: None,
            last_lap_cuts: None,
            penalty_type: None,
            penalty_parameter: None,
            limit_steps: None,
            steps_per_penalty: None,
            steps_per_point: None,
            num_penalties: None,
            path_lateral_m: None,
            track_edge_m: None,
            ai_left_m: None,
            ai_right_m: None,
            body_size_m: None,
            geometry_source: text(),
            geometry_kind: text(),
            geometry_left_m: None,
            geometry_right_m: None,
            geometry_lateral_m: None,
            geometry_flag: None,
            wheels: Some(Vec::new()),
            channels: Some(BTreeMap::new()),
        }
    }
}

/// The C# `WheelTrackTelemetry` as `System.Text.Json` sees it.
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct WireWheel {
    #[serde(skip_serializing_if = "Option::is_none")]
    contact_point: Option<Vec<f32>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    position: Option<Vec<f32>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    contact_normal: Option<Vec<f32>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    outside_direction: Option<Vec<f32>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    width_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    radius_m: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    surface_valid: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    surface_section: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    surface_origin: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    surface_type: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    surface_name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    surface_pitlane: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    surface_grip: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    contact_material_id1: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    contact_material_id2: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    in_contact: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    channels: Option<BTreeMap<String, f64>>,
}

impl Default for WireWheel {
    fn default() -> Self {
        WireWheel {
            contact_point: None,
            position: None,
            contact_normal: None,
            outside_direction: None,
            width_m: None,
            radius_m: None,
            surface_valid: None,
            surface_section: None,
            surface_origin: None,
            surface_type: None,
            surface_name: Some(String::new()),
            surface_pitlane: None,
            surface_grip: None,
            contact_material_id1: None,
            contact_material_id2: None,
            in_contact: None,
            channels: Some(BTreeMap::new()),
        }
    }
}

impl Wire {
    fn from_model(d: &TrackLimitTelemetry) -> Option<Wire> {
        let text = |s: &String| Some(s.clone());
        Some(Wire {
            source: text(&d.source),
            source_version: text(&d.source_version),
            observed_at_utc: date_time_text(d.observed_at_utc)?,
            source_time_seconds: d.source_time_seconds,
            source_sequence: d.source_sequence,
            track_id: text(&d.track_id),
            layout_id: text(&d.layout_id),
            car_id: text(&d.car_id),
            wheels_outside: d.wheels_outside,
            allowed_tyres_out: d.allowed_tyres_out,
            penalties_enabled: d.penalties_enabled,
            lap_valid: d.lap_valid,
            joined_lap_validity_known: d.joined_lap_validity_known,
            joined_previous_lap_valid: d.joined_previous_lap_valid,
            lap_cuts: d.lap_cuts,
            last_lap_cuts: d.last_lap_cuts,
            penalty_type: d.penalty_type,
            penalty_parameter: d.penalty_parameter,
            limit_steps: d.limit_steps,
            steps_per_penalty: d.steps_per_penalty,
            steps_per_point: d.steps_per_point,
            num_penalties: d.num_penalties,
            path_lateral_m: d.path_lateral_m,
            track_edge_m: d.track_edge_m,
            ai_left_m: d.ai_left_m,
            ai_right_m: d.ai_right_m,
            body_size_m: d.body_size_m.clone(),
            geometry_source: text(&d.geometry_source),
            geometry_kind: text(&d.geometry_kind),
            geometry_left_m: d.geometry_left_m,
            geometry_right_m: d.geometry_right_m,
            geometry_lateral_m: d.geometry_lateral_m,
            geometry_flag: d.geometry_flag,
            wheels: Some(d.wheels.iter().map(|w| Some(WireWheel::from_model(w))).collect()),
            channels: Some(d.channels.clone()),
        })
    }

    /// `None` where the C# refuses the object: a list that is null, or a wheel that is.
    fn into_model(self) -> Option<TrackLimitTelemetry> {
        let wheels = self.wheels?.into_iter().map(|w| w?.into_model()).collect::<Option<Vec<_>>>()?;
        Some(TrackLimitTelemetry {
            source: self.source.unwrap_or_default(),
            source_version: self.source_version.unwrap_or_default(),
            observed_at_utc: date_time_seconds(&self.observed_at_utc)?,
            source_time_seconds: self.source_time_seconds,
            source_sequence: self.source_sequence,
            track_id: self.track_id.unwrap_or_default(),
            layout_id: self.layout_id.unwrap_or_default(),
            car_id: self.car_id.unwrap_or_default(),
            wheels_outside: self.wheels_outside,
            allowed_tyres_out: self.allowed_tyres_out,
            penalties_enabled: self.penalties_enabled,
            lap_valid: self.lap_valid,
            joined_lap_validity_known: self.joined_lap_validity_known,
            joined_previous_lap_valid: self.joined_previous_lap_valid,
            lap_cuts: self.lap_cuts,
            last_lap_cuts: self.last_lap_cuts,
            penalty_type: self.penalty_type,
            penalty_parameter: self.penalty_parameter,
            limit_steps: self.limit_steps,
            steps_per_penalty: self.steps_per_penalty,
            steps_per_point: self.steps_per_point,
            num_penalties: self.num_penalties,
            path_lateral_m: self.path_lateral_m,
            track_edge_m: self.track_edge_m,
            ai_left_m: self.ai_left_m,
            ai_right_m: self.ai_right_m,
            body_size_m: self.body_size_m,
            geometry_source: self.geometry_source.unwrap_or_default(),
            geometry_kind: self.geometry_kind.unwrap_or_default(),
            geometry_left_m: self.geometry_left_m,
            geometry_right_m: self.geometry_right_m,
            geometry_lateral_m: self.geometry_lateral_m,
            geometry_flag: self.geometry_flag,
            wheels,
            channels: self.channels?,
        })
    }
}

impl WireWheel {
    fn from_model(w: &WheelTrackTelemetry) -> WireWheel {
        let vector = |v: &Option<[f32; 3]>| v.map(|v| v.to_vec());
        WireWheel {
            contact_point: vector(&w.contact_point),
            position: vector(&w.position),
            contact_normal: vector(&w.contact_normal),
            outside_direction: vector(&w.outside_direction),
            width_m: w.width_m,
            radius_m: w.radius_m,
            surface_valid: w.surface_valid,
            surface_section: w.surface_section,
            surface_origin: w.surface_origin,
            surface_type: w.surface_type,
            surface_name: Some(w.surface_name.clone()),
            surface_pitlane: w.surface_pitlane,
            surface_grip: w.surface_grip,
            contact_material_id1: w.contact_material_id1,
            contact_material_id2: w.contact_material_id2,
            in_contact: w.in_contact,
            channels: Some(w.channels.clone()),
        }
    }

    fn into_model(self) -> Option<WheelTrackTelemetry> {
        // A vector that is there has three numbers.
        let vector = |v: Option<Vec<f32>>| -> Option<Option<[f32; 3]>> {
            match v {
                None => Some(None),
                Some(v) => <[f32; 3]>::try_from(v).ok().map(Some),
            }
        };
        Some(WheelTrackTelemetry {
            contact_point: vector(self.contact_point)?,
            position: vector(self.position)?,
            contact_normal: vector(self.contact_normal)?,
            outside_direction: vector(self.outside_direction)?,
            width_m: self.width_m,
            radius_m: self.radius_m,
            surface_valid: self.surface_valid,
            surface_section: self.surface_section,
            surface_origin: self.surface_origin,
            surface_type: self.surface_type,
            surface_name: self.surface_name.unwrap_or_default(),
            surface_pitlane: self.surface_pitlane,
            surface_grip: self.surface_grip,
            contact_material_id1: self.contact_material_id1,
            contact_material_id2: self.contact_material_id2,
            in_contact: self.in_contact,
            channels: self.channels?,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    type Codec = TrackLimitTelemetryCodec;

    fn full() -> TrackLimitTelemetry {
        let wheel = |n: f32| WheelTrackTelemetry {
            contact_point: Some([n, 0.5, -2.25]),
            position: Some([1.0, 2.0, 3.0]),
            contact_normal: Some([0.0, 1.0, 0.0]),
            outside_direction: None,
            width_m: Some(0.305),
            radius_m: Some(0.34),
            surface_valid: Some(n < 2.0),
            surface_section: Some(3),
            surface_origin: None,
            surface_type: Some(0),
            surface_name: "GRASS".into(),
            surface_pitlane: Some(false),
            surface_grip: Some(0.6),
            contact_material_id1: Some(12),
            contact_material_id2: None,
            in_contact: Some(true),
            channels: BTreeMap::from([("slip".to_string(), 0.125)]),
        };
        TrackLimitTelemetry {
            source: "AC.CSP".into(),
            source_version: "0.2.3".into(),
            observed_at_utc: 1_700_000_000.5,
            source_time_seconds: Some(12.25),
            source_sequence: Some(9_000_000_000),
            track_id: "ks_nürburgring".into(),
            layout_id: "gp".into(),
            car_id: "bmw_m3_e30".into(),
            wheels_outside: Some(2),
            allowed_tyres_out: Some(4),
            penalties_enabled: Some(true),
            lap_valid: Some(false),
            joined_lap_validity_known: Some(true),
            joined_previous_lap_valid: None,
            lap_cuts: Some(1),
            last_lap_cuts: Some(0),
            penalty_type: None,
            penalty_parameter: Some(1e-5),
            limit_steps: Some(2.0),
            steps_per_penalty: Some(3),
            steps_per_point: None,
            num_penalties: Some(0),
            path_lateral_m: Some(-3.75),
            track_edge_m: Some(5.5),
            ai_left_m: Some(4.0),
            ai_right_m: Some(4.5),
            body_size_m: Some(vec![1.75, 4.25]),
            geometry_source: "fast_lane.ai".into(),
            geometry_kind: "ai-corridor".into(),
            geometry_left_m: Some(4.0),
            geometry_right_m: Some(4.5),
            geometry_lateral_m: Some(-3.75),
            geometry_flag: Some(1),
            wheels: vec![wheel(1.0), wheel(2.0)],
            channels: BTreeMap::from([("b".to_string(), 2.0), ("a".to_string(), -0.5)]),
        }
    }

    // Expected: what `JsonSerializer.Serialize` with `WhenWritingNull` makes of the C# class (property names and
    // order of TrackLimitTelemetry.cs, a default DateTime, numbers and escapes as .NET writes them).
    #[test]
    fn the_wire_format_is_the_csharps() {
        assert_eq!(
            Codec::serialize(Some(&TrackLimitTelemetry::default())).unwrap(),
            r#"{"Source":"","SourceVersion":"","ObservedAtUtc":"0001-01-01T00:00:00","TrackId":"","LayoutId":"","CarId":"","GeometrySource":"","GeometryKind":"","Wheels":[],"Channels":{}}"#
        );
        let data = TrackLimitTelemetry {
            source: "BeamNG.PCB3".into(),
            observed_at_utc: 1_700_000_000.5,
            source_sequence: Some(77),
            track_id: "Zoë <1>".into(),
            lap_valid: Some(true),
            penalty_parameter: Some(1e-5),
            path_lateral_m: Some(2.0),
            body_size_m: Some(vec![1.5, 4.0]),
            wheels: vec![WheelTrackTelemetry { contact_point: Some([1.0, 2.5, -3.0]), surface_valid: Some(false), ..Default::default() }],
            channels: BTreeMap::from([("isOnRoad".to_string(), 1.0)]),
            ..Default::default()
        };
        assert_eq!(
            Codec::serialize(Some(&data)).unwrap(),
            concat!(
                r#"{"Source":"BeamNG.PCB3","SourceVersion":"","ObservedAtUtc":"2023-11-14T22:13:20.5Z","SourceSequence":77,"#,
                r#""TrackId":"Zo\u00EB \u003C1\u003E","LayoutId":"","CarId":"","LapValid":true,"PenaltyParameter":1E-05,"#,
                r#""PathLateralM":2,"BodySizeM":[1.5,4],"GeometrySource":"","GeometryKind":"","#,
                r#""Wheels":[{"ContactPoint":[1,2.5,-3],"SurfaceValid":false,"SurfaceName":"","Channels":{}}],"#,
                r#""Channels":{"isOnRoad":1}}"#
            )
        );
    }

    #[test]
    fn what_is_written_reads_back_the_same() {
        for data in [TrackLimitTelemetry::default(), full()] {
            let text = Codec::serialize(Some(&data)).unwrap();
            let back = Codec::deserialize(Some(&text)).unwrap();
            assert_eq!(back, data);
            assert_eq!(Codec::serialize(Some(&back)).unwrap(), text);
        }
        // The wall clock of a frame comes back to the tick (100 ns) .NET keeps.
        let now = TrackLimitTelemetry { observed_at_utc: 1_794_593_820.123_456_7, ..Default::default() };
        let text = Codec::serialize(Some(&now)).unwrap();
        assert!(text.contains(r#""ObservedAtUtc":"2026-11-13T18:17:00.1234567Z""#) || text.contains("18:17:00.1234"), "{text}");
        let back = Codec::deserialize(Some(&text)).unwrap();
        assert!((back.observed_at_utc - now.observed_at_utc).abs() < 1e-6);
    }

    #[test]
    fn text_from_the_csharp_app_reads() {
        // Unknown properties are skipped, a missing one keeps its default, a time with an offset is moved to UTC.
        let text = r#" {"Source":"LMU","ObservedAtUtc":"2026-11-13T19:17:00.25+01:00","WheelsOutside":4,"Future":{"a":[1,2]},
            "Wheels":[{"SurfaceName":"KERB","Position":[1,2,3],"Channels":{"mTerrainName":3}},{}],"Channels":{"x":1e2}} "#;
        let data = Codec::deserialize(Some(text)).unwrap();
        assert_eq!((data.source.as_str(), data.wheels_outside, data.observed_at_utc), ("LMU", Some(4), 1_794_593_820.25));
        assert_eq!(data.wheels.len(), 2);
        assert_eq!((data.wheels[0].surface_name.as_str(), data.wheels[0].position), ("KERB", Some([1.0, 2.0, 3.0])));
        assert_eq!(data.wheels[0].channels["mTerrainName"], 3.0);
        assert_eq!(data.wheels[1], WheelTrackTelemetry::default());
        assert_eq!(data.channels["x"], 100.0);
        // Text that is null is empty text here; a time without a zone is taken as UTC.
        let nulls = Codec::deserialize(Some(r#"{"Source":null,"ObservedAtUtc":"2023-11-14T22:13:20","LapCuts":null}"#)).unwrap();
        assert_eq!((nulls.source.as_str(), nulls.observed_at_utc, nulls.lap_cuts), ("", 1_700_000_000.0, None));
    }

    #[test]
    fn what_is_not_valid_is_unknown_and_never_an_error() {
        assert_eq!(Codec::serialize(None), None);
        let with = |change: &dyn Fn(&mut TrackLimitTelemetry)| {
            let mut data = full();
            change(&mut data);
            Codec::serialize(Some(&data))
        };
        assert!(with(&|_| {}).is_some());
        // Non-finite numbers, anywhere
        assert_eq!(with(&|d| d.path_lateral_m = Some(f64::NAN)), None);
        assert_eq!(with(&|d| d.body_size_m = Some(vec![1.0, f32::INFINITY])), None);
        assert_eq!(with(&|d| d.wheels[1].contact_normal = Some([0.0, f32::NAN, 0.0])), None);
        assert_eq!(with(&|d| d.wheels[0].surface_grip = Some(f64::NEG_INFINITY)), None);
        assert_eq!(with(&|d| d.channels = BTreeMap::from([("bad".to_string(), f64::NAN)])), None);
        assert_eq!(with(&|d| d.wheels[0].channels = BTreeMap::from([("bad".to_string(), f64::INFINITY)])), None);
        assert_eq!(with(&|d| d.observed_at_utc = f64::NAN), None);
        // More wheels than a car has, more channels than a source has
        assert!(with(&|d| d.wheels = vec![WheelTrackTelemetry::default(); 4]).is_some());
        assert_eq!(with(&|d| d.wheels = vec![WheelTrackTelemetry::default(); 5]), None);
        let many = |n: usize| (0..n).map(|i| (format!("c{i}"), i as f64)).collect::<BTreeMap<_, _>>();
        assert!(with(&|d| d.channels = many(128)).is_some());
        assert_eq!(with(&|d| d.channels = many(129)), None);
        assert_eq!(with(&|d| d.wheels[0].channels = many(129)), None);
        // Too long
        assert_eq!(with(&|d| d.track_id = "x".repeat(MAX_LENGTH)), None);

        for text in [
            None,
            Some(""),
            Some("  \r\n"),
            Some("null"),
            Some("[]"),
            Some("{"),
            Some(r#"{"Source":"x",}"#),
            Some(r#"{"PathLateralM":1e999}"#),
            Some(r#"{"BodySizeM":[1e39]}"#),
            Some(r#"{"Channels":{"x":1e999}}"#),
            Some(r#"{"WheelsOutside":1.5}"#),
            Some(r#"{"WheelsOutside":"2"}"#),
            Some(r#"{"LapValid":1}"#),
            Some(r#"{"Wheels":null}"#),
            Some(r#"{"Wheels":[null]}"#),
            Some(r#"{"Wheels":[{},{},{},{},{}]}"#),
            Some(r#"{"Wheels":[{"Channels":null}]}"#),
            Some(r#"{"Wheels":[{"Position":[1,2]}]}"#),
            Some(r#"{"Channels":null}"#),
            Some(r#"{"ObservedAtUtc":"yesterday"}"#),
            Some(r#"{"ObservedAtUtc":"2026-02-30T00:00:00Z"}"#),
        ] {
            assert_eq!(Codec::deserialize(text), None, "{text:?}");
        }
        let long = format!(r#"{{"TrackId":"{}"}}"#, "x".repeat(MAX_LENGTH));
        assert_eq!(Codec::deserialize(Some(&long)), None);
        // Nested deeper than the reader allows, also in a property nobody reads
        let nested = |depth: usize| format!(r#"{{"Future":{}1{}}}"#, "[".repeat(depth), "]".repeat(depth));
        assert!(Codec::deserialize(Some(&nested(MAX_DEPTH - 1))).is_some());
        assert_eq!(Codec::deserialize(Some(&nested(MAX_DEPTH))), None);
    }

    #[test]
    fn dates_as_dotnet_writes_and_reads_them() {
        assert_eq!(date_time_text(0.0).unwrap(), "0001-01-01T00:00:00");
        assert_eq!(date_time_text(1_700_000_000.0).unwrap(), "2023-11-14T22:13:20Z");
        assert_eq!(date_time_text(1_700_000_000.25).unwrap(), "2023-11-14T22:13:20.25Z");
        assert_eq!(date_time_text(1e18), None);
        for (text, seconds) in [
            ("0001-01-01T00:00:00", Some(0.0)),
            ("0001-01-01T00:00:00Z", Some(0.0)),
            ("1970-01-01T00:00:00Z", Some(0.0)),
            ("1970-01-01T00:00:01.5Z", Some(1.5)),
            ("2023-11-14T22:13:20.2500000Z", Some(1_700_000_000.25)),
            ("2023-11-14T23:13:20+01:00", Some(1_700_000_000.0)),
            ("2023-11-14T17:13:20-05:00", Some(1_700_000_000.0)),
            ("0001-01-01T00:00:00.0000000", Some(0.0)),
            ("2023-02-29T00:00:00Z", None),
            ("", None),
        ] {
            assert_eq!(date_time_seconds(text), seconds, "{text}");
        }
    }
}
