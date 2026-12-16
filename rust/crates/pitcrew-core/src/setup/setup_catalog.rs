//! Port of `Setup/SetupCatalog.cs`.
//!
//! Which settings a car has, per game and per class.
//!
//! Order of certainty:
//!  1. The setup file of the game itself (LMU .svm, AC .ini): it says per setting whether it is adjustable. See
//!     `setup_file_reader`.
//!  2. An addition of the player's own: `carlo_setup_overrides.json` in the PitCrew folder, per car or class
//!     ("add"/"remove").
//!  3. The class table below. For AMS2 that is the only source, because AMS2 writes its setups in binary. The table
//!     is per class family: which knobs that kind of car has in AMS2 (a Formula Vee has no wings, a GT3 does have TC
//!     and ABS, most historic cars neither). What the telemetry shows fills it out: when the game reports an ABS or
//!     TC setting, the car has it.

use super::setup_model::{CarSetupProfile, SetupParam};
use super::setup_overrides;
use crate::championship::dotnet::{contains_ignore_case, eq_ignore_case, starts_with_ignore_case, to_upper_invariant};
use regex::Regex;
use std::collections::BTreeSet;
use std::path::Path;
use std::sync::LazyLock;
use SetupParam::*;

const MECHANICAL: [SetupParam; 10] =
    [TyrePressure, Camber, Toe, Springs, AntiRollBar, SlowBump, SlowRebound, RideHeight, BrakeBias, BrakePressure];

const DAMPERS4: [SetupParam; 2] = [FastBump, FastRebound];

fn combine(parts: &[&[SetupParam]]) -> BTreeSet<SetupParam> {
    parts.iter().flat_map(|p| p.iter().copied()).collect()
}

/// Class families: what that kind of car (in AMS2) can adjust.
fn family(name: &str) -> BTreeSet<SetupParam> {
    let m: &[SetupParam] = &MECHANICAL;
    let d: &[SetupParam] = &DAMPERS4;
    match name {
        "formula_modern" => combine(&[
            m,
            d,
            &[
                Caster, Packers, FrontWing, RearWing, BrakeDucts, Radiator, DiffPower, DiffCoast, DiffPreload,
                FinalDrive, GearRatios, EngineBraking,
            ],
        ]),
        "formula_winged" => combine(&[m, &[FrontWing, RearWing, BrakeDucts, Radiator, DiffPower, DiffCoast, GearRatios]]),
        "formula_vintage" => combine(&[&[
            TyrePressure, Camber, Toe, Springs, AntiRollBar, SlowBump, SlowRebound, RideHeight, BrakeBias, GearRatios,
        ]]),
        "formula_vee" => combine(&[&[TyrePressure, Camber, Toe, RideHeight, BrakeBias]]),
        "gt_modern" => combine(&[m, d, &[RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl, Abs]]),
        "gt_classic" => combine(&[
            m,
            d,
            &[FrontWing, RearWing, BrakeDucts, Radiator, DiffPower, DiffCoast, DiffPreload, FinalDrive, GearRatios],
        ]),
        "proto_modern" => {
            combine(&[m, d, &[Packers, RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl, EngineMap]])
        }
        "proto_classic" => combine(&[
            m,
            d,
            &[FrontWing, RearWing, BrakeDucts, Radiator, DiffPower, DiffCoast, FinalDrive, GearRatios],
        ]),
        "touring" => combine(&[m, &[BrakeDucts, Radiator, DiffPreload, GearRatios, FinalDrive]]),
        "stock" => combine(&[m, &[RearWing, BrakeDucts, Radiator, GearRatios, FinalDrive]]),
        "cup" => combine(&[&[TyrePressure, Camber, Toe, Springs, AntiRollBar, RideHeight, BrakeBias, BrakePressure]]),
        "road" => combine(&[m, &[TractionControl, Abs, FinalDrive]]),
        "kart" => combine(&[&[TyrePressure, Camber, Toe, FinalDrive]]),
        "offroad" => combine(&[&[
            TyrePressure, Springs, AntiRollBar, SlowBump, SlowRebound, RideHeight, BrakeBias, DiffPower, DiffCoast,
            GearRatios,
        ]]),

        // LMU: this is the fallback. The setup file leads.
        "lmu_hypercar" => {
            combine(&[m, d, &[Packers, RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl, EngineMap]])
        }
        "lmu_lmp2" => combine(&[m, d, &[Packers, RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl]]),
        "lmu_lmp3" => combine(&[m, d, &[Packers, RearWing, BrakeDucts, Radiator, DiffPower, TractionControl]]),
        "lmu_gt" => combine(&[m, d, &[Packers, RearWing, BrakeDucts, Radiator, DiffPreload, TractionControl, Abs]]),

        // AC: fallback when no setup of the car has been saved (yet).
        "ac_generic" => combine(&[m, &[FrontWing, RearWing, DiffPower, DiffCoast, FinalDrive, TractionControl, Abs]]),

        // "generic"
        _ => combine(&[&[TyrePressure, Camber, Toe, Springs, AntiRollBar, RideHeight, BrakeBias]]),
    }
}

/// AMS2 class (as the game reports it, see VehicleClasses) to family.
const AMS2_CLASSES: &[(&str, &str)] = &[
    ("F-Ultimate", "formula_modern"), ("F-Ultimate_Gen1", "formula_modern"), ("F-Ultimate_Gen2", "formula_modern"),
    ("F-Reiza", "formula_modern"), ("F-V10_Gen1", "formula_modern"), ("F-V10_Gen2", "formula_modern"),
    ("F-V10_Gen3", "formula_modern"), ("F-V8_Gen1", "formula_modern"), ("F-V8_Gen2", "formula_modern"),
    ("F-Hitech_Gen1", "formula_modern"), ("F-Hitech_Gen2", "formula_modern"),
    ("F-USA_Gen1", "formula_modern"), ("F-USA_Gen2", "formula_modern"), ("F-USA_Gen3", "formula_modern"),
    ("F-USA_2023", "formula_modern"), ("FE-G1", "formula_modern"),
    ("F-3", "formula_winged"), ("F-Inter", "formula_winged"), ("F-Trainer", "formula_winged"),
    ("F-Trainer_A", "formula_winged"), ("F-Classic_Gen2", "formula_winged"), ("F-Classic_Gen3", "formula_winged"),
    ("F-Classic_Gen4", "formula_winged"), ("F-Retro_Gen1", "formula_winged"), ("F-Retro_Gen2", "formula_winged"),
    ("F-Retro_Gen3", "formula_winged"),
    ("F-Vintage_Gen1", "formula_vintage"), ("F-Vintage_Gen2", "formula_vintage"),
    ("F-Classic_Gen1", "formula_vintage"), ("F-Junior", "formula_vintage"),
    ("F-Vee", "formula_vee"), ("F-Vee_Gen2", "formula_vee"),
    ("F-Dirt", "offroad"),

    ("GT3", "gt_modern"), ("GT3_Gen2", "gt_modern"), ("GT4", "gt_modern"), ("GT5", "gt_modern"),
    ("GTE", "gt_modern"), ("GTOpen", "gt_modern"),
    ("GT1", "gt_classic"), ("GT1_LD", "gt_classic"), ("GT1_05", "gt_classic"), ("GT2_05", "gt_classic"),
    ("GTR_04", "gt_classic"), ("Procar", "gt_classic"), ("Group A", "touring"),

    ("LMDh", "proto_modern"), ("DPI", "proto_modern"), ("LMP2", "proto_modern"), ("LES_2025", "proto_modern"),
    ("P1Gen2", "proto_modern"),
    ("LMP1_05", "proto_classic"), ("LMP2_05", "proto_classic"), ("LMP2_Gen1", "proto_classic"),
    ("Group C", "proto_classic"), ("P1", "proto_classic"), ("P2", "proto_classic"),
    ("P3", "proto_classic"), ("P4", "proto_classic"),

    ("StockCar99", "stock"), ("StockCarV8", "stock"), ("StockCarV8_2020", "stock"),
    ("StockCarV8_2021", "stock"), ("StockCarV8_2022", "stock"), ("StockCarV8_2023", "stock"),
    ("StockCarV8_2024", "stock"), ("Stock_USA_Gen1", "stock"), ("Stock_USA_Gen2", "stock"),
    ("Stock_USA_Gen3", "stock"), ("Stock_USA_Gen3_LM", "stock"), ("Opala79", "touring"),
    ("Opala86", "touring"), ("OldStock", "touring"), ("SuperV8", "touring"), ("Montana", "touring"),
    ("ST96", "touring"), ("STT", "touring"), ("TC60S", "touring"), ("TC60S2", "touring"), ("TC70S", "touring"),

    ("Carrera Cup", "cup"), ("SprintRace", "cup"), ("Super Trofeo", "cup"), ("Trofeo_2005", "cup"),
    ("CopaUno", "cup"), ("CopaClassicB", "cup"), ("CopaClassicFL", "cup"), ("CopaFusca", "cup"),
    ("Cat620R", "cup"), ("Cat_Academy", "cup"), ("Cat_Superlight", "cup"), ("Cat_Supersport", "cup"),
    ("ARC_Cam", "cup"), ("MiniChallenge", "cup"), ("G40Cup", "cup"), ("G55Supercup", "cup"),
    ("LancerCup", "cup"), ("TSICup", "cup"),

    ("Hypercars", "road"), ("Supercars", "road"), ("Street", "road"), ("Hot Cars", "road"),
    ("Kart125cc", "kart"), ("KartGX390", "kart"), ("KartRental", "kart"), ("KartShifter", "kart"),
    ("SuperKart", "kart"), ("Kartcross", "offroad"), ("CopaTruck", "touring"), ("RX", "offroad"),
];

/// RaceRoom's class (the name in r3e-data.json, 104 classes on 22 November 2026) to a family, by its name. Until
/// 22 November RaceRoom had no table and every car got the general list; the setup screen (`SetupScreenMemory`) now
/// says per car what is there, this is what is assumed for the tabs not opened yet. Order matters: "FR X-22 Cup" is
/// a formula car before it is a cup car, "Touring Cars Cup" touring.
pub(crate) fn race_room_family(car_class: &str) -> Option<&'static str> {
    static YEAR: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\b(19|20)\d\d\b").expect("year pattern"));
    let c = car_class.trim();
    if c.is_empty() {
        return None;
    }
    let has = |s: &str| contains_ignore_case(c, s);
    let year: i32 = YEAR.find(c).and_then(|m| m.as_str().parse().ok()).unwrap_or(0);

    if has("Safety Car") || has("Shopping Cart") || has("Hypercars") || has("Drift") || has("Mach E") || has("Super Racer") {
        return Some("road");
    }
    if has("ID. R") || has("e-Racer") {
        return Some("generic");
    }
    if has("Crossl") {
        return Some("formula_vintage");
    }
    if has("FR X-90") || has("FR US") || has("FR X-17") || has("FR X-22") || has("FRX-22") {
        return Some("formula_modern");
    }
    if has("FR2") || has("FR3") || has("FRJ") || has("Tatuus") || has("F4") {
        return Some("formula_winged");
    }
    if has("DTM") {
        return Some(if year >= 2021 || has("Esports 2022") {
            "gt_modern"
        } else if year >= 2013 {
            "gt_classic"
        } else {
            "touring"
        });
    }
    if has("Mercedes-AMG Motorsport") {
        return Some("touring");
    }
    if has("WTCC") || has("WTCR") || has("Touring") || has("Truck") || has("German Nationals") {
        return Some("touring");
    }
    if has("Group C") {
        return Some("proto_classic");
    }
    if c == "P1" || c == "P2" || has("Dpi") {
        return Some("proto_modern");
    }
    if has("GTR 1")
        || has("GTO Classics")
        || has("Group 2")
        || has("Group 4")
        || has("Group 5")
        || has("Silhouette")
        || has("Procar")
        || has("Hillclimb")
    {
        return Some("gt_classic");
    }
    if has("Cup") || has("Trophy") || has("Praga") || has("Porsche Esports") {
        return Some("cup");
    }
    if has("GT Masters") || has("GTR 2") || has("GTR 3") || has("GTR 4") || c == "GT2" || c == "GTE" || has("KTM GTX") {
        return Some("gt_modern");
    }
    if has("RaceRoom Esports") {
        return Some("gt_modern");
    }
    None
}

/// Classes with an adjustable rear wing within a family that usually has none.
const AMS2_EXTRAS: &[(&str, &[SetupParam])] = &[
    ("Carrera Cup", &[RearWing, Abs]),
    ("Super Trofeo", &[RearWing, Abs, TractionControl]),
    ("G55Supercup", &[RearWing]),
    ("SuperKart", &[FrontWing, RearWing]),
];

/// The profile for this car. The setup file (when there is one) goes first; otherwise the class table, filled out
/// with what the telemetry shows and with the player's own additions.
pub fn for_car(
    game: &str,
    car: &str,
    car_class: &str,
    from_file: Option<&CarSetupProfile>,
    telemetry_has_abs: bool,
    telemetry_has_tc: bool,
    overrides_path: Option<&Path>,
) -> CarSetupProfile {
    let mut profile = match from_file {
        Some(from_file) => CarSetupProfile {
            game: game.to_owned(),
            car: car.to_owned(),
            car_class: car_class.to_owned(),
            adjustable: from_file.adjustable.clone(),
            verified: from_file.verified,
            source: from_file.source.clone(),
            source_key: from_file.source_key.clone(),
            source_args: from_file.source_args.clone(),
            current: from_file.current.clone(),
            steps: from_file.steps.clone(),
            compounds: from_file.compounds.clone(),
            limits: from_file.limits.clone(),
            game_brakes: from_file.game_brakes,
            capabilities: from_file.capabilities.clone(),
            limits_changed: false,
        },
        None => {
            let (family_name, source) = family_for(game, car_class);
            let mut set = family(family_name);
            if is_ams2(game) {
                if let Some((_, extra)) = AMS2_EXTRAS.iter().find(|(name, _)| eq_ignore_case(name, car_class)) {
                    set.extend(extra.iter().copied());
                }
            }
            let (key, args) = source_key_for(&source);
            CarSetupProfile {
                game: game.to_owned(),
                car: car.to_owned(),
                car_class: car_class.to_owned(),
                adjustable: set,
                verified: false,
                source,
                source_key: key.to_owned(),
                source_args: args,
                ..Default::default()
            }
        }
    };

    // The telemetry knows for certain: reporting a setting means it is there.
    if telemetry_has_abs {
        profile.adjustable.insert(Abs);
    }
    if telemetry_has_tc {
        profile.adjustable.insert(TractionControl);
    }

    if let Some(path) = overrides_path {
        setup_overrides::apply(&mut profile, path);
    }
    profile
}

/// The profile from the class table alone: no setup file, nothing from the telemetry, no additions.
pub fn for_class(game: &str, car: &str, car_class: &str) -> CarSetupProfile {
    for_car(game, car, car_class, None, false, false, None)
}

fn family_for(game: &str, car_class: &str) -> (&'static str, String) {
    if is_ams2(game) {
        if let Some((_, fam)) = AMS2_CLASSES.iter().find(|(name, _)| eq_ignore_case(name, car_class)) {
            return (*fam, format!("AMS2-klasse {car_class}"));
        }
        // Variants like "F-Hitech_Gen2_HD": recognise the beginning. The longest class that fits, the first of those.
        let mut hit: Option<&(&str, &str)> = None;
        for entry in AMS2_CLASSES {
            if starts_with_ignore_case(car_class, entry.0) && hit.map_or(true, |h| entry.0.len() > h.0.len()) {
                hit = Some(entry);
            }
        }
        if let Some((name, fam)) = hit {
            return (*fam, format!("AMS2-klasse {name}"));
        }
        return ("generic", "algemeen (klasse onbekend)".to_owned());
    }
    if is_lmu(game) {
        let c = to_upper_invariant(car_class);
        if c.contains("HYPER") || c.contains("LMH") || c.contains("LMDH") {
            return ("lmu_hypercar", "LMU-klasse Hypercar".to_owned());
        }
        if c.contains("LMP2") {
            return ("lmu_lmp2", "LMU-klasse LMP2".to_owned());
        }
        if c.contains("LMP3") {
            return ("lmu_lmp3", "LMU-klasse LMP3".to_owned());
        }
        if c.contains("GT") {
            return ("lmu_gt", "LMU-klasse GT".to_owned());
        }
        return ("generic", "algemeen (LMU-klasse onbekend)".to_owned());
    }
    if is_ac(game) {
        return ("ac_generic", "AC algemeen (geen opgeslagen setup)".to_owned());
    }
    if is_race_room(game) {
        return match race_room_family(car_class) {
            None => ("generic", "algemeen (klasse onbekend)".to_owned()),
            Some(fam) => (fam, format!("RaceRoom-klasse {car_class}")),
        };
    }
    ("generic", "algemeen".to_owned())
}

/// Families whose cars brake on carbon discs: modern formula cars, prototypes, hypercars, LMP2.
const CARBON_FAMILIES: [&str; 4] = ["formula_modern", "proto_modern", "lmu_hypercar", "lmu_lmp2"];

/// Carbon brakes (see `BrakeWindow`): by the class family, so the same for every source of the profile.
pub fn has_carbon_brakes(game: &str, car_class: &str) -> bool {
    CARBON_FAMILIES.contains(&family_for(game, car_class).0)
}

/// The text key for the screen that goes with a source of [`family_for`].
fn source_key_for(source: &str) -> (&'static str, Vec<String>) {
    for prefix in ["AMS2", "LMU", "RaceRoom"] {
        if let Some(class) = source.strip_prefix(prefix).and_then(|rest| rest.strip_prefix("-klasse ")) {
            return ("ui.carlo.src.game_class", vec![prefix.to_owned(), class.to_owned()]);
        }
    }
    match source {
        "algemeen (klasse onbekend)" | "algemeen (LMU-klasse onbekend)" => ("ui.carlo.src.generic_unknown_class", Vec::new()),
        "AC algemeen (geen opgeslagen setup)" => ("ui.carlo.src.ac_generic", Vec::new()),
        _ => ("ui.carlo.src.generic", Vec::new()),
    }
}

pub fn is_ams2(game: &str) -> bool {
    contains_ignore_case(game, "Automobilista") || eq_ignore_case(game, "AMS2")
}

pub fn is_race_room(game: &str) -> bool {
    contains_ignore_case(game, "RaceRoom") || eq_ignore_case(game, "R3E") || eq_ignore_case(game, "RR")
}

pub fn is_lmu(game: &str) -> bool {
    contains_ignore_case(game, "Le Mans") || eq_ignore_case(game, "LMU")
}

/// The original Assetto Corsa, whose setup files and classes this catalog reads.
pub fn is_ac(game: &str) -> bool {
    eq_ignore_case(game, "Assetto Corsa") || eq_ignore_case(game, "AC")
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::setup::text::tests::assert_lines;

    pub(crate) fn names<'a, T: std::fmt::Display + 'a>(items: impl IntoIterator<Item = &'a T>) -> String {
        items.into_iter().map(T::to_string).collect::<Vec<_>>().join(",")
    }

    /// Every class of the three tables, and what no table knows.
    const CASES: &[(&str, &str, bool, bool)] = &[
        ("Automobilista 2", "GT3", false, false),
        ("AMS2", "gt3_gen2", false, false),
        ("Automobilista 2", "F-Hitech_Gen2_HD", false, false),
        ("Automobilista 2", "F-Vee", true, true),
        ("Automobilista 2", "F-Vee_Gen2", false, false),
        ("Automobilista 2", "F-Ultimate_Gen2", false, false),
        ("Automobilista 2", "F-Classic_Gen1", false, false),
        ("Automobilista 2", "F-3", false, false),
        ("Automobilista 2", "GT1", false, false),
        ("Automobilista 2", "LMDh", false, false),
        ("Automobilista 2", "P1Gen2", false, false),
        ("Automobilista 2", "P1", false, false),
        ("Automobilista 2", "Group C", false, false),
        ("Automobilista 2", "StockCarV8_2024", false, false),
        ("Automobilista 2", "Group A", false, false),
        ("Automobilista 2", "Carrera Cup", false, false),
        ("Automobilista 2", "super trofeo", false, false),
        ("Automobilista 2", "G55Supercup", false, false),
        ("Automobilista 2", "SuperKart", false, false),
        ("Automobilista 2", "Kart125cc", false, false),
        ("Automobilista 2", "Hypercars", false, false),
        ("Automobilista 2", "RX", false, false),
        ("Automobilista 2", "Something new", false, false),
        ("Automobilista 2", "", false, true),
        ("Le Mans Ultimate", "Hypercar", false, false),
        ("LMU", "LMP2 (WEC)", false, false),
        ("Le Mans Ultimate", "LMP3", false, false),
        ("Le Mans Ultimate", "LMGT3", false, false),
        ("Le Mans Ultimate", "Safety", false, false),
        ("Assetto Corsa", "", false, false),
        ("AC", "street", true, false),
        ("Assetto Corsa Competizione", "GT3", false, false),
        ("Assetto Corsa EVO", "", false, false),
        ("RaceRoom Racing Experience", "GTR 3", false, false),
        ("RaceRoom Racing Experience", "FR X-22 Cup", false, false),
        ("RaceRoom Racing Experience", "Porsche 992 GT3 Cup", false, false),
        ("R3E", "DTM 2024", false, false),
        ("RR", "DTM 2016", false, false),
        ("RaceRoom Racing Experience", "DTM 1992", false, false),
        ("RaceRoom Racing Experience", "DTM Esports 2022", false, false),
        ("RaceRoom Racing Experience", "Touring Cars Cup", false, false),
        ("RaceRoom Racing Experience", "WTCR 2022", false, false),
        ("RaceRoom Racing Experience", "Group C", false, false),
        ("RaceRoom Racing Experience", "P1", false, false),
        ("RaceRoom Racing Experience", "P2", false, false),
        ("RaceRoom Racing Experience", "P3", false, false),
        ("RaceRoom Racing Experience", "Daytona Prototype DPi", false, false),
        ("RaceRoom Racing Experience", "GTO Classics", false, false),
        ("RaceRoom Racing Experience", "ADAC GT Masters 2021", false, false),
        ("RaceRoom Racing Experience", "GT2", false, false),
        ("RaceRoom Racing Experience", "GTE", false, false),
        ("RaceRoom Racing Experience", "KTM GTX", false, false),
        ("RaceRoom Racing Experience", "Volkswagen ID. R", false, false),
        ("RaceRoom Racing Experience", "Crosslé 90F", false, false),
        ("RaceRoom Racing Experience", "Tatuus F4", false, false),
        ("RaceRoom Racing Experience", "FR US Cup", false, false),
        ("RaceRoom Racing Experience", "Hypercars", false, false),
        ("RaceRoom Racing Experience", "Mercedes-AMG Motorsport 190E", false, false),
        ("RaceRoom Racing Experience", "RaceRoom Esports", false, false),
        ("RaceRoom Racing Experience", "Praga R1", false, false),
        ("RaceRoom Racing Experience", "Hillclimb Icons", false, false),
        ("RaceRoom Racing Experience", "Truck Racing", false, false),
        ("RaceRoom Racing Experience", "  ", false, false),
        ("RaceRoom Racing Experience", "Unheard of", false, false),
        ("BeamNG.drive", "", false, false),
        ("Richard Burns Rally", "WRC", true, true),
    ];

    #[test]
    fn the_class_tables_are_the_csharp_tables() {
        let ours: Vec<String> = CASES
            .iter()
            .map(|(game, class, abs, tc)| {
                let p = for_car(game, "car", class, None, *abs, *tc, None);
                format!(
                    "{game}|{class}: {} | {} [{}] | {} | carbon {}",
                    p.source,
                    p.source_key,
                    p.source_args.join(";"),
                    names(&p.adjustable),
                    has_carbon_brakes(game, class)
                )
            })
            .collect();
        assert_lines(&ours, "catalog");
    }

    // tools/setup-screen-test, check 5
    #[test]
    fn race_rooms_classes_get_a_family() {
        assert_eq!(for_class("RaceRoom Racing Experience", "BMW M4 GT3", "GTR 3").source_args, ["RaceRoom", "GTR 3"]);
        assert!(for_class("RaceRoom Racing Experience", "x", "FR X-22 Cup").has(FrontWing));
        assert!(!for_class("RaceRoom Racing Experience", "x", "Porsche 992 GT3 Cup").has(DiffPower));
        assert_eq!(race_room_family("FRX-22 Cup"), Some("formula_modern"));
        assert_eq!(race_room_family("DTM 2013"), Some("gt_classic"));
        assert_eq!(race_room_family("DTM 2020"), Some("gt_classic"));
        assert_eq!(race_room_family("DTM 2021"), Some("gt_modern"));
        assert_eq!(race_room_family("DTM 20211"), Some("touring"), "a year is four digits on their own");
        assert_eq!(race_room_family("p1"), None, "P1 and P2 by their exact name");
        assert_eq!(race_room_family(""), None);
    }

    #[test]
    fn a_setup_file_goes_before_the_class_table() {
        let mut from_file = CarSetupProfile {
            adjustable: [Camber, RearWing].into_iter().collect(),
            verified: true,
            source: "LMU-setupbestand".into(),
            source_key: "ui.carlo.src.setup_file".into(),
            source_args: vec!["LMU".into()],
            ..Default::default()
        };
        from_file.current.insert((RearWing, crate::setup::Axle::Rear), "P2".into());
        from_file.steps.insert((RearWing, crate::setup::Axle::Rear), 1);
        let p = for_car("Le Mans Ultimate", "Porsche 963", "Hypercar", Some(&from_file), true, false, None);
        assert_eq!((p.game.as_str(), p.car.as_str(), p.car_class.as_str()), ("Le Mans Ultimate", "Porsche 963", "Hypercar"));
        assert_eq!(names(&p.adjustable), "Camber,RearWing,Abs");
        assert!(p.verified && p.source == "LMU-setupbestand" && p.source_args == ["LMU"]);
        assert_eq!(p.current_value(RearWing, crate::setup::Axle::Rear), Some("P2"));
        assert_eq!(p.steps.get(&(RearWing, crate::setup::Axle::Rear)), Some(&1));
    }

    #[test]
    fn games_by_their_names() {
        assert!(is_ams2("Automobilista 2") && is_ams2("ams2") && !is_ams2("AMS"));
        assert!(is_race_room("RaceRoom Racing Experience") && is_race_room("r3e") && is_race_room("RR") && !is_race_room("R"));
        assert!(is_lmu("Le Mans Ultimate") && is_lmu("lmu") && !is_lmu("Le Man"));
        assert!(is_ac("assetto corsa") && is_ac("AC") && !is_ac("Assetto Corsa Competizione") && !is_ac("Assetto Corsa EVO"));
    }
}
