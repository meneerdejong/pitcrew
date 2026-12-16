//! Port of `SharedMemory/AcReplayFieldMessage.cs`: the optional PCA1-RF1 extension ("rf") of PitCrew's CSP app.

use super::ac_pages::{eq_ignore_case, utf16_len};
use super::ac_track_limit::normalize_id;
use crate::models::{GameState, ParticipantData, PitMode, RaceState, ReplayTelemetry, SessionState, TelemetryData};
use serde_json::Value;
use std::collections::HashSet;

/// A bounded, named CSP scoring snapshot. It never carries player physics, driver intent or inferred results.
#[derive(Debug, Clone, PartialEq)]
pub struct AcReplayFieldSnapshot {
    pub track: String,
    pub layout: String,
    pub session_index: i32,
    pub session: SessionState,
    pub paused: bool,
    pub started: Option<bool>,
    pub track_length: Option<f32>,
    /// -1 when the app names no focused car.
    pub focus_index: i32,
    pub cars: Vec<AcReplayFieldCar>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AcReplayFieldCar {
    pub index: i32,
    pub model: String,
    pub name: String,
    pub rank: i32,
    pub laps: i32,
    pub spline: f32,
    pub speed_kmh: f32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub in_pit: Option<bool>,
}

pub const MAX_CARS: usize = 128;

/// The optional PCA1-RF1 extension. Explicit native replay status and canonical track/layout IDs are required.
pub fn try_parse(root: &Value) -> Option<AcReplayFieldSnapshot> {
    let rf = root.as_object()?.get("rf").filter(|rf| rf.is_object())?;
    if integer(rf, "v") != Some(1) || boolean(rf, "replay") != Some(true) {
        return None;
    }
    let paused = boolean(rf, "paused")?;
    let track = text(rf, "track", 160).filter(|track| !track.is_empty())?;
    let layout = text(rf, "layout", 160)?;
    let session_index = integer(rf, "sessionIndex").filter(|index| (0..=1000).contains(index))?;
    let cars = rf.get("cars").and_then(Value::as_array).filter(|cars| cars.len() <= MAX_CARS)?;
    let length = number(rf, "trackLength").filter(|length| (100.0..=100000.0).contains(length));
    let focus = integer(rf, "focus").filter(|focus| (0..MAX_CARS as i32).contains(focus)).unwrap_or(-1);
    let session = match text(rf, "session", 16).as_deref() {
        Some("race") => SessionState::Race,
        Some("qualify") => SessionState::Qualify,
        Some("practice") => SessionState::Practice,
        Some("timeattack") => SessionState::TimeAttack,
        _ => SessionState::Invalid,
    };
    let mut result = Vec::new();
    let mut indices = HashSet::new();
    let mut names = HashSet::new();
    for car in cars {
        if !car.is_object() || boolean(car, "active") != Some(true) || boolean(car, "connected") == Some(false) {
            continue;
        }
        let read = (|| {
            let index = integer(car, "i").filter(|index| (0..MAX_CARS as i32).contains(index))?;
            let model = text(car, "id", 160).filter(|model| !model.is_empty())?;
            let name = text(car, "name", 160).filter(|name| !name.is_empty())?;
            let rank = integer(car, "rank").filter(|rank| (1..=MAX_CARS as i32).contains(rank))?;
            let laps = integer(car, "laps").filter(|laps| (0..=100000).contains(laps))?;
            let spline = number(car, "spline").filter(|spline| (0.0..=1.0).contains(spline))?;
            let speed = number(car, "speedKmh").filter(|speed| (0.0..=1000.0).contains(speed))?;
            let world = vector(car, "world")?;
            Some((index, model, name, rank, laps, spline, speed, world))
        })();
        let Some((index, model, name, rank, laps, spline, speed_kmh, world)) = read else { continue };
        // ParticipantTracker is keyed by names. Ambiguous names must not silently combine separate physical cars.
        if !indices.insert(index) || !names.insert(name.clone()) {
            return None;
        }
        result.push(AcReplayFieldCar {
            index,
            model,
            name,
            rank,
            laps,
            spline,
            speed_kmh,
            x: world[0],
            y: world[1],
            z: world[2],
            in_pit: boolean(car, "pit"),
        });
    }
    Some(AcReplayFieldSnapshot {
        track,
        layout,
        session_index,
        session,
        paused,
        started: boolean(rf, "started"),
        track_length: length,
        focus_index: focus,
        cars: result,
    })
}

/// The same native id: trimmed, without case.
pub(crate) fn same_id(left: &str, right: &str) -> bool {
    eq_ignore_case(normalize_id(left), normalize_id(right))
}

/// A track length a frame can be trusted on: a number between 100 m and 100 km.
pub(crate) fn sane_length(length: f32) -> bool {
    length.is_finite() && (100.0..=100000.0).contains(&length)
}

/// Joins the replay field to the same native track/layout. Original player physics is preserved and unqualified.
pub fn try_apply(snapshot: &AcReplayFieldSnapshot, frame: &mut TelemetryData) -> bool {
    if !matches!(frame.game_state, GameState::IngameReplay | GameState::FrontEndReplay | GameState::IngamePaused)
        && frame.replay.as_ref().and_then(|replay| replay.active) != Some(true)
    {
        return false;
    }
    if frame.track_name.trim().is_empty() || !same_id(&frame.track_name, &snapshot.track) || !same_id(&frame.track_variation, &snapshot.layout)
    {
        return false;
    }
    let length = if sane_length(frame.track_length) { frame.track_length } else { snapshot.track_length.unwrap_or(0.0) };
    if let Some(source_length) = snapshot.track_length {
        if length > 0.0 && (source_length - length).abs() > 10.0 {
            return false;
        }
    }
    frame.track_length = length;
    if snapshot.session != SessionState::Invalid {
        frame.session_state = snapshot.session;
    }
    let started = snapshot.started == Some(true);
    if frame.session_state == SessionState::Race {
        frame.race_state = if started { RaceState::Racing } else { RaceState::NotStarted };
    }
    frame.game_state = if snapshot.paused { GameState::IngamePaused } else { GameState::IngameReplay };
    // Presence and rank do not establish whether an individual car has finished or retired.
    let race_state = if frame.session_state == SessionState::Race && started { RaceState::Racing } else { RaceState::NotStarted };
    frame.participants = snapshot
        .cars
        .iter()
        .map(|car| ParticipantData {
            vehicle_id: format!("AC:{}:{}", car.index, car.model),
            name: car.name.clone(),
            car_name: car.model.clone(),
            is_active: true,
            race_position: car.rank,
            laps_completed: car.laps,
            current_lap: car.laps + 1,
            current_lap_distance: if length > 0.0 { car.spline * length } else { -1.0 },
            speed: car.speed_kmh / 3.6,
            world_position: [car.x, car.y, car.z],
            pit_mode: if car.in_pit == Some(true) { PitMode::InPit } else { PitMode::None },
            race_state,
            ..Default::default()
        })
        .collect();
    frame.num_participants = frame.participants.len() as i32;
    let focused = snapshot.cars.iter().find(|car| car.index == snapshot.focus_index);
    frame.replay = Some(ReplayTelemetry {
        active: Some(true),
        timeline_id: format!("AC.CSP:{}|{}|{}", snapshot.track, snapshot.layout, snapshot.session_index),
        focus_id: focused.map(|car| format!("AC:{}:{}", car.index, car.model)).unwrap_or_default(),
        focus_world_position: focused.map(|car| [car.x, car.y, car.z]),
        focus_distance_meters: focused
            .filter(|_| length > 0.0)
            .map(|car| car.laps as f64 * length as f64 + (car.spline * length) as f64),
        field_available: frame.participants.len() >= 2 && length > 0.0,
        vehicle_telemetry_available: false,
        inputs_available: false,
        wheel_telemetry_available: false,
        race_clock_available: false,
        ..frame.replay.take().unwrap_or_default()
    });
    true
}

/// A whole number written without a fraction or an exponent that fits an int.
pub(crate) fn integer(value: &Value, key: &str) -> Option<i32> {
    value.get(key)?.as_i64().and_then(|number| i32::try_from(number).ok())
}

/// A number that is one, as a float.
pub(crate) fn number(value: &Value, key: &str) -> Option<f32> {
    value.get(key)?.as_f64().map(|number| number as f32).filter(|number| number.is_finite())
}

pub(crate) fn boolean(value: &Value, key: &str) -> Option<bool> {
    value.get(key)?.as_bool()
}

/// A trimmed text of at most `max` characters without control characters.
pub(crate) fn text(value: &Value, key: &str, max: usize) -> Option<String> {
    let text = value.get(key)?.as_str()?.trim();
    (utf16_len(text) <= max && !text.chars().any(char::is_control)).then(|| text.to_owned())
}

/// Three numbers, each within ten thousand kilometres of the origin.
pub(crate) fn vector(value: &Value, key: &str) -> Option<[f32; 3]> {
    let vector = value.get(key)?.as_array().filter(|vector| vector.len() == 3)?;
    let mut numbers = [0.0f32; 3];
    for (slot, element) in numbers.iter_mut().zip(vector) {
        let number = element.as_f64()? as f32;
        if !number.is_finite() || number.abs() > 10_000_000.0 {
            return None;
        }
        *slot = number;
    }
    Some(numbers)
}

#[cfg(test)]
pub(crate) mod test_messages {
    use serde_json::{json, Value};

    pub fn car(index: i32, name: &str, rank: i32, spline: f64, world: [f64; 3]) -> Value {
        json!({"i": index, "active": true, "connected": true, "id": "ks_ferrari_488_gt3", "name": name, "rank": rank,
               "laps": 3, "spline": spline, "speedKmh": 180.0, "world": world, "pit": false})
    }

    pub fn replay_field() -> Value {
        json!({
            "m": "PCA1",
            "rf": {
                "v": 1, "replay": true, "paused": false, "track": "ks_vallelunga", "layout": "extended_circuit",
                "sessionIndex": 2, "session": "race", "started": true, "trackLength": 4085.0, "focus": 1,
                "cars": [car(0, "Andre", 2, 0.25, [10.0, 1.0, 20.0]), car(1, "Pete", 1, 0.5, [30.0, 2.0, 40.0])]
            }
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn replay_frame() -> TelemetryData {
        TelemetryData {
            game_state: GameState::IngameReplay,
            track_name: "KS_Vallelunga".to_owned(),
            track_variation: "extended_circuit".to_owned(),
            track_length: 4085.0,
            replay: Some(ReplayTelemetry { active: Some(true), playback_speed: Some(2.0), ..Default::default() }),
            ..Default::default()
        }
    }

    #[test]
    fn a_replay_field_is_read_car_by_car() {
        let snapshot = try_parse(&test_messages::replay_field()).unwrap();
        assert_eq!((snapshot.track.as_str(), snapshot.layout.as_str(), snapshot.session_index), ("ks_vallelunga", "extended_circuit", 2));
        assert_eq!((snapshot.session, snapshot.paused, snapshot.started), (SessionState::Race, false, Some(true)));
        assert_eq!((snapshot.track_length, snapshot.focus_index, snapshot.cars.len()), (Some(4085.0), 1, 2));
        assert_eq!(
            snapshot.cars[1],
            AcReplayFieldCar {
                index: 1,
                model: "ks_ferrari_488_gt3".into(),
                name: "Pete".into(),
                rank: 1,
                laps: 3,
                spline: 0.5,
                speed_kmh: 180.0,
                x: 30.0,
                y: 2.0,
                z: 40.0,
                in_pit: Some(false)
            }
        );
    }

    #[test]
    fn only_an_explicit_replay_with_its_ids_is_taken() {
        let good = test_messages::replay_field();
        let with = |change: &dyn Fn(&mut Value)| {
            let mut message = good.clone();
            change(&mut message);
            try_parse(&message)
        };
        assert!(with(&|m| m["rf"]["v"] = 2.into()).is_none());
        assert!(with(&|m| m["rf"]["replay"] = false.into()).is_none());
        assert!(with(&|m| m["rf"]["paused"] = Value::Null).is_none());
        assert!(with(&|m| m["rf"]["track"] = " ".into()).is_none());
        assert!(with(&|m| m["rf"]["layout"] = Value::Null).is_none());
        assert!(with(&|m| m["rf"]["sessionIndex"] = 1001.into()).is_none());
        assert!(with(&|m| m["rf"]["cars"] = "none".into()).is_none());
        assert!(with(&|m| m["rf"]["cars"] = Value::Array(vec![Value::Null; MAX_CARS + 1])).is_none());
        assert!(try_parse(&json!([1, 2])).is_none());
        assert!(try_parse(&json!({"m": "PCA1"})).is_none());

        // What is optional falls back: no length, no focus, an unknown session.
        let loose = with(&|m| {
            m["rf"]["trackLength"] = 50.into();
            m["rf"]["focus"] = 500.into();
            m["rf"]["session"] = "drift".into();
            m["rf"]["layout"] = "".into();
        })
        .unwrap();
        assert_eq!((loose.track_length, loose.focus_index, loose.session, loose.layout.as_str()), (None, -1, SessionState::Invalid, ""));
    }

    #[test]
    fn a_car_that_does_not_read_is_left_out_and_two_with_one_name_refuse_the_field() {
        let mut message = test_messages::replay_field();
        let cars = message["rf"]["cars"].as_array_mut().unwrap();
        // Not active, disconnected, no name, a rank of 0, a place outside the lap, a position that is none.
        let mut odd = test_messages::car(2, "Rob", 3, 0.1, [0.0, 0.0, 0.0]);
        odd["active"] = false.into();
        cars.push(odd);
        let mut odd = test_messages::car(3, "Rob", 3, 0.1, [0.0, 0.0, 0.0]);
        odd["connected"] = false.into();
        cars.push(odd);
        cars.push(test_messages::car(4, "", 3, 0.1, [0.0, 0.0, 0.0]));
        cars.push(test_messages::car(5, "Rob", 0, 0.1, [0.0, 0.0, 0.0]));
        cars.push(test_messages::car(6, "Rob", 3, 1.5, [0.0, 0.0, 0.0]));
        cars.push(test_messages::car(7, "Rob", 3, 0.1, [0.0, 2e7, 0.0]));
        cars.push(json!("no car"));
        let snapshot = try_parse(&message).unwrap();
        assert_eq!(snapshot.cars.iter().map(|car| car.index).collect::<Vec<_>>(), [0, 1]);

        // Two cars with one name, or one index twice: no field at all.
        let mut twice = test_messages::replay_field();
        twice["rf"]["cars"].as_array_mut().unwrap().push(test_messages::car(2, "Pete", 3, 0.1, [0.0, 0.0, 0.0]));
        assert!(try_parse(&twice).is_none());
        let mut twice = test_messages::replay_field();
        twice["rf"]["cars"].as_array_mut().unwrap().push(test_messages::car(1, "Rob", 3, 0.1, [0.0, 0.0, 0.0]));
        assert!(try_parse(&twice).is_none());
    }

    #[test]
    fn the_field_joins_a_replay_of_the_same_track() {
        let snapshot = try_parse(&test_messages::replay_field()).unwrap();
        let mut frame = replay_frame();
        assert!(try_apply(&snapshot, &mut frame));
        assert_eq!((frame.game_state, frame.session_state, frame.race_state, frame.num_participants), (GameState::IngameReplay, SessionState::Race, RaceState::Racing, 2));
        let pete = &frame.participants[1];
        assert_eq!((pete.vehicle_id.as_str(), pete.name.as_str(), pete.car_name.as_str()), ("AC:1:ks_ferrari_488_gt3", "Pete", "ks_ferrari_488_gt3"));
        assert_eq!((pete.race_position, pete.laps_completed, pete.current_lap, pete.current_lap_distance), (1, 3, 4, 2042.5));
        assert_eq!((pete.speed, pete.world_position, pete.pit_mode, pete.race_state), (50.0, [30.0, 2.0, 40.0], PitMode::None, RaceState::Racing));
        assert!(pete.is_active);
        let replay = frame.replay.unwrap();
        assert_eq!((replay.active, replay.timeline_id.as_str()), (Some(true), "AC.CSP:ks_vallelunga|extended_circuit|2"));
        assert_eq!((replay.focus_id.as_str(), replay.focus_world_position), ("AC:1:ks_ferrari_488_gt3", Some([30.0, 2.0, 40.0])));
        assert_eq!(replay.focus_distance_meters, Some(3.0 * 4085.0 + 2042.5));
        assert!(replay.field_available && !replay.race_clock_available);
        // What the reader knew of the replay stays.
        assert_eq!(replay.playback_speed, Some(2.0));
    }

    #[test]
    fn another_track_a_live_frame_or_another_length_is_refused() {
        let snapshot = try_parse(&test_messages::replay_field()).unwrap();
        let mut live = replay_frame();
        live.game_state = GameState::IngamePlaying;
        live.replay = Some(ReplayTelemetry { active: Some(false), ..Default::default() });
        assert!(!try_apply(&snapshot, &mut live));
        live.replay = None;
        assert!(!try_apply(&snapshot, &mut live));

        let mut other = replay_frame();
        other.track_name = "ks_brands_hatch".to_owned();
        assert!(!try_apply(&snapshot, &mut other));
        let mut other = replay_frame();
        other.track_variation = "club_circuit".to_owned();
        assert!(!try_apply(&snapshot, &mut other));
        let mut other = replay_frame();
        other.track_name = "  ".to_owned();
        assert!(!try_apply(&snapshot, &mut other));
        let mut other = replay_frame();
        other.track_length = 4100.0;
        assert!(!try_apply(&snapshot, &mut other));
        assert!(other.participants.is_empty());

        // A frame without a length takes the app's; a paused replay before the start.
        let mut paused = test_messages::replay_field();
        paused["rf"]["paused"] = true.into();
        paused["rf"]["started"] = false.into();
        paused["rf"]["focus"] = 9.into();
        let snapshot = try_parse(&paused).unwrap();
        let mut frame = replay_frame();
        frame.track_length = 0.0;
        frame.game_state = GameState::IngamePaused;
        frame.replay = None;
        assert!(try_apply(&snapshot, &mut frame));
        assert_eq!((frame.track_length, frame.game_state, frame.race_state), (4085.0, GameState::IngamePaused, RaceState::NotStarted));
        assert_eq!(frame.participants[0].race_state, RaceState::NotStarted);
        let replay = frame.replay.unwrap();
        assert_eq!((replay.focus_id.as_str(), replay.focus_world_position, replay.focus_distance_meters), ("", None, None));
    }

    #[test]
    fn the_json_readers_take_only_what_is_what_it_says() {
        let value = json!({"whole": 5, "real": 5.5, "big": 5000000000i64, "text": "  Spa \t", "bell": "a\u{7}", "flag": true,
                           "at": [1, 2.5, -3], "short": [1, 2], "far": [0, 0, 1e9], "mixed": [1, "2", 3]});
        assert_eq!((integer(&value, "whole"), integer(&value, "real"), integer(&value, "big"), integer(&value, "text")), (Some(5), None, None, None));
        assert_eq!((number(&value, "whole"), number(&value, "real"), number(&value, "flag")), (Some(5.0), Some(5.5), None));
        assert_eq!((boolean(&value, "flag"), boolean(&value, "whole"), boolean(&value, "absent")), (Some(true), None, None));
        assert_eq!((text(&value, "text", 160).as_deref(), text(&value, "text", 2), text(&value, "bell", 160), text(&value, "whole", 160)), (Some("Spa"), None, None, None));
        assert_eq!((vector(&value, "at"), vector(&value, "short"), vector(&value, "far"), vector(&value, "mixed")), (Some([1.0, 2.5, -3.0]), None, None, None));
    }
}
