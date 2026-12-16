//! Port of `Championship/RetiredRaceWatch.cs`.

use super::dotnet::is_white;
use super::ClassifiedCar;
use crate::models::{ParticipantData, RaceState};

/// The player is out of a championship race (retired, DNF, disqualified): the round still counts, as a DNF for him and
/// with the field's result for the AI. Until 22 October 2026 only a race the player finished was taken, so a
/// retirement lost the AI's results of that round, never counted the player's DNF and left the round open
/// (tools/champ-sim).
///
/// What AMS2 does after a retirement is not in any recording yet: the race may go on with the player watching, or the
/// game may go to the results. Both are covered. The result is taken as soon as every other car is home (finished or
/// out), and when the game leaves the race before that, the last order seen counts, the cars still running classified
/// where they ran.
#[derive(Debug, Clone, Default)]
pub struct RetiredRaceWatch {
    last: Option<Vec<ClassifiedCar>>,
}

impl RetiredRaceWatch {
    pub fn new() -> Self {
        Self::default()
    }

    /// The player is out and the round waits for the field.
    pub fn waiting(&self) -> bool {
        self.last.is_some()
    }

    pub fn is_out(state: RaceState) -> bool {
        matches!(state, RaceState::Retired | RaceState::DNF | RaceState::Disqualified)
    }

    /// A frame of the race. `player_state` is the player's own state from the participant list: the game's race state
    /// belongs to the car on screen, which after a retirement may be another one.
    ///
    /// Returns the classification once every other car is home; `None` while waiting, or when the player is not out.
    pub fn frame(&mut self, participants: &[ParticipantData], player_name: Option<&str>, player_state: RaceState) -> Option<Vec<ClassifiedCar>> {
        if !Self::is_out(player_state) {
            // On the grid or racing again: a restart, nothing waits any more (a finish is the ordinary way in)
            if matches!(player_state, RaceState::NotStarted | RaceState::Racing) {
                self.last = None;
            }
            return None;
        }

        let cars: Vec<&ParticipantData> = participants.iter().filter(|p| p.is_active && !is_white(&p.name)).collect();
        if cars.is_empty() {
            return None; // the list is gone: what was seen last stays
        }
        self.last = Some(cars.iter().map(|p| ClassifiedCar { name: p.name.clone(), position: p.race_position, dnf: Self::is_out(p.race_state) }).collect());

        let home = cars.iter().filter(|p| Some(p.name.as_str()) != player_name).all(|p| p.race_state == RaceState::Finished || Self::is_out(p.race_state));
        if home {
            self.take()
        } else {
            None
        }
    }

    /// The game left the race: the last order seen if the player was out and the field not yet home, else `None`.
    pub fn left(&mut self) -> Option<Vec<ClassifiedCar>> {
        self.take()
    }

    pub fn reset(&mut self) {
        self.last = None;
    }

    fn take(&mut self) -> Option<Vec<ClassifiedCar>> {
        self.last.take()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::championship_engine::sim::*;
    use crate::championship::dotnet::DotNetRandom;
    use crate::championship::livery_database::get_liveries;
    use crate::championship::RaceResult;

    fn car(name: &str, position: i32, state: RaceState) -> ParticipantData {
        ParticipantData { is_active: true, name: name.to_string(), race_position: position, race_state: state, ..Default::default() }
    }

    fn field(names: &[String], state: impl Fn(usize) -> RaceState) -> Vec<ParticipantData> {
        let mut cars: Vec<ParticipantData> = names.iter().enumerate().map(|(i, name)| car(name, i as i32 + 1, state(i))).collect();
        cars.push(car(PLAYER_NAME, names.len() as i32 + 1, RaceState::Retired));
        cars
    }

    // ── tools/champ-sim: the app's way in for a retirement ──
    #[test]
    fn a_retired_players_round_waits_for_the_field_and_then_counts() {
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(3);
        let mut engine = new_season(GT3, 20, 5, 10, &mut rng);
        drive_round(&mut engine, 5, liveries, 0.5, &mut rng);
        let points = engine.player.championship_points;
        let (grid, _) = engine.build_game_field_with(5, liveries, &mut rng);
        let names: Vec<String> = grid.iter().map(|d| d.name().to_string()).collect();

        // The player out on lap 3, the others still racing
        let mut watch = RetiredRaceWatch::new();
        let still_racing = field(&names, |_| RaceState::Racing);
        assert!(watch.frame(&still_racing, Some(PLAYER_NAME), RaceState::Retired).is_none() && watch.waiting());
        let home = field(&names, |i| if i == 4 { RaceState::Retired } else { RaceState::Finished });
        let classified = watch.frame(&home, Some(PLAYER_NAME), RaceState::Retired).expect("every other car is home");
        assert!(!watch.waiting());
        let player = classified.iter().find(|c| c.name == PLAYER_NAME).unwrap();
        assert!(player.dnf && classified.iter().filter(|c| c.dnf).count() == 2, "the player and an AI out");

        // That round counts: every AI's result, the player's DNF, no points for him
        let (races_before, round) = (engine.player.races, engine.current_round());
        let results = engine.match_results(&classified);
        engine.process_race_results_with(&results, Some(&RaceResult { driver_id: 0, finishing_position: player.position, dnf: true }), &mut rng);
        assert_eq!(results.len(), home.len() - 1);
        assert_eq!((engine.current_round(), engine.player.races, engine.player.dnf_count, engine.player.championship_points), (round + 1, races_before + 1, 1, points));

        // The game leaves the race before the others are home: the order as it was last seen counts, once
        let mut left = RetiredRaceWatch::new();
        left.frame(&still_racing, Some(PLAYER_NAME), RaceState::Retired);
        assert!(left.frame(&[], Some(PLAYER_NAME), RaceState::Retired).is_none()); // the list already gone
        let as_it_was = left.left().unwrap();
        assert_eq!((as_it_was.len(), as_it_was.iter().filter(|c| c.dnf).count()), (still_racing.len(), 1));
        assert!(left.left().is_none());

        // A restart after retiring drops the wait; a player who finished never waits
        let mut restart = RetiredRaceWatch::new();
        restart.frame(&still_racing, Some(PLAYER_NAME), RaceState::Retired);
        restart.frame(&still_racing, Some(PLAYER_NAME), RaceState::NotStarted);
        let mut finished = RetiredRaceWatch::new();
        finished.frame(&home, Some(PLAYER_NAME), RaceState::Finished);
        assert!(!restart.waiting() && restart.left().is_none() && !finished.waiting() && finished.left().is_none());
    }

    #[test]
    fn states_and_cars_that_do_not_count() {
        assert!(RetiredRaceWatch::is_out(RaceState::Retired) && RetiredRaceWatch::is_out(RaceState::DNF) && RetiredRaceWatch::is_out(RaceState::Disqualified));
        assert!(!RetiredRaceWatch::is_out(RaceState::Finished) && !RetiredRaceWatch::is_out(RaceState::Racing) && !RetiredRaceWatch::is_out(RaceState::Invalid));

        let mut watch = RetiredRaceWatch::new();
        let cars = [
            car("A", 1, RaceState::Finished),
            car("B", 2, RaceState::Disqualified),
            car(" ", 3, RaceState::Racing),
            ParticipantData { is_active: false, ..car("Gone", 4, RaceState::Racing) },
            car("Me", 5, RaceState::DNF),
        ];
        // The empty slot and the car that left are not waited for
        let done = watch.frame(&cars, Some("Me"), RaceState::DNF).unwrap();
        assert_eq!(done, [ClassifiedCar::new("A", 1, false), ClassifiedCar::new("B", 2, true), ClassifiedCar::new("Me", 5, true)]);

        // A state that is neither out nor a restart (finished, or none) leaves a wait as it is
        watch.frame(&[car("A", 1, RaceState::Racing), car("Me", 2, RaceState::Retired)], Some("Me"), RaceState::Retired);
        assert!(watch.frame(&cars, Some("Me"), RaceState::Invalid).is_none() && watch.waiting());
        watch.reset();
        assert!(!watch.waiting());
    }
}
