//! Synthetic lap and expected behaviour from tools/brake-trainer-test.
use super::*;
use crate::coaching::{BrakeBeeper, TraceWindow};

fn map() -> TrackCornerMap {
    TrackCornerMap {
        track_length: 1000.0,
        ..Default::default()
    }
}

fn run() -> CornerRun {
    let mut w = TraceWindow::new(0.0, 201);
    for (i, sample) in w.brake.iter_mut().enumerate() {
        let u = i as f32 * SessionTrace::STEP;
        *sample = if u < 100.0 {
            0.0
        } else if u < 106.0 {
            0.9 * (u - 98.0) / 8.0
        } else if u <= 120.0 {
            0.9
        } else {
            0.9 * (180.0 - u).max(0.0) / 60.0
        };
    }
    CornerRun {
        turn_number: 1,
        valid: true.into(),
        brake_point: Some(100.0),
        brake_release: Some(182.0),
        peak_brake: 0.9,
        apex_point: 190.0,
        corner_time: 5.0,
        window: Some(Arc::new(w)).into(),
        pressure: Some(PressureBand::new(0.78, 0.86)).into(),
        ..Default::default()
    }
}

fn traces() -> [Arc<BrakeTrace>; 1] {
    [Arc::new(
        BrakeTrace::from_run(&run(), &map(), BrakeTraceSource::Own).unwrap(),
    )]
}

#[test]
fn target_matches_jacks_spoken_peak_and_measured_release() {
    let [t] = traces();
    assert_eq!((t.turn, t.start, t.length, t.peak), (1, 100.0, 82.0, 0.8));
    assert!((t.tolerance - 0.09).abs() < 0.001);
    assert!((t.target.iter().copied().fold(0.0, f32::max) - 0.8).abs() < 0.001);
    assert!(t.target_at(15.0) > t.target_at(40.0) && t.target_at(40.0) > t.target_at(60.0));
    assert!(t.target_at(78.0) < 0.12);
    assert_eq!((t.target_at(-1.0), t.target_at(83.0)), (0.0, 0.0));

    let mut r = run();
    r.peak_brake = 0.83;
    r.pressure.set(None);
    let no_band = BrakeTrace::from_run(&r, &map(), BrakeTraceSource::Own).unwrap();
    assert_eq!((no_band.peak, no_band.tolerance), (0.85, 0.06));
    r.pressure.set(Some(PressureBand::new(0.55, 0.90)));
    assert_eq!(
        BrakeTrace::from_run(&r, &map(), BrakeTraceSource::Own)
            .unwrap()
            .tolerance,
        0.15
    );
    r.window.set(None);
    assert!(BrakeTrace::from_run(&r, &map(), BrakeTraceSource::Own).is_none());
    let mut lift = run();
    lift.brake_point = None;
    assert!(BrakeTrace::from_run(&lift, &map(), BrakeTraceSource::Own).is_none());
}

#[test]
fn approach_peak_release_and_the_start_line() {
    let mut trainer = BrakeTrainer::default();
    let t = traces();
    let map = map();
    assert!(trainer.follow(&t, &map, 20.0, 60.0, 0.0, 0.0).is_none());
    assert_eq!(
        trainer.next_brake,
        Some((1, 80.0)),
        "count-in starts before the meter"
    );
    let a = trainer.follow(&t, &map, 60.0, 60.0, 0.0, 0.1).unwrap();
    assert_eq!(
        (a.phase, a.target, a.verdict()),
        (BrakeMeterPhase::Approach, 0.8, 0)
    );
    assert!(a.score.is_nan() && (0.4..0.7).contains(&a.progress));
    assert_eq!(BrakeBeeper::interval(Some(a)), None);
    assert_eq!(
        trainer
            .follow(&t, &map, 90.0, 60.0, 0.4, 0.2)
            .unwrap()
            .verdict(),
        1
    );
    for (d, brake, verdict) in [(110.0, 0.8, 0), (112.0, 0.5, -1), (114.0, 1.0, 1)] {
        let state = trainer.follow(&t, &map, d, 55.0, brake, d / 55.0).unwrap();
        assert_eq!(
            (state.phase, state.verdict()),
            (BrakeMeterPhase::Braking, verdict)
        );
    }
    let bleed = trainer.follow(&t, &map, 145.0, 45.0, 0.45, 3.0).unwrap();
    assert!(bleed.target < 0.6 && bleed.next < bleed.target && bleed.verdict() == 0);

    let line = [Arc::new(BrakeTrace {
        turn: 9,
        source: BrakeTraceSource::Reference,
        start: 980.0,
        length: 60.0,
        target: (0..=30).map(|i| 0.9 - i as f32 * 0.03).collect(),
        peak: 0.9,
        tolerance: 0.06,
    })];
    trainer.reset();
    let before = trainer.follow(&line, &map, 960.0, 40.0, 0.0, 21.0).unwrap();
    assert_eq!(before.phase, BrakeMeterPhase::Approach);
    let across = trainer.follow(&line, &map, 10.0, 40.0, 0.6, 22.0).unwrap();
    assert_eq!(
        (across.phase, across.turn, across.source),
        (BrakeMeterPhase::Braking, 9, BrakeTraceSource::Reference)
    );
    assert!((across.target - 0.45).abs() < 0.001);
}

#[test]
fn result_lingers_and_a_distance_jump_cannot_score_twice() {
    let mut trainer = BrakeTrainer::default();
    let t = traces();
    let map = map();
    for i in 0..40 {
        let x = i as f32 * 2.0;
        let brake = t[0].target_at(x) + if i < 30 { 0.0 } else { 0.3 };
        trainer.follow(&t, &map, x + 100.0, 50.0, brake, 10.0 + x / 40.0);
    }
    let result = trainer.follow(&t, &map, 200.0, 30.0, 0.0, 12.1).unwrap();
    assert_eq!(
        (result.phase, result.score),
        (BrakeMeterPhase::Result, 0.75)
    );
    assert_eq!(trainer.take_finished().unwrap().score, 0.75);
    let jump = trainer.follow(&t, &map, 170.0, 30.0, 0.5, 13.1).unwrap();
    assert_eq!(jump.phase, BrakeMeterPhase::Result);
    assert!(trainer.follow(&t, &map, 500.0, 60.0, 0.0, 22.0).is_none());
    assert!(trainer.take_finished().is_none());
    assert_eq!(
        trainer
            .follow(&t, &map, 110.0, 50.0, 0.8, 42.0)
            .unwrap()
            .phase,
        BrakeMeterPhase::Braking
    );
}

#[test]
fn real_timing_errors_and_pressure_errors_get_distinct_verdicts() {
    use BrakeZoneVerdict as V;
    let t = traces();
    let map = map();
    let zone = |foot: fn(f32, f32) -> f32| {
        let mut trainer = BrakeTrainer::default();
        for d in (60..260).step_by(2) {
            let x = d as f32 - 100.0;
            let pressure = foot(x, t[0].target_at(x));
            trainer.follow(&t, &map, d as f32, 40.0, pressure, d as f32 / 40.0);
        }
        trainer.take_finished()
    };
    let perfect = zone(|_, target| target).unwrap();
    assert!(perfect.score > 0.9 && perfect.verdict() == V::Good);
    let early = zone(|x, t| if (-24.0..0.0).contains(&x) { 0.8 } else { t }).unwrap();
    assert_eq!(
        (early.verdict(), early.early_metres),
        (V::Early, Some(24.0))
    );
    let dab = zone(|x, t| if (-30.0..-26.0).contains(&x) { 0.5 } else { t }).unwrap();
    assert_eq!((dab.verdict(), dab.early_metres), (V::Good, None));
    let late = zone(|x, t| if x < 14.0 { 0.0 } else { t }).unwrap();
    assert_eq!((late.verdict(), late.late_metres), (V::Late, Some(14.0)));
    let soft = zone(|x, t| if (0.0..30.0).contains(&x) { 0.45 } else { t }).unwrap();
    assert_eq!(soft.verdict(), V::Soft);
    let hard = zone(|x, t| if (0.0..30.0).contains(&x) { 1.0 } else { t }).unwrap();
    assert_eq!(hard.verdict(), V::Hard);
    assert_eq!(
        BrakeZoneResult { peak: 1.0, ..hard }.verdict(),
        V::ReleaseLate
    );
    assert_eq!(
        zone(|x, t| if x >= 35.0 { 0.0 } else { t })
            .unwrap()
            .verdict(),
        V::ReleaseEarly
    );
    assert_eq!(
        zone(|x, t| if (35.0..=82.0).contains(&x) { 0.8 } else { t })
            .unwrap()
            .verdict(),
        V::ReleaseLate
    );
    assert!(zone(|_, _| 0.0).is_none());
}

#[test]
fn four_counts_land_on_the_brake_point_even_with_slow_distance_updates() {
    let map = map();
    let t = traces();
    let drive = |speed: f32, latency: f32, start: f32, move_every: i32, hold: bool, brake: f32| {
        let mut trainer = BrakeTrainer::default();
        let mut beeper = BrakeBeeper::default();
        beeper.latency = latency;
        let mut heard = Vec::new();
        for i in 0..300 {
            let now = i as f32 / 60.0;
            let d = start + speed * ((i / move_every * move_every) as f32 / 60.0);
            trainer.follow(&t, &map, d, speed, brake, now);
            for b in beeper.count(trainer.next_brake, speed, brake, hold, now) {
                heard.push((b.count, now + b.delay + latency));
            }
        }
        heard
    };
    for (speed, latency, every) in [
        (50.0, 0.0, 1),
        (25.0, 0.0, 1),
        (50.0, 0.15, 1),
        (50.0, 0.0, 12),
    ] {
        let heard = drive(speed, latency, 0.0, every, false, 0.0);
        assert_eq!(heard.len(), 4);
        for (i, (count, time)) in heard.into_iter().enumerate() {
            assert_eq!(count, i as i32 + 1);
            assert!((time - (100.0 / speed - (4 - count) as f32 * 0.5)).abs() < 0.005);
        }
    }
    let short = drive(50.0, 0.0, 70.0, 1, false, 0.0);
    assert_eq!(short.iter().map(|b| b.0).collect::<Vec<_>>(), [3, 4]);
    assert!(drive(50.0, 0.0, 0.0, 1, true, 0.0).is_empty());
    assert!(drive(50.0, 0.0, 0.0, 1, false, 0.4).is_empty());
}

#[test]
fn pressure_pulses_slow_down_and_stop_at_release() {
    assert_eq!(BrakeBeeper::interval_for(1.0), Some(0.0));
    assert_eq!(BrakeBeeper::interval_for(0.05), None);
    assert_eq!(BrakeBeeper::interval_for(f32::NAN), None);
    let mut trainer = BrakeTrainer::default();
    let map = map();
    let t = traces();
    let rhythm: Vec<_> = (110..200)
        .map(|d| {
            BrakeBeeper::interval(trainer.follow(&t, &map, d as f32, 40.0, 0.5, d as f32 / 40.0))
        })
        .collect();
    assert_eq!(rhythm.last(), Some(&None));
    let tones: Vec<_> = rhythm.into_iter().flatten().collect();
    assert!(tones.len() > 20);
    assert!(tones.windows(2).all(|pair| pair[1] >= pair[0] - 1e-4));
}
