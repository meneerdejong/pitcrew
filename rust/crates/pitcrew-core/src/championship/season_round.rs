//! Port of `Championship/SeasonRound.cs`.

use super::dotnet::{is_white, to_lower_invariant, DotNetRandom};
use super::json::{dto, int_enum};
use super::track_database;
use std::collections::HashSet;

int_enum! {
    /// How the track of a round was filled in.
    pub enum RoundTrackSource { Unset = 0, Chosen = 1, Random = 2, Detected = 3 }
}

/// The weather choices in the calendar, in the order of the list.
pub const WEATHER_OPTIONS: [&str; 4] = ["Droog", "Nat", "Regen verwacht", "Droogt op"];

/// `Strategy.RaceLength`, `Strategy.WeatherForecast` and `Strategy.RacePlan`: the strategy module's own, under the
/// names this module first had for them.
pub use crate::strategy::race_plan::{RaceLength, RacePlan, WeatherForecast};

/// What [`SeasonRound::to_race_plan`] gives: Carlo's own plan (this module had a plan of its own before the strategy
/// module was ported).
pub type RoundRacePlan = RacePlan;

/// Planning for one round of the championship: which track, how many laps, weather and free notes. Purely
/// informative: shown in the round panel and saved with the season, but exported to the game nowhere.
///
/// The values with a range go through a setter, also when a season file is read. (The C# class also raises change
/// events for the window; those are not part of the port.)
#[derive(Debug, Clone, PartialEq, serde::Serialize, serde::Deserialize)]
#[serde(from = "SeasonRoundJson", into = "SeasonRoundJson")]
pub struct SeasonRound {
    pub round_number: i32,
    /// The internal AMS2 name of the layout ("Circuit_de_Catalunya_GP"); see [`track_display`](Self::track_display).
    pub track_key: String,
    laps: i32,

    // An ordinary weekend is qualifying plus race; a free practice you add yourself. Planning only: PitCrew does not
    // set the sessions in AMS2.
    /// Is a free practice driven this weekend?
    pub has_practice: bool,
    /// Is there qualifying, or does everyone start in the order of the standings?
    pub has_qualifying: bool,
    /// The race itself. Can be switched off, for a test weekend for example.
    pub has_race: bool,

    pub weather: String,
    pub notes: String,
    pub completed: bool,

    // ── Race settings for Carlo (see to_race_plan) ──
    race_minutes: i32,
    fuel_multiplier: f32,
    tyre_wear_multiplier: f32,
    mandatory_stops: i32,
    pub mandatory_tyre_change: bool,
    pub refuelling_allowed: bool,
    weather_change_lap: i32,

    /// Where the track of this round comes from: chosen by the player, filled at random, or taken from what AMS2
    /// itself reported when the session began. Only to show: so it is clear which rounds still need attention and
    /// which the game has filled in itself.
    pub track_source: RoundTrackSource,
}

impl Default for SeasonRound {
    fn default() -> Self {
        Self {
            round_number: 0,
            track_key: String::new(),
            laps: 0,
            has_practice: false,
            has_qualifying: true,
            has_race: true,
            weather: "Droog".to_string(),
            notes: String::new(),
            completed: false,
            race_minutes: 0,
            fuel_multiplier: 1.0,
            tyre_wear_multiplier: 1.0,
            mandatory_stops: 0,
            mandatory_tyre_change: false,
            refuelling_allowed: true,
            weather_change_lap: 0,
            track_source: RoundTrackSource::Unset,
        }
    }
}

impl SeasonRound {
    pub fn new(round_number: i32, track_key: &str, track_source: RoundTrackSource) -> Self {
        Self { round_number, track_key: track_key.to_string(), track_source, ..Default::default() }
    }

    /// How many laps the race lasts. Zero means: not filled in yet.
    pub fn laps(&self) -> i32 {
        self.laps
    }

    pub fn set_laps(&mut self, value: i32) {
        self.laps = value.max(0);
    }

    /// A race on time instead of on laps. Zero: the race goes on laps.
    pub fn race_minutes(&self) -> i32 {
        self.race_minutes
    }

    pub fn set_race_minutes(&mut self, value: i32) {
        self.race_minutes = value.max(0);
    }

    /// Fuel use as in the race settings (0 = off, 1 = normal).
    pub fn fuel_multiplier(&self) -> f32 {
        self.fuel_multiplier
    }

    pub fn set_fuel_multiplier(&mut self, value: f32) {
        self.fuel_multiplier = if value < 0.0 { 0.0 } else { value };
    }

    /// Tyre wear as in the race settings (0 = off, 1 = normal).
    pub fn tyre_wear_multiplier(&self) -> f32 {
        self.tyre_wear_multiplier
    }

    pub fn set_tyre_wear_multiplier(&mut self, value: f32) {
        self.tyre_wear_multiplier = if value < 0.0 { 0.0 } else { value };
    }

    pub fn mandatory_stops(&self) -> i32 {
        self.mandatory_stops
    }

    pub fn set_mandatory_stops(&mut self, value: i32) {
        self.mandatory_stops = value.clamp(0, 5);
    }

    /// Around which lap the weather turns (with "Regen verwacht" / "Droogt op"). Zero: unknown.
    pub fn weather_change_lap(&self) -> i32 {
        self.weather_change_lap
    }

    pub fn set_weather_change_lap(&mut self, value: i32) {
        self.weather_change_lap = value.max(0);
    }

    /// What Carlo must know about this race. Only when the race is really filled in (laps or minutes); else `None`.
    /// What the round does not say stays as a fresh plan has it (no extra lap, no formation lap, one lap of reserve).
    pub fn to_race_plan(&self) -> Option<RacePlan> {
        if !self.has_race || (self.laps <= 0 && self.race_minutes <= 0) {
            return None;
        }
        Some(RacePlan {
            length_kind: if self.race_minutes > 0 { RaceLength::Minutes } else { RaceLength::Laps },
            laps: self.laps,
            minutes: self.race_minutes,
            fuel_multiplier: self.fuel_multiplier,
            tyre_wear_multiplier: self.tyre_wear_multiplier,
            refuelling_allowed: self.refuelling_allowed,
            mandatory_stops: self.mandatory_stops,
            mandatory_tyre_change: self.mandatory_tyre_change,
            weather: match to_lower_invariant(self.weather.trim()).as_str() {
                "nat" => WeatherForecast::Wet,
                "regen verwacht" | "regen" => WeatherForecast::RainExpected,
                "droogt op" | "opdrogend" => WeatherForecast::DryingExpected,
                _ => WeatherForecast::Dry,
            },
            weather_change_lap: self.weather_change_lap,
            source: format!("kampioenschap ronde {}", self.round_number),
            ..RacePlan::default()
        })
    }

    /// The track name as a person knows it. The grid shows this instead of the key: that is AMS2's internal name and
    /// reads as "Circuit_de_Catalunya_GP".
    pub fn track_display(&self) -> String {
        if is_white(&self.track_key) {
            String::new()
        } else {
            track_database::find(Some(&self.track_key)).map_or_else(|| self.track_key.clone(), |t| t.display.clone())
        }
    }

    /// Readable form of [`track_source`](Self::track_source) for the calendar overview.
    pub fn source(&self) -> &'static str {
        match self.track_source {
            RoundTrackSource::Detected => "uit AMS2",
            RoundTrackSource::Chosen => "gekozen",
            RoundTrackSource::Random => "willekeurig",
            RoundTrackSource::Unset => "",
        }
    }

    /// Readable planning text for the round panel, for example "Interlagos GP (20 ronden, Droog)".
    pub fn describe(&self) -> String {
        if is_white(&self.track_key) {
            return "nog niet gepland".to_string();
        }

        let track = self.track_display();
        let mut details: Vec<String> = Vec::new();
        if self.race_minutes > 0 {
            details.push(format!("{} minuten", self.race_minutes));
        } else if self.laps > 0 {
            details.push(format!("{} ronden", self.laps));
        }
        if !is_white(&self.weather) {
            details.push(self.weather.clone());
        }

        if details.is_empty() {
            track
        } else {
            format!("{track} ({})", details.join(", "))
        }
    }
}

dto! {
    /// A round as it stands in a season file, under the C# property names and in their order.
    pub struct SeasonRoundJson {
        pub round_number: i32 = 0,
        pub track_key: String = String::new(),
        pub laps: i32 = 0,
        pub has_practice: bool = false,
        pub has_qualifying: bool = true,
        pub has_race: bool = true,
        pub weather: String = "Droog".to_string(),
        pub notes: String = String::new(),
        pub completed: bool = false,
        pub race_minutes: i32 = 0,
        pub fuel_multiplier: f32 = 1.0,
        pub tyre_wear_multiplier: f32 = 1.0,
        pub mandatory_stops: i32 = 0,
        pub mandatory_tyre_change: bool = false,
        pub refuelling_allowed: bool = true,
        pub weather_change_lap: i32 = 0,
        pub track_source: RoundTrackSource = RoundTrackSource::Unset,
    }
}

impl From<SeasonRoundJson> for SeasonRound {
    fn from(j: SeasonRoundJson) -> Self {
        let mut r = SeasonRound {
            round_number: j.round_number,
            track_key: j.track_key,
            has_practice: j.has_practice,
            has_qualifying: j.has_qualifying,
            has_race: j.has_race,
            weather: j.weather,
            notes: j.notes,
            completed: j.completed,
            mandatory_tyre_change: j.mandatory_tyre_change,
            refuelling_allowed: j.refuelling_allowed,
            track_source: j.track_source,
            ..Default::default()
        };
        r.set_laps(j.laps);
        r.set_race_minutes(j.race_minutes);
        r.set_fuel_multiplier(j.fuel_multiplier);
        r.set_tyre_wear_multiplier(j.tyre_wear_multiplier);
        r.set_mandatory_stops(j.mandatory_stops);
        r.set_weather_change_lap(j.weather_change_lap);
        r
    }
}

impl From<SeasonRound> for SeasonRoundJson {
    fn from(r: SeasonRound) -> Self {
        Self {
            round_number: r.round_number,
            track_key: r.track_key,
            laps: r.laps,
            has_practice: r.has_practice,
            has_qualifying: r.has_qualifying,
            has_race: r.has_race,
            weather: r.weather,
            notes: r.notes,
            completed: r.completed,
            race_minutes: r.race_minutes,
            fuel_multiplier: r.fuel_multiplier,
            tyre_wear_multiplier: r.tyre_wear_multiplier,
            mandatory_stops: r.mandatory_stops,
            mandatory_tyre_change: r.mandatory_tyre_change,
            refuelling_allowed: r.refuelling_allowed,
            weather_change_lap: r.weather_change_lap,
            track_source: r.track_source,
        }
    }
}

/// Fills a calendar up with random, unique tracks to a wanted number of rounds: existing rounds (already completed
/// ones for example) stay as they are.
pub mod calendar_generator {
    use super::*;

    pub fn fill(existing: &[SeasonRound], round_count: i32, rng: &mut DotNetRandom) -> Vec<SeasonRound> {
        let mut rounds = existing.to_vec();
        if round_count <= 0 {
            return rounds;
        }

        let have: HashSet<i32> = rounds.iter().map(|r| r.round_number).collect();
        let pool = shuffled(track_database::all().iter().map(|t| t.key.clone()).collect(), rng);
        if pool.is_empty() {
            return rounds;
        }

        let mut index = 0;
        for round in 1..=round_count {
            if have.contains(&round) {
                continue;
            }

            rounds.push(SeasonRound::new(round, &pool[index % pool.len()], RoundTrackSource::Random));
            index += 1;
        }

        rounds.sort_by_key(|r| r.round_number); // stable, as OrderBy
        rounds
    }

    fn shuffled(mut items: Vec<String>, rng: &mut DotNetRandom) -> Vec<String> {
        for i in (1..items.len()).rev() {
            let j = rng.next_max(i as i32 + 1) as usize;
            items.swap(i, j);
        }
        items
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::json;

    #[test]
    fn setters_keep_the_race_settings_in_range() {
        let mut r = SeasonRound::default();
        r.set_laps(-3);
        r.set_race_minutes(-1);
        r.set_fuel_multiplier(-1.0);
        r.set_tyre_wear_multiplier(2.5);
        r.set_mandatory_stops(9);
        r.set_weather_change_lap(-2);
        assert_eq!((r.laps(), r.race_minutes(), r.fuel_multiplier(), r.tyre_wear_multiplier(), r.mandatory_stops(), r.weather_change_lap()), (0, 0, 0.0, 2.5, 5, 0));
        assert_eq!((r.has_practice, r.has_qualifying, r.has_race, r.refuelling_allowed, r.weather.as_str()), (false, true, true, true, "Droog"));
    }

    // Expected: the C# `ToRacePlan` on the same round
    #[test]
    fn race_plan_for_carlo() {
        let mut r = SeasonRound { round_number: 3, weather: " Regen ".into(), ..Default::default() };
        assert_eq!(r.to_race_plan(), None);
        r.set_race_minutes(30);
        r.set_mandatory_stops(9);
        r.set_fuel_multiplier(-1.0);
        let plan = r.to_race_plan().unwrap();
        assert_eq!((plan.length_kind, plan.laps, plan.minutes, plan.fuel_multiplier, plan.mandatory_stops), (RaceLength::Minutes, 0, 30, 0.0, 5));
        assert_eq!((plan.weather, plan.source.as_str(), plan.refuelling_allowed), (WeatherForecast::RainExpected, "kampioenschap ronde 3", true));
        // What the round does not say is as in a fresh plan, and the plan reads as Carlo's page shows it.
        assert_eq!((plan.reserve_laps, plan.extra_lap, plan.formation_lap), (1.0, false, false));
        assert!(plan.made_for.is_empty() && plan.made_at_is_unset());
        r.set_mandatory_stops(1);
        r.set_fuel_multiplier(2.0);
        r.refuelling_allowed = false;
        r.mandatory_tyre_change = true;
        r.set_weather_change_lap(8);
        assert_eq!(
            r.to_race_plan().unwrap().describe(),
            "30 minuten, brandstof 2\u{d7}, niet bijtanken, 1 verplichte stop met banden, regen rond ronde 8"
        );

        let mut laps = SeasonRound::default();
        laps.set_laps(20);
        assert_eq!(laps.to_race_plan().unwrap().length_kind, RaceLength::Laps);
        for (weather, forecast) in [("Nat", WeatherForecast::Wet), ("Droogt op", WeatherForecast::DryingExpected), ("OPDROGEND", WeatherForecast::DryingExpected), ("Droog", WeatherForecast::Dry), ("?", WeatherForecast::Dry)] {
            laps.weather = weather.into();
            assert_eq!(laps.to_race_plan().unwrap().weather, forecast, "{weather}");
        }
        laps.has_race = false;
        assert_eq!(laps.to_race_plan(), None);
    }

    #[test]
    fn describes_the_round() {
        let mut r = SeasonRound::new(2, "OultonPark_Classic", RoundTrackSource::Detected);
        r.set_laps(20);
        assert_eq!((r.describe().as_str(), r.track_display().as_str(), r.source()), ("Oulton Park Classic (20 ronden, Droog)", "Oulton Park Classic", "uit AMS2"));
        r.set_race_minutes(45);
        r.weather = " ".into();
        assert_eq!(r.describe(), "Oulton Park Classic (45 minuten)");
        let unknown = SeasonRound { track_key: "Not_A_Track".into(), weather: String::new(), ..Default::default() };
        assert_eq!((unknown.describe().as_str(), unknown.track_display().as_str(), unknown.source()), ("Not_A_Track", "Not_A_Track", ""));
        assert_eq!((SeasonRound::default().describe().as_str(), SeasonRound::default().track_display().as_str()), ("nog niet gepland", ""));
        assert_eq!(SeasonRound::new(1, "x", RoundTrackSource::Chosen).source(), "gekozen");
    }

    // Expected: CalendarGenerator.Fill with new Random(3) in the C#
    #[test]
    fn fill_keeps_existing_rounds_and_adds_random_tracks() {
        let existing = [SeasonRound { round_number: 2, track_key: "X".into(), ..Default::default() }];
        let filled = calendar_generator::fill(&existing, 4, &mut DotNetRandom::new(3));
        let summary: Vec<String> = filled.iter().map(|r| format!("{}:{}:{}", r.round_number, r.track_key, r.source())).collect();
        assert_eq!(summary, ["1:Cascais_Alternate:willekeurig", "2:X:", "3:Circuit_de_Catalunya_RX:willekeurig", "4:CadwellPark:willekeurig"]);
        assert_eq!(calendar_generator::fill(&existing, 0, &mut DotNetRandom::new(3)), existing);
    }

    #[test]
    fn a_round_reads_and_writes_as_the_csharp_file() {
        let text = r#"{"RoundNumber":2,"TrackKey":"Laguna_Seca_2020","Laps":0,"HasPractice":false,"HasQualifying":true,"HasRace":true,"Weather":"Regen verwacht","Notes":"","Completed":true,"RaceMinutes":30,"FuelMultiplier":1,"TyreWearMultiplier":1,"MandatoryStops":0,"MandatoryTyreChange":false,"RefuellingAllowed":true,"WeatherChangeLap":0,"TrackSource":3}"#;
        let r: SeasonRound = json::from_str(text).unwrap();
        assert_eq!((r.round_number, r.track_key.as_str(), r.race_minutes(), r.completed, r.track_source), (2, "Laguna_Seca_2020", 30, true, RoundTrackSource::Detected));
        assert_eq!(json::to_string(&r), text);
        let clamped: SeasonRound = json::from_str(r#"{"Laps":-5,"MandatoryStops":12,"TrackKey":null}"#).unwrap();
        assert_eq!((clamped.laps(), clamped.mandatory_stops(), clamped.track_key.as_str(), clamped.has_race), (0, 5, "", true));
    }
}
