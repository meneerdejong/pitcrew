//! Port of `Championship/ChampionshipEngine.cs`.

use super::difficulty_mapper;
use super::dotnet::{clamp_f32, eq_ignore_case, is_white, letters_and_digits_lower, DotNetRandom};
use super::driver_feed::{self, DriverFeedEntry};
use super::driver_fields::{self, SkillBand};
use super::player_profile::{player_rating, PlayerProfile};
use super::seed_data;
use super::track_database;
use super::{ClassifiedCar, Driver, RaceResult, SeasonRound};
use std::collections::HashMap;

// Standard F1-style points system for the top 10.
const POINT_SYSTEM: [i32; 10] = [25, 18, 15, 12, 10, 8, 6, 4, 2, 1];

// ---- Tuning knobs for how hard the field moves ------------------------------------------
// Lasting growth/shrink per race, per result. These decide how fast individual drivers grow apart; deliberately
// large enough to be visible over a season.
const GROWTH_WIN: f32 = 0.0200;
const GROWTH_PODIUM: f32 = 0.0120;
const GROWTH_POINTS: f32 = 0.0060;
const GROWTH_MIDFIELD: f32 = -0.0030;
const GROWTH_BACK: f32 = -0.0080;
const GROWTH_DNF: f32 = -0.0120;

/// Which part of the gap between the field average and the player's level is closed every race. 0.5 = halve the
/// difference per race: within a few races the field is around the player, without one result upsetting everything.
const CALIBRATION_STRENGTH: f32 = 0.8; // 0.5 until 8 October: too slow in a career season

/// Half the width of the band the field is kept in around the player's level at export. Small enough for close
/// racing, large enough that not every race is won by the same driver.
pub const FIELD_SPREAD: f32 = 0.045;

/// How much morale counts in the form of the day: (morale - 1) x this factor.
pub(crate) const MORALE_INFLUENCE: f32 = 0.02;

/// Aftermath of a DNF in the previous race on the form of the day.
pub(crate) const DNF_FORM_PENALTY: f32 = -0.035;

/// Keeps a season for one AMS2 vehicle class: processes race results (points, form, morale) and generates at export a
/// "dynamic" custom AI file in which race_skill/qualifying_skill/aggression/defending/consistency/
/// avoidance_of_mistakes/avoidance_of_forced_mistakes vary a little with the current form of each driver.
///
/// This follows the logic of the earlier C++ prototype (championship_engine.h/.cpp): the same points system, the same
/// form and morale formulas.
///
/// The dice: the engine has its own ([`process_race_results`](Self::process_race_results),
/// [`build_race_export_snapshot`](Self::build_race_export_snapshot), [`build_game_field`](Self::build_game_field)).
/// The C# can share one `Random` between the engine and its caller (tools/champ-sim does, to replay a season from one
/// seed); for that the same three exist with the dice passed in (`..._with`).
#[derive(Debug, Clone)]
pub struct ChampionshipEngine {
    random: DotNetRandom,
    vehicle_class_name: String,
    current_round: i32,

    // Following a driver is done in the Paddock: every AI driver of a season pushed to the server has an account, his
    // race news is posted there under his own name, and the Paddock's follow button follows him (server
    // relationships). The local list of followed drivers from before that was never filled and is gone (17 October
    // 2026).
    drivers: Vec<Driver>,

    /// Optional planning per round (track/laps/weather): purely informative, see [`SeasonRound`]. Empty unless filled
    /// by the calendar generator or by hand.
    pub calendar: Vec<SeasonRound>,

    /// The story behind the season: one post per driver (and the player) per processed race, in order of time. See
    /// [`driver_feed`].
    pub feed: Vec<DriverFeedEntry>,

    /// A field that stays at one level all season: set, the field no longer moves towards the player and what goes to
    /// the game stays in this level's band ([`difficulty_mapper::get_band`]), whatever the player does. A career
    /// season (since 22 October 2026): with the field following the player he ended mid-field in every season, the
    /// top 3 that moves up was luck, and tools/champ-sim found no career finished in 40 seasons at any level. `None`
    /// (a free championship): the field follows the player, as before.
    pub fixed_level: Option<i32>,

    /// The player himself, rated on the same scale as the AI. Steers the calibration of the field.
    pub player: PlayerProfile,
}

impl ChampionshipEngine {
    /// What a finishing position is worth; 0 outside the points or when retired.
    pub fn points_for(finishing_position: i32) -> i32 {
        if finishing_position >= 1 && finishing_position <= POINT_SYSTEM.len() as i32 {
            POINT_SYSTEM[(finishing_position - 1) as usize]
        } else {
            0
        }
    }

    pub fn vehicle_class_name(&self) -> &str {
        &self.vehicle_class_name
    }

    pub fn current_round(&self) -> i32 {
        self.current_round
    }

    pub fn drivers(&self) -> &[Driver] {
        &self.drivers
    }

    /// The drivers themselves can be changed (the grid edits them); the list is the engine's.
    pub fn drivers_mut(&mut self) -> &mut [Driver] {
        &mut self.drivers
    }

    /// The planning for the current round, or `None` when it does not exist yet.
    pub fn current_round_plan(&self) -> Option<&SeasonRound> {
        self.calendar.iter().find(|r| r.round_number == self.current_round)
    }

    /// Every round on the calendar is driven: the counter stands one past the last round. Nothing is open any more,
    /// no race is matched to it and no book is opened for it (after round 10 of 10 the app kept a betting book "R11"
    /// open and tried every race as round 11, October 2026).
    pub fn is_finished(&self) -> bool {
        !self.calendar.is_empty() && self.current_round > self.calendar.len() as i32
    }

    /// Puts the championship on the round that is really being driven.
    ///
    /// The player chooses in the game himself which round he drives, and that need not be the next one open here: an
    /// earlier result can have been missed, or he takes the calendar in another order. Then the result belongs to the
    /// round of THAT circuit and not to the round the counter happens to stand on.
    ///
    /// Only to a round that is still open: back to a processed round would count that result again. Back to a skipped
    /// round is allowed (22 October 2026, tools/champ-sim): driving round 2 after round 3 counted as round 4, and
    /// every result after it moved a round up until the season was "done" with round 2 never driven.
    pub fn align_to_round(&mut self, round: i32) -> bool {
        if round == self.current_round {
            return false;
        }
        if self.calendar.is_empty() {
            return self.align_forward(round);
        }

        match self.calendar.iter().find(|r| r.round_number == round) {
            Some(plan) if !plan.completed => {}
            _ => return false,
        }

        self.current_round = round;
        true
    }

    fn align_forward(&mut self, round: i32) -> bool {
        if round <= self.current_round {
            return false;
        }
        self.current_round = round;
        true
    }

    /// After a processed round: the first round of the calendar still open, one past the last when all are driven.
    /// Without a calendar simply the next.
    fn next_open_round(&self) -> i32 {
        if self.calendar.is_empty() {
            return self.current_round + 1;
        }
        let open = self.calendar.iter().filter(|r| !r.completed).map(|r| r.round_number).min().unwrap_or(0);
        if open > 0 {
            open
        } else {
            self.calendar.iter().map(|r| r.round_number).max().unwrap_or(0) + 1
        }
    }

    /// The round on this track that is still open (the first), else the first one on it; `None` when the calendar
    /// does not have the track. A result belongs to the round of its circuit, not to the one the counter stands on.
    pub fn round_on_track<'a>(calendar: &'a [SeasonRound], track_key: &str) -> Option<&'a SeasonRound> {
        let mut candidates = calendar.iter().filter(|r| eq_ignore_case(&r.track_key, track_key));
        let first = candidates.next()?;
        if !first.completed {
            return Some(first);
        }
        candidates.find(|r| !r.completed).or(Some(first))
    }

    /// A new field: the first `count` drivers of the roster in this language, with fresh skills in the band of the
    /// level.
    pub fn generate_field(language: Option<&str>, count: usize, level: i32, rng: &mut DotNetRandom) -> Vec<Driver> {
        let mut drivers: Vec<Driver> = seed_data::get_initial_drivers(language).into_iter().take(count).collect();
        for d in &mut drivers {
            difficulty_mapper::randomize_skills(d, level, rng);
        }
        drivers
    }

    /// A name as it is compared with the game's: letters and digits only, lower case. PitCrew wrote the names into
    /// the custom AI file itself, so AMS2 reports them back; spaces and accents are where they could differ.
    pub fn name_key(name: &str) -> String {
        letters_and_digits_lower(name)
    }

    /// The cars of a finished race that are drivers of this field, as results. Who is not in the field (the player, a
    /// human in an online race) is left out.
    pub fn match_results(&self, cars: &[ClassifiedCar]) -> Vec<RaceResult> {
        let mut by_name: HashMap<String, i32> = HashMap::new();
        for d in &self.drivers {
            by_name.insert(Self::name_key(d.name()), d.id());
        }

        let mut results = Vec::new();
        for car in cars {
            let Some(driver_id) = by_name.get(&Self::name_key(&car.name)) else {
                continue;
            };
            results.push(RaceResult { driver_id: *driver_id, finishing_position: car.position, dnf: car.dnf });
        }
        results
    }

    /// `random`: the dice for form and the feed; a seeded one replays a season. `None`: dice of its own.
    pub fn new(vehicle_class_name: &str, initial_drivers: &[Driver], random: Option<DotNetRandom>) -> Self {
        let mut engine = Self {
            random: random.unwrap_or_else(DotNetRandom::from_clock),
            vehicle_class_name: vehicle_class_name.to_string(),
            current_round: 1,
            drivers: Vec::new(),
            calendar: Vec::new(),
            feed: Vec::new(),
            fixed_level: None,
            player: PlayerProfile::default(),
        };
        engine.start_new_championship(vehicle_class_name, initial_drivers);
        engine
    }

    /// Resets the season: the given starting grid, round 1, fresh statistics, empty calendar and feed.
    pub fn start_new_championship(&mut self, vehicle_class_name: &str, initial_drivers: &[Driver]) {
        self.vehicle_class_name = vehicle_class_name.to_string();
        self.current_round = 1;
        self.drivers = initial_drivers.to_vec();
        self.calendar = Vec::new();
        self.feed = Vec::new();
        self.player = PlayerProfile::default();
    }

    /// Restores a season saved earlier: takes over round, statistics, calendar AND feed (no reset to round 1). The
    /// drivers are copied so the engine owns its own.
    pub fn restore(
        vehicle_class_name: &str,
        current_round: i32,
        drivers: &[Driver],
        calendar: Option<Vec<SeasonRound>>,
        feed: Option<Vec<DriverFeedEntry>>,
        player: Option<PlayerProfile>,
        random: Option<DotNetRandom>,
    ) -> Self {
        let mut engine = Self::new(vehicle_class_name, drivers, random);
        engine.current_round = current_round;
        engine.calendar = calendar.unwrap_or_default();
        engine.feed = feed.unwrap_or_default();
        engine.player = player.unwrap_or_default();
        engine
    }

    /// Processes the result of the race just driven: gives points, updates morale, podiums, wins and the DNF count,
    /// lets every driver grow or shrink for good by his result, posts a story per driver in the feed, ticks off the
    /// calendar round (when planned) and sorts the standings by points.
    ///
    /// `player_result` is optional: when the human player drove along (caught from AMS2 for example), the player's
    /// level is first estimated from it and then the whole field is moved towards it: so the AI drives the next race
    /// close to your level instead of you winning for ever or having no chance.
    pub fn process_race_results(&mut self, results: &[RaceResult], player_result: Option<&RaceResult>) {
        let mut rng = std::mem::replace(&mut self.random, DotNetRandom::new(0));
        self.process_race_results_with(results, player_result, &mut rng);
        self.random = rng;
    }

    /// [`process_race_results`](Self::process_race_results) with the caller's dice.
    pub fn process_race_results_with(&mut self, results: &[RaceResult], player_result: Option<&RaceResult>, rng: &mut DotNetRandom) {
        let round = self.current_round;
        let track_name: Option<String> = self
            .current_round_plan()
            .filter(|plan| !is_white(&plan.track_key))
            .and_then(|plan| track_database::find(Some(&plan.track_key)))
            .map(|t| t.display.clone());

        // The field as it stood at the start: the player is judged against this, before the growth of this race is
        // added.
        let field_skills_at_start: Vec<f32> =
            results.iter().filter_map(|r| self.drivers.iter().find(|d| d.id() == r.driver_id)).map(Driver::race_skill).collect();

        for result in results {
            let Some(driver) = self.drivers.iter_mut().find(|d| d.id() == result.driver_id) else {
                continue;
            };

            update_driver_morale_and_stats(driver, result);
            apply_skill_progression(driver, result);
            self.feed.push(driver_feed::build(driver, result, round, track_name.as_deref(), rng));
        }

        if let Some(player_result) = player_result {
            self.update_player_profile(player_result, results, &field_skills_at_start);
            self.calibrate_field_to_player();
            self.feed.push(driver_feed::build_player_post(player_result, round, track_name.as_deref(), rng));
        }

        // Stable, as OrderByDescending: drivers level on points keep their order
        self.drivers.sort_by_key(|d| std::cmp::Reverse(d.championship_points()));

        let current = self.current_round;
        if let Some(plan) = self.calendar.iter_mut().find(|r| r.round_number == current) {
            plan.completed = true;
        }

        self.current_round = self.next_open_round();
    }

    /// Updates the player statistics and re-estimates the player's level from where the player landed in the skill
    /// spread of the field. A DNF counts for the statistics but not for the rating: retiring says nothing about your
    /// pace.
    fn update_player_profile(&mut self, player_result: &RaceResult, ai_results: &[RaceResult], field_skills_at_start: &[f32]) {
        let player = &mut self.player;
        player.races += 1;
        player.finish_history.push(if player_result.dnf { 0 } else { player_result.finishing_position });

        if player_result.dnf {
            player.dnf_count += 1;
            return;
        }

        if (1..=10).contains(&player_result.finishing_position) {
            player.championship_points += POINT_SYSTEM[(player_result.finishing_position - 1) as usize];
        }

        if player_result.finishing_position == 1 {
            player.wins += 1;
        }
        if player_result.finishing_position <= 3 {
            player.podiums += 1;
        }

        if field_skills_at_start.is_empty() {
            return;
        }

        let beaten = player_rating::count_beaten(ai_results, player_result);
        let streak = player.finish_history.iter().rev().take_while(|p| **p == 1).count() as i32;
        player.last_place_streak = if beaten == 0 { player.last_place_streak + 1 } else { 0 };
        let implied = player_rating::implied_skill(field_skills_at_start, beaten, ai_results.len() as i32, streak, player.last_place_streak);

        player.rating = player_rating::blend(player.rating, implied, player.rated_races);
        player.rated_races += 1;
    }

    /// Moves the whole AI field towards the player's level: the average moves part of the gap per race, while the
    /// differences between drivers stay as they are (the veteran stays faster than the rookie). That gives close
    /// racing without everyone becoming equally fast.
    fn calibrate_field_to_player(&mut self) {
        if self.fixed_level.is_some() || !self.player.has_rating() || self.drivers.is_empty() {
            return;
        }

        // As LINQ's Average over floats: summed as doubles, the mean back to a float
        let field_mean = (self.drivers.iter().map(|d| d.race_skill() as f64).sum::<f64>() / self.drivers.len() as f64) as f32;
        let shift = (self.player.rating - field_mean) * CALIBRATION_STRENGTH;
        if shift.abs() < 1e-5 {
            return;
        }

        for driver in &mut self.drivers {
            for f in driver_fields::progression_fields() {
                f.set_float(driver, f.get_float(driver) + shift);
            }
        }
    }

    /// Builds an export snapshot: copies every driver and works out the 7 "dynamic" fields again with form noise
    /// (Gaussian, width = volatility) plus the morale and DNF modifiers.
    ///
    /// The band they are clamped in follows the player once he is rated: then the field lies around the player's
    /// rating ± [`FIELD_SPREAD`]. As long as there is no player level yet (the very first race) the band of the
    /// slider counts: that decides the starting level, not a ceiling for ever. Without this all growth and
    /// calibration would stay invisible in the game, because a slider band is only 0.1 wide.
    pub fn build_race_export_snapshot(&mut self, difficulty_level: i32) -> Vec<Driver> {
        let mut rng = std::mem::replace(&mut self.random, DotNetRandom::new(0));
        let snapshot = self.build_race_export_snapshot_with(difficulty_level, &mut rng);
        self.random = rng;
        snapshot
    }

    /// [`build_race_export_snapshot`](Self::build_race_export_snapshot) with the caller's dice.
    pub fn build_race_export_snapshot_with(&self, difficulty_level: i32, rng: &mut DotNetRandom) -> Vec<Driver> {
        let (low, high) = self.export_band(difficulty_level);
        let mut snapshot = Vec::with_capacity(self.drivers.len());

        for driver in &self.drivers {
            let mut clone = driver.clone();

            // Only the "dynamic" fields (the form noise fields) get form noise and are clamped within their band;
            // everything else stays as it is.
            for f in driver_fields::form_noise_fields() {
                let (lo, hi) = if f.band == SkillBand::AggressionDefending {
                    (difficulty_mapper::AGGRESSION_DEFENDING_LOW, difficulty_mapper::AGGRESSION_DEFENDING_HIGH)
                } else {
                    (low, high)
                };
                f.set_float(&mut clone, calculate_dynamic_skill(rng, driver, f.get_float(driver), lo, hi));
            }

            snapshot.push(clone);
        }

        snapshot
    }

    /// The field as it goes into the game's custom AI file: the export snapshot (form, morale), cut to the cars the
    /// class has, and every driver on a livery of his own (AMS2 puts one driver in one livery), the same one all
    /// season. Returns the field and how many drivers were dropped.
    pub fn build_game_field(&mut self, difficulty_level: i32, liveries: &[String]) -> (Vec<Driver>, usize) {
        let mut rng = std::mem::replace(&mut self.random, DotNetRandom::new(0));
        let field = self.build_game_field_with(difficulty_level, liveries, &mut rng);
        self.random = rng;
        field
    }

    /// [`build_game_field`](Self::build_game_field) with the caller's dice.
    pub fn build_game_field_with(&self, difficulty_level: i32, liveries: &[String], rng: &mut DotNetRandom) -> (Vec<Driver>, usize) {
        // In the drivers' own order, not the standings': the leader moved into the first livery after every race, and
        // in a class of several makes drivers changed cars between rounds (tools/champ-sim, 22 October 2026)
        let mut snapshot = self.build_race_export_snapshot_with(difficulty_level, rng);
        snapshot.sort_by_key(Driver::id);
        let dropped = snapshot.len().saturating_sub(liveries.len());
        if dropped > 0 {
            snapshot.truncate(liveries.len());
        }
        if !liveries.is_empty() {
            for (i, driver) in snapshot.iter_mut().enumerate() {
                driver.set_livery_name(&liveries[i % liveries.len()]);
            }
        }
        (snapshot, dropped)
    }

    /// The band exported skills fall in: around the player's level once that is known, else the band of the chosen
    /// difficulty.
    pub fn export_band(&self, difficulty_level: i32) -> (f32, f32) {
        if let Some(fixed_level) = self.fixed_level {
            return difficulty_mapper::get_band(fixed_level);
        }
        if !self.player.has_rating() {
            return difficulty_mapper::get_band(difficulty_level);
        }

        let low = clamp_f32(self.player.rating - FIELD_SPREAD, player_rating::MIN_RATING, player_rating::MAX_RATING);
        let high = clamp_f32(self.player.rating + FIELD_SPREAD, player_rating::MIN_RATING, player_rating::MAX_RATING);
        (low, high)
    }
}

/// Lasting skill growth/shrink for the dynamic skill fields (not aggression/defending: those are traits of
/// character). Small per race, so a season shows a believable, gradual development instead of wild swings; the
/// driver's own setters already clamp the result to 0.00-1.00.
fn apply_skill_progression(driver: &mut Driver, result: &RaceResult) {
    let delta = progression_delta(result);
    for f in driver_fields::progression_fields() {
        f.set_float(driver, f.get_float(driver) + delta);
    }
}

fn progression_delta(result: &RaceResult) -> f32 {
    if result.dnf {
        return GROWTH_DNF;
    }
    match result.finishing_position {
        1 => GROWTH_WIN,
        i32::MIN..=3 => GROWTH_PODIUM,
        4..=10 => GROWTH_POINTS,
        11..=20 => GROWTH_MIDFIELD,
        _ => GROWTH_BACK,
    }
}

fn update_driver_morale_and_stats(driver: &mut Driver, result: &RaceResult) {
    driver.set_dnf_last_race(result.dnf);

    if result.dnf {
        driver.set_dnf_count(driver.dnf_count() + 1);
        // A DNF lowers confidence for a while.
        driver.set_current_morale((driver.current_morale() - 0.15).max(0.75));
        return;
    }

    if (1..=10).contains(&result.finishing_position) {
        driver.set_championship_points(driver.championship_points() + POINT_SYSTEM[(result.finishing_position - 1) as usize]);
    }

    if result.finishing_position == 1 {
        driver.set_race_wins(driver.race_wins() + 1);
        driver.set_podiums(driver.podiums() + 1);
        driver.set_current_morale((driver.current_morale() + 0.10).min(1.25));
    } else if result.finishing_position <= 3 {
        driver.set_podiums(driver.podiums() + 1);
        driver.set_current_morale((driver.current_morale() + 0.05).min(1.20));
    } else if result.finishing_position > 20 {
        driver.set_current_morale((driver.current_morale() - 0.03).max(0.85));
    } else {
        // Gradual recovery towards 1.0.
        driver.set_current_morale(driver.current_morale() + (1.00 - driver.current_morale()) * 0.2);
    }
}

fn calculate_dynamic_skill(rng: &mut DotNetRandom, driver: &Driver, base_value: f32, low: f32, high: f32) -> f32 {
    let form_offset = next_gaussian(rng, 0.0, driver.volatility() as f64) as f32;
    let morale_modifier = (driver.current_morale() - 1.0) * MORALE_INFLUENCE;
    let dnf_penalty = if driver.dnf_last_race() { DNF_FORM_PENALTY } else { 0.0 };

    clamp_f32(base_value + form_offset + morale_modifier + dnf_penalty, low, high)
}

/// Box-Muller transform: .NET has no built-in Gaussian random. Since the move to the PitCrew server the odds run on
/// the same distribution, but on the values already exported; see betting_odds.py.
pub(crate) fn next_gaussian(random: &mut DotNetRandom, mean: f64, std_dev: f64) -> f64 {
    if std_dev <= 0.0 {
        return mean;
    }

    let u1 = 1.0 - random.next_double();
    let u2 = 1.0 - random.next_double();
    let standard_normal = (-2.0 * u1.ln()).sqrt() * (2.0 * std::f64::consts::PI * u2).sin();
    mean + std_dev * standard_normal
}

#[cfg(test)]
pub(crate) mod sim {
    //! The pieces of tools/champ-sim the tests share: a season as the tab generates it and the stand-in for a race.

    use super::*;
    use crate::championship::season_round::calendar_generator;

    pub const PLAYER_NAME: &str = "Sim Player";
    pub const GT3: &str = "GT3_Gen2";

    /// A championship as the tab generates it: the roster's first drivers at this level, a calendar of n rounds. The
    /// dice are the caller's, as in the tool (one `Random` for everything).
    pub fn new_season(vehicle_class: &str, drivers: usize, level: i32, rounds: i32, rng: &mut DotNetRandom) -> ChampionshipEngine {
        let field = ChampionshipEngine::generate_field(Some("en"), drivers, level, rng);
        let mut engine = ChampionshipEngine::new(vehicle_class, &field, Some(DotNetRandom::new(0)));
        engine.calendar = calendar_generator::fill(&[], rounds, rng);
        engine
    }

    pub struct Race {
        pub cars: Vec<ClassifiedCar>,
        pub player_position: i32,
    }

    /// The stand-in for AMS2: pace is race skill plus a normal race-day spread; the AI falls out the more often the
    /// lower its avoidance of mistakes (1% to 6%). Retired cars are classified behind the finishers, as AMS2 does.
    /// The player finishes.
    pub fn run_race(grid: &[Driver], player_skill: f64, rng: &mut DotNetRandom, sigma: f64) -> Race {
        let mut cars: Vec<(String, f64, bool)> = Vec::with_capacity(grid.len() + 1);
        // The player's dice first: in the tool his car is made when the query is put together, the AI's only when it
        // is run
        let player = (PLAYER_NAME.to_string(), player_skill + gauss(rng) * sigma, false);
        for d in grid {
            let pace = d.race_skill() as f64 + gauss(rng) * sigma;
            let dnf = rng.next_double() < 0.01 + 0.05 * (1.0 - d.avoidance_of_mistakes()) as f64;
            cars.push((d.name().to_string(), pace, dnf));
        }
        cars.push(player);
        cars.sort_by(|a, b| a.2.cmp(&b.2).then(b.1.total_cmp(&a.1)));
        let cars: Vec<ClassifiedCar> = cars.iter().enumerate().map(|(i, c)| ClassifiedCar::new(&c.0, i as i32 + 1, c.2)).collect();
        let player_position = cars.iter().find(|c| c.name == PLAYER_NAME).unwrap().position;
        Race { cars, player_position }
    }

    fn gauss(rng: &mut DotNetRandom) -> f64 {
        let u1 = 1.0 - rng.next_double();
        let u2 = 1.0 - rng.next_double();
        (-2.0 * u1.ln()).sqrt() * (2.0 * std::f64::consts::PI * u2).sin()
    }

    /// One round as the tool drives it: the field to the game, the race, the result back.
    pub fn drive_round(engine: &mut ChampionshipEngine, level: i32, liveries: &[String], skill: f64, rng: &mut DotNetRandom) -> Race {
        let (grid, _) = engine.build_game_field_with(level, liveries, rng);
        let race = run_race(&grid, skill, rng, 0.03);
        let results = engine.match_results(&race.cars);
        engine.process_race_results_with(&results, Some(&RaceResult::finished(0, race.player_position)), rng);
        race
    }
}

#[cfg(test)]
mod tests {
    use super::sim::*;
    use super::*;
    use crate::championship::livery_database::get_liveries;
    use crate::championship::{json, FeedCategory};

    fn close(a: f32, b: f32) -> bool {
        (a - b).abs() < 2e-6
    }

    #[test]
    fn points_for_the_top_ten() {
        assert_eq!([1, 2, 3, 10, 11, 0, -1].map(ChampionshipEngine::points_for), [25, 18, 15, 1, 0, 0, 0]);
    }

    // tools/champ-sim's season with `new Random(1)`, replayed: the numbers are the C# program's (.NET 10). The skills
    // went through Math.Log/Sin there and ln/sin here, so they are compared to the sixth decimal; everything counted
    // must be the same.
    #[test]
    fn a_season_replays_as_in_the_csharp() {
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(1);
        let mut engine = new_season(GT3, 24, 5, 10, &mut rng);
        let calendar: Vec<&str> = engine.calendar.iter().map(|c| c.track_key.as_str()).collect();
        assert_eq!(calendar, [
            "OultonPark_Classic", "Laguna_Seca_2020", "Virginia_North", "Tykki_Tarmac", "Road_Atlanta_2005_short",
            "Snetterton_200", "Kansai_GP", "Ascurra_DIRT", "Donington_Nat", "Kansai_East"
        ]);
        let field0: Vec<f32> = driver_fields::randomised().iter().map(|f| f.get_float(&engine.drivers()[0])).collect();
        assert_eq!(field0, [
            0.424942, 0.41116333, 0.8933554, 0.95424366, 0.46578613, 0.44333497, 0.43547297, 0.49439183, 0.4102165,
            0.46428132, 0.4029608, 0.42487812, 0.432079, 0.49897775
        ]);

        // (player's place, winner, retirements, low end of the band before the round)
        let expected_rounds = [
            (3, "Toby Marsden", 1, 0.4001),
            (15, "Matthew Selby", 0, 0.43758875),
            (11, "William Ackroyd", 2, 0.42898595),
            (7, "Owen Lockwood", 0, 0.43290138),
            (21, "Matthew Selby", 1, 0.44783866),
            (10, "Charlie Webb", 0, 0.42304814),
            (5, "Callum Price", 0, 0.43664408),
            (15, "William Ackroyd", 1, 0.46515763),
            (16, "Thomas Ashby", 1, 0.44659084),
            (9, "Matthew Selby", 1, 0.42803496),
        ];
        for (round, (place, winner, dnfs, band_low)) in expected_rounds.into_iter().enumerate() {
            assert!(close(engine.export_band(5).0, band_low), "band before round {}", round + 1);
            if round == 0 {
                let mut peek = rng.clone();
                let (grid, dropped) = engine.build_game_field_with(5, liveries, &mut peek);
                assert_eq!((grid[0].livery_name(), dropped), ("AMR Vantage GT3 Evo #23 (IMSA 2024)", 0));
                let noisy: Vec<f32> = driver_fields::form_noise_fields().iter().map(|f| f.get_float(&grid[0])).collect();
                let expected = [0.43994904, 0.4001, 0.90463656, 0.97686183, 0.47409257, 0.43251964, 0.5];
                assert!(noisy.iter().zip(expected).all(|(a, b)| close(*a, b)), "{noisy:?}");
            }
            let race = drive_round(&mut engine, 5, liveries, 0.5, &mut rng);
            assert_eq!(
                (race.player_position, race.cars[0].name.as_str(), race.cars.iter().filter(|c| c.dnf).count()),
                (place, winner, dnfs),
                "round {}",
                round + 1
            );
        }

        // id, points, wins, podiums, DNFs, race skill, morale: the standings after ten rounds
        let expected_standings: [(i32, i32, i32, i32, i32, f32, f32); 24] = [
            (13, 144, 3, 5, 0, 0.6414804, 1.240352),
            (16, 133, 2, 6, 0, 0.6148912, 1.1600001),
            (3, 113, 0, 4, 0, 0.5902622, 1.0903679),
            (6, 80, 0, 1, 0, 0.5785763, 1.0256),
            (5, 79, 1, 3, 0, 0.5779302, 1.1704799),
            (17, 74, 0, 1, 0, 0.54264086, 1.04),
            (18, 69, 1, 3, 0, 0.5458347, 1.0778239),
            (22, 58, 1, 3, 1, 0.44136748, 0.93663996),
            (21, 47, 1, 1, 0, 0.54334563, 1.0126157),
            (2, 44, 1, 1, 0, 0.53418565, 1.03584),
            (4, 35, 0, 0, 0, 0.5300828, 0.9921357),
            (20, 34, 0, 1, 0, 0.51185304, 1.05),
            (8, 18, 0, 0, 0, 0.44505796, 0.97797996),
            (11, 16, 0, 0, 1, 0.44284996, 0.89084804),
            (23, 14, 0, 0, 1, 0.42725435, 0.9330304),
            (19, 10, 0, 0, 0, 0.51564413, 1.0),
            (10, 4, 0, 0, 0, 0.41416654, 0.93310535),
            (24, 2, 0, 0, 1, 0.42976642, 0.8992),
            (14, 1, 0, 0, 0, 0.41546082, 0.9616),
            (12, 1, 0, 0, 1, 0.40509117, 0.904),
            (1, 0, 0, 0, 0, 0.40188378, 0.85),
            (7, 0, 0, 0, 1, 0.43402743, 0.85),
            (9, 0, 0, 0, 0, 0.41576827, 0.9616),
            (15, 0, 0, 0, 1, 0.42077813, 0.7909696),
        ];
        assert_eq!(engine.drivers().len(), 24);
        for (d, (id, points, wins, podiums, dnfs, skill, morale)) in engine.drivers().iter().zip(expected_standings) {
            assert_eq!((d.id(), d.championship_points(), d.race_wins(), d.podiums(), d.dnf_count()), (id, points, wins, podiums, dnfs));
            assert!(close(d.race_skill(), skill) && close(d.current_morale(), morale), "driver {id}: {} {}", d.race_skill(), d.current_morale());
        }
        let p = &engine.player;
        assert!(close(p.rating, 0.49622285), "{}", p.rating);
        assert_eq!((p.rated_races, p.championship_points, p.wins, p.podiums), (10, 34, 0, 1));
        assert_eq!(p.finish_history, [3, 15, 11, 7, 21, 10, 5, 15, 16, 9]);
        assert_eq!(crate::championship::career::player_position(&engine), 12);
        assert_eq!((engine.feed.len(), engine.current_round(), engine.is_finished()), (250, 11, true));
        assert_eq!(engine.feed[0].text, "Toby Marsden pakt de zege in ronde 1 op Oulton Park Classic! Alweer overwinning nummer 1 dit seizoen.");
        assert_eq!(engine.feed[1].text, "Sterke race van Matthew Selby: podium in ronde 1 op Oulton Park Classic.");
        assert_eq!(engine.feed[2].text, "Solide optreden: Jack Thornton sleept punten binnen in ronde 1 op Oulton Park Classic.");
        assert_eq!(engine.feed[24].text, "Podium voor jou in ronde 1 op Oulton Park Classic — de concurrentie scherpt de messen.");
        // Exactly as many throws of the dice as the C# made
        assert_eq!(rng.next(), 264388310);
    }

    // A free championship with the engine's own dice (`new Random(7)`), one race: the C# program's numbers.
    #[test]
    fn the_engines_own_dice_and_one_race() {
        let drivers: Vec<Driver> = seed_data::get_initial_drivers(Some("de")).into_iter().take(6).collect();
        let mut engine = ChampionshipEngine::new("F-3", &drivers, Some(DotNetRandom::new(7)));
        let snapshot: Vec<f32> = engine.build_race_export_snapshot(9).iter().map(Driver::race_skill).collect();
        let expected = [0.9, 0.86240137, 0.9, 0.8707245, 0.8618269, 0.8875119];
        assert!(snapshot.iter().zip(expected).all(|(a, b)| close(*a, b)), "{snapshot:?}");

        let results = [
            RaceResult::finished(3, 1),
            RaceResult::finished(1, 2),
            RaceResult::finished(2, 12),
            RaceResult::finished(4, 25),
            RaceResult { driver_id: 5, finishing_position: 3, dnf: true },
        ];
        engine.process_race_results(&results, Some(&RaceResult::finished(0, 3)));

        // id, name, points, race skill, consistency, aggression, morale, DNF last race
        let expected = [
            (3, "Maximilian Rohde", 25, 0.9297333, 0.8797333, 0.98, 1.1, false),
            (1, "Lukas Brenner", 18, 0.95173335, 0.9817333, 0.82, 1.05, false),
            (2, "Jonas Kellermann", 0, 0.9467333, 0.8267333, 0.95, 1.0, false),
            (4, "Felix Hagedorn", 0, 0.8817333, 0.8617333, 0.86, 0.97, false),
            (5, "Tobias Lindner", 0, 0.8877333, 0.9377333, 0.78, 0.85, true),
            (6, "Niklas Brandt", 0, 0.85973334, 0.86973333, 0.83, 1.0, false),
        ];
        for (d, (id, name, points, skill, consistency, aggression, morale, dnf)) in engine.drivers().iter().zip(expected) {
            assert_eq!((d.id(), d.name(), d.championship_points(), d.dnf_last_race()), (id, name, points, dnf));
            assert_eq!((d.race_skill(), d.consistency(), d.aggression(), d.current_morale()), (skill, consistency, aggression, morale), "{name}");
        }
        assert_eq!((engine.player.rating, engine.export_band(9), engine.current_round()), (0.912, (0.867, 0.957), 2));
        let feed: Vec<(i32, FeedCategory, &str)> = engine.feed.iter().map(|f| (f.driver_id, f.category, f.text.as_str())).collect();
        assert_eq!(feed, [
            (3, FeedCategory::Win, "Dominant optreden van Maximilian Rohde — wint in ronde 1."),
            (1, FeedCategory::Podium, "Sterke race van Lukas Brenner: podium in ronde 1."),
            (2, FeedCategory::Midfield, "Een wat kleurloze race voor Jonas Kellermann: P12 in ronde 1."),
            (4, FeedCategory::Back, "Lastige race voor Felix Hagedorn, die achteraan finisht op P25 in ronde 1."),
            (5, FeedCategory::Dnf, "Race voorbij voor Tobias Lindner — DNF in ronde 1."),
            (0, FeedCategory::Podium, "Podium voor jou in ronde 1 — de concurrentie scherpt de messen."),
        ]);
        let snapshot: Vec<(f32, f32)> = engine.build_race_export_snapshot(9).iter().map(|d| (d.race_skill(), d.aggression())).collect();
        let expected = [(0.957, 0.9999), (0.957, 0.8226517), (0.867, 0.9999), (0.8717235, 0.8), (0.867, 0.8), (0.867, 0.8493777)];
        assert!(snapshot.iter().zip(expected).all(|(a, b)| close(a.0, b.0) && close(a.1, b.1)), "{snapshot:?}");
    }

    // ── tools/champ-sim, "Seasons": what must hold in every season ──
    #[test]
    fn seasons_keep_their_points_order_rounds_bands_and_cars() {
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(1);
        for _season in 0..40 {
            let skill = 0.1 + 0.8 * rng.next_double();
            let level = 1 + rng.next_max(10);
            let mut engine = new_season(GT3, 24, level, 10, &mut rng);
            let mut cars: HashMap<i32, String> = HashMap::new();
            for round in 1..=10 {
                let band = engine.export_band(level);
                let (grid, _) = engine.build_game_field_with(level, liveries, &mut rng);
                for d in &grid {
                    for f in driver_fields::form_noise_fields() {
                        let (lo, hi) = if f.band == SkillBand::AggressionDefending { (0.8, 0.9999) } else { band };
                        let v = f.get_float(d);
                        assert!(v >= lo - 1e-5 && v <= hi + 1e-5, "round {round}: {} {} {v} outside {lo}-{hi}", d.name(), f.prop);
                    }
                    // Every AI driver has a car of his own, one the class has, and keeps it all season
                    assert!(liveries.iter().any(|l| l == d.livery_name()));
                    if let Some(car) = cars.insert(d.id(), d.livery_name().to_string()) {
                        assert_eq!(car, d.livery_name(), "{} changed car in round {round}", d.name());
                    }
                }
                let distinct: std::collections::HashSet<&str> = grid.iter().map(Driver::livery_name).collect();
                assert_eq!(distinct.len(), grid.len());

                let race = run_race(&grid, skill, &mut rng, 0.03);
                let total = |e: &ChampionshipEngine| e.drivers().iter().map(Driver::championship_points).sum::<i32>() + e.player.championship_points;
                let before = total(&engine);
                let results = engine.match_results(&race.cars);
                assert_eq!(results.len(), grid.len(), "every AI car on the grid is found back by its name");
                engine.process_race_results_with(&results, Some(&RaceResult::finished(0, race.player_position)), &mut rng);
                let expected: i32 = race.cars.iter().filter(|c| !c.dnf).map(|c| ChampionshipEngine::points_for(c.position)).sum();
                assert_eq!(total(&engine) - before, expected, "round {round}: the points of its classification");
                assert!(engine.drivers().windows(2).all(|w| w[1].championship_points() <= w[0].championship_points()));
                assert_eq!((engine.current_round(), engine.is_finished()), (round + 1, round == 10));
                for d in engine.drivers() {
                    for f in driver_fields::randomised() {
                        let v = f.get_float(d);
                        assert!((0.0..=1.0).contains(&v));
                    }
                }
            }
            assert!(engine.calendar.iter().all(|r| r.completed) && engine.player.races == 10);
        }
    }

    // ── tools/champ-sim: more drivers than the class has cars ──
    #[test]
    fn the_field_is_cut_to_the_cars_of_the_class_and_stays_the_same() {
        let small = crate::championship::vehicle_classes::ALL
            .iter()
            .map(|c| c.file_name)
            .filter(|f| (4..16).contains(&get_liveries(f).len()))
            .min_by_key(|f| get_liveries(f).len())
            .expect("a class with few cars");
        let liveries = get_liveries(small);
        let mut rng = DotNetRandom::new(1);
        let mut engine = new_season(small, 24, 5, 6, &mut rng);
        let mut racing = std::collections::HashSet::new();
        for _round in 1..=6 {
            let (grid, dropped) = engine.build_game_field_with(5, liveries, &mut rng);
            assert_eq!((grid.len(), dropped), (liveries.len(), 24 - liveries.len()));
            racing.extend(grid.iter().map(Driver::id));
            let race = run_race(&grid, 0.5, &mut rng, 0.03);
            let results = engine.match_results(&race.cars);
            engine.process_race_results_with(&results, Some(&RaceResult::finished(0, race.player_position)), &mut rng);
        }
        assert_eq!(racing.len(), liveries.len(), "the same drivers race all season, not others every round");
        // No cars at all: everyone dropped, nothing to assign
        assert_eq!(engine.build_game_field(5, &[]).1, 24);
    }

    // ── tools/champ-sim: the player out of the race ──
    #[test]
    fn a_dnf_of_the_player_counts_as_a_race_and_leaves_his_level_alone() {
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(3);
        let mut engine = new_season(GT3, 20, 5, 10, &mut rng);
        drive_round(&mut engine, 5, liveries, 0.5, &mut rng);
        let (rating, points) = (engine.player.rating, engine.player.championship_points);
        let (grid, _) = engine.build_game_field_with(5, liveries, &mut rng);
        let race = run_race(&grid, 0.5, &mut rng, 0.03);
        let results = engine.match_results(&race.cars);
        engine.process_race_results_with(&results, Some(&RaceResult { driver_id: 0, finishing_position: 24, dnf: true }), &mut rng);
        let p = &engine.player;
        assert_eq!((p.races, p.dnf_count, p.rating, p.championship_points), (2, 1, rating, points));
        assert_eq!(p.finish_history.last(), Some(&0));
        assert_eq!(engine.feed.last().unwrap().category, FeedCategory::Dnf);
    }

    // ── tools/champ-sim: rounds driven out of order ──
    #[test]
    fn a_race_counts_for_the_round_of_its_own_track() {
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(4);
        let mut engine = new_season(GT3, 20, 5, 6, &mut rng);
        let keys: Vec<String> = engine.calendar.iter().map(|r| r.track_key.clone()).collect();
        for planned in [1, 3, 2, 4, 5, 6] {
            assert!(!engine.is_finished());
            // As the app does it: the round of this track, if the counter may go there
            let target = ChampionshipEngine::round_on_track(&engine.calendar, &keys[planned - 1]).map(|r| r.round_number);
            if let Some(round) = target.filter(|r| *r != engine.current_round()) {
                engine.align_to_round(round);
            }
            assert_eq!(engine.current_round(), planned as i32, "the track of R{planned}");
            drive_round(&mut engine, 5, liveries, 0.5, &mut rng);
        }
        assert!(engine.calendar.iter().all(|r| r.completed) && engine.is_finished());

        // The track of a round already driven, again: it may not count for that round twice
        let mut again = new_season(GT3, 20, 5, 4, &mut rng);
        let first_track = again.calendar[0].track_key.clone();
        for _ in 0..2 {
            let target = ChampionshipEngine::round_on_track(&again.calendar, &first_track).map(|r| r.round_number);
            if let Some(round) = target.filter(|r| *r != again.current_round()) {
                again.align_to_round(round);
            }
            drive_round(&mut again, 5, liveries, 0.5, &mut rng);
        }
        assert!(again.calendar[0].completed && again.calendar[1].completed);
        assert_eq!((again.current_round(), again.player.races), (3, 2));
    }

    #[test]
    fn aligning_only_goes_to_a_round_still_open() {
        let mut engine = ChampionshipEngine::new("GT4", &[], Some(DotNetRandom::new(1)));
        // Without a calendar: only forward
        assert!(!engine.align_to_round(1) && engine.align_to_round(3) && !engine.align_to_round(2));
        assert_eq!(engine.current_round(), 3);
        engine.process_race_results(&[], None);
        assert_eq!((engine.current_round(), engine.is_finished()), (4, false));

        let mut engine = ChampionshipEngine::new("GT4", &[], Some(DotNetRandom::new(1)));
        engine.calendar = (1..=3).map(|n| SeasonRound::new(n, &format!("T{n}"), Default::default())).collect();
        engine.calendar[1].track_key = "t1".into(); // the same track twice
        assert_eq!(engine.current_round_plan().unwrap().track_key, "T1");
        assert!(!engine.align_to_round(9), "a round the calendar does not have");
        assert!(engine.align_to_round(3));
        engine.process_race_results(&[], None);
        assert_eq!(engine.current_round(), 1, "back to the first round still open");
        assert!(!engine.align_to_round(3), "a round already driven");
        assert_eq!(ChampionshipEngine::round_on_track(&engine.calendar, "T1").unwrap().round_number, 1);
        engine.process_race_results(&[], None);
        assert_eq!(ChampionshipEngine::round_on_track(&engine.calendar, "T1").unwrap().round_number, 2);
        engine.process_race_results(&[], None);
        assert_eq!((engine.current_round(), engine.is_finished()), (4, true));
        assert_eq!(ChampionshipEngine::round_on_track(&engine.calendar, "T1").unwrap().round_number, 1, "all driven: the first on it");
        assert!(ChampionshipEngine::round_on_track(&engine.calendar, "T9").is_none());
        assert!(engine.current_round_plan().is_none());
    }

    // ── tools/champ-sim: the player's level when he is last every race ──
    #[test]
    fn last_places_in_a_row_are_a_streak_until_someone_is_beaten() {
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(7);
        let mut engine = new_season(GT3, 10, 10, 6, &mut rng);
        for _ in 0..3 {
            let (grid, _) = engine.build_game_field_with(10, liveries, &mut rng);
            let cars: Vec<ClassifiedCar> = grid.iter().enumerate().map(|(i, d)| ClassifiedCar::new(d.name(), i as i32 + 1, false)).collect();
            let results = engine.match_results(&cars);
            engine.process_race_results_with(&results, Some(&RaceResult::finished(0, grid.len() as i32 + 1)), &mut rng);
        }
        assert_eq!(engine.player.last_place_streak, 3);
        let (grid, _) = engine.build_game_field_with(10, liveries, &mut rng);
        let cars: Vec<ClassifiedCar> = grid.iter().enumerate().map(|(i, d)| ClassifiedCar::new(d.name(), i as i32 + 2, false)).collect();
        let results = engine.match_results(&cars);
        engine.process_race_results_with(&results, Some(&RaceResult::finished(0, 1)), &mut rng);
        assert_eq!((engine.player.last_place_streak, engine.player.wins), (0, 1));
    }

    #[test]
    fn a_fixed_level_keeps_the_field_where_it_is() {
        let liveries = get_liveries(GT3);
        let mut rng = DotNetRandom::new(5);
        let mut engine = new_season(GT3, 12, 2, 3, &mut rng);
        engine.fixed_level = Some(2);
        let mean = |e: &ChampionshipEngine| e.drivers().iter().map(|d| d.race_skill() as f64).sum::<f64>() / 12.0;
        let before = mean(&engine);
        while !engine.is_finished() {
            assert_eq!(engine.export_band(9), difficulty_mapper::get_band(2));
            drive_round(&mut engine, 9, liveries, 0.95, &mut rng);
        }
        // Only the growth per result moved the field, not the player far above it
        assert!((mean(&engine) - before).abs() < 0.03 && engine.player.rating > 0.2);
    }

    #[test]
    fn restore_takes_the_season_over() {
        let drivers = seed_data::get_initial_drivers(Some("nl"));
        let calendar = vec![SeasonRound::new(1, "A", Default::default()), SeasonRound::new(2, "B", Default::default())];
        let player = PlayerProfile { rating: 0.4, rated_races: 3, ..Default::default() };
        let engine = ChampionshipEngine::restore("GT4", 2, &drivers[..5], Some(calendar.clone()), None, Some(player.clone()), None);
        assert_eq!((engine.vehicle_class_name(), engine.current_round(), engine.drivers().len()), ("GT4", 2, 5));
        assert_eq!((engine.calendar.clone(), engine.feed.len(), engine.player.clone(), engine.fixed_level), (calendar, 0, player, None));
        let mut engine = engine;
        engine.drivers_mut()[0].set_championship_points(50);
        engine.start_new_championship("GT3", &drivers[..2]);
        assert_eq!((engine.vehicle_class_name(), engine.current_round(), engine.drivers().len(), engine.calendar.len()), ("GT3", 1, 2, 0));
        assert_eq!(engine.player, PlayerProfile::default());
    }

    #[test]
    fn names_are_matched_on_letters_and_digits() {
        assert_eq!(ChampionshipEngine::name_key("Ruben 's-Gravenmade"), "rubensgravenmade");
        let drivers = seed_data::get_initial_dutch_drivers();
        let engine = ChampionshipEngine::new("GT4", &drivers[..8], None);
        let cars = [
            ClassifiedCar::new("RUBEN S GRAVENMADE", 1, false),
            ClassifiedCar::new("A Human", 2, false),
            ClassifiedCar::new("lars van der berg", 3, true),
        ];
        assert_eq!(engine.match_results(&cars), [RaceResult::finished(7, 1), RaceResult { driver_id: 1, finishing_position: 3, dnf: true }]);
    }

    #[test]
    fn gaussian_without_spread_is_the_mean_and_costs_no_dice() {
        let mut a = DotNetRandom::new(2);
        let mut b = DotNetRandom::new(2);
        assert_eq!(next_gaussian(&mut a, 0.3, 0.0), 0.3);
        assert_eq!(a.next(), b.next());
        let mut sum = 0.0;
        for _ in 0..4000 {
            sum += next_gaussian(&mut a, 1.0, 0.5);
        }
        assert!((sum / 4000.0 - 1.0).abs() < 0.05);
    }

    // The saved season of the C# program (two drivers of the season above): what a driver looks like after ten rounds
    #[test]
    fn standings_serialise_like_the_csharp_file() {
        let mut rng = DotNetRandom::new(1);
        let mut engine = new_season(GT3, 24, 5, 10, &mut rng);
        for _ in 0..10 {
            drive_round(&mut engine, 5, get_liveries(GT3), 0.5, &mut rng);
        }
        let leader = json::to_string(&engine.drivers()[0]);
        assert!(
            leader.starts_with(
                r#"{"Id":13,"Name":"Matthew Selby","Country":"GBR","LiveryName":"Custom Livery #13","TitleRole":"Ice Cool","Backstory":"Nothing and nobody gets to him. Immune to pressure from behind and always keeps his calm.","BaseSkillLevel":0.85,"Volatility":0.015,"RaceSkill":0.64148"#
            ),
            "{leader}"
        );
        assert!(leader.contains(r#""VehicleReliability":0.94,"ChampionshipPoints":144,"RaceWins":3,"Podiums":5,"DnfCount":0,"DnfLastRace":false,"CurrentMorale":1.2403"#), "{leader}");
    }
}
