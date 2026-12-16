//! Replay the session recorded by testdata/EngineGolden.cs on .NET 10.

use std::sync::Arc;

use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::models::{GameState, RaceState, SessionState, TelemetryData};

use super::{CoachingEngine, EngineEvent, TextOnlySpeech};
use crate::phrases::ResponseManager;

fn captions(engine: &mut CoachingEngine, transcript: &mut Vec<String>) {
    for event in engine.take_events() {
        if let EngineEvent::CoachMessage { persona, message } = event {
            transcript.push(format!("said {persona}: {message}"));
        }
    }
}

#[test]
fn driver_requests_and_session_state_match_the_csharp_engine() {
    let responses = Arc::new(ResponseManager::new(DotNetRandom::new(1)));
    responses.load_built_in(r#"{"en":{"Jack":{"startup":["Ready."],"talk_quiet":["Quiet now."],"talk_again":["Back again."]}}}"#).unwrap();
    let mut engine = CoachingEngine::with(
        responses,
        Arc::new(TextOnlySpeech),
        Arc::new(|| 10_000.0),
        Some(1),
    );
    let mut transcript = Vec::new();

    engine.speak_startup();
    captions(&mut engine, &mut transcript);
    transcript.push(format!("broadcast {}", engine.broadcast_mode()));
    engine.set_jack_enabled(false);
    engine.speak_startup();
    let repeated = engine.say_again("Jack", "Repeat this.");
    captions(&mut engine, &mut transcript);
    transcript.push(format!("repeat disabled {repeated}"));
    engine.set_carlo_enabled(false);
    engine.set_fred_enabled(true);
    transcript.push(format!("broadcast {}", engine.broadcast_mode()));
    engine.set_jack_enabled(true);
    engine.set_carlo_enabled(true);
    engine.set_fred_enabled(false);
    transcript.push(format!("broadcast {}", engine.broadcast_mode()));

    engine.set_session_frequency("Jack", "Practice", -10);
    engine.speak_startup();
    captions(&mut engine, &mut transcript);
    transcript.push(format!(
        "practice {}",
        engine.get_session_frequency("Jack", "Practice")
    ));
    engine.set_session_frequency("Jack", "Practice", 110);
    transcript.push(format!(
        "practice {}",
        engine.get_session_frequency("Jack", "Practice")
    ));

    let mut frame = TelemetryData {
        game_state: GameState::IngamePlaying,
        session_state: SessionState::Race,
        race_state: RaceState::Racing,
        car_name: "Parity GT3".into(),
        car_class: "GT3".into(),
        track_name: "Parity circuit".into(),
        track_length: 4000.0,
        laps_completed: 2,
        current_lap: 3,
        lap_distance: 400.0,
        fuel_level: 0.7,
        fuel_capacity: 100.0,
        ..Default::default()
    };
    engine.on_session_start(&frame, "Automobilista 2");
    engine.analyze_telemetry(&frame);
    engine.take_events();
    transcript.push("-- driver --".into());
    engine.set_quiet(&["Jack", "Jack", "Nobody"], true);
    captions(&mut engine, &mut transcript);
    transcript.push(format!("quiet {}", engine.is_quiet("Jack")));
    engine.say_again("Jack", "Driver requested repeat.");
    captions(&mut engine, &mut transcript);
    frame.lap_distance = 200.0;
    frame.laps_completed += 1;
    frame.current_lap += 1;
    engine.analyze_telemetry(&frame);
    transcript.push(format!("before full lap {}", engine.is_quiet("Jack")));
    frame.lap_distance = 405.0;
    engine.analyze_telemetry(&frame);
    transcript.push(format!("after full lap {}", engine.is_quiet("Jack")));
    engine.take_events();

    engine.set_tts_enabled(false);
    let replied = engine.say_again("Carlo", "Radio check.");
    captions(&mut engine, &mut transcript);
    transcript.push(format!("reply with TTS off {replied}"));

    assert_eq!(
        transcript,
        include_str!("testdata/engine_golden.txt")
            .lines()
            .collect::<Vec<_>>()
    );
}
