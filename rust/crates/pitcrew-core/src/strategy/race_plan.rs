//! Port of `Strategy/RacePlan.cs`.
//!
//! What Carlo has to know about the race to make a strategy: how long, how fast fuel and tyres go (the settings of
//! the race), whether refuelling is allowed, mandatory stops, and the weather.
//!
//! The player fills this in on Carlo's page, or it comes from the championship calendar when that has a round at this
//! track (`championship::SeasonRound::to_race_plan`). The consumption itself is not in here: Carlo measures that.
//!
//! The apps keep the plan as JSON (`JsonSerializer.Serialize(plan)`, setting `ui_carlo_plan`): the same property
//! names, enums as numbers, and the two read-only properties `IsSet` and `HasRaceFacts` written along, so a plan saved
//! by either app reads in the other.

use crate::championship::dotnet::{custom_fixed_f32, eq_ignore_case, to_lower_invariant};
use crate::championship::json::{int_enum, null_default};
use serde::ser::SerializeStruct;
use serde::{Deserialize, Serialize, Serializer};

int_enum! {
    /// How long the race is: a number of laps, or a number of minutes.
    pub enum RaceLength { Laps = 0, Minutes = 1 }
}

int_enum! {
    /// What the player knows about the weather (the forecast in the game, or the calendar).
    pub enum WeatherForecast { Dry = 0, Wet = 1, RainExpected = 2, DryingExpected = 3 }
}

/// A `DateTime` that was never set, as `System.Text.Json` writes it.
pub const NO_DATE_TIME: &str = "0001-01-01T00:00:00";

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct RacePlan {
    pub length_kind: RaceLength,

    /// Laps, when the race goes on laps. Zero: unknown.
    pub laps: i32,

    /// Minutes, when the race goes on time. Zero: unknown.
    pub minutes: i32,

    /// A timed race: one whole lap more after the clock has run out (some series and servers do that). The lap that
    /// is running when the clock is at zero is always finished, and Carlo counts that one anyway.
    pub extra_lap: bool,

    /// A formation lap behind the safety car costs fuel too.
    pub formation_lap: bool,

    /// Fuel use as in the race settings: 0 = off, 1 = normal, 2 = double.
    pub fuel_multiplier: f32,

    /// Tyre wear as in the race settings: 0 = off, 1 = normal, 3 = three times as fast.
    pub tyre_wear_multiplier: f32,

    pub refuelling_allowed: bool,

    /// How many times you have to come in.
    pub mandatory_stops: i32,

    /// At a mandatory stop new tyres have to go on too.
    pub mandatory_tyre_change: bool,

    pub weather: WeatherForecast,

    /// Around which lap the weather turns (rain expected / drying). Zero: unknown.
    pub weather_change_lap: i32,

    /// How many laps of fuel stay in the tank as a margin.
    pub reserve_laps: f32,

    /// Where the plan comes from, to show: "handmatig", "kampioenschap ronde 3".
    #[serde(deserialize_with = "null_default")]
    pub source: String,

    /// The race this plan was made for ([`RacePlan::race_key`]: game, track and layout), or empty when it was made
    /// with no game running: then it belongs to the first race that starts after it, and gets that race's key there.
    /// A plan made by hand used to stay for ever, so "10 laps, one mandatory stop with tyres" from one evening was
    /// Carlo's plan for every race in three other games the next day, and he called the driver in for it ten times
    /// (11 November 2026).
    #[serde(deserialize_with = "null_default")]
    pub made_for: String,

    /// When the player made the plan (UTC), as the file holds it ("2026-11-11T20:15:30.1234567Z"; [`NO_DATE_TIME`]
    /// when never set). Not set in a plan saved before 11 November 2026: such a plan belongs to no race any more.
    pub made_at: String,
}

impl Default for RacePlan {
    fn default() -> Self {
        Self {
            length_kind: RaceLength::Laps,
            laps: 0,
            minutes: 0,
            extra_lap: false,
            formation_lap: false,
            fuel_multiplier: 1.0,
            tyre_wear_multiplier: 1.0,
            refuelling_allowed: true,
            mandatory_stops: 0,
            mandatory_tyre_change: false,
            weather: WeatherForecast::Dry,
            weather_change_lap: 0,
            reserve_laps: 1.0,
            source: String::new(),
            made_for: String::new(),
            made_at: NO_DATE_TIME.to_owned(),
        }
    }
}

impl Serialize for RacePlan {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut s = serializer.serialize_struct("RacePlan", 18)?;
        s.serialize_field("LengthKind", &self.length_kind)?;
        s.serialize_field("Laps", &self.laps)?;
        s.serialize_field("Minutes", &self.minutes)?;
        s.serialize_field("ExtraLap", &self.extra_lap)?;
        s.serialize_field("FormationLap", &self.formation_lap)?;
        s.serialize_field("FuelMultiplier", &self.fuel_multiplier)?;
        s.serialize_field("TyreWearMultiplier", &self.tyre_wear_multiplier)?;
        s.serialize_field("RefuellingAllowed", &self.refuelling_allowed)?;
        s.serialize_field("MandatoryStops", &self.mandatory_stops)?;
        s.serialize_field("MandatoryTyreChange", &self.mandatory_tyre_change)?;
        s.serialize_field("Weather", &self.weather)?;
        s.serialize_field("WeatherChangeLap", &self.weather_change_lap)?;
        s.serialize_field("ReserveLaps", &self.reserve_laps)?;
        s.serialize_field("Source", &self.source)?;
        s.serialize_field("MadeFor", &self.made_for)?;
        s.serialize_field("MadeAt", &self.made_at)?;
        // The C# class's read-only properties: System.Text.Json writes them, and skips them when reading.
        s.serialize_field("IsSet", &self.is_set())?;
        s.serialize_field("HasRaceFacts", &self.has_race_facts())?;
        s.end()
    }
}

impl RacePlan {
    /// Is there enough filled in to calculate with?
    pub fn is_set(&self) -> bool {
        if self.length_kind == RaceLength::Laps {
            self.laps > 0
        } else {
            self.minutes > 0
        }
    }

    /// The plan says something that is true of one race only: its length, its stops, its weather.
    pub fn has_race_facts(&self) -> bool {
        self.is_set()
            || self.mandatory_stops > 0
            || self.mandatory_tyre_change
            || self.weather != WeatherForecast::Dry
            || self.weather_change_lap > 0
    }

    /// [`made_at`](Self::made_at) was never set (the C# `MadeAt == default`).
    pub fn made_at_is_unset(&self) -> bool {
        let text = self.made_at.trim();
        if text.is_empty() {
            return true;
        }
        let Some(rest) = text.strip_prefix(NO_DATE_TIME) else { return false };
        let rest = rest.strip_prefix('.').map_or(rest, |fraction| fraction.trim_start_matches('0'));
        rest.is_empty() || rest == "Z"
    }

    /// How a race is told apart: the game, the track and its layout.
    pub fn race_key(game: Option<&str>, track: Option<&str>, variation: Option<&str>) -> String {
        let part = |text: Option<&str>| text.map_or("", str::trim).to_owned();
        to_lower_invariant(&format!("{}|{}|{}", part(game), part(track), part(variation)))
    }

    /// A plan made by hand that holds race facts for another race than the one at `here`: made on another track or in
    /// another game, or saved before plans knew their race.
    pub fn is_for_another_race(&self, here: &str) -> bool {
        self.source == "handmatig"
            && self.has_race_facts()
            && (self.made_at_is_unset() || (!self.made_for.is_empty() && !eq_ignore_case(&self.made_for, here)))
    }

    /// The same plan without what belongs to one race (length, mandatory stops, the forecast). What the player set
    /// for his game stays: the multipliers, refuelling, the reserve, the formation lap, the extra lap.
    pub fn without_the_race(&self) -> RacePlan {
        let mut plan = self.clone();
        plan.laps = 0;
        plan.minutes = 0;
        plan.mandatory_stops = 0;
        plan.mandatory_tyre_change = false;
        plan.weather = WeatherForecast::Dry;
        plan.weather_change_lap = 0;
        plan.made_for = String::new();
        plan.made_at = NO_DATE_TIME.to_owned();
        plan
    }

    /// The plan as it holds for the race at `here`: without the race facts when it was made for another race, and
    /// marked as this race's when it was made with no game running. Returns the plan, `changed` (save it again) and
    /// `dropped` (its race facts were left out).
    pub fn for_race(&self, here: &str) -> (RacePlan, bool, bool) {
        if self.source != "handmatig" {
            return (self.clone(), false, false);
        }
        if self.is_for_another_race(here) {
            return (self.without_the_race(), true, true);
        }
        if self.has_race_facts() && self.made_for.is_empty() {
            let mut plan = self.clone();
            plan.made_for = here.to_owned();
            return (plan, true, false);
        }
        (self.clone(), false, false)
    }

    /// Short readable form for the screen, e.g. "25 ronden, brandstof 2×, 1 verplichte stop".
    pub fn describe(&self) -> String {
        if !self.is_set() {
            return "nog niet ingevuld".to_owned();
        }

        let mut parts = vec![if self.length_kind == RaceLength::Laps {
            format!("{} ronden", self.laps)
        } else {
            format!("{} minuten{}", self.minutes, if self.extra_lap { " + 1 ronde" } else { "" })
        }];
        if self.fuel_multiplier != 1.0 {
            parts.push(if self.fuel_multiplier == 0.0 {
                "brandstof uit".to_owned()
            } else {
                format!("brandstof {}", Self::multiplier(self.fuel_multiplier))
            });
        }
        if self.tyre_wear_multiplier != 1.0 {
            parts.push(if self.tyre_wear_multiplier == 0.0 {
                "bandenslijtage uit".to_owned()
            } else {
                format!("banden {}", Self::multiplier(self.tyre_wear_multiplier))
            });
        }
        if !self.refuelling_allowed {
            parts.push("niet bijtanken".to_owned());
        }
        if self.mandatory_stops > 0 {
            parts.push(format!(
                "{} verplichte stop{}{}",
                self.mandatory_stops,
                if self.mandatory_stops > 1 { "s" } else { "" },
                if self.mandatory_tyre_change { " met banden" } else { "" }
            ));
        }
        if self.formation_lap {
            parts.push("opwarmronde".to_owned());
        }
        parts.push(match self.weather {
            WeatherForecast::Wet => "nat".to_owned(),
            WeatherForecast::RainExpected => {
                if self.weather_change_lap > 0 {
                    format!("regen rond ronde {}", self.weather_change_lap)
                } else {
                    "regen verwacht".to_owned()
                }
            }
            WeatherForecast::DryingExpected => {
                if self.weather_change_lap > 0 {
                    format!("droogt op rond ronde {}", self.weather_change_lap)
                } else {
                    "droogt op".to_owned()
                }
            }
            WeatherForecast::Dry => "droog".to_owned(),
        });
        parts.join(", ")
    }

    /// A multiplier as the screen shows it (the C# format "0.#" and a "×"): "2×", "1.5×".
    pub fn multiplier(m: f32) -> String {
        let text = custom_fixed_f32(m, 1);
        format!("{}\u{d7}", text.strip_suffix(".0").unwrap_or(&text))
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::championship::json;

    /// What the C# gave for the same cases (testdata/GoldenGenerator.cs, .NET 10).
    pub(crate) const GOLDEN: &str = include_str!("testdata/golden.txt");

    /// The lines of one section ("== name") of a golden file.
    pub(crate) fn section<'a>(golden: &'a str, name: &str) -> Vec<&'a str> {
        let head = format!("== {name}");
        let lines: Vec<&str> =
            golden.lines().skip_while(|l| *l != head).skip(1).take_while(|l| !l.starts_with("== ")).collect();
        assert!(!lines.is_empty(), "no section '{name}' in the golden file");
        lines
    }

    fn plans() -> Vec<RacePlan> {
        vec![
            RacePlan::default(),
            RacePlan { laps: 25, ..Default::default() },
            RacePlan {
                length_kind: RaceLength::Minutes,
                minutes: 30,
                extra_lap: true,
                fuel_multiplier: 2.0,
                tyre_wear_multiplier: 3.0,
                refuelling_allowed: false,
                mandatory_stops: 2,
                mandatory_tyre_change: true,
                formation_lap: true,
                weather: WeatherForecast::RainExpected,
                weather_change_lap: 12,
                source: "handmatig".into(),
                made_for: "ams2|spa|gp".into(),
                made_at: "2026-11-11T20:15:30.1234567Z".into(),
                ..Default::default()
            },
            RacePlan {
                laps: 10,
                fuel_multiplier: 0.0,
                tyre_wear_multiplier: 0.0,
                mandatory_stops: 1,
                weather: WeatherForecast::Wet,
                ..Default::default()
            },
            RacePlan {
                laps: 40,
                fuel_multiplier: 1.5,
                tyre_wear_multiplier: 0.25,
                weather: WeatherForecast::DryingExpected,
                reserve_laps: 0.5,
                ..Default::default()
            },
            RacePlan {
                length_kind: RaceLength::Minutes,
                minutes: 45,
                laps: 99,
                weather: WeatherForecast::DryingExpected,
                weather_change_lap: 9,
                ..Default::default()
            },
            RacePlan { length_kind: RaceLength::Minutes, laps: 20, weather: WeatherForecast::RainExpected, ..Default::default() },
            RacePlan { laps: 5, fuel_multiplier: 1.25, tyre_wear_multiplier: 1.05, ..Default::default() },
        ]
    }

    #[test]
    fn describe_reads_as_the_csharp() {
        let ours: Vec<String> = plans().iter().map(RacePlan::describe).collect();
        assert_eq!(ours, section(GOLDEN, "race plan describe"));
    }

    #[test]
    fn json_is_what_the_csharp_writes_and_reads_back() {
        let ours: Vec<String> = plans().iter().map(json::to_string).collect();
        assert_eq!(ours, section(GOLDEN, "race plan json"));
        for (plan, text) in plans().iter().zip(&ours) {
            assert_eq!(&json::from_str::<RacePlan>(text).unwrap(), plan);
        }
        // A plan saved before 11 November 2026 has no MadeFor and MadeAt; null text is an empty text here.
        let old: RacePlan = json::from_str(r#"{"LengthKind":1,"Minutes":20,"Source":null,"Unknown":5}"#).unwrap();
        assert_eq!(old, RacePlan { length_kind: RaceLength::Minutes, minutes: 20, ..Default::default() });
        assert!(old.made_at_is_unset());
    }

    #[test]
    fn a_plan_by_hand_belongs_to_its_race() {
        let here = RacePlan::race_key(Some(" AMS2 "), Some("Spa"), Some("GP"));
        assert_eq!(here, "ams2|spa|gp");
        assert_eq!(RacePlan::race_key(None, Some("Imola"), None), "|imola|");
        let mut cases = plans();
        // Made by hand before plans knew their race; with no game running; for this race; from the calendar.
        cases.push(RacePlan { laps: 10, mandatory_stops: 1, source: "handmatig".into(), ..Default::default() });
        cases.push(RacePlan {
            laps: 10,
            source: "handmatig".into(),
            made_at: "2026-11-12T08:00:00Z".into(),
            ..Default::default()
        });
        cases.push(RacePlan {
            laps: 10,
            source: "handmatig".into(),
            made_for: "AMS2|Spa|GP".into(),
            made_at: "2026-11-12T08:00:00Z".into(),
            ..Default::default()
        });
        cases.push(RacePlan {
            fuel_multiplier: 2.0,
            source: "handmatig".into(),
            made_for: "lmu|monza|".into(),
            ..Default::default()
        });
        cases.push(RacePlan { laps: 10, source: "kampioenschap ronde 3".into(), ..Default::default() });
        let mut ours = Vec::new();
        for plan in &cases {
            for race in [here.as_str(), "lmu|monza|"] {
                let (result, changed, dropped) = plan.for_race(race);
                ours.push(format!(
                    "{} {} {} | {} | {} | {}",
                    plan.is_for_another_race(race),
                    changed,
                    dropped,
                    result.describe(),
                    result.made_for,
                    result.made_at
                ));
            }
        }
        assert_eq!(ours, section(GOLDEN, "race plan for race"));
    }

    #[test]
    fn a_date_that_was_never_set() {
        let mut plan = RacePlan::default();
        assert!(plan.made_at_is_unset());
        for (text, unset) in [
            ("0001-01-01T00:00:00Z", true),
            ("0001-01-01T00:00:00.0000000", true),
            ("", true),
            ("2026-11-11T20:15:30Z", false),
            ("0001-01-01T00:00:00.0000001", false),
        ] {
            plan.made_at = text.to_owned();
            assert_eq!(plan.made_at_is_unset(), unset, "{text}");
        }
    }
}
