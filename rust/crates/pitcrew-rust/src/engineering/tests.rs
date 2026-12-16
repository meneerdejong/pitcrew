use super::*;
use crate::drive::Drive;
use pitcrew_core::{
    championship::{season_store, DotNetRandom, RoundTrackSource, SeasonRound, SeasonState},
    models::{GameState, RaceState, SessionState},
};
use pitcrew_services::phrases::ResponseManager;

fn store(profile: &Path) -> Arc<LocalTelemetryStore> {
    let s = Arc::new(LocalTelemetryStore::new());
    assert!(s.initialize(profile.join("Data").to_str()));
    s
}
fn frame(track: &str) -> TelemetryData {
    TelemetryData {
        game_state: GameState::IngamePlaying,
        session_state: SessionState::Race,
        race_state: RaceState::Racing,
        track_name: track.into(),
        car_name: "GT3".into(),
        car_class: "GT3 Gen2".into(),
        player_name: "Pilot".into(),
        track_length: 1000.,
        speed: 25.,
        fuel_capacity: 90.,
        fuel_level: 0.8,
        tyre_pressure: [170., 175., 180., 190.],
        tyre_temp: [80., 79., 78., 77.],
        ..Default::default()
    }
}
#[test]
fn desktop_race_plan_is_bound_to_the_actual_race_and_restores_the_stint_measurements() {
    let root = tempfile::tempdir().unwrap();
    let profile = root.path().join("Users/1");
    let other = root.path().join("Users/2");
    let s = store(&profile);
    let responses = Arc::new(ResponseManager::new(DotNetRandom::new(1)));
    let mut drive = Drive::new("Automobilista 2", &s, responses.clone());
    let plan = RacePlan {
        laps: 12,
        mandatory_stops: 2,
        fuel_multiplier: 2.,
        ..Default::default()
    };
    assert!(lock(&drive.engineering.controls).save_manual(&s, "", plan));
    let f = frame("Hockenheim_GP");
    drive.tick(&f);
    assert!(drive.session_id() > 0);
    let mut observer = Run::new(&s);
    observer.observe(&s, drive.engine(), &f);
    assert!(observer.live.test.is_none());
    let key = RacePlan::race_key(Some("Automobilista 2"), Some("Hockenheim_GP"), None);
    assert_eq!(lock(&drive.engineering.controls).manual.made_for, key);
    assert_eq!(drive.engine().engineer().unwrap().plan().laps, 12);
    let history = EngineerHistory {
        litres_per_lap: 2.4,
        avg_lap_time: 62.,
        best_lap_time: 60.,
        ..Default::default()
    };
    drive.engineering.measured(&s, &history);
    lock(&drive.engineering.controls).save_card(
        &s,
        &("Keep the rear pressure".into(), "T4 · −0.20 s".into()),
    );
    drive.finish();
    drop(drive);
    let mut again = Drive::new("Automobilista 2", &s, responses.clone());
    again.tick(&f);
    let saved = again.engineering.live.history.as_deref().unwrap();
    assert!(!saved.source.is_empty());
    assert_eq!(
        saved,
        &EngineerHistory {
            source: saved.source.clone(),
            ..history
        }
    );
    assert_eq!(again.engine().engineer().unwrap().plan().mandatory_stops, 2);
    assert!(lock(&again.engineering.controls)
        .last_test
        .as_ref()
        .unwrap()
        .1
        .contains("T4"));
    again.finish();
    drop(again);
    let mut elsewhere = Drive::new("Automobilista 2", &s, responses);
    elsewhere.tick(&frame("OultonPark_Classic"));
    let c = lock(&elsewhere.engineering.controls);
    assert_eq!(
        (
            c.manual.laps,
            c.manual.mandatory_stops,
            c.manual.fuel_multiplier
        ),
        (0, 0, 2.)
    );
    drop(c);
    assert!(elsewhere.engineering.live.history.is_none());
    let second = link(&store(&other));
    let c = lock(&second);
    assert_eq!(c.manual, RacePlan::default());
    assert!(c.last_test.is_none());
}
#[test]
fn active_calendar_overrides_only_the_matched_race_and_user_can_return_to_manual() {
    let temp = tempfile::tempdir().unwrap();
    let profile = temp.path().join("Users/1");
    let s = store(&profile);
    let root = profile.join("Championship");
    let folder = root.join("season-123");
    std::fs::create_dir_all(&folder).unwrap();
    let mut round = SeasonRound::new(1, "Hockenheim_GP", RoundTrackSource::Chosen);
    round.set_laps(22);
    round.set_mandatory_stops(1);
    let season = SeasonState {
        season_id: "a".into(),
        current_round: 1,
        vehicle_class_name: "GT3_Gen2".into(),
        drivers: pitcrew_core::championship::ChampionshipEngine::generate_field(
            Some("en"),
            2,
            3,
            &mut DotNetRandom::new(1),
        ),
        calendar: vec![round],
        ..Default::default()
    };
    season_store::save(&folder.join("championship.json"), &season).unwrap();
    std::fs::write(root.join("current"), "season-123").unwrap();
    std::fs::write(folder.join("desktop-championship-active.json"), "true").unwrap();
    let mut drive = Drive::new(
        "Automobilista 2",
        &s,
        Arc::new(ResponseManager::new(DotNetRandom::new(1))),
    );
    let f = frame("Hockenheim_GP");
    let manual = RacePlan {
        laps: 11,
        ..Default::default()
    };
    assert!(lock(&drive.engineering.controls).save_manual(&s, "", manual));
    drive.tick(&f);
    assert_eq!(drive.engine().engineer().unwrap().plan().laps, 22);
    drive.driver_request("Carlo, the race is 31 laps", "en");
    assert_eq!(drive.engine().engineer().unwrap().plan().laps, 31);
    drive.driver_request("Carlo, there are two mandatory stops", "en");
    let stated = drive.engine().engineer().unwrap().plan();
    assert_eq!((stated.laps, stated.mandatory_stops), (31, 2));
    assert_eq!(lock(&link(&s)).manual.laps, 11);
    drive.engineering.calendar_revision = 0;
    drive.tick(&f);
    assert_eq!(drive.engine().engineer().unwrap().plan().laps, 31);
    assert_eq!(
        lock(&drive.engineering.controls)
            .effective()
            .mandatory_stops,
        2
    );
    {
        let mut c = lock(&drive.engineering.controls);
        c.set_calendar(&s, false);
        let here = c.here.clone();
        assert!(c.save_manual(
            &s,
            &here,
            RacePlan {
                laps: 14,
                ..Default::default()
            }
        ));
    }
    drive.tick(&f);
    assert_eq!(drive.engine().engineer().unwrap().plan().laps, 14);
    let next = link(&s);
    let c = lock(&next);
    assert!(!c.use_calendar);
    assert_eq!(c.manual.laps, 14);
    drop(c);
    lock(&drive.engineering.controls).set_calendar(&s, true);
    drive.tick(&f);
    assert_eq!(drive.engine().engineer().unwrap().plan().laps, 31);
    drive.finish();
    drive.tick(&f);
    assert_eq!(drive.engine().engineer().unwrap().plan().laps, 31);
    drive.finish();
    drive.tick(&frame("Unknown Track"));
    assert!(lock(&drive.engineering.controls).calendar.is_none());
    drive.finish();
    drive.tick(&f);
    assert_eq!(drive.engine().engineer().unwrap().plan().laps, 22);
    drive.finish();
    let mut other = Drive::new(
        "RaceRoom Racing Experience",
        &s,
        Arc::new(ResponseManager::new(DotNetRandom::new(1))),
    );
    other.tick(&f);
    assert!(lock(&other.engineering.controls).calendar.is_none());
    other.driver_request("Carlo, the race is 18 laps", "en");
    assert_eq!(other.engine().engineer().unwrap().plan().laps, 18);
    assert_eq!(lock(&link(&s)).manual.laps, 18);
}

#[test]
fn both_weekend_formats_accept_recent_measurements_and_reject_missing_or_stale_fuel() {
    let now = DateTime::utc_ymd_hms(2026, 12, 15, 17, 8, 0);
    assert_eq!(
        Weekend::local_label(now.unix_seconds() as i64, "nl"),
        "di 17:08"
    );
    assert_eq!(Weekend::local_label(0, "ja"), "木 00:00");
    let flat = r#"{"SavedAt":"2026-12-15T17:38:00+01:00","LitresPerLap":2.5,"FuelMultiplier":2,"AvgLapTime":90,"TyreWearPerLap":0.05,"TyreMultiplier":3}"#;
    let nested = r#"{"SavedAt":"2026-12-15T16:38:00Z","History":{"LitresPerLap":2.5,"FuelMultiplier":2,"AvgLapTime":90,"TyreWearPerLap":0.05,"TyreMultiplier":3}}"#;
    let h = Weekend::read(flat, now).unwrap();
    assert_eq!(h, Weekend::read(nested, now).unwrap());
    assert_eq!(
        (h.litres_per_lap, h.fuel_multiplier, h.tyre_multiplier),
        (2.5, 2., 3.)
    );
    assert!(!h.source.contains("{0"));
    assert!(Weekend::read(nested, now.add_days(3.)).is_none());
    assert!(Weekend::read(nested, now.add_seconds(-3600.)).is_none());
    assert!(Weekend::read(&flat.replace("2.5", "0"), now).is_none());
}

#[test]
fn carlo_does_not_scale_old_session_measurements_twice() {
    let temp = tempfile::tempdir().unwrap();
    let s = store(temp.path());
    {
        let conn = pitcrew_services::storage::local_telemetry_database::create_connection(
            &s.get_database_path(),
            false,
            2,
        )
        .unwrap();
        conn.execute_batch(
            "
            INSERT INTO sessions(id,game_name,track,car,setup_fuel_capacity,started_at,session_type)
            VALUES(1,'Automobilista 2','Test','GT3',100,'2026-10-10T10:00:00Z','Race');
            INSERT INTO telemetry(session_id,timestamp,lap,fuel_level,tyre_wear_fl)
            VALUES (1,'2026-10-10T10:00:00Z',1,0.50,0.02),
                   (1,'2026-10-10T10:01:00Z',2,0.48,0.04),
                   (1,'2026-10-10T10:02:00Z',3,0.46,0.06),
                   (1,'2026-10-10T10:03:00Z',4,0.44,0.08);
        ",
        )
        .unwrap();
    }
    let mut drive = Drive::new(
        "Automobilista 2",
        &s,
        Arc::new(ResponseManager::new(DotNetRandom::new(1))),
    );
    let plan = RacePlan {
        laps: 24,
        fuel_multiplier: 3.,
        tyre_wear_multiplier: 2.,
        ..Default::default()
    };
    assert!(lock(&drive.engineering.controls).save_manual(&s, "", plan));
    drive.tick(&frame("Test"));
    let h = drive.engineering.live.history.as_ref().unwrap();
    assert_eq!((h.fuel_multiplier, h.tyre_multiplier), (3., 2.));
    let engineer = drive.engine().engineer().unwrap();
    assert!((engineer.litres_per_lap() - 2.).abs() < 0.0001);
    assert!((engineer.tyre_wear_per_lap() - 0.02).abs() < 0.0001);
}
