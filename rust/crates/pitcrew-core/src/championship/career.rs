//! Port of `Championship/Career.cs`.
//!
//! Career mode (0.8.4, the user's request of 7 October 2026): start in the slowest karts against the weakest AI and
//! work up through cars and tracks. A career is a row of ordinary championships, one season per step of the ladder
//! (career_ladder.json). Every step has its own AI level (base_level) and the field stays at it all season
//! ([`ChampionshipEngine::fixed_level`]): the player moves up by being fast enough for it. Until 22 October 2026 the
//! field followed the player within a season and started at his rating the next, so he ended mid-field every season
//! whatever his speed, and no career in tools/champ-sim was finished in 40 seasons.

use super::data::CAREER_LADDER_JSON;
use super::difficulty_mapper;
use super::dotnet::{contains_ignore_case, ends_with_ignore_case, is_letter, starts_with_ignore_case, to_lower_invariant, DotNetRandom};
use super::json::{self, dto};
use super::track_database::TrackVariation;
use super::vehicle_classes::{self, VehicleClass};
use super::ChampionshipEngine;
use std::path::Path;
use std::sync::LazyLock;

/// One step of the ladder.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CareerStep {
    pub key: String,
    pub base_level: i32,
    pub rounds: i32,
    pub kart: bool,
    pub classes: Vec<String>,
}

dto! {
    /// One finished career season.
    pub struct CareerSeason {
        pub step: i32 = 0,
        pub step_key: String = String::new(),
        pub class_name: String = String::new(),
        pub season_id: String = String::new(),
        pub position: i32 = 0,
        pub points: i32 = 0,
        pub wins: i32 = 0,
        pub field_size: i32 = 0,
        pub promoted: bool = false,
    }
}

dto! {
    /// Where a player's career stands; saved as career.json in the profile folder.
    pub struct CareerState {
        pub schema_version: i32 = 1,
        pub active: bool = false,
        pub step: i32 = 0,
        pub season: i32 = 0,
        /// The championship season that belongs to the career's current season; empty between seasons.
        pub current_season_id: String = String::new(),
        pub current_class: String = String::new(),
        /// Finished: the last step was won. The career stays readable.
        pub completed: bool = false,
        /// The player's level (the profile's rating) at the end of the last season: the next field starts there.
        pub player_rating: f32 = 0.0,
        pub rated_races: i32 = 0,
        pub history: Vec<CareerSeason> = Vec::new(),
    }
}

impl CareerState {
    /// The career in this file; `None` when the file is not there or is no career (as the C#: not JSON at all, or
    /// JSON of another shape). A file that cannot be read for another reason is an error.
    pub fn load(path: &Path) -> std::io::Result<Option<CareerState>> {
        if !path.is_file() {
            return Ok(None);
        }
        let text = std::fs::read_to_string(path)?;
        Ok(json::from_str::<Option<CareerState>>(&text).ok().flatten())
    }

    /// Written whole or not at all (through a .tmp next to it).
    pub fn save(&self, path: &Path) -> std::io::Result<()> {
        if let Some(dir) = path.parent().filter(|d| !d.as_os_str().is_empty()) {
            std::fs::create_dir_all(dir)?;
        }
        let mut temp = path.as_os_str().to_owned();
        temp.push(".tmp");
        std::fs::write(&temp, json::to_string_indented(self))?;
        std::fs::rename(&temp, path)
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CareerOutcome {
    Promoted,
    Stayed,
    Completed,
}

/// What the next season of a career will be: the class, the calendar, how many AI and at what level.
#[derive(Debug, Clone, PartialEq)]
pub struct CareerSeasonPlan {
    pub step: CareerStep,
    pub class: VehicleClass,
    pub calendar: Vec<TrackVariation>,
    pub field_size: i32,
    pub level: i32,
}

/// Why no season could be planned.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CareerPlanProblem {
    None,
    NoClass,
    NoTracks,
}

/// Tracks for karts: AMS2's kart circuits (a kart on a Grand Prix track is no race).
const KART_TRACK_PREFIXES: [&str; 6] = ["GranjaVianaKart", "InterlagosKart", "LondrinaKart", "Ortona", "Speedland", "Buskerud"];

pub fn is_kart_track(key: &str) -> bool {
    KART_TRACK_PREFIXES.iter().any(|p| starts_with_ignore_case(key, p))
}

/// Not for a circuit season: rallycross and dirt (Tykki, Ascurra, "_RX", "_DIRT"), ovals, and the stadium-truck
/// layouts ("_STT", grid 20). A simulated career put a Lancer Cup season on Tykki RX, a grid of 8.
pub fn is_special_track(key: &str) -> bool {
    ends_with_ignore_case(key, "_RX")
        || ends_with_ignore_case(key, "_STT")
        || contains_ignore_case(key, "DIRT")
        || contains_ignore_case(key, "OVAL")
        || starts_with_ignore_case(key, "Tykki")
        || starts_with_ignore_case(key, "Ascurra")
}

struct LadderData {
    promote: i32,
    steps: Vec<CareerStep>,
}

static DATA: LazyLock<LadderData> = LazyLock::new(|| load_ladder(CAREER_LADDER_JSON));

fn load_ladder(text: &str) -> LadderData {
    #[derive(serde::Deserialize)]
    struct Step {
        key: Option<String>,
        base_level: i32,
        rounds: i32,
        kart: bool,
        classes: Vec<Option<String>>,
    }
    #[derive(serde::Deserialize)]
    struct File {
        promote: Option<i32>,
        steps: Vec<Step>,
    }
    let file: File = json::from_str(text).expect("career_ladder.json is built in and must read");
    LadderData {
        promote: file.promote.unwrap_or(3),
        steps: file
            .steps
            .into_iter()
            .map(|s| CareerStep {
                key: s.key.unwrap_or_default(),
                base_level: s.base_level,
                rounds: s.rounds,
                kart: s.kart,
                classes: s.classes.into_iter().map(Option::unwrap_or_default).collect(),
            })
            .collect(),
    }
}

pub fn ladder() -> &'static [CareerStep] {
    &DATA.steps
}

/// Championship positions that go up a step.
pub fn promotion_places() -> i32 {
    DATA.promote
}

fn step_of(state: &CareerState) -> &'static CareerStep {
    &ladder()[state.step.clamp(0, ladder().len() as i32 - 1) as usize]
}

/// The class for a season of a step: one AMS2 knows cars for (liveries), at random; the class driven last season of
/// the same step is avoided when there is a choice. `None` when none of the step's classes has liveries.
pub fn pick_class(step: &CareerStep, previous: Option<&str>, livery_count: &dyn Fn(&str) -> i32, rng: &mut DotNetRandom) -> Option<VehicleClass> {
    let usable: Vec<&'static VehicleClass> =
        step.classes.iter().filter_map(|c| vehicle_classes::find_by_file_name(c)).filter(|c| livery_count(c.file_name) > 0).collect();
    if usable.is_empty() {
        return None;
    }
    let fresh: Vec<&'static VehicleClass> = usable.iter().copied().filter(|c| Some(c.file_name) != previous).collect();
    let pool = if fresh.is_empty() { &usable } else { &fresh };
    Some(*pool[rng.next_max(pool.len() as i32) as usize])
}

/// The AI level of a season of this step: the step's own, whatever the player's rating.
pub fn season_level(step: &CareerStep) -> i32 {
    step.base_level.clamp(difficulty_mapper::MIN_LEVEL, difficulty_mapper::MAX_LEVEL)
}

/// `source.OrderBy(_ => rng.Next()).ToList()`: a key per item in order, then a stable sort on the keys. For a single
/// item .NET (10) throws no dice at all: there is nothing to sort. tools/champ-sim's calendars with a seed depend on it.
fn in_random_order<T>(items: Vec<T>, rng: &mut DotNetRandom) -> Vec<T> {
    if items.len() <= 1 {
        return items;
    }
    let mut keyed: Vec<(i32, T)> = items.into_iter().map(|item| (rng.next(), item)).collect();
    keyed.sort_by_key(|(key, _)| *key);
    keyed.into_iter().map(|(_, item)| item).collect()
}

/// A calendar for the step: kart tracks for karts, other circuits for cars; no layout twice where possible.
pub fn plan_calendar(step: &CareerStep, tracks: &[TrackVariation], rng: &mut DotNetRandom) -> Vec<TrackVariation> {
    let pool: Vec<&TrackVariation> = tracks.iter().filter(|t| is_kart_track(&t.key) == step.kart && !is_special_track(&t.key)).collect();
    if pool.is_empty() {
        return Vec::new();
    }
    // One layout per venue first ("Ortona1".."Ortona4" are one place), then the others
    let mut groups: Vec<(String, Vec<&TrackVariation>)> = Vec::new();
    for track in &pool {
        let name = venue(&track.key);
        match groups.iter_mut().find(|(v, _)| *v == name) {
            Some((_, layouts)) => layouts.push(track),
            None => groups.push((name, vec![track])),
        }
    }
    let by_venue = in_random_order(groups, rng);
    let mut order: Vec<&TrackVariation> = Vec::new();
    let mut layer = 0;
    while order.len() < pool.len() {
        for (_, venue_layouts) in &by_venue {
            // Shuffled again for every layer, as the C# query is run again each time
            let layouts = in_random_order(venue_layouts.clone(), rng);
            if layer < layouts.len() {
                order.push(layouts[layer]);
            }
        }
        layer += 1;
    }
    (0..step.rounds.max(0) as usize).map(|i| order[i % order.len()].clone()).collect()
}

fn venue(key: &str) -> String {
    to_lower_invariant(&key.chars().take_while(|c| is_letter(*c)).collect::<String>())
}

/// How many AI drivers fit: the class's cars, every grid of the calendar (one place is the player's), the roster.
pub fn field_size(liveries: i32, calendar: &[TrackVariation], roster: i32) -> i32 {
    let grid = calendar.iter().map(|t| t.grid_size).min().unwrap_or(24);
    liveries.min(grid - 1).min(roster.min(24)).max(2)
}

/// The player's place in the standings: points, then wins (as the championship orders its drivers).
pub fn player_position(engine: &ChampionshipEngine) -> i32 {
    let player = &engine.player;
    1 + engine
        .drivers()
        .iter()
        .filter(|d| {
            d.championship_points() > player.championship_points || (d.championship_points() == player.championship_points && d.race_wins() > player.wins)
        })
        .count() as i32
}

/// The next season of the career's step: a class of the step (another than last season's when there is a choice), a
/// calendar of fitting tracks, a field that fits the cars and grids, the AI at the step's level. An error, with the
/// reason, when the step has no usable class or no tracks.
pub fn plan_season(
    state: &CareerState,
    livery_count: &dyn Fn(&str) -> i32,
    tracks: &[TrackVariation],
    roster: i32,
    rng: &mut DotNetRandom,
) -> Result<CareerSeasonPlan, CareerPlanProblem> {
    let step = step_of(state);
    let previous = state.history.iter().rev().find(|h| h.step == state.step).map(|h| h.class_name.as_str());
    let Some(vehicle_class) = pick_class(step, previous, livery_count, rng) else {
        return Err(CareerPlanProblem::NoClass);
    };
    let calendar = plan_calendar(step, tracks, rng);
    if calendar.is_empty() {
        return Err(CareerPlanProblem::NoTracks);
    }
    let field = field_size(livery_count(vehicle_class.file_name), &calendar, roster);
    let level = season_level(step);
    Ok(CareerSeasonPlan { step: step.clone(), class: vehicle_class, calendar, field_size: field, level })
}

/// A generated championship becomes the career's season: its field stays at the step's level all season, the player's
/// rating goes along from season to season (for his profile; it no longer moves the field), and the season is counted.
pub fn begin_season(state: &mut CareerState, engine: &mut ChampionshipEngine, season_id: &str, class_file_name: &str, level: i32) {
    engine.fixed_level = Some(level);
    if state.rated_races > 0 {
        engine.player.rating = state.player_rating;
        engine.player.rated_races = state.rated_races;
    }
    state.season += 1;
    state.current_season_id = season_id.to_string();
    state.current_class = class_file_name.to_string();
}

/// The last round is driven: the player's level is kept for the next season, then [`finish_season`].
pub fn close_season(state: &mut CareerState, engine: &ChampionshipEngine) -> CareerOutcome {
    if engine.player.has_rating() {
        state.player_rating = engine.player.rating;
        state.rated_races = engine.player.rated_races;
    }
    finish_season(state, engine)
}

/// Close a finished season: record it and move up a step when the player finished in the promotion places. Winning
/// the last step completes the career.
pub fn finish_season(state: &mut CareerState, engine: &ChampionshipEngine) -> CareerOutcome {
    let position = player_position(engine);
    let promoted = position <= promotion_places();
    let step = step_of(state);
    let last = ladder().len() as i32 - 1;
    state.history.push(CareerSeason {
        step: state.step,
        step_key: step.key.clone(),
        class_name: engine.vehicle_class_name().to_string(),
        season_id: state.current_season_id.clone(),
        position,
        points: engine.player.championship_points,
        wins: engine.player.wins,
        field_size: engine.drivers().len() as i32 + 1,
        promoted,
    });
    state.current_season_id = String::new();

    if state.step >= last && position == 1 {
        state.completed = true;
        return CareerOutcome::Completed;
    }
    if promoted && state.step < last {
        state.step += 1;
        return CareerOutcome::Promoted;
    }
    CareerOutcome::Stayed
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::championship_engine::sim::*;
    use crate::championship::json::NEW_LINE;
    use crate::championship::livery_database::get_liveries;
    use crate::championship::{seed_data, track_database, RaceResult, RoundTrackSource, SeasonRound};
    use std::collections::HashSet;

    fn liveries_of(class: &str) -> i32 {
        get_liveries(class).len() as i32
    }

    #[test]
    fn the_ladder_of_the_csharp_tree() {
        assert_eq!((ladder().len(), promotion_places()), (11, 3));
        let first = &ladder()[0];
        assert_eq!((first.key.as_str(), first.base_level, first.rounds, first.kart, first.classes.as_slice()), ("rental_karts", 1, 6, true, &["KartRental".to_string()][..]));
        let last = &ladder()[10];
        assert_eq!((last.key.as_str(), last.base_level, last.rounds, last.kart, last.classes.len()), ("world_class", 7, 10, false, 3));
        assert_eq!(load_ladder(r#"{"steps":[]}"#).promote, 3);
    }

    #[test]
    fn kart_and_special_tracks() {
        assert!(is_kart_track("Ortona3") && is_kart_track("granjavianakart102") && !is_kart_track("Spa_Francorchamps_2022"));
        assert!(is_special_track("Tykki_Tarmac") && is_special_track("Circuit_de_Catalunya_RX") && is_special_track("Ascurra_DIRT"));
        assert!(is_special_track("x_stt") && is_special_track("Daytona_Speedway_Tri_Oval") && !is_special_track("Kansai_GP"));
        // What the C# counts in the same catalogue
        assert_eq!(track_database::all().iter().filter(|t| is_kart_track(&t.key)).count(), 18);
        assert_eq!(track_database::all().iter().filter(|t| is_special_track(&t.key)).count(), 30);
    }

    // Career.PlanSeason with `new Random(5)` for steps 0, 4 and 10, one after the other on the same dice: the C#
    // program's classes, fields and calendars.
    #[test]
    fn seasons_are_planned_as_in_the_csharp() {
        let mut rng = DotNetRandom::new(5);
        let expected = [
            (0, "rental_karts", "KartRental", 10, 1, "Speedland3,GranjaVianaKart102,Buskerud_Short,LondrinaKart2,InterlagosKart2,Ortona1"),
            (4, "first_cars", "Cat_Academy", 24, 2, "Jerez_GP2019,Termas_Rio_Hondo,Londrina_short,Monza_1971,Bathurst_1983,Brasilia_Full,GoianiaShort,Fontana_SCC"),
            (
                10,
                "world_class",
                "F-Ultimate_Gen2",
                20,
                7,
                "Guapore,Termas_Rio_Hondo,Silverstone_GP,Watkins_Glen_GP,Taruma_Chicane,Cascavel2,Monza_1971_Junior,CadwellPark,Cordoba_NATL,Le_Mans_24h_2005",
            ),
        ];
        for (step, key, class, field, level, calendar) in expected {
            let state = CareerState { active: true, step, ..Default::default() };
            let plan = plan_season(&state, &liveries_of, track_database::all(), 30, &mut rng).unwrap();
            let keys: Vec<&str> = plan.calendar.iter().map(|t| t.key.as_str()).collect();
            assert_eq!((plan.step.key.as_str(), plan.class.file_name, plan.field_size, plan.level, keys.join(",").as_str()), (key, class, field, level, calendar));
        }
        assert_eq!(rng.next(), 1877603457);
    }

    // ── tools/champ-sim, "Career ladder": classes, cars, tracks ──
    #[test]
    fn every_step_has_cars_and_calendars_without_special_layouts() {
        let mut rng = DotNetRandom::new(1);
        let roster = seed_data::get_initial_drivers(Some("nl")).len() as i32;
        for (index, step) in ladder().iter().enumerate() {
            assert!(step.classes.iter().all(|c| vehicle_classes::find_by_file_name(c).is_some()), "step {}", index + 1);
            let usable: Vec<&String> = step.classes.iter().filter(|c| liveries_of(c) > 0).collect();
            assert!(!usable.is_empty(), "step {} {}", index + 1, step.key);

            let pool = track_database::all().iter().filter(|t| is_kart_track(&t.key) == step.kart && !is_special_track(&t.key)).count();
            for _ in 0..30 {
                let calendar = plan_calendar(step, track_database::all(), &mut rng);
                assert_eq!(calendar.len() as i32, step.rounds);
                assert!(calendar.iter().all(|t| is_kart_track(&t.key) == step.kart && !is_special_track(&t.key)));
                let distinct: HashSet<&str> = calendar.iter().map(|t| t.key.as_str()).collect();
                assert!(pool < step.rounds as usize || distinct.len() == step.rounds as usize, "step {}: a layout twice", index + 1);
                for class in &usable {
                    assert!(field_size(liveries_of(class), &calendar, roster) >= 2);
                }
            }
        }
    }

    #[test]
    fn class_choice_avoids_last_seasons_when_it_can() {
        let step = &ladder()[4]; // F-Vee, CopaFusca, Cat_Academy
        let mut rng = DotNetRandom::new(2);
        for _ in 0..40 {
            let picked = pick_class(step, Some("CopaFusca"), &liveries_of, &mut rng).unwrap();
            assert!(picked.file_name != "CopaFusca" && step.classes.iter().any(|c| c == picked.file_name));
        }
        // One class with cars: that one, also when it was last season's
        let only = |class: &str| if class == "CopaFusca" { 5 } else { 0 };
        assert_eq!(pick_class(step, Some("CopaFusca"), &only, &mut rng).unwrap().file_name, "CopaFusca");
        assert_eq!(pick_class(step, None, &|_| 0, &mut rng), None);
        let state = CareerState { step: 4, ..Default::default() };
        assert_eq!(plan_season(&state, &|_| 0, track_database::all(), 30, &mut rng), Err(CareerPlanProblem::NoClass));
        assert_eq!(plan_season(&state, &liveries_of, &[], 30, &mut rng), Err(CareerPlanProblem::NoTracks));
        // A step beyond the ladder is the last one, a negative one the first
        assert_eq!(plan_season(&CareerState { step: 99, ..Default::default() }, &liveries_of, track_database::all(), 30, &mut rng).unwrap().step.key, "world_class");
        assert_eq!(plan_season(&CareerState { step: -1, ..Default::default() }, &liveries_of, track_database::all(), 30, &mut rng).unwrap().step.key, "rental_karts");
    }

    #[test]
    fn field_size_fits_cars_grids_and_roster() {
        let track = |grid| TrackVariation { key: "t".into(), display: "t".into(), grid_size: grid };
        assert_eq!(field_size(48, &[track(32), track(26)], 30), 24);
        assert_eq!(field_size(48, &[track(32), track(12)], 30), 11);
        assert_eq!(field_size(9, &[track(32)], 30), 9);
        assert_eq!(field_size(48, &[track(32)], 15), 15);
        assert_eq!(field_size(48, &[], 30), 23);
        assert_eq!(field_size(1, &[track(2)], 30), 2);
        assert_eq!(season_level(&CareerStep { key: "k".into(), base_level: 14, rounds: 1, kart: false, classes: vec![] }), 10);
    }

    // ── tools/champ-sim, "Career": promotion, the end, saving ──
    #[test]
    fn the_top_three_go_up_and_winning_the_last_step_ends_the_career() {
        let mut rng = DotNetRandom::new(5);
        let mut finish = |step: i32, player_place: i32| {
            let mut state = CareerState { active: true, step, current_season_id: "s".into(), ..Default::default() };
            let mut engine = new_season(GT3, 12, 5, 1, &mut rng);
            // Points that put the player exactly at player_place
            for (i, d) in engine.drivers_mut().iter_mut().enumerate() {
                let i = i as i32;
                d.set_championship_points(100 - i * 5 - if i >= player_place - 1 { 5 } else { 0 });
            }
            engine.player.championship_points = 100 - (player_place - 1) * 5;
            let outcome = finish_season(&mut state, &engine);
            (outcome, state)
        };
        let last = ladder().len() as i32 - 1;
        assert_eq!([finish(0, 1).0, finish(0, 3).0, finish(0, 4).0], [CareerOutcome::Promoted, CareerOutcome::Promoted, CareerOutcome::Stayed]);
        assert_eq!([finish(last, 1).0, finish(last, 2).0], [CareerOutcome::Completed, CareerOutcome::Stayed]);

        let (_, state) = finish(2, 2);
        let season = &state.history[0];
        assert_eq!((state.step, state.completed, state.current_season_id.as_str()), (3, false, ""));
        assert_eq!((season.step, season.step_key.as_str(), season.class_name.as_str(), season.season_id.as_str()), (2, "125cc_karts", GT3, "s"));
        assert_eq!((season.position, season.points, season.wins, season.field_size, season.promoted), (2, 95, 0, 13, true));
        let (_, done) = finish(last, 1);
        assert_eq!((done.step, done.completed), (last, true));
    }

    #[test]
    fn wins_break_a_tie_on_points() {
        let drivers = seed_data::get_initial_dutch_drivers();
        let mut engine = ChampionshipEngine::new("GT4", &drivers[..3], None);
        engine.player.championship_points = 50;
        engine.player.wins = 1;
        engine.drivers_mut()[0].set_championship_points(50);
        engine.drivers_mut()[0].set_race_wins(2);
        engine.drivers_mut()[1].set_championship_points(50);
        engine.drivers_mut()[1].set_race_wins(1);
        engine.drivers_mut()[2].set_championship_points(60);
        assert_eq!(player_position(&engine), 3);
    }

    // The file is the C# program's (CareerState.Save); it must read here and come out the same again.
    #[test]
    fn a_career_file_of_the_csharp_app_loads_and_saves_back_the_same() {
        let file = [
            "{",
            "  \"SchemaVersion\": 1,",
            "  \"Active\": true,",
            "  \"Step\": 3,",
            "  \"Season\": 5,",
            "  \"CurrentSeasonId\": \"\",",
            "  \"CurrentClass\": \"Kart125cc\",",
            "  \"Completed\": false,",
            "  \"PlayerRating\": 0.42,",
            "  \"RatedRaces\": 31,",
            "  \"History\": [",
            "    {",
            "      \"Step\": 2,",
            "      \"StepKey\": \"125cc_karts\",",
            "      \"ClassName\": \"Kart125cc\",",
            "      \"SeasonId\": \"\",",
            "      \"Position\": 2,",
            "      \"Points\": 99,",
            "      \"Wins\": 0,",
            "      \"FieldSize\": 0,",
            "      \"Promoted\": true",
            "    }",
            "  ]",
            "}",
        ]
        .join(NEW_LINE);
        let mut career = CareerState { active: true, step: 3, season: 5, player_rating: 0.42, rated_races: 31, current_class: "Kart125cc".into(), ..Default::default() };
        career.history.push(CareerSeason { step: 2, step_key: "125cc_karts".into(), class_name: "Kart125cc".into(), position: 2, points: 99, promoted: true, ..Default::default() });
        assert_eq!(json::from_str::<CareerState>(&file).unwrap(), career);

        let dir = std::env::temp_dir().join(format!("pitcrew_rust_career_{}", std::process::id()));
        let path = dir.join("deep").join("career.json");
        career.save(&path).unwrap();
        assert_eq!(std::fs::read_to_string(&path).unwrap(), file);
        assert_eq!(CareerState::load(&path).unwrap(), Some(career));
        assert!(!dir.join("deep").join("career.json.tmp").exists());

        std::fs::write(&path, "not json").unwrap();
        assert_eq!(CareerState::load(&path).unwrap(), None);
        std::fs::write(&path, "null").unwrap();
        assert_eq!(CareerState::load(&path).unwrap(), None);
        assert_eq!(CareerState::load(&dir.join("nothing.json")).unwrap(), None);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn every_step_plans_a_season_at_its_own_level_whatever_the_rating() {
        let mut rng = DotNetRandom::new(5);
        for step in 0..ladder().len() as i32 {
            for state in [
                CareerState { active: true, step, ..Default::default() },
                CareerState { active: true, step, player_rating: 0.93, rated_races: 40, ..Default::default() },
            ] {
                let plan = plan_season(&state, &liveries_of, track_database::all(), 30, &mut rng).unwrap();
                assert!(plan.level == ladder()[step as usize].base_level && plan.field_size >= 2);
            }
        }
    }

    // A career season: the field stays at the step's level, however the player drives; so a player far faster than
    // the step wins it and moves up
    #[test]
    fn a_career_season_stays_at_its_level_and_the_fast_player_moves_up() {
        let mut rng = DotNetRandom::new(5);
        let mut fast = CareerState { active: true, step: 4, player_rating: 0.9, rated_races: 30, ..Default::default() };
        let plan = plan_season(&fast, &liveries_of, track_database::all(), 30, &mut rng).unwrap();
        let liveries = get_liveries(plan.class.file_name);
        let field = ChampionshipEngine::generate_field(Some("en"), plan.field_size as usize, plan.level, &mut rng);
        let mut season = ChampionshipEngine::new(plan.class.file_name, &field, None);
        season.calendar = plan.calendar.iter().enumerate().map(|(i, t)| SeasonRound::new(i as i32 + 1, &t.key, RoundTrackSource::Chosen)).collect();
        begin_season(&mut fast, &mut season, "sim", plan.class.file_name, plan.level);
        assert_eq!((fast.season, fast.current_season_id.as_str(), fast.current_class.as_str()), (1, "sim", plan.class.file_name));
        assert_eq!((season.player.rating, season.player.rated_races, season.fixed_level), (0.9, 30, Some(plan.level)));

        let (band_low, band_high) = difficulty_mapper::get_band(plan.level);
        let mut rounds = 0;
        while !season.is_finished() && rounds < 50 {
            let (grid, _) = season.build_game_field_with(plan.level, liveries, &mut rng);
            assert!(grid.iter().all(|d| d.race_skill() >= band_low - 1e-5 && d.race_skill() <= band_high + 1e-5));
            let race = run_race(&grid, 0.9, &mut rng, 0.03);
            let results = season.match_results(&race.cars);
            season.process_race_results_with(&results, Some(&RaceResult::finished(0, race.player_position)), &mut rng);
            rounds += 1;
        }
        assert_eq!((rounds, season.fixed_level), (plan.step.rounds, Some(plan.level)));
        assert_eq!(player_position(&season), 1);
        assert_eq!(close_season(&mut fast, &season), CareerOutcome::Promoted);
        assert_eq!((fast.step, fast.rated_races, fast.history.len()), (5, 30 + plan.step.rounds, 1));
        assert!(fast.player_rating != 0.9 && fast.history[0].promoted && fast.history[0].position == 1);
    }

    #[test]
    fn a_new_career_starts_its_first_season_unrated() {
        let mut state = CareerState::default();
        assert_eq!((state.schema_version, state.active, state.step), (1, false, 0));
        let mut engine = ChampionshipEngine::new("KartRental", &seed_data::get_initial_dutch_drivers()[..4], None);
        begin_season(&mut state, &mut engine, "a", "KartRental", 1);
        assert_eq!((engine.player.rating, engine.player.rated_races, engine.fixed_level, state.season), (0.0, 0, Some(1), 1));
        // No rated race in the season: the career keeps what it had
        state.player_rating = 0.3;
        assert_eq!(close_season(&mut state, &engine), CareerOutcome::Promoted);
        assert_eq!(state.player_rating, 0.3);
    }
}
