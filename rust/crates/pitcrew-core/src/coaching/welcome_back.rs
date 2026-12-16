//! Port of `Coaching/WelcomeBack.cs`.

use std::sync::OnceLock;

use regex::Regex;

use super::session_memory::{SessionMemory, SessionRecall};
use super::track_corner_map::TrackTurn;

/// What the app knows at start-up of the player's earlier driving, for Jack's welcome ([`WelcomeBack`]).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct WelcomeFacts {
    /// The name Jack says: the display name, the account name, or the game's driver name; "" for none.
    pub name: String,
    /// Sessions with a timed lap, on every track.
    pub sessions: i32,
    /// The track of the last session with a timed lap, as it is said ("Spa Francorchamps").
    pub track: String,
    /// The sessions on that track, newest first: the last drive is the first.
    pub recall: Option<SessionRecall>,
    /// The corner Jack worked on there with that car, on the map as he names it; `None` for none.
    pub focus_turn: Option<TrackTurn>,
}

/// What goes in a sentence of the welcome (the C# passes `object`s: the track, places in a race, a corner).
#[derive(Debug, Clone, PartialEq)]
pub enum WelcomeArg {
    Text(String),
    Int(i32),
    Turn(TrackTurn),
}

/// One sentence of the welcome: a coach trigger of Jack's and what goes in it.
#[derive(Debug, Clone, PartialEq)]
pub struct WelcomeLine {
    pub trigger: String,
    pub args: Vec<WelcomeArg>,
}

impl WelcomeLine {
    pub fn new(trigger: &str, args: Vec<WelcomeArg>) -> Self {
        Self { trigger: trigger.to_string(), args }
    }
}

/// Jack's welcome when PitCrew starts, for a player who has driven with it before (the owner, 23 October 2026: "I also
/// want to change the welcome message when PitCrew starts for returning players. Jack should welcome them back by
/// name. And suggest what to do based on previous results"). A greeting by name, then one suggestion from the last
/// time, the first that fits:
///
///  1. a break of two weeks or more: easy laps first;
///  2. a race last time: how it went (won, places gained, places lost, the result) and what comes next;
///  3. a practice with a corner Jack worked on: go back and see if it stuck (spaced review, as the corner coach does on
///     track);
///  4. offs and spins: start calm;
///  5. quicker session after session: keep it going;
///  6. the best lap standing still for three practice sessions: something new (a setup step with Carlo, a race);
///  7. practice only on that track, three times or more: ready to race there;
///  8. else where we were last time.
///
/// A player without earlier sessions hears Jack's first-time line ("startup"), as before.
pub struct WelcomeBack;

impl WelcomeBack {
    pub const LONG_BREAK_DAYS: i32 = 14;
    /// Spins or offs in the last session that make "start calm".
    const CALM_SPINS: i32 = 3;
    const CALM_OFFS: usize = 4;
    /// Three practice bests within this much of each other (s): standing still.
    const PLATEAU_SPREAD: f32 = 0.25;
    const RACE_READY_SESSIONS: usize = 3;

    /// `now_utc`: seconds on the same clock as [`SessionMemory::started_utc`].
    pub fn lines(f: &WelcomeFacts, now_utc: f64) -> Vec<WelcomeLine> {
        let name = f.name.trim();
        let mut lines = vec![if !name.is_empty() {
            WelcomeLine::new("jack_welcome_back", vec![WelcomeArg::Text(name.to_string())])
        } else {
            WelcomeLine::new("jack_welcome_back_anon", Vec::new())
        }];
        if let Some(next) = Self::suggestion(f, now_utc) {
            lines.push(next);
        }
        lines
    }

    fn suggestion(f: &WelcomeFacts, now_utc: f64) -> Option<WelcomeLine> {
        let recall = f.recall.as_ref()?;
        let sessions: &[SessionMemory] = &recall.sessions;
        let last = sessions.first()?;
        let track = || WelcomeArg::Text(f.track.clone());

        if let Some(started) = last.started_utc {
            if (now_utc - started) / 86_400.0 >= Self::LONG_BREAK_DAYS as f64 {
                return Some(WelcomeLine::new("jack_welcome_long_break", vec![track()]));
            }
        }

        if let (true, Some(rank)) = (last.is_race(), last.finish_rank.filter(|&r| r > 0)) {
            if rank == 1 {
                return Some(WelcomeLine::new("jack_welcome_race_won", vec![track()]));
            }
            if let Some(grid) = last.grid_rank.filter(|&g| g > 0) {
                if rank < grid {
                    return Some(WelcomeLine::new(
                        "jack_welcome_race_gained",
                        vec![track(), WelcomeArg::Int(rank), WelcomeArg::Int(grid)],
                    ));
                }
                if rank > grid + 2 {
                    return Some(WelcomeLine::new(
                        "jack_welcome_race_lost",
                        vec![track(), WelcomeArg::Int(rank), WelcomeArg::Int(grid)],
                    ));
                }
            }
            return Some(WelcomeLine::new("jack_welcome_race", vec![track(), WelcomeArg::Int(rank)]));
        }

        if let (true, Some(turn)) = (last.is_practice_like(), &f.focus_turn) {
            return Some(WelcomeLine::new("jack_welcome_focus", vec![track(), WelcomeArg::Turn(turn.clone())]));
        }

        if last.spins >= Self::CALM_SPINS || last.off_distances.len() >= Self::CALM_OFFS {
            return Some(WelcomeLine::new("jack_welcome_calm", vec![track()]));
        }

        if recall.improving_sessions() >= 2 {
            return Some(WelcomeLine::new("jack_welcome_improving", vec![track()]));
        }

        // The practice bests with this car in the same conditions, the last three
        let bests: Vec<f32> = sessions
            .iter()
            .filter(|s| {
                s.is_practice_like()
                    && s.best_lap > 0.0
                    && s.laps >= 3
                    && s.wet == last.wet
                    && s.car.to_uppercase() == last.car.to_uppercase()
            })
            .take(3)
            .map(|s| s.best_lap)
            .collect();
        if bests.len() == 3 {
            let max = bests.iter().copied().fold(f32::NEG_INFINITY, f32::max);
            let min = bests.iter().copied().fold(f32::INFINITY, f32::min);
            if max - min <= Self::PLATEAU_SPREAD {
                return Some(WelcomeLine::new("jack_welcome_plateau", vec![track()]));
            }
        }

        if !sessions.iter().any(|s| s.is_race()) && sessions.iter().filter(|s| s.is_practice_like()).count() >= Self::RACE_READY_SESSIONS {
            return Some(WelcomeLine::new("jack_welcome_race_ready", vec![track()]));
        }

        Some(WelcomeLine::new("jack_welcome_last", vec![track()]))
    }

    /// A track's name as it is said: "SpaFrancorchamps" is "Spa Francorchamps", "Laguna_Seca" is "Laguna Seca",
    /// "ImolaAMS2" is "Imola" (the games' own names, as the sessions keep them).
    pub fn spoken_track(track: Option<&str>) -> String {
        static PATTERNS: OnceLock<[Regex; 4]> = OnceLock::new();
        let [ams2, camel, year, spaces] = PATTERNS.get_or_init(|| {
            [
                Regex::new(r"(?i)\s*AMS2\s*$").expect("a fixed pattern"),
                // The C# pattern is a place between a small and a capital letter (look-behind and look-ahead)
                Regex::new(r"(\p{Ll})(\p{Lu})").expect("a fixed pattern"),
                Regex::new(r"\b(19|20)\d\d\b").expect("a fixed pattern"),
                Regex::new(r"\s{2,}").expect("a fixed pattern"),
            ]
        });
        let Some(track) = track.filter(|t| !t.trim().is_empty()) else {
            return String::new();
        };
        let s = track.replace('_', " ");
        let s = ams2.replace_all(&s, "");
        let s = camel.replace_all(&s, "$1 $2");
        let s = year.replace_all(&s, "");
        spaces.replace_all(&s, " ").trim().to_string()
    }

    /// The name as Jack says it to the player: the first name of "André de Jong" (a name of two or three words), else
    /// the whole name ("The Stig", "Speedy").
    pub fn spoken_name(name: Option<&str>) -> String {
        let words: Vec<&str> = name.unwrap_or("").trim().split(' ').filter(|w| !w.is_empty()).collect();
        if words.len() < 2 || words.len() > 3 {
            return words.join(" ");
        }
        let first = words[0];
        let mut chars = first.chars();
        let initial = chars.next();
        let personal = first.chars().count() >= 2
            && initial.is_some_and(char::is_uppercase)
            && chars.all(char::is_alphabetic)
            && !matches!(first.to_lowercase().as_str(), "the" | "de" | "el" | "la" | "le" | "der" | "die" | "het" | "mr" | "dr");
        if personal {
            first.to_string()
        } else {
            words.join(" ")
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const DAY: f64 = 86_400.0;
    const NOW: f64 = 2_000_000_000.0;

    fn session(kind: &str, best: f32, days_ago: f64) -> SessionMemory {
        SessionMemory {
            car: "GT3".into(),
            session_type: kind.into(),
            best_lap: best,
            laps: 10,
            started_utc: Some(NOW - days_ago * DAY),
            ..Default::default()
        }
    }

    fn facts(sessions: Vec<SessionMemory>) -> WelcomeFacts {
        WelcomeFacts {
            name: " André ".into(),
            sessions: sessions.len() as i32,
            track: "Spa Francorchamps".into(),
            recall: Some(SessionRecall::new(sessions, "GT3", false)),
            focus_turn: None,
        }
    }

    fn second(f: &WelcomeFacts) -> String {
        let lines = WelcomeBack::lines(f, NOW);
        assert_eq!(lines.len(), 2);
        lines[1].trigger.clone()
    }

    #[test]
    fn a_greeting_by_name_and_nothing_more_without_earlier_sessions() {
        let lines = WelcomeBack::lines(&facts(Vec::new()), NOW);
        assert_eq!(lines, [WelcomeLine::new("jack_welcome_back", vec![WelcomeArg::Text("André".into())])]);
        let anon = WelcomeFacts { name: "  ".into(), ..Default::default() };
        assert_eq!(WelcomeBack::lines(&anon, NOW), [WelcomeLine::new("jack_welcome_back_anon", Vec::new())]);
    }

    #[test]
    fn one_suggestion_the_first_that_fits() {
        assert_eq!(second(&facts(vec![session("Practice", 100.0, 14.0)])), "jack_welcome_long_break");

        let mut race = session("Race", 100.0, 1.0);
        race.finish_rank = Some(1);
        assert_eq!(second(&facts(vec![race.clone()])), "jack_welcome_race_won");
        race.finish_rank = Some(3);
        race.grid_rank = Some(6);
        let gained = WelcomeBack::lines(&facts(vec![race.clone()]), NOW);
        assert_eq!(
            gained[1],
            WelcomeLine::new(
                "jack_welcome_race_gained",
                vec![WelcomeArg::Text("Spa Francorchamps".into()), WelcomeArg::Int(3), WelcomeArg::Int(6)]
            )
        );
        race.finish_rank = Some(9);
        assert_eq!(second(&facts(vec![race.clone()])), "jack_welcome_race_lost");
        race.finish_rank = Some(8);
        assert_eq!(second(&facts(vec![race.clone()])), "jack_welcome_race", "two places lost is the result, no more");
        race.grid_rank = None;
        assert_eq!(second(&facts(vec![race])), "jack_welcome_race");

        let mut with_focus = facts(vec![session("Practice", 100.0, 1.0)]);
        with_focus.focus_turn = Some(TrackTurn { number: 5, ..Default::default() });
        assert_eq!(second(&with_focus), "jack_welcome_focus");

        let mut wild = session("Practice", 100.0, 1.0);
        wild.spins = 3;
        assert_eq!(second(&facts(vec![wild])), "jack_welcome_calm");
        let mut offs = session("Qualify", 100.0, 1.0);
        offs.off_distances = vec![1.0, 2.0, 3.0, 4.0];
        assert_eq!(second(&facts(vec![offs])), "jack_welcome_calm");

        assert_eq!(second(&facts(vec![session("Practice", 99.0, 1.0), session("Practice", 100.0, 2.0)])), "jack_welcome_improving");

        let still = vec![session("Practice", 100.1, 1.0), session("Practice", 100.0, 2.0), session("Practice", 100.2, 3.0)];
        assert_eq!(second(&facts(still)), "jack_welcome_plateau");

        let apart = vec![session("Practice", 100.5, 1.0), session("Practice", 100.2, 2.0), session("Test", 101.0, 3.0)];
        assert_eq!(second(&facts(apart.clone())), "jack_welcome_race_ready");
        let mut raced = apart;
        raced.push(session("Race", 101.0, 4.0));
        assert_eq!(second(&facts(raced)), "jack_welcome_last");
        assert_eq!(second(&facts(vec![session("Practice", 100.0, 1.0)])), "jack_welcome_last");

        // A start that is not known is no long break
        let mut unknown = session("Practice", 100.0, 400.0);
        unknown.started_utc = None;
        assert_eq!(second(&facts(vec![unknown])), "jack_welcome_last");
    }

    #[test]
    fn names_as_they_are_said() {
        assert_eq!(WelcomeBack::spoken_track(Some("SpaFrancorchamps")), "Spa Francorchamps");
        assert_eq!(WelcomeBack::spoken_track(Some("Laguna_Seca")), "Laguna Seca");
        assert_eq!(WelcomeBack::spoken_track(Some("ImolaAMS2")), "Imola");
        assert_eq!(WelcomeBack::spoken_track(Some("Imola ams2 ")), "Imola");
        assert_eq!(WelcomeBack::spoken_track(Some("Silverstone 2020  GP")), "Silverstone GP");
        assert_eq!(WelcomeBack::spoken_track(Some("Monza1988")), "Monza1988", "a year stuck to the name stays");
        assert_eq!(WelcomeBack::spoken_track(Some("  ")), "");
        assert_eq!(WelcomeBack::spoken_track(None), "");

        assert_eq!(WelcomeBack::spoken_name(Some("André de Jong")), "André");
        assert_eq!(WelcomeBack::spoken_name(Some("  Max  Verstappen ")), "Max");
        assert_eq!(WelcomeBack::spoken_name(Some("The Stig")), "The Stig");
        assert_eq!(WelcomeBack::spoken_name(Some("Speedy")), "Speedy");
        assert_eq!(WelcomeBack::spoken_name(Some("speedy gonzales")), "speedy gonzales");
        assert_eq!(WelcomeBack::spoken_name(Some("R2 D2")), "R2 D2");
        assert_eq!(WelcomeBack::spoken_name(Some("A B C D")), "A B C D");
        assert_eq!(WelcomeBack::spoken_name(None), "");
    }
}
