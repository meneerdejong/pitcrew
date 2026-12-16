//! Port of `Championship/Driver.cs`.

use super::dotnet::{clamp_f32, to_upper_invariant};
use super::json::dto;
use std::fmt;

/// One AI driver: his AMS2 personality values (which end up in the custom AI file of the class) and the season
/// statistics the [`ChampionshipEngine`](super::ChampionshipEngine) keeps (points, podiums, form, morale).
///
/// race_skill, qualifying_skill, aggression, defending, consistency, avoidance_of_mistakes and
/// avoidance_of_forced_mistakes are the "dynamic" fields: at every export the engine works out a temporary, slightly
/// varied value for them (from `volatility` and `current_morale`); the values here are the BASE values. The other
/// fields are "static" and exported as they are.
///
/// Every value goes through its setter, which keeps it in range, also when a season file is read. (The C# class also
/// raises change events for the grid of the window; those are not part of the port.)
#[derive(Debug, Clone, PartialEq, serde::Serialize, serde::Deserialize)]
#[serde(from = "DriverJson", into = "DriverJson")]
pub struct Driver {
    // ---------- Identity ----------
    id: i32,
    name: String,
    country: String,
    livery_name: String,
    title_role: String,
    backstory: String,

    // ---------- Career configuration (steers the engine) ----------
    base_skill_level: f32,
    volatility: f32,

    // ---------- Base AMS2 skills (dynamic) ----------
    race_skill: f32,
    qualifying_skill: f32,
    aggression: f32,
    defending: f32,
    consistency: f32,
    avoidance_of_mistakes: f32,
    avoidance_of_forced_mistakes: f32,

    // ---------- Base AMS2 skills (static: exported as they are, no form noise) ----------
    stamina: f32,
    start_reactions: f32,
    wet_skill: f32,
    tyre_management: f32,
    fuel_management: f32,
    blue_flag_conceding: f32,
    weather_tyre_changes: f32,
    vehicle_reliability: f32,

    // ---------- Advanced, optional AMS2 fields (since more recent AMS2 updates) ----------
    weight_scalar: Option<f32>,
    power_scalar: Option<f32>,
    drag_scalar: Option<f32>,
    setup_downforce: Option<f32>,
    setup_downforce_randomness: Option<f32>,

    // ---------- Season statistics (kept by the engine) ----------
    championship_points: i32,
    race_wins: i32,
    podiums: i32,
    dnf_count: i32,
    dnf_last_race: bool,
    current_morale: f32,
}

impl Default for Driver {
    fn default() -> Self {
        Self {
            id: 0,
            name: "Nieuwe Coureur".to_string(),
            country: "NLD".to_string(),
            livery_name: String::new(),
            title_role: String::new(),
            backstory: String::new(),
            base_skill_level: 0.85,
            volatility: 0.03,
            race_skill: 0.85,
            qualifying_skill: 0.85,
            aggression: 0.85,
            defending: 0.85,
            consistency: 0.85,
            avoidance_of_mistakes: 0.85,
            avoidance_of_forced_mistakes: 0.85,
            stamina: 0.85,
            start_reactions: 0.85,
            wet_skill: 0.85,
            tyre_management: 0.85,
            fuel_management: 0.85,
            blue_flag_conceding: 0.85,
            weather_tyre_changes: 0.85,
            vehicle_reliability: 0.90,
            weight_scalar: None,
            power_scalar: None,
            drag_scalar: None,
            setup_downforce: None,
            setup_downforce_randomness: None,
            championship_points: 0,
            race_wins: 0,
            podiums: 0,
            dnf_count: 0,
            dnf_last_race: false,
            current_morale: 1.00,
        }
    }
}

fn clamp01(value: f32) -> f32 {
    clamp_f32(value, 0.00, 1.00)
}

fn clamp_nullable(value: Option<f32>, min: f32, max: f32) -> Option<f32> {
    value.map(|v| clamp_f32(v, min, max))
}

fn normalize_country(value: &str) -> String {
    let v = to_upper_invariant(value.trim());
    // Three UTF-16 units, as the C# string counts
    let units: Vec<u16> = v.encode_utf16().collect();
    if units.len() > 3 {
        String::from_utf16_lossy(&units[..3])
    } else {
        v
    }
}

macro_rules! text {
    ($(#[$m:meta])* $get:ident, $set:ident) => {
        $(#[$m])*
        pub fn $get(&self) -> &str {
            &self.$get
        }
        pub fn $set(&mut self, value: &str) {
            self.$get = value.to_string();
        }
    };
}

macro_rules! value {
    ($(#[$m:meta])* $get:ident, $set:ident, $t:ty) => {
        value!($(#[$m])* $get, $set, $t, |v| v);
    };
    ($(#[$m:meta])* $get:ident, $set:ident, $t:ty, |$v:ident| $keep:expr) => {
        $(#[$m])*
        pub fn $get(&self) -> $t {
            self.$get
        }
        pub fn $set(&mut self, $v: $t) {
            self.$get = $keep;
        }
    };
}

impl Driver {
    pub fn new() -> Self {
        Self::default()
    }

    value!(id, set_id, i32);
    text!(name, set_name);
    text!(livery_name, set_livery_name);
    text!(title_role, set_title_role);
    text!(backstory, set_backstory);

    pub fn country(&self) -> &str {
        &self.country
    }

    /// Trimmed, upper case, three characters at most.
    pub fn set_country(&mut self, value: &str) {
        self.country = normalize_country(value);
    }

    value!(
        /// General indication of level (0.00-1.00), mainly for sorting and display.
        base_skill_level, set_base_skill_level, f32, |v| clamp01(v)
    );
    value!(
        /// How erratic the driver is (standard deviation of the form noise per race).
        volatility, set_volatility, f32, |v| clamp_f32(v, 0.00, 0.20)
    );

    value!(race_skill, set_race_skill, f32, |v| clamp01(v));
    value!(qualifying_skill, set_qualifying_skill, f32, |v| clamp01(v));
    value!(aggression, set_aggression, f32, |v| clamp01(v));
    value!(defending, set_defending, f32, |v| clamp01(v));
    value!(consistency, set_consistency, f32, |v| clamp01(v));
    value!(avoidance_of_mistakes, set_avoidance_of_mistakes, f32, |v| clamp01(v));
    value!(avoidance_of_forced_mistakes, set_avoidance_of_forced_mistakes, f32, |v| clamp01(v));

    value!(stamina, set_stamina, f32, |v| clamp01(v));
    value!(start_reactions, set_start_reactions, f32, |v| clamp01(v));
    value!(wet_skill, set_wet_skill, f32, |v| clamp01(v));
    value!(tyre_management, set_tyre_management, f32, |v| clamp01(v));
    value!(fuel_management, set_fuel_management, f32, |v| clamp01(v));
    value!(blue_flag_conceding, set_blue_flag_conceding, f32, |v| clamp01(v));
    value!(weather_tyre_changes, set_weather_tyre_changes, f32, |v| clamp01(v));
    value!(
        /// Ratio between the lowest and highest reliability of the class. Officially this may be outside 0.00-1.00
        /// (even negative), so deliberately NOT clamped.
        vehicle_reliability, set_vehicle_reliability, f32
    );

    value!(weight_scalar, set_weight_scalar, Option<f32>, |v| clamp_nullable(v, 0.900, 1.100));
    value!(power_scalar, set_power_scalar, Option<f32>, |v| clamp_nullable(v, 0.900, 1.100));
    value!(drag_scalar, set_drag_scalar, Option<f32>, |v| clamp_nullable(v, 0.900, 1.100));
    value!(setup_downforce, set_setup_downforce, Option<f32>, |v| clamp_nullable(v, 0.000, 1.000));
    value!(setup_downforce_randomness, set_setup_downforce_randomness, Option<f32>, |v| clamp_nullable(v, 0.000, 1.000));

    value!(championship_points, set_championship_points, i32);
    value!(race_wins, set_race_wins, i32);
    value!(podiums, set_podiums, i32);
    value!(dnf_count, set_dnf_count, i32);
    value!(dnf_last_race, set_dnf_last_race, bool);
    value!(current_morale, set_current_morale, f32);
}

impl fmt::Display for Driver {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{} ({})", self.name, self.country)
    }
}

dto! {
    /// A driver as he stands in a season file: every field, under the C# property names and in their order.
    pub struct DriverJson {
        pub id: i32 = 0,
        pub name: String = "Nieuwe Coureur".to_string(),
        pub country: String = "NLD".to_string(),
        pub livery_name: String = String::new(),
        pub title_role: String = String::new(),
        pub backstory: String = String::new(),
        pub base_skill_level: f32 = 0.85,
        pub volatility: f32 = 0.03,
        pub race_skill: f32 = 0.85,
        pub qualifying_skill: f32 = 0.85,
        pub aggression: f32 = 0.85,
        pub defending: f32 = 0.85,
        pub consistency: f32 = 0.85,
        pub avoidance_of_mistakes: f32 = 0.85,
        pub avoidance_of_forced_mistakes: f32 = 0.85,
        pub stamina: f32 = 0.85,
        pub start_reactions: f32 = 0.85,
        pub wet_skill: f32 = 0.85,
        pub tyre_management: f32 = 0.85,
        pub fuel_management: f32 = 0.85,
        pub blue_flag_conceding: f32 = 0.85,
        pub weather_tyre_changes: f32 = 0.85,
        pub vehicle_reliability: f32 = 0.90,
        pub weight_scalar: Option<f32> = None,
        pub power_scalar: Option<f32> = None,
        pub drag_scalar: Option<f32> = None,
        pub setup_downforce: Option<f32> = None,
        pub setup_downforce_randomness: Option<f32> = None,
        pub championship_points: i32 = 0,
        pub race_wins: i32 = 0,
        pub podiums: i32 = 0,
        pub dnf_count: i32 = 0,
        pub dnf_last_race: bool = false,
        pub current_morale: f32 = 1.00,
    }
}

impl From<DriverJson> for Driver {
    fn from(j: DriverJson) -> Self {
        let mut d = Driver::default();
        d.set_id(j.id);
        d.set_name(&j.name);
        d.set_country(&j.country);
        d.set_livery_name(&j.livery_name);
        d.set_title_role(&j.title_role);
        d.set_backstory(&j.backstory);
        d.set_base_skill_level(j.base_skill_level);
        d.set_volatility(j.volatility);
        d.set_race_skill(j.race_skill);
        d.set_qualifying_skill(j.qualifying_skill);
        d.set_aggression(j.aggression);
        d.set_defending(j.defending);
        d.set_consistency(j.consistency);
        d.set_avoidance_of_mistakes(j.avoidance_of_mistakes);
        d.set_avoidance_of_forced_mistakes(j.avoidance_of_forced_mistakes);
        d.set_stamina(j.stamina);
        d.set_start_reactions(j.start_reactions);
        d.set_wet_skill(j.wet_skill);
        d.set_tyre_management(j.tyre_management);
        d.set_fuel_management(j.fuel_management);
        d.set_blue_flag_conceding(j.blue_flag_conceding);
        d.set_weather_tyre_changes(j.weather_tyre_changes);
        d.set_vehicle_reliability(j.vehicle_reliability);
        d.set_weight_scalar(j.weight_scalar);
        d.set_power_scalar(j.power_scalar);
        d.set_drag_scalar(j.drag_scalar);
        d.set_setup_downforce(j.setup_downforce);
        d.set_setup_downforce_randomness(j.setup_downforce_randomness);
        d.set_championship_points(j.championship_points);
        d.set_race_wins(j.race_wins);
        d.set_podiums(j.podiums);
        d.set_dnf_count(j.dnf_count);
        d.set_dnf_last_race(j.dnf_last_race);
        d.set_current_morale(j.current_morale);
        d
    }
}

impl From<Driver> for DriverJson {
    fn from(d: Driver) -> Self {
        Self {
            id: d.id,
            name: d.name,
            country: d.country,
            livery_name: d.livery_name,
            title_role: d.title_role,
            backstory: d.backstory,
            base_skill_level: d.base_skill_level,
            volatility: d.volatility,
            race_skill: d.race_skill,
            qualifying_skill: d.qualifying_skill,
            aggression: d.aggression,
            defending: d.defending,
            consistency: d.consistency,
            avoidance_of_mistakes: d.avoidance_of_mistakes,
            avoidance_of_forced_mistakes: d.avoidance_of_forced_mistakes,
            stamina: d.stamina,
            start_reactions: d.start_reactions,
            wet_skill: d.wet_skill,
            tyre_management: d.tyre_management,
            fuel_management: d.fuel_management,
            blue_flag_conceding: d.blue_flag_conceding,
            weather_tyre_changes: d.weather_tyre_changes,
            vehicle_reliability: d.vehicle_reliability,
            weight_scalar: d.weight_scalar,
            power_scalar: d.power_scalar,
            drag_scalar: d.drag_scalar,
            setup_downforce: d.setup_downforce,
            setup_downforce_randomness: d.setup_downforce_randomness,
            championship_points: d.championship_points,
            race_wins: d.race_wins,
            podiums: d.podiums,
            dnf_count: d.dnf_count,
            dnf_last_race: d.dnf_last_race,
            current_morale: d.current_morale,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::json;

    #[test]
    fn defaults_are_the_csharp_initialisers() {
        let d = Driver::new();
        assert_eq!((d.name(), d.country(), d.livery_name()), ("Nieuwe Coureur", "NLD", ""));
        assert_eq!((d.base_skill_level(), d.volatility(), d.race_skill(), d.vehicle_reliability(), d.current_morale()), (0.85, 0.03, 0.85, 0.90, 1.0));
        assert_eq!((d.weight_scalar(), d.championship_points(), d.dnf_last_race()), (None, 0, false));
        assert_eq!(d.to_string(), "Nieuwe Coureur (NLD)");
    }

    #[test]
    fn setters_keep_values_in_range() {
        let mut d = Driver::new();
        d.set_race_skill(1.5);
        d.set_aggression(-0.2);
        d.set_volatility(0.5);
        d.set_vehicle_reliability(-0.25);
        d.set_weight_scalar(Some(2.0));
        d.set_setup_downforce(Some(-1.0));
        d.set_current_morale(1.4);
        assert_eq!((d.race_skill(), d.aggression(), d.volatility(), d.vehicle_reliability()), (1.0, 0.0, 0.20, -0.25));
        assert_eq!((d.weight_scalar(), d.setup_downforce(), d.current_morale()), (Some(1.1), Some(0.0), 1.4));
        d.set_weight_scalar(None);
        assert_eq!(d.weight_scalar(), None);
    }

    #[test]
    fn country_is_three_upper_case_characters() {
        let mut d = Driver::new();
        d.set_country(" straße ");
        assert_eq!(d.country(), "STR");
        d.set_country("nederland");
        assert_eq!(d.country(), "NED");
        d.set_country("be");
        assert_eq!(d.country(), "BE");
    }

    #[test]
    fn a_file_goes_through_the_setters() {
        let d: Driver = json::from_str(r#"{"Id":7,"Name":"A","Country":"deutschland","RaceSkill":3,"Volatility":0.9,"PowerScalar":1.5,"Later":1}"#).unwrap();
        assert_eq!((d.id(), d.name(), d.country(), d.race_skill(), d.volatility(), d.power_scalar()), (7, "A", "DEU", 1.0, 0.20, Some(1.1)));
        // What the file does not say is the default
        assert_eq!((d.defending(), d.current_morale(), d.drag_scalar()), (0.85, 1.0, None));
        let text = json::to_string(&d);
        assert!(text.starts_with(r#"{"Id":7,"Name":"A","Country":"DEU","LiveryName":"","TitleRole":"","Backstory":"","BaseSkillLevel":0.85,"Volatility":0.2,"RaceSkill":1,"#), "{text}");
        assert!(text.contains(r#""VehicleReliability":0.9,"PowerScalar":1.1,"ChampionshipPoints":0,"#) && !text.contains("WeightScalar"));
        assert_eq!(json::from_str::<Driver>(&text).unwrap(), d);
    }
}
