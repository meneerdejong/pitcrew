//! Port of `Championship/DriverFields.cs`.

use super::Driver;
use std::sync::LazyLock;

/// Column group in the grid: always visible, or behind a checkbox.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FieldGroup {
    Basic,
    Advanced,
    Season,
}

/// Decides column type, cell format and how export/import treat the field.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FieldKind {
    Text,
    Int,
    Bool,
    Decimal,
    DecimalNullable,
}

/// Within which band a field is set at random AND clamped.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SkillBand {
    None,
    Difficulty,
    AggressionDefending,
}

/// How the field's value is read from and written to a driver (the C# does this by reflection on the property name).
#[derive(Clone, Copy)]
pub enum FieldAccess {
    Text(fn(&Driver) -> &str, fn(&mut Driver, &str)),
    Int(fn(&Driver) -> i32, fn(&mut Driver, i32)),
    Bool(fn(&Driver) -> bool, fn(&mut Driver, bool)),
    Float(fn(&Driver) -> f32, fn(&mut Driver, f32)),
    NullableFloat(fn(&Driver) -> Option<f32>, fn(&mut Driver, Option<f32>)),
}

/// One row of metadata per driver field. This is the ONLY place where column title, width, column group, AMS2 XML
/// tag, import behaviour and race dynamics stand together. The grid, the XML export and import, the difficulty mapper
/// and the engine all read from [`ALL`]: adding a new AMS2 field is exactly one line.
#[derive(Clone, Copy)]
pub struct DriverField {
    pub prop: &'static str,
    pub header: &'static str,
    pub width: i32,
    pub group: FieldGroup,
    pub kind: FieldKind,
    pub xml: Option<&'static str>,
    pub import_default: f32,
    pub import_clamp: bool,
    pub import_text: &'static str,
    pub band: SkillBand,
    pub form_noise: bool,
    pub access: FieldAccess,
}

impl std::fmt::Debug for DriverField {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "DriverField({})", self.prop)
    }
}

impl DriverField {
    const fn new(prop: &'static str, header: &'static str, width: i32, group: FieldGroup, kind: FieldKind, access: FieldAccess) -> Self {
        Self {
            prop,
            header,
            width,
            group,
            kind,
            xml: None,
            import_default: 0.0,
            import_clamp: true,
            import_text: "",
            band: SkillBand::None,
            form_noise: false,
            access,
        }
    }

    const fn xml(mut self, tag: &'static str) -> Self {
        self.xml = Some(tag);
        self
    }

    const fn import_default(mut self, value: f32) -> Self {
        self.import_default = value;
        self
    }

    const fn import_unclamped(mut self) -> Self {
        self.import_clamp = false;
        self
    }

    const fn import_text(mut self, value: &'static str) -> Self {
        self.import_text = value;
        self
    }

    const fn band(mut self, band: SkillBand) -> Self {
        self.band = band;
        self
    }

    const fn form_noise(mut self) -> Self {
        self.form_noise = true;
        self
    }

    fn wrong_type(&self, wanted: &str) -> ! {
        panic!("driver field {} is not {wanted}", self.prop)
    }

    pub fn get_float(&self, d: &Driver) -> f32 {
        match self.access {
            FieldAccess::Float(get, _) => get(d),
            _ => self.wrong_type("a float"),
        }
    }

    pub fn set_float(&self, d: &mut Driver, v: f32) {
        match self.access {
            FieldAccess::Float(_, set) => set(d, v),
            _ => self.wrong_type("a float"),
        }
    }

    pub fn get_nullable_float(&self, d: &Driver) -> Option<f32> {
        match self.access {
            FieldAccess::NullableFloat(get, _) => get(d),
            FieldAccess::Float(get, _) => Some(get(d)),
            _ => self.wrong_type("a float"),
        }
    }

    pub fn set_nullable_float(&self, d: &mut Driver, v: Option<f32>) {
        match self.access {
            FieldAccess::NullableFloat(_, set) => set(d, v),
            _ => self.wrong_type("a nullable float"),
        }
    }

    /// The text of a text field; "" for any other kind.
    pub fn get_text<'a>(&self, d: &'a Driver) -> &'a str {
        match self.access {
            FieldAccess::Text(get, _) => get(d),
            _ => "",
        }
    }

    pub fn set_text(&self, d: &mut Driver, v: &str) {
        match self.access {
            FieldAccess::Text(_, set) => set(d, v),
            _ => self.wrong_type("text"),
        }
    }

    pub fn get_int(&self, d: &Driver) -> i32 {
        match self.access {
            FieldAccess::Int(get, _) => get(d),
            _ => self.wrong_type("an int"),
        }
    }

    pub fn set_int(&self, d: &mut Driver, v: i32) {
        match self.access {
            FieldAccess::Int(_, set) => set(d, v),
            _ => self.wrong_type("an int"),
        }
    }

    pub fn get_bool(&self, d: &Driver) -> bool {
        match self.access {
            FieldAccess::Bool(get, _) => get(d),
            _ => self.wrong_type("a bool"),
        }
    }

    pub fn set_bool(&self, d: &mut Driver, v: bool) {
        match self.access {
            FieldAccess::Bool(_, set) => set(d, v),
            _ => self.wrong_type("a bool"),
        }
    }
}

use FieldAccess as A;
use FieldGroup::{Advanced, Basic, Season};
use FieldKind as K;
use SkillBand::{AggressionDefending, Difficulty};

const fn text(prop: &'static str, header: &'static str, width: i32, group: FieldGroup, get: fn(&Driver) -> &str, set: fn(&mut Driver, &str)) -> DriverField {
    DriverField::new(prop, header, width, group, K::Text, A::Text(get, set))
}

const fn decimal(prop: &'static str, header: &'static str, width: i32, group: FieldGroup, get: fn(&Driver) -> f32, set: fn(&mut Driver, f32)) -> DriverField {
    DriverField::new(prop, header, width, group, K::Decimal, A::Float(get, set))
}

const fn nullable(
    prop: &'static str,
    header: &'static str,
    width: i32,
    get: fn(&Driver) -> Option<f32>,
    set: fn(&mut Driver, Option<f32>),
) -> DriverField {
    DriverField::new(prop, header, width, Advanced, K::DecimalNullable, A::NullableFloat(get, set))
}

const fn int(prop: &'static str, header: &'static str, width: i32, get: fn(&Driver) -> i32, set: fn(&mut Driver, i32)) -> DriverField {
    DriverField::new(prop, header, width, Season, K::Int, A::Int(get, set))
}

/// The field table. Order = column order in the grid. The order of elements in the XML means nothing to AMS2 (the
/// importer reads by tag name), so the export follows the same order. The headers are the grid's own (Dutch) titles.
pub static ALL: [DriverField; 33] = [
    text("Name", "Naam", 140, Basic, Driver::name, Driver::set_name).xml("name"),
    text("Country", "Land", 50, Basic, Driver::country, Driver::set_country).xml("country").import_text("NLD"),
    text("LiveryName", "Livery", 160, Basic, Driver::livery_name, Driver::set_livery_name),
    decimal("RaceSkill", "Race Skill", 75, Basic, Driver::race_skill, Driver::set_race_skill).xml("race_skill").import_default(0.80).band(Difficulty).form_noise(),
    decimal("QualifyingSkill", "Kwal. Skill", 75, Basic, Driver::qualifying_skill, Driver::set_qualifying_skill).xml("qualifying_skill").import_default(0.80).band(Difficulty).form_noise(),
    decimal("Aggression", "Agressie", 70, Basic, Driver::aggression, Driver::set_aggression).xml("aggression").import_default(0.50).band(AggressionDefending).form_noise(),
    decimal("Defending", "Verdedigen", 75, Basic, Driver::defending, Driver::set_defending).xml("defending").import_default(0.50).band(AggressionDefending).form_noise(),
    decimal("Consistency", "Consistentie", 80, Basic, Driver::consistency, Driver::set_consistency).xml("consistency").import_default(0.80).band(Difficulty).form_noise(),
    decimal("WetSkill", "Nat Weer", 65, Basic, Driver::wet_skill, Driver::set_wet_skill).xml("wet_skill").import_default(0.80).band(Difficulty),
    decimal("StartReactions", "Startreactie", 80, Basic, Driver::start_reactions, Driver::set_start_reactions).xml("start_reactions").import_default(0.80).band(Difficulty),
    decimal("TyreManagement", "Bandenbeheer", 90, Basic, Driver::tyre_management, Driver::set_tyre_management).xml("tyre_management").import_default(0.80).band(Difficulty),
    decimal("Stamina", "Uithouding", 75, Advanced, Driver::stamina, Driver::set_stamina).xml("stamina").import_default(0.80).band(Difficulty),
    decimal("FuelManagement", "Brandstofbeheer", 100, Advanced, Driver::fuel_management, Driver::set_fuel_management).xml("fuel_management").import_default(0.50).band(Difficulty),
    decimal("BlueFlagConceding", "Blauwe Vlag", 80, Advanced, Driver::blue_flag_conceding, Driver::set_blue_flag_conceding).xml("blue_flag_conceding").import_default(0.50).band(Difficulty),
    decimal("WeatherTyreChanges", "Bandenwissel (Weer)", 130, Advanced, Driver::weather_tyre_changes, Driver::set_weather_tyre_changes).xml("weather_tyre_changes").import_default(0.50).band(Difficulty),
    decimal("AvoidanceOfMistakes", "Foutvermijding", 100, Advanced, Driver::avoidance_of_mistakes, Driver::set_avoidance_of_mistakes).xml("avoidance_of_mistakes").import_default(0.80).band(Difficulty).form_noise(),
    decimal("AvoidanceOfForcedMistakes", "Foutverm. o. Druk", 120, Advanced, Driver::avoidance_of_forced_mistakes, Driver::set_avoidance_of_forced_mistakes).xml("avoidance_of_forced_mistakes").import_default(0.80).band(Difficulty).form_noise(),
    decimal("VehicleReliability", "Betrouwbaarheid", 100, Advanced, Driver::vehicle_reliability, Driver::set_vehicle_reliability).xml("vehicle_reliability").import_default(0.90).import_unclamped(),
    nullable("WeightScalar", "Gewicht x", 70, Driver::weight_scalar, Driver::set_weight_scalar).xml("weight_scalar"),
    nullable("PowerScalar", "Vermogen x", 75, Driver::power_scalar, Driver::set_power_scalar).xml("power_scalar"),
    nullable("DragScalar", "Luchtweerst. x", 90, Driver::drag_scalar, Driver::set_drag_scalar).xml("drag_scalar"),
    nullable("SetupDownforce", "Downforce-voork.", 110, Driver::setup_downforce, Driver::set_setup_downforce).xml("setup_downforce"),
    nullable("SetupDownforceRandomness", "Downforce-var.", 100, Driver::setup_downforce_randomness, Driver::set_setup_downforce_randomness).xml("setup_downforce_randomness"),
    text("TitleRole", "Rol", 130, Season, Driver::title_role, Driver::set_title_role),
    decimal("BaseSkillLevel", "Niveau", 65, Season, Driver::base_skill_level, Driver::set_base_skill_level),
    decimal("Volatility", "Wisselvalligh.", 90, Season, Driver::volatility, Driver::set_volatility),
    int("ChampionshipPoints", "Punten", 60, Driver::championship_points, Driver::set_championship_points),
    int("RaceWins", "Zeges", 55, Driver::race_wins, Driver::set_race_wins),
    int("Podiums", "Podiums", 60, Driver::podiums, Driver::set_podiums),
    int("DnfCount", "DNF's", 55, Driver::dnf_count, Driver::set_dnf_count),
    DriverField::new("DnfLastRace", "DNF Vorige Race", 100, Season, K::Bool, A::Bool(Driver::dnf_last_race, Driver::set_dnf_last_race)),
    decimal("CurrentMorale", "Moraal", 65, Season, Driver::current_morale, Driver::set_current_morale),
    text("Backstory", "Achtergrondverhaal", 260, Season, Driver::backstory, Driver::set_backstory),
];

static GAME_XML: LazyLock<Vec<&'static DriverField>> = LazyLock::new(|| ALL.iter().filter(|f| f.xml.is_some()).collect());
static FORM_NOISE: LazyLock<Vec<&'static DriverField>> = LazyLock::new(|| ALL.iter().filter(|f| f.form_noise).collect());
static PROGRESSION: LazyLock<Vec<&'static DriverField>> =
    LazyLock::new(|| ALL.iter().filter(|f| f.form_noise && f.band == SkillBand::Difficulty).collect());
static RANDOMISED: LazyLock<Vec<&'static DriverField>> = LazyLock::new(|| ALL.iter().filter(|f| f.band != SkillBand::None).collect());

/// Fields that stand as a child element in the AMS2 custom AI file.
pub fn game_xml() -> &'static [&'static DriverField] {
    &GAME_XML
}

/// Fields the engine lets vary a little per race (form noise).
pub fn form_noise_fields() -> &'static [&'static DriverField] {
    &FORM_NOISE
}

/// The "real" skill fields that grow or shrink for good after every race, by the result (see the engine's skill
/// progression): the form noise fields without aggression and defending, which are traits of character, not skill.
pub fn progression_fields() -> &'static [&'static DriverField] {
    &PROGRESSION
}

/// Fields that are generated at random within a difficulty band.
pub fn randomised() -> &'static [&'static DriverField] {
    &RANDOMISED
}

/// The field of a C# property name.
pub fn by_prop(prop: &str) -> Option<&'static DriverField> {
    ALL.iter().find(|f| f.prop == prop)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_groups_are_the_csharp_ones() {
        let names = |fields: &[&DriverField]| fields.iter().map(|f| f.prop).collect::<Vec<_>>();
        assert_eq!(ALL.len(), 33);
        assert_eq!(game_xml().len(), 22);
        assert_eq!(
            names(form_noise_fields()),
            ["RaceSkill", "QualifyingSkill", "Aggression", "Defending", "Consistency", "AvoidanceOfMistakes", "AvoidanceOfForcedMistakes"]
        );
        assert_eq!(names(progression_fields()), ["RaceSkill", "QualifyingSkill", "Consistency", "AvoidanceOfMistakes", "AvoidanceOfForcedMistakes"]);
        assert_eq!(randomised().len(), 14);
        assert_eq!(game_xml().iter().filter(|f| f.kind == FieldKind::Decimal).count(), 15);
        let reliability = by_prop("VehicleReliability").unwrap();
        assert_eq!((reliability.xml, reliability.import_default, reliability.import_clamp, reliability.band), (Some("vehicle_reliability"), 0.90, false, SkillBand::None));
        assert_eq!(by_prop("Country").unwrap().import_text, "NLD");
    }

    #[test]
    fn values_go_through_the_drivers_setters() {
        let mut d = Driver::new();
        let skill = by_prop("RaceSkill").unwrap();
        skill.set_float(&mut d, 1.7);
        assert_eq!((skill.get_float(&d), d.race_skill()), (1.0, 1.0));
        by_prop("WeightScalar").unwrap().set_nullable_float(&mut d, Some(0.5));
        assert_eq!(by_prop("WeightScalar").unwrap().get_nullable_float(&d), Some(0.9));
        by_prop("Country").unwrap().set_text(&mut d, "deu ");
        assert_eq!(by_prop("Country").unwrap().get_text(&d), "DEU");
        by_prop("Podiums").unwrap().set_int(&mut d, 4);
        by_prop("DnfLastRace").unwrap().set_bool(&mut d, true);
        assert_eq!((by_prop("Podiums").unwrap().get_int(&d), by_prop("DnfLastRace").unwrap().get_bool(&d)), (4, true));
        assert_eq!(by_prop("Podiums").unwrap().get_text(&d), "");
    }

    #[test]
    #[should_panic(expected = "is not a float")]
    fn a_text_field_has_no_float() {
        by_prop("Name").unwrap().get_float(&Driver::new());
    }
}
