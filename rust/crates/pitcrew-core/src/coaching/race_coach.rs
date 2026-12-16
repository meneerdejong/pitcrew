//! Jack's race tactics on the real corner coach: [`RaceCoach`] for [`CornerCoach`].
//!
//! The C# `RaceTactics` holds a `CornerCoach` and calls it directly (`_coach.Map`, `_coach.Mode`, `_coach.Enqueue`,
//! `_coach.LossRanking()`, `_coach.DiagnoseTurn(turn)`). The Rust tactics were ported before the coach and ask for
//! those five through the trait [`RaceCoach`]; this is the coach answering them, so the owner writes
//! `tactics.update(&mut coach, ...)` with the coach itself. The coach's `Incident` event is a
//! [`CornerCoachEvent::Incident`](super::corner_coach::CornerCoachEvent) the owner passes on to
//! [`RaceTactics::on_incident`](super::race_tactics::RaceTactics::on_incident).

use std::sync::Arc;

use super::coach_messages::{CoachMessage, CoachMode, CoachPhrase, CornerCoachOutput};
use super::corner_coach::CornerCoach;
use super::race_tactics::RaceCoach;
use super::track_corner_map::{TrackCornerMap, TrackTurn};

impl<O: CornerCoachOutput> RaceCoach for CornerCoach<O> {
    fn map(&self) -> Option<Arc<TrackCornerMap>> {
        CornerCoach::map(self).cloned()
    }

    fn mode(&self) -> CoachMode {
        CornerCoach::mode(self)
    }

    fn enqueue(&mut self, message: CoachMessage) {
        CornerCoach::enqueue(self, message);
    }

    fn loss_ranking(&self) -> Vec<(TrackTurn, f32)> {
        CornerCoach::loss_ranking(self)
    }

    /// Each finding as the tactics say it: `DiagnosisKey(f.Kind)` with `DiagnosisArgs(f)`.
    fn diagnose_turn(&self, turn: &TrackTurn) -> Vec<CoachPhrase> {
        CornerCoach::diagnose_turn(self, turn)
            .iter()
            .map(|f| CoachPhrase::new(Self::diagnosis_key(f.kind), Self::diagnosis_args(f)))
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::coaching::coach_messages::CueWord;
    use crate::coaching::coach_replay::testing::{lap, map};
    use crate::coaching::race_tactics::RaceTactics;

    /// What Jack said, in order; speech takes four seconds.
    #[derive(Default)]
    struct Recorder {
        said: Vec<CoachMessage>,
    }

    impl CornerCoachOutput for Recorder {
        fn estimate(&mut self, _message: &CoachMessage) -> f32 {
            4.0
        }
        fn prepare(&mut self, _message: &CoachMessage) {}
        fn say(&mut self, message: &CoachMessage) {
            self.said.push(message.clone());
        }
        fn cue(&mut self, _word: CueWord) {}
        fn cue_window(&mut self, _active: bool) {}
        fn map_ready(&mut self, _map: &TrackCornerMap) {}
        fn log(&mut self, _text: &str) {}
    }

    /// Laps of the made-up practice of the corner coach's own tests; from the fourth on the medium corner is driven
    /// carefully.
    fn drive(coach: &mut CornerCoach<Recorder>, clock: &mut f32, laps: usize) {
        for n in 0..laps {
            for s in lap(16.9, 17.3, 19.5, 1.5, n >= 3) {
                *clock += 1.0 / s.speed.max(1.0);
                coach.update(&s, false, Some(*clock));
            }
        }
    }

    fn keys(coach: &CornerCoach<Recorder>) -> Vec<String> {
        coach.output().said.iter().flat_map(|m| m.phrases.iter().map(|p| p.key.clone())).collect()
    }

    #[test]
    fn the_corner_coach_answers_the_race_tactics() {
        let mut coach = CornerCoach::new(Recorder::default());
        coach.start_session(3000.0, Some(map()), CoachMode::Race, None);
        let mut clock = 0.0;
        drive(&mut coach, &mut clock, 9);

        // The trait gives what the coach itself gives: the same map, the mode, the ranking, the findings as phrases.
        let seen: &dyn RaceCoach = &coach;
        assert_eq!(seen.mode(), CoachMode::Race);
        assert!(Arc::ptr_eq(&seen.map().unwrap(), CornerCoach::map(&coach).unwrap()));
        let ranking = seen.loss_ranking();
        assert_eq!(ranking, CornerCoach::loss_ranking(&coach));
        assert!(!ranking.is_empty() && ranking[0].0.number == 2, "the careful corner loses most: {ranking:?}");
        assert!(ranking.windows(2).all(|w| w[0].1 >= w[1].1), "big first");
        let worst = &ranking[0].0;
        let findings = CornerCoach::diagnose_turn(&coach, worst);
        let phrases = seen.diagnose_turn(worst);
        assert!(!phrases.is_empty(), "the careful corner differs from the best pass");
        assert_eq!(phrases.len(), findings.len());
        for (phrase, finding) in phrases.iter().zip(&findings) {
            assert_eq!(phrase.key, CornerCoach::<Recorder>::diagnosis_key(finding.kind));
            assert!(phrase.key.starts_with("cc_diag_"));
            assert_eq!(phrase.args, CornerCoach::<Recorder>::diagnosis_args(finding));
        }

        // The tactics hand their lines to the coach, who says them when there is room.
        let mut tactics = RaceTactics::new();
        tactics.start_session(Some(10));
        tactics.on_race_start(&mut coach);
        drive(&mut coach, &mut clock, 1);
        assert!(keys(&coach).iter().any(|k| k == "rc_start"), "{:?}", keys(&coach));
    }

    #[test]
    fn outside_a_race_the_tactics_stay_silent_through_the_real_coach() {
        let mut coach = CornerCoach::new(Recorder::default());
        coach.start_session(3000.0, Some(map()), CoachMode::Technique, None);
        let mut tactics = RaceTactics::new();
        tactics.start_session(None);
        tactics.on_formation_lap(&mut coach);
        tactics.on_race_start(&mut coach);
        let mut clock = 0.0;
        drive(&mut coach, &mut clock, 1);
        assert!(!keys(&coach).iter().any(|k| k.starts_with("rc_")), "{:?}", keys(&coach));
    }
}
