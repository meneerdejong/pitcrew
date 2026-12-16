//! Jack on made-up laps: the coach parts of the C# `tools/limit-test` and `tools/lost-laps-test` with their own
//! expectations, and what the corner work does lap by lap on the same made-up practice.

use serde_json::json;

use super::*;
use crate::coaching::car_limits::CarLimits;
use crate::coaching::coach_messages::CueWord;
use crate::coaching::coach_replay::testing::{lap, map};
use crate::coaching::session_memory::SessionMemory;

/// Jack's output for the tests: what he said, in order; speech takes four seconds (the C# tools' `Recorder`).
#[derive(Default)]
struct Recorder {
    said: Vec<CoachMessage>,
    cues: Vec<CueWord>,
    windows: Vec<bool>,
    logs: Vec<String>,
    prepared: usize,
    maps: usize,
}

impl CornerCoachOutput for Recorder {
    fn estimate(&mut self, _message: &CoachMessage) -> f32 {
        4.0
    }
    fn prepare(&mut self, _message: &CoachMessage) {
        self.prepared += 1;
    }
    fn say(&mut self, message: &CoachMessage) {
        self.said.push(message.clone());
    }
    fn cue(&mut self, word: CueWord) {
        self.cues.push(word);
    }
    fn cue_window(&mut self, active: bool) {
        self.windows.push(active);
    }
    fn map_ready(&mut self, _map: &TrackCornerMap) {
        self.maps += 1;
    }
    fn log(&mut self, text: &str) {
        self.logs.push(text.to_string());
    }
}

/// The made-up car of `tools/limit-test`: 17 m/s² in slow corners, 20 in fast ones, 16 on the brakes.
const TEST_SET: &str = r#"
{"version":1,"generated":"2026-11-10T00:00:00Z","cars":[
 {"game":"Test","car":"Test GT","class":"GT","sessions":40,"drivers":8,"confidence":"high","top_speed":75,
  "stint":{"slow":[17.0,30],"medium":[17.5,30],"fast":[20.0,25],"braking":[16.0,30]},
  "working":{"laps":200,"temp_front":[64.6,78.6,85.6],"temp_rear":[62.7,79.9,87.6],"pressure_front":[192.1,197.6,205.6],"pressure_rear":[189.5,197.6,208.6],"cold_below":60.0,"cold_costs":3.6},
  "lat":[[50,14.0],[70,17.0],[110,17.4],[150,18.5],[190,19.8],[230,21.0]],
  "brake":[[70,13.5],[110,15.5],[150,16.2],[190,17.0],[230,17.8]]},
 {"game":"Test","car":"Test Low","class":"GT","sessions":3,"drivers":1,"confidence":"low",
  "stint":{"slow":[17.0,3],"medium":[17.5,3],"fast":[20.0,3],"braking":[16.0,3]},"lat":[[70,17.0],[110,17.4],[150,18.5]]}],
 "classes":[{"game":"Test","class":"GT","sessions":43,"drivers":9,"confidence":"high",
  "stint":{"slow":[17.0,33],"medium":[17.5,33],"fast":[20.0,28],"braking":[16.0,33]},"lat":[[70,17.0],[110,17.4],[150,18.5],[190,19.8],[230,21.0]]}]}
"#;

fn test_car(name: &str) -> Arc<CarLimit> {
    let set = CarLimits::read_set(TEST_SET).expect("the test set reads");
    set.into_iter().find(|c| c.car == name).expect("the car is in the set")
}

/// The practice of `tools/limit-test`, with the clock of the test running on over the sessions.
struct Practice {
    coach: CornerCoach<Recorder>,
    clock: f32,
    slow: f32,
    medium: f32,
    fast: f32,
    laps: usize,
    qualifying: bool,
    limit: Arc<CarLimit>,
    /// How hard the made-up driver brakes in a straight line (1 = 11.4 m/s² into the slow corner, 71% of the car).
    decel_scale: f32,
    /// From the fourth lap on the medium corner is driven carefully, so Jack finds a corner to work on.
    wobble: bool,
}

impl Practice {
    fn new(fast: f32) -> Self {
        Self {
            coach: CornerCoach::new(Recorder::default()),
            clock: 0.0,
            slow: 16.9,
            medium: 17.3,
            fast,
            laps: 9,
            qualifying: false,
            limit: test_car("Test GT"),
            decel_scale: 1.0,
            wobble: false,
        }
    }

    fn start(&mut self) {
        self.coach.qualifying = self.qualifying;
        self.coach.start_session(3000.0, Some(map()), CoachMode::Technique, None);
        self.coach.car_limit = Some(Arc::clone(&self.limit));
        self.coach.output_mut().said.clear();
    }

    fn drive_lap(&mut self, careful: bool) {
        for s in lap(self.slow, self.medium, self.fast, self.decel_scale, careful) {
            self.clock += 1.0 / s.speed.max(1.0);
            self.coach.update(&s, false, Some(self.clock));
        }
    }

    fn run(&mut self) -> &mut Self {
        self.start();
        for n in 0..self.laps {
            self.drive_lap(self.wobble && n >= 3);
        }
        self
    }

    fn phrases(&self) -> Vec<&crate::coaching::coach_messages::CoachPhrase> {
        self.coach.output().said.iter().flat_map(|m| m.phrases.iter()).collect()
    }

    fn keys(&self) -> String {
        self.phrases().iter().map(|p| p.key.as_str()).collect::<Vec<_>>().join(" ")
    }

    fn said_key(&self, key: &str) -> bool {
        self.phrases().iter().any(|p| p.key == key)
    }

    fn said_starting(&self, prefixes: &[&str]) -> bool {
        self.phrases().iter().any(|p| prefixes.iter().any(|prefix| p.key.starts_with(prefix)))
    }

    fn percent_of(&self, key: &str, arg: usize) -> f32 {
        match self.phrases().iter().find(|p| p.key == key).map(|p| &p.args[arg]) {
            Some(CoachArg::Percent(v)) => *v,
            _ => f32::NAN,
        }
    }

    fn limits(&self) -> String {
        self.phrases().iter().filter(|p| p.key.starts_with("cc_limit")).map(|p| p.key.as_str()).collect::<Vec<_>>().join(" | ")
    }
}

/// `tools/limit-test`, "Jack says it": the sessions one after the other on one coach, check for check.
#[test]
fn the_limit_test_practice_of_the_csharp_tool() {
    let mut p = Practice::new(16.0);
    p.run();
    for n in 1..=3 {
        let best = p.coach.best_run(n).expect("the corners of the made-up lap are measured");
        assert!(best.valid() && !best.peak_lat.is_nan(), "T{n}");
    }
    assert!(p.said_key("cc_limit_fast_aero"), "the fast corners are where the car has more, with the downforce line: {}", p.limits());
    let before = p.percent_of("cc_limit_fast_aero", 0);
    assert!(before > 78.0 && before < 86.0, "with the share in use (about 82%): {before}");
    assert!(
        p.phrases().iter().any(|ph| ph.key == "cc_limit_corner" && matches!(&ph.args[0], CoachArg::Turn(t) if t.turn.number == 3)),
        "and the corner to start with: the fast one"
    );
    assert_eq!(p.phrases().iter().filter(|ph| ph.key.starts_with("cc_limit_fast")).count(), 1, "once in the session");

    p.run();
    assert!(!p.said_starting(&["cc_limit"]), "the same car and the same share: not said again: {}", p.limits());

    p.fast = 17.8;
    p.run();
    assert!(p.said_key("cc_limit_progress_fast"), "a session later at 91%: the progress: {}", p.limits());
    assert!((p.percent_of("cc_limit_progress_fast", 0) - before).abs() <= 0.5, "from the old share");
    let now = p.percent_of("cc_limit_progress_fast", 1);
    assert!(now > 88.0 && now < 95.0, "to the new: {now}");

    p.fast = 19.5;
    p.run();
    assert!(p.said_key("cc_limit_progress_fast") && !p.said_key("cc_limit_braking_aero"), "progress once more, before anything else: {}", p.limits());

    p.run();
    assert!(p.said_key("cc_limit_braking_aero"), "the corners on the limit, the stops at two thirds: the brakes: {}", p.limits());
    let brakes = p.percent_of("cc_limit_braking_aero", 0);
    assert!(brakes > 55.0 && brakes < 80.0, "{brakes}");

    p.decel_scale = 1.5;
    p.run();
    assert!(p.said_key("cc_limit_progress_braking") && !p.said_key("cc_limit_all"), "first the progress on the brakes: {}", p.limits());

    p.run();
    assert!(p.said_key("cc_limit_all"), "on the car's limit everywhere: the time is in the line and the exits: {}", p.limits());
}

#[test]
fn the_limit_is_not_homework_in_qualifying_after_few_laps_or_from_a_thin_record() {
    let mut q = Practice::new(16.0);
    q.qualifying = true;
    q.run();
    assert!(!q.said_starting(&["cc_limit"]), "in qualifying there is no homework about the car: {}", q.limits());

    let mut few = Practice::new(16.0);
    few.laps = 4;
    few.run();
    assert!(!few.said_starting(&["cc_limit"]), "four laps are too few to say it");

    let mut low = Practice::new(16.0);
    low.limit = test_car("Test Low");
    low.run();
    assert!(!low.said_starting(&["cc_limit"]), "with a record few made Jack says nothing about the car's limit");
}

/// `tools/limit-test`, "Jack's short explanations".
#[test]
fn short_explanations_leave_the_background_out() {
    let mut long = Practice::new(19.5);
    long.wobble = true;
    long.decel_scale = 1.5;
    long.run();
    assert!(long.said_key("cc_focus") && long.said_starting(&["cc_rung_"]), "Jack starts on the corner, with its rung: {}", long.keys());

    let mut brief = Practice::new(19.5);
    brief.wobble = true;
    brief.decel_scale = 1.5;
    brief.coach.options.brief = true;
    brief.run();
    assert!(brief.said_key("cc_focus") && brief.said_starting(&["cc_diag_", "cc_plan_"]), "the corner and what to change: {}", brief.keys());
    assert!(
        !brief.said_starting(&["cc_rung_", "cc_worth", "cc_guide_", "cc_ov_", "cc_review_last"]),
        "no skill ladder, worth, track notes or overview: {}",
        brief.keys()
    );
}

/// A practice in which the medium corner is driven carefully from the fourth lap on: what Jack does with it.
fn wobble_practice(laps: usize) -> Practice {
    let mut p = Practice::new(19.5);
    p.wobble = true;
    p.decel_scale = 1.5;
    p.laps = laps;
    p.run();
    p
}

#[test]
fn jack_picks_the_corner_that_loses_time_counts_down_to_it_and_says_how_it_went() {
    let mut p = wobble_practice(9);
    let events = p.coach.take_events();
    let chosen: Vec<(i32, FindingKind, SkillRung)> = events
        .iter()
        .filter_map(|e| match e {
            CornerCoachEvent::FocusChosen { turn, kind, rung } => Some((*turn, *kind, *rung)),
            _ => None,
        })
        .collect();
    assert!(!chosen.is_empty() && chosen[0].0 == 2, "the medium corner is the one to work on: {chosen:?}");
    let evidence = events.iter().filter_map(|event|match event{CornerCoachEvent::FocusEvidence(e)=>Some(e),_=>None}).collect::<Vec<_>>();
    assert_eq!(evidence.len(),chosen.len());
    let first=evidence[0];
    assert_eq!((first.turn,first.kind,first.rung),chosen[0]);
    assert!(first.clean>0 && first.clean<=first.passes && first.loss>0. && first.ref_seconds>0.);
    let counted = events.iter().filter(|e| matches!(e, CornerCoachEvent::RunMeasured { counted: true, .. })).count();
    assert!(counted >= 20, "every pass measured live is reported: {counted}");
    assert!(!events.iter().any(|e| matches!(e, CornerCoachEvent::LapSpoiled(_) | CornerCoachEvent::Incident(_))));

    // The intro names the corner and the loss, and what goes differently there
    let said = &p.coach.output().said;
    let intro = said.iter().find(|m| m.phrases.iter().any(|ph| ph.key == "cc_focus")).expect("the corner is announced");
    assert_eq!((intro.priority, intro.topic.as_str()), (3, "tech-focus"));
    let focus = intro.phrases.iter().find(|ph| ph.key == "cc_focus").unwrap();
    assert!(matches!(&focus.args[0], CoachArg::Turn(t) if t.turn.number == 2 && !t.short));
    assert!(matches!(focus.args[1], CoachArg::Seconds(s) if s > 0.2 && s < 2.0), "{:?}", focus.args[1]);
    assert!(intro.phrases.iter().any(|ph| ph.key.starts_with("cc_diag_")), "{intro}");
    assert!(intro.phrases.iter().any(|ph| ph.key == "cc_plan_brake"), "the first time he says how the count-down goes: {intro}");

    // The count-down: the instruction with the pedal pressure of the best pass (90 percent), then three, two, one
    // to the brake point, one to the turn-in and the throttle, with the other coaches quiet meanwhile
    let instruction = said.iter().find(|m| m.topic == "instruction").expect("the instruction before the count-down");
    assert!(instruction.timed && instruction.priority == 9);
    assert_eq!(instruction.phrases[0].key, "cc_instr_brake");
    assert_eq!(instruction.phrases[0].args[1], CoachArg::Percent(90.0));
    let cues = &p.coach.output().cues;
    // (the made-up driver is on the brakes 50 m early in these laps, so "brake" itself is not called any more)
    assert_eq!(cues[..6], [CueWord::Three, CueWord::Two, CueWord::One, CueWord::One, CueWord::TurnIn, CueWord::Power], "{cues:?}");
    assert!(!cues.contains(&CueWord::Brake), "{cues:?}");
    let windows = &p.coach.output().windows;
    assert!(windows.len() >= 2 && windows[0] && !windows[1], "{windows:?}");

    // Right after the corner: how it went
    let feedback: Vec<&CoachMessage> = said.iter().filter(|m| m.topic == "tech-feedback").collect();
    assert!(!feedback.is_empty(), "{}", p.keys());
    assert!(
        feedback.iter().any(|m| m.phrases.iter().any(|ph| ph.key.starts_with("cc_fb_"))),
        "feedback on the pass: {}",
        p.keys()
    );
    assert!(p.coach.output().logs.iter().any(|l| l.starts_with("focus: rung ") && l.contains("T2 verlies ")));
    assert!(p.coach.output().logs.iter().any(|l| l.starts_with("feedback T2: verlies ")));
    assert!(p.coach.output().prepared >= 1);

    // What the session knows by now
    assert_eq!(p.coach.completed_laps(), 8);
    assert_eq!(p.coach.session_runs(2).len(), 8, "eight passes of the medium corner counted (not the first lap)");
    let loss = p.coach.recent_loss(2, 3).expect("a loss to name");
    assert!(loss > 0.2, "{loss}");
    assert_eq!(p.coach.loss_ranking()[0].0.number, 2);
    let findings = p.coach.diagnose_turn(&map().turns[1]);
    assert!(findings.iter().any(|x| x.kind == FindingKind::ApexSlow), "{findings:?}");
    let control = p.coach.control().expect("a map, so a control score");
    assert!(control.corners >= 1 && control.min_speed_delta > 0.0, "{control:?}");
}

#[test]
fn the_driver_talks_to_jack_about_his_corner_work() {
    let mut p = wobble_practice(7);
    let turns = map().turns;
    assert_eq!(p.coach.focus_turn().map(|t| t.number), Some(2));

    // Questions
    let losing = p.coach.where_losing();
    assert_eq!(losing.phrases[0].key, "talk_losing");
    assert!(matches!(&losing.phrases[0].args[0], CoachArg::Turn(t) if t.turn.number == 2 && t.short));
    assert!(losing.phrases.len() >= 2 && losing.phrases[1].key.starts_with("cc_diag_"), "{losing}");
    let brake = p.coach.brake_point_for(Some(&turns[0]));
    assert_eq!(brake.phrases[0].key, "talk_brake");
    assert_eq!(brake.phrases[0].args[1], CoachArg::Percent(90.0));
    assert_eq!(brake.phrases[1].key, "talk_brake_before", "braked a hundred metres before the turn-in: {brake}");
    assert_eq!(brake.phrases[1].args[0], CoachArg::Meters(100.0));
    assert_eq!(p.coach.brake_point_for(None).phrases[0].key, "talk_brake", "without a corner named: the one worked on");
    let (gear_turn, best_gear, last_gear) = p.coach.gear_now().expect("a best pass of the corner worked on");
    assert_eq!((gear_turn.number, best_gear, last_gear), (2, 3, 3));
    assert_eq!(p.coach.focus_line().unwrap().phrases[0].key, "talk_doing_focus");
    let work = p.coach.what_to_work_on().expect("the corner being worked on");
    assert_eq!(work.phrases[0].key, "talk_work_on");
    assert_eq!(p.coach.lap_review(0.0, 60.0).phrases[0].key, "talk_lap_none");
    assert_eq!(p.coach.lap_review(60.0, 60.0).phrases[0].key, "talk_lap_review_best");
    let review = p.coach.lap_review(61.0, 60.0);
    assert_eq!(review.phrases[0].key, "talk_lap_review", "{review}");
    assert!(matches!(&review.phrases[0].args[2], CoachArg::Turn(t) if t.turn.number == 2));

    // Another corner, by name
    assert_eq!(p.coach.request_corner(Some(&turns[1])), CornerRequestResult::Already);
    assert_eq!(p.coach.request_corner(Some(&turns[0])), CornerRequestResult::Started);
    assert_eq!(p.coach.focus_turn().map(|t| t.number), Some(1));
    p.drive_lap(true);
    assert!(p.said_starting(&["cc_focus_chosen"]), "the corner asked for is announced: {}", p.keys());

    // Another corner, any: the one asked for rests, and with nothing else worth the work Jack says so
    let result = p.coach.request_corner(None);
    assert!(matches!(result, CornerRequestResult::Started | CornerRequestResult::NothingElse), "{result:?}");
    assert_ne!(p.coach.focus_turn().map(|t| t.number), Some(1));
    p.drive_lap(true);
    assert!(p.said_key("cc_talk_other"), "{}", p.keys());

    // Traffic: the corners of the last seconds do not count
    let before = p.coach.session_runs(3).len();
    let (passes, _) = p.coach.note_traffic();
    assert_eq!(passes, 0, "the corner just driven is only measured a little past its stretch");
    assert!(p.coach.take_events().iter().any(|e| matches!(e, CornerCoachEvent::LapSpoiled(_))));
    p.drive_lap(true);
    assert_eq!(p.coach.session_runs(3).len(), before, "when it is measured it is not counted");
    assert!(p.coach.output().logs.iter().any(|l| l.starts_with("T3 lap ") && l.ends_with(": traffic_said, niet meegeteld")));
    assert_eq!(p.coach.note_no_traffic().0, 0, "nothing Jack himself threw away as traffic");

    // Not in a race, not without a map, not when calm laps were asked for
    p.coach.hold_new_work = Some(Box::new(|| true));
    assert_eq!(p.coach.request_corner(None), CornerRequestResult::Calm);
    p.coach.hold_new_work = None;
    p.coach.set_mode(CoachMode::Race);
    assert_eq!(p.coach.request_corner(None), CornerRequestResult::NotTeaching);
    assert!(p.coach.focus_turn().is_none(), "no corner work in a race");
    let mut bare = CornerCoach::new(Recorder::default());
    bare.start_session(3000.0, None, CoachMode::Technique, None);
    assert_eq!(bare.request_corner(None), CornerRequestResult::NoMap);
    assert_eq!(bare.what_to_work_on().unwrap().phrases[0].key, "talk_work_none");
    assert_eq!(bare.where_losing().phrases[0].key, "talk_losing_early");
    assert_eq!(bare.brake_point_for(None).phrases[0].key, "talk_brake_which");
    assert!(bare.gear_now().is_none() && bare.focus_line().is_none());
}

#[test]
fn the_session_clock_ends_the_homework_and_the_session_is_wrapped_up() {
    let mut p = Practice::new(19.5);
    p.wobble = true;
    p.decel_scale = 1.5;
    p.start();
    let mut left = 420.0f32;
    for n in 0..8 {
        for s in lap(p.slow, p.medium, p.fast, p.decel_scale, n >= 3) {
            p.clock += 1.0 / s.speed.max(1.0);
            left -= 1.0 / s.speed.max(1.0);
            p.coach.set_session_clock(left);
            p.coach.update(&s, false, Some(p.clock));
            if s.lap_distance == 2999.0 {
                // The app reports the lap at the line
                p.coach.on_lap_time(55.0 + if n >= 3 { 1.0 } else { 0.0 }, true, n == 0);
            }
        }
        if left <= 0.0 {
            break;
        }
    }
    assert!(left <= 0.0, "the clock ran out in the laps driven: {left}");
    assert!(p.said_key("cc_last_lap"), "the last lap is called: {}", p.keys());
    p.coach.pause();
    let wrap = p.coach.output().said.last().expect("the wrap is said at once");
    assert_eq!((wrap.topic.as_str(), wrap.priority, wrap.max_delay), ("session-end", 8, 60.0));
    assert_eq!(wrap.phrases[0].key, "cc_wrap_intro");
    assert!(matches!(wrap.phrases.last().unwrap().key.as_str(), "cc_wrap_next" | "cc_wrap_plain"), "{wrap}");
    assert!(p.coach.focus_turn().is_none());
    let said = p.coach.output().said.len();
    p.coach.pause();
    assert_eq!(p.coach.output().said.len(), said, "once");
}

#[test]
fn jack_remembers_the_earlier_sessions() {
    let earlier = |best: f32| SessionMemory { car: "GT".into(), session_type: "Practice".into(), best_lap: best, laps: 9, ..Default::default() };

    // The first time here
    let mut first = Practice::new(19.5);
    first.laps = 2;
    first.start();
    first.coach.set_recall(Some(SessionRecall::new(Vec::new(), "GT", false)));
    first.drive_lap(false);
    first.drive_lap(false);
    assert!(first.said_key("mem_first_visit"), "{}", first.keys());
    assert!(first.coach.output().logs.iter().any(|l| l == "memory: mem_first_visit (0 earlier sessions here)"));

    // A best to beat, and the lap that beats it
    let mut again = Practice::new(19.5);
    again.start();
    again.coach.set_recall(Some(SessionRecall::new(vec![earlier(57.0)], "GT", false)));
    again.drive_lap(false);
    again.drive_lap(false);
    let best = again.phrases().into_iter().find(|ph| ph.key == "mem_last_best").expect("the best from before").clone();
    assert_eq!(best.args[0], CoachArg::LapTimeValue(57.0));
    again.coach.on_lap_time(57.5, true, true);
    assert!(!again.coach.last_lap_beat_memory());
    again.coach.on_lap_time(56.0, true, true);
    assert!(again.coach.last_lap_beat_memory());
    again.coach.on_lap_time(55.0, true, true);
    assert!(!again.coach.last_lap_beat_memory(), "said once a session");
    again.drive_lap(false);
    let beat = again.phrases().into_iter().find(|ph| ph.key == "mem_beat_best").expect("Jack says so").clone();
    assert!(matches!(beat.args[0], CoachArg::Seconds(s) if (s - 1.0).abs() < 1e-4));

    // The corner worked on last time comes first in the memory line
    let mut review = Practice::new(19.5);
    review.start();
    review.coach.preferred_turn = Some(3);
    review.coach.set_recall(Some(SessionRecall::new(vec![earlier(57.0)], "GT", false)));
    review.drive_lap(false);
    review.drive_lap(false);
    assert!(review.said_key("mem_focus_again"), "{}", review.keys());
}

#[test]
fn the_conditions_and_the_history_set_the_bar() {
    let mut p = wobble_practice(5);
    assert!(!p.coach.has_history());
    let best_dry = Arc::clone(p.coach.best_run(2).unwrap());
    p.coach.switch_conditions(true);
    assert!(p.coach.best_run(2).is_none(), "a dry pass is no yardstick in the wet");
    p.coach.reset_bests();
    assert!(Arc::ptr_eq(p.coach.best_run(2).unwrap(), &best_dry), "this session's dry runs come back");

    // A quicker pass from an earlier session is the mark once it is driven (nearly) again
    let quicker = |by: f32| CornerRun { corner_time: best_dry.corner_time - by, source: "history".into(), ..(*best_dry).clone() };
    p.coach.add_history(vec![quicker(0.30), quicker(0.28)]);
    assert!(p.coach.has_history());
    let best = p.coach.best_run(2).unwrap();
    assert_eq!(best.source, "history");
    assert!((best_dry.tech_time() - best.tech_time() - 0.30).abs() < 1e-3);
    // A single lucky one is not trusted: the next one is
    let mut lone = wobble_practice(5);
    let own = Arc::clone(lone.coach.best_run(2).unwrap());
    lone.coach.add_history(vec![CornerRun { corner_time: own.corner_time - 2.0, source: "history".into(), ..(*own).clone() }]);
    assert!(Arc::ptr_eq(lone.coach.best_run(2).unwrap(), &own));
}

#[test]
fn the_quick_passes_give_the_pressure_band_and_the_best_that_is_trusted() {
    let run = |tech: f32, peak: f32| {
        Arc::new(CornerRun { corner_time: tech, brake_point: Some(100.0), peak_brake: peak, valid: true.into(), ..Default::default() })
    };
    // Within 0.15 s or 2.5% of the best (0.174 s here): five passes with 82, 86, 60, 69 and 90 percent
    let sorted = vec![run(6.96, 0.82), run(7.00, 0.86), run(7.05, 0.60), run(7.10, 0.69), run(7.12, 0.90), run(7.60, 0.30)];
    let band = CornerCoach::<Recorder>::quick_pressures(&sorted, &sorted[0]).expect("five quick passes that braked");
    assert_eq!((band.low, band.high), (0.60, 0.90));
    assert!(!band.matters());
    assert!(CornerCoach::<Recorder>::quick_pressures(&sorted[..1], &sorted[0]).is_none(), "one quick pass: its own pressure counts");
    let unbraked = Arc::new(CornerRun { corner_time: 6.9, ..Default::default() });
    assert!(CornerCoach::<Recorder>::quick_pressures(&sorted, &unbraked).is_none());

    assert!(Arc::ptr_eq(CornerCoach::<Recorder>::confirmed_best(&sorted), &sorted[0]));
    let lucky = vec![run(6.0, 0.8), run(6.96, 0.8), run(7.00, 0.8)];
    assert!(Arc::ptr_eq(CornerCoach::<Recorder>::confirmed_best(&lucky), &lucky[1]), "a best counts once it is driven again");
    let apart = vec![run(6.0, 0.8), run(6.5, 0.8), run(7.0, 0.8)];
    assert!(Arc::ptr_eq(CornerCoach::<Recorder>::confirmed_best(&apart), &apart[1]));
}

#[test]
fn the_lines_get_their_keys_and_values_from_the_finding() {
    type Jack = CornerCoach<Recorder>;
    assert_eq!(Jack::diagnosis_key(FindingKind::BrakeEarly), "cc_diag_brake_early");
    assert_eq!(Jack::gain_key(FindingKind::GripUnusedExit), "cc_gain_grip_unused_exit");
    assert_eq!(Jack::rival_key(FindingKind::LineApexWide).as_deref(), Some("cc_rv_line_apex_wide"));
    assert_eq!(Jack::rival_key(FindingKind::BrakeLate), None);
    let finding = |kind, value, reference| CornerFinding::new(kind, value, reference, 1.5);
    assert_eq!(Jack::diagnosis_args(&finding(FindingKind::BrakeTooHard, 80.0, 60.0)), [CoachArg::Percent(80.0), CoachArg::Percent(60.0)]);
    assert_eq!(Jack::diagnosis_args(&finding(FindingKind::ApexSlow, 6.0, 120.0)), [CoachArg::Kph(6.0)]);
    assert_eq!(Jack::diagnosis_args(&finding(FindingKind::LiftTooMuch, 40.0, 70.0)), [CoachArg::Percent(70.0)]);
    assert_eq!(Jack::diagnosis_args(&finding(FindingKind::Gear, 2.0, 3.0)), [CoachArg::GearNo(3), CoachArg::GearNo(2)]);
    assert_eq!(Jack::diagnosis_args(&finding(FindingKind::GripLeftApex, 11.0, 0.0)), [CoachArg::Percent(11.0)]);
    assert_eq!(Jack::diagnosis_args(&finding(FindingKind::LineTight, 9.0, 35.0)), [CoachArg::Meters(9.0)]);
    assert!(Jack::diagnosis_args(&finding(FindingKind::ThrottleEarly, 9.0, 0.0)).is_empty());
    assert!(Jack::diagnosis_args(&finding(FindingKind::BrakeWhileTurning, 9.0, 2.0)).is_empty());

    // What the tyres say about the fault named first (tools/grip-test)
    let all = [finding(FindingKind::ApexSlow, 7.0, 90.0), finding(FindingKind::GripLeftApex, 11.0, 0.0), finding(FindingKind::ExitSlow, 4.0, 0.0)];
    assert_eq!(Jack::grip_why(&all[0], &all).map(|x| x.kind), Some(FindingKind::GripLeftApex));
    assert!(Jack::grip_why(&all[2], &all).is_none());

    // More speed through the slowest point, given back on the exit
    let map = map();
    let best = CornerRun { min_speed: 30.0, full_throttle: Some(1400.0), throttle_on: Some(1330.0), ..Default::default() };
    let hot = CornerRun { min_speed: 31.0, full_throttle: Some(1425.0), throttle_on: Some(1330.0), ..Default::default() };
    let (more, later) = Jack::gave_speed_back(&hot, &best, &map).expect("3.6 km/h more and 25 m later to full throttle");
    assert!((more - 3.6).abs() < 1e-3 && later == 25.0);
    assert!(Jack::gave_speed_back(&CornerRun { full_throttle: Some(1405.0), ..hot.clone() }, &best, &map).is_none());
    assert!(Jack::gave_speed_back(&CornerRun { min_speed: 30.2, ..hot.clone() }, &best, &map).is_none());
    assert!(Jack::gave_speed_back(&best, &hot, &map).is_none());
}

#[test]
fn the_fastest_lap_on_record_is_measured_like_your_own() {
    let mut p = wobble_practice(6);
    assert!(p.coach.rival_run(2).is_none(), "no fastest lap, no comparison");
    let quick = lap(17.5, 18.5, 20.5, 1.5, false);
    p.coach.set_rival("Ada", 54.0, &quick, false, false);
    let rival = p.coach.rival_run(2).expect("the corner is measured in the middle of three laps");
    assert!(rival.valid() && rival.source == "rival" && rival.lap == 1);
    assert!(p.coach.output().logs.iter().any(|l| l == "snelste ronde gemeten: 3 van 3 bochten"), "{:?}", p.coach.output().logs.last());
    assert!(!p.coach.rival_is_group());
    p.coach.set_rival("the fast laps", 54.0, &quick, false, true);
    assert!(p.coach.rival_is_group());
    p.coach.set_rival("nobody", 0.0, &[], false, true);
    assert!(!p.coach.rival_is_group() && p.coach.rival_run(2).is_none());
    assert!(p.coach.overview().is_some(), "the lap at a glance, once the map is final");
    assert_eq!(CornerCoach::<Recorder>::spoken_turn_count(&map()), 3);
}

// ── tools/lost-laps-test: what Jack answers when asked ──

const LENGTH: f32 = 6000.0;

/// A track of 6000 m with eight corners; the third and fourth are one chicane (seven corners to the driver).
fn ring() -> TrackCornerMap {
    let turn = |number, start: f32, end: f32, part: i32, size: i32| TrackTurn {
        // A corner's stretch starts just before its brake point; the second part of a chicane starts where the first
        // ends
        number,
        start,
        end,
        apex: (start + end) / 2.0,
        segment_start: if part > 1 { start - 15.0 } else { start - 120.0 },
        braked: true,
        min_speed_kph: 90.0,
        group_part: part,
        group_size: size,
        grouped_with_next: part == 1,
        ..Default::default()
    };
    TrackCornerMap {
        track_length: LENGTH,
        turns: vec![
            turn(1, 300.0, 400.0, 0, 0),
            turn(2, 1000.0, 1100.0, 0, 0),
            turn(3, 1900.0, 1960.0, 1, 2),
            turn(4, 1990.0, 2050.0, 2, 2),
            turn(5, 3200.0, 3320.0, 0, 0),
            turn(6, 3900.0, 4000.0, 0, 0),
            turn(7, 4600.0, 4700.0, 0, 0),
            turn(8, 5300.0, 5400.0, 0, 0),
        ],
        ..Default::default()
    }
}

fn many(at: f64, count: usize, drivers: &[i32]) -> Vec<(f64, i32)> {
    (0..count).map(|i| (at + i as f64 * 1.5, drivers[i % drivers.len()])).collect()
}

fn verdicts(lost: &[(f64, i32)], laps: i32, kept: i32, four_lost: i32) -> Option<TrackVerdicts> {
    let lost_at: Vec<serde_json::Value> = lost.iter().map(|l| json!([l.0, l.1])).collect();
    TrackVerdicts::parse(&json!({
        "version": 1, "game": "Made Up Sim", "track": "Made Up Ring", "variation": "GP", "drivers": 6,
        "track_length": LENGTH, "laps": laps + 10, "laps_judged": laps, "verdict_known": true, "lost": lost.len(),
        "wheels_from": "terrain", "four_off": {"kept": kept, "lost": four_lost, "lost_share": null},
        "edge_points": null, "lost_at": lost_at,
    }))
}

fn asked(verdicts: Option<TrackVerdicts>, with_map: Option<TrackCornerMap>, brief: bool) -> CornerCoach<Recorder> {
    let mut coach = CornerCoach::new(Recorder::default());
    coach.options.brief = brief;
    coach.start_session(LENGTH, with_map, CoachMode::Technique, None);
    coach.set_track_verdicts(verdicts);
    coach
}

fn keys(m: &CoachMessage) -> String {
    m.phrases.iter().map(|p| p.key.as_str()).collect::<Vec<_>>().join("+")
}

fn turn_number(arg: &CoachArg) -> i32 {
    match arg {
        CoachArg::Turn(t) => t.turn.number,
        _ => -1,
    }
}

#[test]
fn the_lost_laps_test_answers_of_the_csharp_tool() {
    let busy: Vec<(f64, i32)> =
        [many(1040.0, 12, &[1, 2, 3]), many(2010.0, 8, &[2, 4]), many(3260.0, 3, &[5]), vec![(700.0, 1), (2700.0, 3)]].concat();
    let read = verdicts(&busy, 200, 90, 10).expect("the night's file reads");

    let two = asked(Some(read.clone()), Some(ring()), false).where_laps_are_taken();
    assert_eq!(keys(&two), "talk_limits_two+talk_limits_four", "two corners close in count, and how strict the game is");
    assert_eq!((turn_number(&two.phrases[0].args[0]), turn_number(&two.phrases[0].args[1])), (2, 3), "in the order driven");
    assert_eq!(two.phrases[1].args[0], CoachArg::Percent(10.0));

    let one_corner = verdicts(&[many(1040.0, 14, &[1, 2, 3]), many(2010.0, 5, &[2, 4]), many(3260.0, 6, &[5, 6])].concat(), 200, 3, 2);
    let one = asked(one_corner, Some(ring()), false).where_laps_are_taken();
    assert_eq!(keys(&one), "talk_limits_one", "one corner well ahead of the next, no word on strictness without enough to tell");
    assert_eq!(turn_number(&one.phrases[0].args[0]), 2);
    assert_eq!(one.phrases[0].args[1], CoachArg::Percent(56.0));

    let even: Vec<(f64, i32)> =
        [350.0, 1040.0, 2010.0, 3260.0, 3950.0, 4650.0, 5350.0].iter().flat_map(|&at| many(at, 4, &[1, 2])).collect();
    let spread = asked(verdicts(&even, 400, 0, 0), Some(ring()), false).where_laps_are_taken();
    assert_eq!(keys(&spread), "talk_limits_spread", "no corner stands out");
    assert_eq!(spread.phrases[0].args[0], CoachArg::Percent(7.0), "the share of all laps the game took");

    let clean = asked(verdicts(&[], 300, 0, 0), Some(ring()), false).where_laps_are_taken();
    assert_eq!(keys(&clean), "talk_limits_spread");
    assert_eq!(clean.phrases[0].args[0], CoachArg::Percent(0.0), "nothing lost: none, not a made-up percent");

    assert_eq!(keys(&asked(None, Some(ring()), false).where_laps_are_taken()), "talk_limits_unknown");
    assert_eq!(keys(&asked(verdicts(&busy, 12, 0, 0), Some(ring()), false).where_laps_are_taken()), "talk_limits_unknown", "too few laps");
    assert_eq!(keys(&asked(Some(read.clone()), None, false).where_laps_are_taken()), "talk_limits_unknown", "before there is a map");
    assert_eq!(keys(&asked(Some(read.clone()), Some(ring()), true).where_laps_are_taken()), "talk_limits_two", "short explanations");
    assert_eq!(asked(Some(read.clone()), Some(ring()), false).verdict_spots().len(), 2);
    assert_eq!(asked(None, Some(ring()), false).verdict_spots().len(), 0);

    let mut logged = asked(Some(read), Some(ring()), false);
    logged.verdict_spots();
    logged.verdict_spots();
    let logs = &logged.output().logs;
    assert_eq!(logs[0], "waar het spel de ronde afkeurt: 25 van 200 ronden kwijt, 6 rijders, vier wielen ernaast kost de ronde in 10%");
    assert_eq!(logs.iter().filter(|l| l.starts_with("waar het spel de ronde afkeurt, per bocht: ")).count(), 1, "worked out once");
    assert!(logs[1].ends_with("; eruit: T2, T3"), "{}", logs[1]);
}

#[test]
fn the_options_are_the_csharp_defaults_and_a_session_needs_a_track() {
    let options = CornerCoachOptions::default();
    assert_eq!(
        (options.audio_latency, options.cue_shift, options.reaction_lead, options.brake_count_spacing, options.quick_count_spacing),
        (0.15, 0.0, 0.25, 1.0, 0.65)
    );
    assert_eq!((options.min_cue_gap, options.min_focus_loss, options.max_attempts, options.cooldown_laps), (0.6, 0.08, 5, 8));
    assert!(options.incident_loss == 1.5 && options.countdown_enabled && !options.brief);

    let mut coach = CornerCoach::new(Recorder::default());
    assert_eq!(coach.mode(), CoachMode::Off);
    coach.start_session(300.0, None, CoachMode::Technique, None);
    assert!(coach.trace().is_none(), "under 500 m is no track");
    coach.update(&CoachSample::new(10.0, 1.0, 30.0, 1.0, 0.0, 0.0, 3, 0.0, 0.0, false, false), false, None);
    coach.start_session(3000.0, Some(TrackCornerMap { track_length: 3100.0, ..map() }), CoachMode::Race, None);
    assert!(coach.map().is_none(), "a map of another length is not this track's");
    coach.set_map_and_history(Some(map()), Vec::new());
    assert_eq!(coach.map().map(|m| m.turns.len()), Some(3));
    assert!(coach.output().logs.iter().any(|l| l == "kaart geladen: 3 bochten"));
    // A message from outside goes through the same queue, and a newer one of the same topic replaces the older
    coach.enqueue(CoachMessage::with(5, "race").add("old", vec![]));
    coach.enqueue(CoachMessage::with(5, "race").add("new", vec![]));
    coach.update(&CoachSample::new(10.0, 1.0, 30.0, 1.0, 0.0, 0.0, 3, 0.0, 0.0, false, false), false, Some(1.0));
    assert_eq!(coach.output().said.iter().map(keys).collect::<Vec<_>>(), ["new"]);
}

#[test]
fn brake_trainer_prefers_own_trace_and_refreshes_when_pressure_changes() {
    use crate::coaching::{BrakeTraceSource, BrakeTrainer};

    let mut coach = CornerCoach::new(Recorder::default());
    let mut trainer = BrakeTrainer::default();
    let mut at = |coach: &mut CornerCoach<Recorder>| trainer.update(coach, 270.0, 60.0, 0.0, 1.0);
    coach.start_session(3000.0, Some(map()), CoachMode::Technique, None);
    assert!(at(&mut coach).is_none());
    coach.set_rival("Fast", 60.0, &lap(16.9, 17.3, 18.0, 1.0, false), false, false);
    assert_eq!(at(&mut coach).unwrap().source, BrakeTraceSource::Reference);
    let sample = coach.rival_run(1).unwrap();
    let history = (*sample).clone();
    history.window.set(None);
    coach.best.insert(1, Arc::new(history));
    assert!(at(&mut coach).is_none(), "a stored best prevents an unrelated reference target");

    let own = Arc::new((*sample).clone());
    own.valid.set(true);
    own.pressure.set(Some(PressureBand::new(0.65, 0.75)));
    coach.session_runs.entry(1).push(own.clone());
    let meter = at(&mut coach).unwrap();
    assert_eq!((meter.source, meter.target), (BrakeTraceSource::Own, 0.70));
    own.pressure.set(Some(PressureBand::new(0.85, 0.95)));
    assert_eq!(at(&mut coach).unwrap().target, 0.90);
    own.valid.set(false);
    assert!(at(&mut coach).is_none());

    let mut provisional = map();
    provisional.provisional = true;
    coach.start_session(3000.0, Some(provisional), CoachMode::Technique, None);
    coach.best.insert(1, sample);
    assert!(at(&mut coach).is_none());
    assert_eq!(trainer.next_brake, None);
}

#[test]
fn brake_feedback_is_short_spaced_and_skips_the_focus_corner() {
    use crate::coaching::{BrakeTraceSource, BrakeZoneResult, CornerTargets};

    let mut coach = CornerCoach::new(Recorder::default());
    coach.start_session(3000.0, Some(map()), CoachMode::Technique, None);
    let good = BrakeZoneResult {
        turn: 1,
        source: BrakeTraceSource::Own,
        score: 0.86,
        early_metres: None,
        late_metres: None,
        peak_under: 0.0,
        peak_over: 0.0,
        bleed_under: 0.0,
        bleed_over: 0.0,
        peak: 0.8,
    };
    let late = BrakeZoneResult { score: 0.55, late_metres: Some(20.0), ..good };
    assert_eq!(coach.brake_zone_done(late), Some("cc_bt_late"));
    let message = coach.pending.last().unwrap();
    assert_eq!((message.topic.as_str(), message.max_delay, message.priority), ("tech-brake", 15.0, 5));
    assert!(matches!(message.phrases[0].args[1], CoachArg::Meters(20.0)));
    coach.clock = 16.0;
    assert_eq!(coach.brake_zone_done(late), None, "same verdict, same lap");
    assert_eq!(coach.brake_zone_done(good), Some("cc_bt_better"));
    assert!(matches!(coach.pending.last().unwrap().phrases[0].args[1], CoachArg::Percent(86.0)));
    coach.clock += 10.0;
    assert_eq!(coach.brake_zone_done(late), None, "corrections spaced by fifteen seconds");
    coach.clock += 5.0;
    assert_eq!(coach.brake_zone_done(late), Some("cc_bt_late"));
    coach.clock += 8.0;
    assert_eq!(coach.brake_zone_done(good), Some("cc_bt_better"));

    let turn = map().turns[0].clone();
    let best = Arc::new(CornerRun { brake_point: Some(300.0), peak_brake: 0.8, ..Default::default() });
    let targets = CornerTargets { turn: turn.clone(), best };
    assert_eq!(focus::plan_key(&targets, false), "cc_plan_brake_quiet");
    assert_eq!(focus::plan_key(&targets, true), "cc_plan_brake");
    coach.focus = Some(focus::Focus::new(
        turn.clone(), vec![turn], targets, 0.2, 4.0, Vec::new(), CoachMessage::new(),
        SkillRung::Consistency, FindingKind::BrakeTooSoft,
    ));
    coach.clock += 20.0;
    assert_eq!(coach.brake_zone_done(late), None);
    coach.set_mode(CoachMode::Race);
    assert_eq!(coach.brake_zone_done(good), None);
    coach.start_session(3000.0, Some(map()), CoachMode::Technique, None);
    assert_eq!(coach.brake_zone_done(good), Some("cc_bt_good"), "new session resets feedback");
}
