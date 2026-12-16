// Inputs and expected outcomes from tools/linux-desktop-test/DesktopModeTests.cs.
use super::*;
use pitcrew_core::{
    championship::DotNetRandom,
    destruction::StuntFrame,
    models::Vec3,
    shared_memory::{
        AcSharedMemoryReader, AcrSharedMemoryReader, BeamNgUdpReader, DirtRally2UdpReader,
        RbrUdpReader,
    },
};
use pitcrew_services::{engine::TextOnlySpeech, phrases::ResponseManager};

fn context() -> (tempfile::TempDir, ModeController, CoachingEngine, i32) {
    let dir = tempfile::tempdir().unwrap();
    let store = Arc::new(LocalTelemetryStore::new());
    assert!(store.initialize(dir.path().to_str()));
    let id = store
        .start_session(
            "Circuit",
            "Car",
            "Practice",
            None,
            None,
            1000.,
            Some("Fixture"),
            None,
            None,
            None,
            None,
        )
        .unwrap();
    let coach = CoachingEngine::new(
        Arc::new(ResponseManager::new(DotNetRandom::new(5))),
        Arc::new(TextOnlySpeech),
    );
    (dir, ModeController::new(store), coach, id)
}
fn at(i: i32) -> DateTime {
    DateTime::utc_ymd_hms(2026, 1, 1, 0, 0, 0).add_seconds(f64::from(i) * 0.05)
}
fn frame() -> TelemetryData {
    TelemetryData {
        game_state: GameState::IngamePlaying,
        car_name: "Car".into(),
        track_name: "Circuit".into(),
        speed: 30.,
        throttle: 0.8,
        local_velocity: [12., 0., -25.],
        track_length: 1000.,
        ..Default::default()
    }
}

#[test]
fn same_rides_as_the_desktop_fixture_create_three_profile_ledger_entries() {
    let (_profile, mut modes, mut coach, id) = context();
    let mut input = ModeInput {
        timed: true,
        ..Default::default()
    };
    modes.apply(ModeChoice::Drift, &input, &mut coach).unwrap();
    assert!(coach.drift_mode && !coach.destruction_mode && !coach.rally_mode);
    for i in 0..=60 {
        modes
            .process_at(
                "Fixture",
                id,
                &frame(),
                &input,
                true,
                false,
                &mut coach,
                at(i),
            )
            .unwrap();
    }
    modes
        .apply(ModeChoice::Destruction, &input, &mut coach)
        .unwrap();
    let runs = modes.store.get_unsynced_drift_runs().unwrap();
    assert_eq!(runs.len(), 1);
    let saved = modes.take_messages();
    assert_eq!(saved.len(), 1);
    assert!(!saved[0].is_empty());
    assert!(modes.take_messages().is_empty());
    assert!(
        runs[0].total_points > 1. && runs[0].duration_seconds >= 3.0 && runs[0].session_id == id
    );
    assert!(coach.drift_mode && coach.destruction_mode);
    for i in 61..81 {
        input.stunt = Some(StuntFrame {
            sim_time: i as f32 * 0.05,
            position: Vec3::new(i as f32, 0., 1.),
            velocity: Vec3::new(20., 0., 0.),
            forward: Vec3::new(1., 0., 0.),
            up: Vec3::new(0., 0., 1.),
            wheel_contact: 15,
            wheel_contact_known: true,
            damage_dealt: (i - 61) as f32 * 1000.,
            cars_wrecked: i32::from(i >= 70),
            ..Default::default()
        });
        modes
            .process_at(
                "Fixture",
                id,
                &frame(),
                &input,
                true,
                false,
                &mut coach,
                at(i),
            )
            .unwrap();
    }
    modes.finish(&mut coach).unwrap();
    modes.finish(&mut coach).unwrap();
    let stunts = modes.store.get_unsynced_destruction_runs().unwrap();
    assert_eq!(stunts.len(), 1);
    assert_eq!(modes.take_messages().len(), 1);
    assert!(stunts[0].destruction_points >= 1500. && stunts[0].cars_wrecked == 1);
    input.stunt = None;
    modes.apply(ModeChoice::Rally, &input, &mut coach).unwrap();
    assert!(coach.rally_mode && !coach.drift_mode);
    for i in 81..101 {
        let f = TelemetryData {
            current_lap_time: (i - 81) as f32 * 2.5,
            lap_distance: (i - 81) as f32 * 50.,
            ..frame()
        };
        modes
            .process_at("Fixture", id, &f, &input, true, false, &mut coach, at(i))
            .unwrap();
    }
    let finish = TelemetryData {
        game_state: GameState::FrontEnd,
        laps_completed: 1,
        last_lap_time: 50.,
        lap_distance: 1000.,
        ..frame()
    };
    let not_player = TelemetryData {
        viewing_other_car: true,
        ..finish.clone()
    };
    modes
        .boundary_at(&not_player, &input, &mut coach, at(101))
        .unwrap();
    assert!(modes.store.get_unsynced_rally_stages().unwrap().is_empty());
    modes
        .boundary_at(&finish, &input, &mut coach, at(102))
        .unwrap();
    modes
        .boundary_at(&finish, &input, &mut coach, at(103))
        .unwrap();
    modes.apply(ModeChoice::Race, &input, &mut coach).unwrap();
    let stages = modes.store.get_unsynced_rally_stages().unwrap();
    assert_eq!(stages.len(), 1);
    assert_eq!(modes.take_messages().len(), 1);
    assert!(stages[0].game_timed);
    assert_eq!((stages[0].stage_time, stages[0].stage_length), (50., 1000.));
    assert!(!coach.drift_mode && !coach.destruction_mode && !coach.rally_mode);
}

#[test]
fn frozen_packets_preserve_the_clock_but_grant_no_points_and_spectators_reset_it() {
    fn score(every_tick: bool, watch: bool) -> f64 {
        let (_profile, mut controller, mut coach, id) = context();
        let data = ModeInput::default();
        controller
            .apply(ModeChoice::Drift, &data, &mut coach)
            .unwrap();
        for i in 0..=80 {
            let fresh = i % 2 == 0;
            if every_tick || fresh {
                let f = TelemetryData {
                    viewing_other_car: watch && !fresh,
                    ..frame()
                };
                controller
                    .process_at(
                        "Fixture",
                        id,
                        &f,
                        &data,
                        fresh,
                        !fresh && !watch,
                        &mut coach,
                        at(i),
                    )
                    .unwrap();
            }
        }
        controller.finish(&mut coach).unwrap();
        controller
            .store
            .get_unsynced_drift_runs()
            .unwrap()
            .first()
            .map_or(0.0, |s| s.total_points)
    }
    let baseline = score(false, false);
    assert!(baseline > 1.);
    assert_eq!(score(true, false), baseline);
    assert_eq!(score(true, true), 0.);
}

#[test]
fn native_readers_supply_their_real_automatic_mode_and_damage_capabilities() {
    let beam = BeamNgUdpReader::new().mode_input();
    assert!(beam.beamng && !beam.timed && beam.stunt.is_none());
    assert_eq!(beam.automatic, ModeChoice::Drift);
    for src in [
        DirtRally2UdpReader::new().mode_input(),
        AcrSharedMemoryReader::new().mode_input(),
    ] {
        assert_eq!(src.automatic, ModeChoice::Rally);
        assert!(src.timed && !src.reports_damage);
    }
    assert!(RbrUdpReader::new().mode_input().reports_damage);
    assert_eq!(
        AcSharedMemoryReader::new().mode_input().automatic,
        ModeChoice::Race
    );
}

#[test]
fn older_beamng_links_get_one_upgrade_notice_only_in_destruction() {
    let (_profile, mut controller, mut coach, id) = context();
    let mut input = ModeInput {
        beamng: true,
        automatic: ModeChoice::Destruction,
        ..Default::default()
    };
    controller
        .apply(ModeChoice::Auto, &input, &mut coach)
        .unwrap();
    for (tick, version) in [0, 6, 5, 5].into_iter().enumerate() {
        input.beamng_protocol = version;
        controller
            .process_at(
                "BeamNG.drive",
                id,
                &frame(),
                &input,
                true,
                false,
                &mut coach,
                at(tick as i32),
            )
            .unwrap();
        assert_eq!(controller.take_messages().len(), usize::from(tick == 2));
    }
}
