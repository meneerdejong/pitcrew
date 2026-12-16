//! Port of `SharedMemory/AcLiveFieldMessage.cs`.
//!
//! The field while the player drives, from PitCrew's CSP app (PCA1-LF1, the "lf" part). Assetto Corsa's shared memory
//! knows the player's car only, so without this the spotter, the glow beside the car, the gaps on the HUD and Fred
//! see nobody else in AC ("Spotter: watching, 0 other cars", the owner's test of 11 November 2026). Car 0 is the
//! player's own car.

use super::ac_replay_field::{boolean, integer, number, same_id, sane_length, text, vector, MAX_CARS};
use crate::models::{CarPosition, GameState, ParticipantData, PitMode, TelemetryData};
use serde_json::Value;
use std::collections::HashSet;

#[derive(Debug, Clone, PartialEq)]
pub struct AcLiveFieldSnapshot {
    pub track: String,
    pub layout: String,
    pub started: Option<bool>,
    pub track_length: Option<f32>,
    pub cars: Vec<AcLiveFieldCar>,
    /// Every car has its own name, its place in the race and its place on the lap, so the field can be the game's
    /// participants; without that the cars are known by where they are only.
    pub named: bool,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AcLiveFieldCar {
    pub index: i32,
    pub model: String,
    pub name: String,
    pub rank: i32,
    pub laps: i32,
    pub spline: f32,
    pub speed: f32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    /// The car's speed over the ground in the world's axes (m/s), or `None` when the app did not give it.
    pub velocity: Option<[f32; 3]>,
    pub in_pit: Option<bool>,
    pub best_lap: f32,
    pub last_lap: f32,
}

/// A car is moved along its own velocity for no longer than this: the app sends 15 times a second.
pub const MAX_AHEAD_SECONDS: f32 = 0.25;

/// The player's car in the app's picture and in the game's shared memory are the same car at nearly the same moment.
/// Further apart than this (a jump to the pits between the two) and the picture is not of this frame.
pub const PLAYER_APART_METRES: f32 = 60.0;

/// Reads the optional "lf" part. A row that does not read is left out.
pub fn try_parse(root: &Value) -> Option<AcLiveFieldSnapshot> {
    let lf = root.as_object()?.get("lf").filter(|lf| lf.is_object())?;
    if integer(lf, "v") != Some(1) || boolean(lf, "replay") != Some(false) {
        return None;
    }
    let track = text(lf, "track", 160).filter(|track| !track.is_empty())?;
    let layout = text(lf, "layout", 160)?;
    let cars = lf.get("cars").and_then(Value::as_array).filter(|cars| cars.len() <= MAX_CARS)?;
    let length = number(lf, "trackLength").filter(|length| (100.0..=100000.0).contains(length));

    let mut result = Vec::new();
    let mut indices = HashSet::new();
    let mut names = HashSet::new();
    let mut named = true;
    for car in cars {
        if !car.is_object() || boolean(car, "active") != Some(true) || boolean(car, "connected") == Some(false) {
            continue;
        }
        let Some(index) = integer(car, "i").filter(|index| (0..MAX_CARS as i32).contains(index)) else { continue };
        let Some(world) = vector(car, "world") else { continue };
        if !indices.insert(index) {
            continue;
        }
        let model = text(car, "id", 160).unwrap_or_default();
        let name = text(car, "name", 160).unwrap_or_default();
        let rank = integer(car, "rank").filter(|rank| (1..=MAX_CARS as i32).contains(rank)).unwrap_or(0);
        let laps = integer(car, "laps").filter(|laps| (0..=100000).contains(laps)).unwrap_or(0);
        let spline = number(car, "spline").filter(|spline| (0.0..=1.0).contains(spline)).unwrap_or(-1.0);
        let velocity = vector(car, "vel").filter(|velocity| velocity.iter().all(|c| c.abs() < 200.0));
        let speed = match (number(car, "speedKmh").filter(|kmh| (0.0..=1000.0).contains(kmh)), velocity) {
            (Some(kmh), _) => kmh / 3.6,
            (None, Some(v)) => (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt(),
            (None, None) => 0.0,
        };
        // The participants are told apart by their names: two cars with one name can not be two participants
        if name.is_empty() || !names.insert(name.clone()) || rank == 0 || spline < 0.0 {
            named = false;
        }
        result.push(AcLiveFieldCar {
            index,
            model,
            name,
            rank,
            laps,
            spline,
            speed,
            x: world[0],
            y: world[1],
            z: world[2],
            velocity,
            in_pit: boolean(car, "pit"),
            best_lap: lap_seconds(car, "best"),
            last_lap: lap_seconds(car, "last"),
        });
    }
    if result.len() < 2 || !indices.contains(&0) {
        return None; // nobody else, or not the player's own car
    }
    Some(AcLiveFieldSnapshot { track, layout, started: boolean(lf, "started"), track_length: length, cars: result, named })
}

/// A lap time in seconds from the app's milliseconds; 0 when there is none (the game gives 0 or a huge number).
fn lap_seconds(car: &Value, key: &str) -> f32 {
    match number(car, key) {
        Some(ms) if ms > 1000.0 && ms < 3_600_000.0 => ms / 1000.0,
        _ => 0.0,
    }
}

/// Puts the field in a frame of live driving on the same track. The other cars are laid down relative to the player's
/// car as the app saw both at one moment, and moved along their own velocity for the `age_seconds` since: the frame's
/// own position (the game's shared memory) stays the player's. Nothing of the player's own car, the session or the
/// race state is changed.
pub fn try_apply(snapshot: &AcLiveFieldSnapshot, frame: &mut TelemetryData, age_seconds: f32) -> bool {
    if frame.game_state != GameState::IngamePlaying || frame.replay.as_ref().and_then(|replay| replay.active) == Some(true) {
        return false;
    }
    if frame.track_name.trim().is_empty() || !same_id(&frame.track_name, &snapshot.track) || !same_id(&frame.track_variation, &snapshot.layout)
    {
        return false;
    }
    let Some(me) = snapshot.cars.iter().find(|car| car.index == 0) else { return false };
    let here = frame.world_position;
    if !here.iter().all(|c| c.is_finite()) {
        return false;
    }
    let (apart_x, apart_y, apart_z) = (me.x - here[0], me.y - here[1], me.z - here[2]);
    if apart_x * apart_x + apart_y * apart_y + apart_z * apart_z > PLAYER_APART_METRES * PLAYER_APART_METRES {
        return false;
    }

    let ahead = if age_seconds.is_finite() { age_seconds.clamp(0.0, MAX_AHEAD_SECONDS) } else { 0.0 };
    let length = if sane_length(frame.track_length) { frame.track_length } else { snapshot.track_length.unwrap_or(0.0) };
    let place = |car: &AcLiveFieldCar| {
        let (mut x, mut y, mut z) = (car.x - me.x, car.y - me.y, car.z - me.z);
        if let (Some(theirs), Some(mine)) = (car.velocity, me.velocity) {
            x += (theirs[0] - mine[0]) * ahead;
            y += (theirs[1] - mine[1]) * ahead;
            z += (theirs[2] - mine[2]) * ahead;
        }
        [here[0] + x, here[1] + y, here[2] + z]
    };

    if !snapshot.named {
        // Known by where they are only: the sides and the glow work, the rest needs names
        frame.other_cars = snapshot
            .cars
            .iter()
            .filter(|car| car.index != 0)
            .map(|car| {
                let at = place(car);
                CarPosition { id: format!("AC:{}", car.index), x: at[0], y: at[1], z: at[2] }
            })
            .collect();
        return true;
    }
    let race_state = frame.race_state;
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
            current_lap_distance: if length > 0.0 {
                (car.spline + if car.index == 0 { 0.0 } else { car.speed * ahead / length }) % 1.0 * length
            } else {
                -1.0
            },
            speed: car.speed,
            world_position: if car.index == 0 { here } else { place(car) },
            pit_mode: if car.in_pit == Some(true) { PitMode::InPit } else { PitMode::None },
            fastest_lap_time: car.best_lap,
            last_lap_time: car.last_lap,
            race_state,
            ..Default::default()
        })
        .collect();
    frame.num_participants = frame.participants.len() as i32;
    frame.player_name = me.name.clone();
    true
}

#[cfg(test)]
pub(crate) mod test_messages {
    use serde_json::{json, Value};

    pub fn car(index: i32, name: &str, rank: i32, spline: f64, world: [f64; 3], vel: [f64; 3]) -> Value {
        json!({"i": index, "active": true, "id": "ks_ferrari_488_gt3", "name": name, "rank": rank, "laps": 3,
               "spline": spline, "speedKmh": 180.0, "world": world, "vel": vel, "pit": false, "best": 94000, "last": 95250})
    }

    pub fn live_field() -> Value {
        json!({
            "m": "PCA1",
            "lf": {
                "v": 1, "replay": false, "track": "ks_vallelunga", "layout": "extended_circuit", "started": true,
                "trackLength": 4085.0,
                "cars": [car(0, "Andre", 2, 0.25, [100.0, 12.0, -250.0], [50.0, 0.0, 0.0]),
                         car(1, "Pete", 1, 0.5, [110.0, 12.0, -246.0], [40.0, 0.0, 4.0])]
            }
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{RaceState, ReplayTelemetry};
    use serde_json::json;

    fn live_frame() -> TelemetryData {
        TelemetryData {
            game_state: GameState::IngamePlaying,
            race_state: RaceState::Racing,
            track_name: "ks_vallelunga".to_owned(),
            track_variation: "Extended_Circuit".to_owned(),
            track_length: 4085.0,
            world_position: [101.0, 12.0, -250.0],
            player_name: "A. de Jong".to_owned(),
            ..Default::default()
        }
    }

    #[test]
    fn a_live_field_is_read_car_by_car() {
        let snapshot = try_parse(&test_messages::live_field()).unwrap();
        assert_eq!((snapshot.track.as_str(), snapshot.layout.as_str(), snapshot.started), ("ks_vallelunga", "extended_circuit", Some(true)));
        assert_eq!((snapshot.track_length, snapshot.cars.len(), snapshot.named), (Some(4085.0), 2, true));
        let pete = &snapshot.cars[1];
        assert_eq!((pete.index, pete.model.as_str(), pete.name.as_str(), pete.rank, pete.laps), (1, "ks_ferrari_488_gt3", "Pete", 1, 3));
        assert_eq!((pete.spline, pete.speed, pete.x, pete.y, pete.z), (0.5, 50.0, 110.0, 12.0, -246.0));
        assert_eq!((pete.velocity, pete.in_pit, pete.best_lap, pete.last_lap), (Some([40.0, 0.0, 4.0]), Some(false), 94.0, 95.25));
    }

    #[test]
    fn a_field_needs_the_player_and_someone_else() {
        let good = test_messages::live_field();
        let with = |change: &dyn Fn(&mut Value)| {
            let mut message = good.clone();
            change(&mut message);
            try_parse(&message)
        };
        assert!(with(&|m| m["lf"]["replay"] = true.into()).is_none());
        assert!(with(&|m| m["lf"]["v"] = 2.into()).is_none());
        assert!(with(&|m| m["lf"]["track"] = "".into()).is_none());
        assert!(with(&|m| m["lf"]["cars"][1]["active"] = false.into()).is_none());
        assert!(with(&|m| m["lf"]["cars"][0]["i"] = 5.into()).is_none());
        assert!(with(&|m| m["lf"]["cars"][1]["i"] = 0.into()).is_none());
        assert!(with(&|m| m["lf"]["cars"][1]["world"] = json!([1, 2])).is_none());
        assert!(try_parse(&json!({"m": "PCA1"})).is_none());
    }

    #[test]
    fn cars_without_a_name_a_rank_or_a_place_on_the_lap_are_known_by_position_only() {
        let good = test_messages::live_field();
        let with = |change: &dyn Fn(&mut Value)| {
            let mut message = good.clone();
            change(&mut message);
            try_parse(&message).unwrap()
        };
        assert!(!with(&|m| m["lf"]["cars"][1]["name"] = "".into()).named);
        assert!(!with(&|m| m["lf"]["cars"][1]["name"] = "Andre".into()).named);
        assert!(!with(&|m| m["lf"]["cars"][1]["rank"] = 0.into()).named);
        assert!(!with(&|m| m["lf"]["cars"][1]["spline"] = 1.5.into()).named);

        // The speed from the velocity when the app gives no km/h; no lap time for the game's 0 or huge number.
        let loose = with(&|m| {
            let car = m["lf"]["cars"][1].as_object_mut().unwrap();
            car.remove("speedKmh");
            car.insert("vel".into(), json!([30.0, 0.0, 40.0]));
            car.insert("best".into(), json!(0));
            car.insert("last".into(), json!(2147483647));
            car.remove("pit");
        });
        let pete = &loose.cars[1];
        assert_eq!((pete.speed, pete.best_lap, pete.last_lap, pete.in_pit), (50.0, 0.0, 0.0, None));
        // A velocity no car has is no velocity, and then there is no speed either.
        let fast = with(&|m| {
            let car = m["lf"]["cars"][1].as_object_mut().unwrap();
            car.remove("speedKmh");
            car.insert("vel".into(), json!([300.0, 0.0, 0.0]));
        });
        assert_eq!((fast.cars[1].velocity, fast.cars[1].speed), (None, 0.0));
    }

    #[test]
    fn the_field_is_laid_around_the_frames_own_position() {
        let snapshot = try_parse(&test_messages::live_field()).unwrap();
        let mut frame = live_frame();
        assert!(try_apply(&snapshot, &mut frame, 0.1));
        assert_eq!((frame.num_participants, frame.player_name.as_str()), (2, "Andre"));
        let (me, pete) = (&frame.participants[0], &frame.participants[1]);
        // The player stays where shared memory has the car, and on the lap where the app saw it.
        assert_eq!((me.world_position, me.current_lap_distance), ([101.0, 12.0, -250.0], 0.25 * 4085.0));
        assert_eq!((me.vehicle_id.as_str(), me.race_position, me.race_state), ("AC:0:ks_ferrari_488_gt3", 2, RaceState::Racing));
        // Pete: 10 m ahead and 4 m aside as the app saw both, moved a tenth of a second along the difference in
        // velocity (-10 and +4 m/s).
        assert_eq!(pete.world_position, [101.0 + 10.0 + (40.0 - 50.0) * 0.1, 12.0, -250.0 + 4.0 + 4.0 * 0.1]);
        assert_eq!(pete.current_lap_distance, (0.5 + 50.0 * 0.1 / 4085.0) % 1.0 * 4085.0);
        assert_eq!((pete.speed, pete.laps_completed, pete.current_lap, pete.pit_mode), (50.0, 3, 4, PitMode::None));
        assert_eq!((pete.fastest_lap_time, pete.last_lap_time), (94.0, 95.25));

        // No older than a quarter of a second, and an age that is none is no age.
        let mut old = live_frame();
        assert!(try_apply(&snapshot, &mut old, 3.0));
        assert_eq!(old.participants[1].world_position[0], 101.0 + 10.0 + (40.0 - 50.0) * 0.25);
        let mut odd = live_frame();
        assert!(try_apply(&snapshot, &mut odd, f32::NAN));
        assert_eq!(odd.participants[1].world_position, [111.0, 12.0, -246.0]);
    }

    #[test]
    fn an_unnamed_field_gives_positions_only() {
        let mut message = test_messages::live_field();
        message["lf"]["cars"][1]["name"] = "".into();
        let snapshot = try_parse(&message).unwrap();
        let mut frame = live_frame();
        assert!(try_apply(&snapshot, &mut frame, 0.0));
        assert!(frame.participants.is_empty());
        assert_eq!(frame.other_cars, [CarPosition { id: "AC:1".into(), x: 111.0, y: 12.0, z: -246.0 }]);
        assert_eq!(frame.player_name, "A. de Jong");
    }

    #[test]
    fn a_replay_another_track_or_a_car_that_is_elsewhere_is_refused() {
        let snapshot = try_parse(&test_messages::live_field()).unwrap();
        let mut frame = live_frame();
        frame.game_state = GameState::IngamePaused;
        assert!(!try_apply(&snapshot, &mut frame, 0.0));
        let mut frame = live_frame();
        frame.replay = Some(ReplayTelemetry { active: Some(true), ..Default::default() });
        assert!(!try_apply(&snapshot, &mut frame, 0.0));
        let mut frame = live_frame();
        frame.track_name = "ks_brands_hatch".to_owned();
        assert!(!try_apply(&snapshot, &mut frame, 0.0));
        let mut frame = live_frame();
        frame.track_variation = "club".to_owned();
        assert!(!try_apply(&snapshot, &mut frame, 0.0));
        // A jump to the pits between the app's picture and the frame.
        let mut frame = live_frame();
        frame.world_position = [100.0, 12.0, -150.0];
        assert!(!try_apply(&snapshot, &mut frame, 0.0));
        let mut frame = live_frame();
        frame.world_position[1] = f32::NAN;
        assert!(!try_apply(&snapshot, &mut frame, 0.0));
        assert!(frame.participants.is_empty());

        // Without a length anywhere the place on the lap is unknown.
        let mut message = test_messages::live_field();
        message["lf"].as_object_mut().unwrap().remove("trackLength");
        let snapshot = try_parse(&message).unwrap();
        let mut frame = live_frame();
        frame.track_length = 0.0;
        assert!(try_apply(&snapshot, &mut frame, 0.0));
        assert_eq!(frame.participants[1].current_lap_distance, -1.0);
    }
}
