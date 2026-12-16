//! Port of `Coaching/SessionMemory.cs`.

use super::track_corner_map::{TrackCornerMap, TrackTurn};

/// One earlier session on this track and layout, as the coaches remember it (the owner, 21 October 2026: "let the
/// coaches have memory of previous sessions"). Built from what the app keeps of it anyway (the lap times, where the
/// car went off, the spins) and from the note the coaches leave at its end (the class position, Carlo's last setup
/// step): so it also works for the sessions driven before there was a memory.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct SessionMemory {
    pub session_id: i32,
    /// The game as stored ("Automobilista 2"); set for the sessions from other games
    /// ([`SessionRecall::other_games`]).
    pub game: String,
    /// When the session started: seconds on the clock the caller also gives [`WelcomeBack`](super::WelcomeBack) as
    /// "now" (the C# `DateTime` in UTC); `None` when not known (the C# `DateTime.MinValue`).
    pub started_utc: Option<f64>,
    pub car: String,
    /// The game's session state as stored (Practice, Qualify, Race, TimeAttack, Test).
    pub session_type: String,
    pub wet: bool,
    pub laps: i32,
    /// The best valid lap, 0 when there was none.
    pub best_lap: f32,
    /// Where each off began (lap distance, m). Only Automobilista 2 reports the surface; empty for the other games.
    pub off_distances: Vec<f32>,
    pub spins: i32,

    // ── From the note at the end of the session (sessions driven with the memory) ──
    /// The finishing place, in the class in a multiclass race; `None` when not noted.
    pub finish_rank: Option<i32>,
    pub grid_rank: Option<i32>,
    /// The cars in the race (in the class in a multiclass race).
    pub field_size: Option<i32>,
    /// The player's class, set only when the race had more than one.
    pub class_name: Option<String>,
    /// Carlo's last setup step, "Param|Axle|Direction|Symptom" (SetupChange), or `None`.
    pub setup_step: Option<String>,
}

impl SessionMemory {
    pub fn is_race(&self) -> bool {
        self.session_type == "Race"
    }

    pub fn is_practice_like(&self) -> bool {
        matches!(self.session_type.as_str(), "Practice" | "Test" | "Qualify" | "TimeAttack")
    }
}

/// The memory at the start of a session: the earlier sessions on this track and layout, newest first, and what the
/// coaches make of them. Laps in the other condition (wet against dry) are no mark to beat, so the bests compare like
/// with like.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct SessionRecall {
    pub sessions: Vec<SessionMemory>,
    pub car: String,
    pub wet: bool,
    /// The sessions on the same circuit in the other games, newest first (`CircuitIdentity`). Their lap times are no
    /// mark to beat (another car, other physics), but the circuit is no new one: Monza in RaceRoom after Monza in AMS2
    /// is not "the first time on this track" (the owner, 28 October 2026).
    pub other_games: Vec<SessionMemory>,
}

impl SessionRecall {
    pub fn new(sessions: Vec<SessionMemory>, car: &str, wet: bool) -> Self {
        Self { sessions, car: car.to_string(), wet, other_games: Vec::new() }
    }

    fn same_car(&self, s: &SessionMemory) -> bool {
        // `StringComparison.OrdinalIgnoreCase`
        s.car.to_uppercase() == self.car.to_uppercase()
    }

    /// Never driven on this track and layout in this game (in this profile).
    pub fn first_visit(&self) -> bool {
        self.sessions.is_empty()
    }

    /// The game with the most laps on this circuit among the others, or `None`.
    pub fn most_driven_other_game(&self) -> Option<&str> {
        let mut games: Vec<(&str, i32)> = Vec::new();
        for s in &self.other_games {
            match games.iter_mut().find(|g| g.0 == s.game) {
                Some(g) => g.1 += s.laps,
                None => games.push((&s.game, s.laps)),
            }
        }
        games.sort_by(|a, b| b.1.cmp(&a.1));
        games.into_iter().map(|g| g.0).find(|g| !g.is_empty())
    }

    /// The track is known, this car on it is not.
    pub fn new_car(&self) -> bool {
        !self.sessions.is_empty() && !self.sessions.iter().any(|s| self.same_car(s))
    }

    /// The last session with this car here.
    pub fn last_same_car(&self) -> Option<&SessionMemory> {
        self.sessions.iter().find(|s| self.same_car(s))
    }

    /// The best laps of the sessions with this car here in the same condition, newest first.
    pub fn bests_same_car(&self) -> Vec<f32> {
        self.sessions
            .iter()
            .filter(|s| self.same_car(s) && s.wet == self.wet && s.best_lap > 0.0)
            .map(|s| s.best_lap)
            .collect()
    }

    /// The best lap ever with this car here in the same condition, 0 when none.
    pub fn best_same_car(&self) -> f32 {
        let bests = self.bests_same_car();
        if bests.is_empty() {
            return 0.0;
        }
        bests.into_iter().fold(f32::INFINITY, f32::min)
    }

    /// How many sessions in a row (the newest backwards) were each quicker than the one before; 0 or 1: no run.
    pub fn improving_sessions(&self) -> i32 {
        let bests = self.bests_same_car();
        if bests.len() < 2 {
            return 0;
        }
        let mut n = 1;
        while n < bests.len() && bests[n - 1] < bests[n] - 0.05 {
            n += 1;
        }
        if n >= 2 {
            n as i32
        } else {
            0
        }
    }

    /// The last race here (any car) with a noted result.
    pub fn last_race(&self) -> Option<&SessionMemory> {
        self.sessions.iter().find(|s| s.is_race() && s.finish_rank.is_some_and(|r| r > 0))
    }

    /// The corner where the car went off two or more times in the last session with this car, and how often. An off
    /// belongs to the corner from 50 m before its start to 80 m after its end (running wide on the exit), as the off
    /// calls and Jack's corner runs place it.
    pub fn trouble_turn<'a>(&self, map: &'a TrackCornerMap) -> Option<(&'a TrackTurn, i32)> {
        let last = self.last_same_car()?;
        if last.off_distances.len() < 2 || map.turns.is_empty() {
            return None;
        }
        let mut counts: Vec<(i32, i32)> = Vec::new();
        for &d in &last.off_distances {
            if let Some(turn) = Self::turn_for(map, d) {
                match counts.iter_mut().find(|c| c.0 == turn.number) {
                    Some(c) => c.1 += 1,
                    None => counts.push((turn.number, 1)),
                }
            }
        }
        // The most offs; of two with as many, the lower number
        counts.sort_by(|a, b| b.1.cmp(&a.1).then(a.0.cmp(&b.0)));
        let top = *counts.first()?;
        if top.1 < 2 {
            return None;
        }
        map.turn_by_number(top.0).map(|t| (t, top.1))
    }

    /// The corner an off at this lap distance belongs to, or `None` between corners.
    pub fn turn_for(map: &TrackCornerMap, lap_distance: f32) -> Option<&TrackTurn> {
        // Of the corners whose stretch holds it: the latest one already entered (an off on the exit of one corner, in
        // the 50 m before the next, is the first one's), else the one about to be entered.
        let (mut entered, mut ahead): (Option<&TrackTurn>, Option<&TrackTurn>) = (None, None);
        let (mut entered_into, mut ahead_into) = (f32::MAX, f32::MAX);
        for turn in &map.turns {
            let into = map.forward(turn.start - 50.0, lap_distance);
            if into > map.forward(turn.start - 50.0, turn.end + 80.0) {
                continue;
            }
            if into >= 50.0 && into < entered_into {
                entered_into = into;
                entered = Some(turn);
            } else if into < 50.0 && into < ahead_into {
                ahead_into = into;
                ahead = Some(turn);
            }
        }
        entered.or(ahead)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn session(car: &str, kind: &str, best: f32) -> SessionMemory {
        SessionMemory { car: car.into(), session_type: kind.into(), best_lap: best, laps: 8, ..Default::default() }
    }

    fn map() -> TrackCornerMap {
        let turn = |number, start: f32, end: f32| TrackTurn { number, start, end, apex: (start + end) / 2.0, ..Default::default() };
        TrackCornerMap {
            track_length: 4000.0,
            turns: vec![turn(1, 300.0, 400.0), turn(2, 440.0, 520.0), turn(3, 2000.0, 2100.0)],
            ..Default::default()
        }
    }

    #[test]
    fn the_bests_compare_like_with_like() {
        let none = SessionRecall::new(Vec::new(), "GT3", false);
        assert!(none.first_visit() && !none.new_car() && none.best_same_car() == 0.0 && none.improving_sessions() == 0);
        assert!(none.last_same_car().is_none() && none.last_race().is_none() && none.most_driven_other_game().is_none());

        let mut wet = session("gt3", "Practice", 99.0);
        wet.wet = true;
        let recall = SessionRecall::new(
            vec![
                session("GT3", "Practice", 90.0),
                session("gt3", "Qualify", 90.4),
                wet,
                session("Other", "Race", 85.0),
                session("GT3", "Practice", 91.0),
                session("GT3", "Practice", 0.0),
            ],
            "GT3",
            false,
        );
        assert!(!recall.first_visit() && !recall.new_car());
        assert_eq!(recall.bests_same_car(), [90.0, 90.4, 91.0], "this car, the same weather, a timed lap; whatever the capitals");
        assert_eq!(recall.best_same_car(), 90.0);
        assert_eq!(recall.improving_sessions(), 3);
        assert_eq!(recall.last_same_car().unwrap().best_lap, 90.0);
        assert!(SessionRecall::new(vec![session("Other", "Practice", 80.0)], "GT3", false).new_car());

        // A step back, or within five hundredths: no run
        let flat = SessionRecall::new(vec![session("GT3", "Practice", 90.0), session("GT3", "Practice", 90.03)], "GT3", false);
        assert_eq!(flat.improving_sessions(), 0);
    }

    #[test]
    fn the_last_race_needs_a_result_and_other_games_count_their_laps() {
        let mut race = session("GT3", "Race", 90.0);
        assert!(race.is_race() && !race.is_practice_like());
        let unnoted = SessionRecall::new(vec![race.clone()], "GT3", false);
        assert!(unnoted.last_race().is_none());
        race.finish_rank = Some(4);
        assert_eq!(SessionRecall::new(vec![race], "GT3", false).last_race().unwrap().finish_rank, Some(4));
        assert!(session("GT3", "TimeAttack", 0.0).is_practice_like() && session("GT3", "Test", 0.0).is_practice_like());

        let other = |game: &str, laps| SessionMemory { game: game.into(), laps, ..Default::default() };
        let recall = SessionRecall {
            other_games: vec![other("RaceRoom", 5), other("Automobilista 2", 4), other("", 40), other("Automobilista 2", 3)],
            ..SessionRecall::new(Vec::new(), "GT3", false)
        };
        assert_eq!(recall.most_driven_other_game(), Some("Automobilista 2"));
    }

    #[test]
    fn an_off_belongs_to_the_corner_it_ran_wide_out_of() {
        let map = map();
        let number = |d: f32| SessionRecall::turn_for(&map, d).map(|t| t.number);
        assert_eq!(number(350.0), Some(1));
        assert_eq!(number(260.0), Some(1), "the 50 m before the corner");
        assert_eq!(number(420.0), Some(1), "on the exit of turn 1, in the 50 m before turn 2: the first one's");
        assert_eq!(number(470.0), Some(2));
        assert_eq!(number(590.0), Some(2), "running wide on the exit");
        assert_eq!(number(1000.0), None);

        let mut last = session("GT3", "Practice", 90.0);
        last.off_distances = vec![350.0, 470.0, 480.0, 2050.0, 2060.0, 1000.0];
        let recall = SessionRecall::new(vec![last.clone()], "GT3", false);
        let (turn, count) = recall.trouble_turn(&map).expect("two corners with two offs: the lower number");
        assert_eq!((turn.number, count), (2, 2));
        last.off_distances = vec![350.0, 470.0];
        assert!(SessionRecall::new(vec![last], "GT3", false).trouble_turn(&map).is_none(), "once per corner is no trouble");
    }
}
