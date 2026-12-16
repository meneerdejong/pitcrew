//! Port of `Championship/AssettoCorsaGrid.cs`.
//!
//! A Content Manager custom Race Grids preset, using its public SaveableData contract: gro-ove/actools,
//! AcManager.Controls/ViewModels/RaceGridViewModel.cs and RaceGridMode.cs. The game's current race and the AMS2
//! championship remain independent of this export.

use super::dotnet::{cmp_ignore_case, eq_ignore_case, is_white, round2};
use super::json;
use super::server_ai_files::is_invalid_file_name_char;
use super::Driver;
use std::fmt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AssettoCorsaGridCar {
    pub id: String,
    pub display_name: String,
    pub skin_ids: Vec<String>,
}

/// The name, wherever a list shows the car as text.
impl fmt::Display for AssettoCorsaGridCar {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.display_name)
    }
}

/// Why a grid could not be made or written.
#[derive(Debug)]
pub enum GridError {
    /// What was passed in does not make a grid (`ArgumentException`); the text is the C# message.
    Argument(&'static str),
    Io(std::io::Error),
}

impl fmt::Display for GridError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            GridError::Argument(message) => f.write_str(message),
            GridError::Io(e) => e.fmt(f),
        }
    }
}

impl std::error::Error for GridError {}

/// Where Content Manager keeps PitCrew's race grid presets: under the local application data of the user
/// (`%LOCALAPPDATA%` on Windows; `$XDG_DATA_HOME` or `~/.local/share` elsewhere, as .NET has it).
pub fn default_preset_directory() -> PathBuf {
    let base = if cfg!(windows) {
        std::env::var_os("LOCALAPPDATA").map(PathBuf::from)
    } else {
        std::env::var_os("XDG_DATA_HOME")
            .filter(|v| !v.is_empty())
            .map(PathBuf::from)
            .or_else(|| std::env::var_os("HOME").map(|home| PathBuf::from(home).join(".local").join("share")))
    };
    base.unwrap_or_default().join("AcTools Content Manager").join("Presets").join("Race Grids").join("PitCrew")
}

/// Only installed cars with at least one actual skin can be put on the grid.
///
/// The name comes from the car's `ui\ui_car.json` through `AcContentNames.NameIn`. Kunos' own ui_car.json is no valid
/// JSON (a tab in the description): that reader still finds the name, so the grid shows "Tatuus FA01" and not
/// "tatuusfa1". A broken file does not make an installed car unusable: without a name the id is shown.
pub fn read_cars(game_directory: &Path) -> Vec<AssettoCorsaGridCar> {
    read_cars_with(game_directory, &crate::shared_memory::ac_content_names::name_in)
}

/// [`read_cars`] with the reader of a car's name passed in (for a test, or another source of names).
pub fn read_cars_with(game_directory: &Path, name_in: &dyn Fn(&Path) -> Option<String>) -> Vec<AssettoCorsaGridCar> {
    let directory = game_directory.join("content").join("cars");
    let Ok(entries) = std::fs::read_dir(&directory) else {
        return Vec::new();
    };
    let mut cars = Vec::new();
    for path in entries.filter_map(Result::ok).map(|e| e.path()).filter(|p| p.is_dir()) {
        let Some(id) = path.file_name().map(|n| n.to_string_lossy().into_owned()).filter(|id| valid_id(id)) else {
            continue;
        };
        // A mod may be removed while the list is being read; other installed cars remain selectable.
        let Ok(skin_entries) = std::fs::read_dir(path.join("skins")) else {
            continue;
        };
        let mut skins: Vec<String> = skin_entries
            .filter_map(Result::ok)
            .filter(|e| e.path().is_dir())
            .map(|e| e.file_name().to_string_lossy().into_owned())
            .filter(|s| valid_id(s))
            .collect();
        skins.sort_by(|a, b| cmp_ignore_case(a, b).then_with(|| a.cmp(b)));
        if skins.is_empty() {
            continue;
        }
        let name = name_in(&path.join("ui").join("ui_car.json")).unwrap_or_else(|| id.clone());
        cars.push(AssettoCorsaGridCar { id, display_name: name, skin_ids: skins });
    }
    // By name as a person reads it (the C# sorts by the rules of the user's language; here by the lower-case text)
    cars.sort_by(|a, b| a.display_name.to_lowercase().cmp(&b.display_name.to_lowercase()).then_with(|| a.id.cmp(&b.id)));
    cars
}

#[derive(serde::Serialize)]
#[serde(rename_all = "PascalCase")]
struct Preset<'a> {
    mode_id: &'static str,
    car_ids: Vec<&'a str>,
    names: Vec<&'a str>,
    nationalities: Vec<&'a str>,
    skin_ids: Vec<&'a str>,
    ai_levels: Vec<f64>,
    ai_aggressions: Vec<f64>,
    opponents_number: usize,
    starting_position: usize,
    ai_level: f64,
    ai_level_min: f64,
    ai_aggression: f64,
    ai_aggression_min: f64,
    ai_level_arrange_random: i32,
    // CM's file-open importer identifies a race grid by this key, even when its value is false.
    ai_level_arrange_reverse: bool,
    ai_aggression_arrange_random: i32,
    ai_aggression_arrange_reverse: bool,
    shuffle_candidates: bool,
}

pub fn serialize(field: &[Driver], car: &AssettoCorsaGridCar) -> Result<String, GridError> {
    if !valid_id(&car.id) || car.skin_ids.is_empty() || car.skin_ids.iter().any(|s| !valid_id(s)) {
        return Err(GridError::Argument("The selected AC car needs a valid id and installed skins."));
    }
    let mut drivers: Vec<&Driver> = field.iter().collect();
    drivers.sort_by_key(|d| d.id());
    if drivers.is_empty() || drivers.iter().any(|d| is_white(d.name())) {
        return Err(GridError::Argument("An AC grid needs named drivers."));
    }

    // AC/CM's normal opponent range is 70..100; map the full PitCrew 0..1 scale into it, instead of letting CM clamp
    // every beginner to the same minimum. Aggression is 0..100.
    let levels: Vec<f64> = drivers.iter().map(|d| round2(70.0 + 30.0 * unit(d.race_skill()))).collect();
    let aggressions: Vec<f64> = drivers.iter().map(|d| round2(100.0 * unit(d.aggression()))).collect();
    let max = |values: &[f64]| values.iter().copied().fold(f64::MIN, f64::max);
    let min = |values: &[f64]| values.iter().copied().fold(f64::MAX, f64::min);
    Ok(json::to_string_indented(&Preset {
        mode_id: "custom",
        car_ids: drivers.iter().map(|_| car.id.as_str()).collect(),
        names: drivers.iter().map(|d| d.name()).collect(),
        nationalities: drivers.iter().map(|d| nationality(d.country())).collect(),
        skin_ids: (0..drivers.len()).map(|i| car.skin_ids[i % car.skin_ids.len()].as_str()).collect(),
        ai_level: max(&levels),
        ai_level_min: min(&levels),
        ai_aggression: max(&aggressions),
        ai_aggression_min: min(&aggressions),
        ai_levels: levels,
        ai_aggressions: aggressions,
        opponents_number: drivers.len(),
        starting_position: drivers.len() + 1,
        ai_level_arrange_random: 0,
        ai_level_arrange_reverse: false,
        ai_aggression_arrange_random: 0,
        ai_aggression_arrange_reverse: false,
        shuffle_candidates: false,
    }))
}

/// Write a complete preset atomically, retaining the previous version beside it.
pub fn export(drivers: &[Driver], car: &AssettoCorsaGridCar, path: &Path) -> Result<(), GridError> {
    static COUNTER: AtomicU64 = AtomicU64::new(0);

    let text = serialize(drivers, car)?;
    let path = std::path::absolute(path).map_err(GridError::Io)?;
    if !path.extension().is_some_and(|ext| eq_ignore_case(&ext.to_string_lossy(), "cmpreset")) {
        return Err(GridError::Argument("A Content Manager preset must use .cmpreset."));
    }
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent).map_err(GridError::Io)?;
    }
    // A name of its own for the temporary file (the C# uses a GUID)
    let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_nanos());
    let unique = format!("{:08x}{:024x}{:04x}", std::process::id(), nanos & ((1u128 << 96) - 1), COUNTER.fetch_add(1, Ordering::Relaxed) & 0xffff);
    let with_suffix = |suffix: &str| {
        let mut name = path.as_os_str().to_owned();
        name.push(suffix);
        PathBuf::from(name)
    };
    let temporary = with_suffix(&format!(".{unique}.tmp"));
    let written = (|| {
        std::fs::write(&temporary, &text)?;
        if path.is_file() {
            std::fs::copy(&path, with_suffix(".bak"))?;
        }
        std::fs::rename(&temporary, &path)
    })();
    if temporary.is_file() {
        let _ = std::fs::remove_file(&temporary);
    }
    written.map_err(GridError::Io)
}

fn valid_id(id: &str) -> bool {
    !is_white(id) && id != "." && id != ".." && !id.chars().any(|c| is_invalid_file_name_char(c) || matches!(c, '/' | '\\' | '\r' | '\n'))
}

fn unit(value: f32) -> f64 {
    if value.is_finite() {
        (value as f64).clamp(0.0, 1.0)
    } else {
        0.0
    }
}

/// The English name of the country with this three-letter code; the code itself when it is none.
fn nationality(country: &str) -> &str {
    REGIONS.iter().find(|(code, _)| eq_ignore_case(code, country)).map_or(country, |(_, name)| name)
}

/// Three-letter ISO region code and English name. The C# asks .NET's culture data (the first culture whose region has
/// the code); this is that answer for every region, from .NET 10 on Windows 11 (November 2026). There is no culture
/// data here to ask.
#[rustfmt::skip]
static REGIONS: [(&str, &str); 244] = [
    ("ABW", "Aruba"),
    ("AFG", "Afghanistan"),
    ("AGO", "Angola"),
    ("AIA", "Anguilla"),
    ("ALA", "Åland Islands"),
    ("ALB", "Albania"),
    ("AND", "Andorra"),
    ("ARE", "United Arab Emirates"),
    ("ARG", "Argentina"),
    ("ARM", "Armenia"),
    ("ASM", "American Samoa"),
    ("ATG", "Antigua & Barbuda"),
    ("AUS", "Australia"),
    ("AUT", "Austria"),
    ("AZE", "Azerbaijan"),
    ("BDI", "Burundi"),
    ("BEL", "Belgium"),
    ("BEN", "Benin"),
    ("BES", "Bonaire, Sint Eustatius and Saba"),
    ("BFA", "Burkina Faso"),
    ("BGD", "Bangladesh"),
    ("BGR", "Bulgaria"),
    ("BHR", "Bahrain"),
    ("BHS", "Bahamas"),
    ("BIH", "Bosnia & Herzegovina"),
    ("BLM", "St. Barthélemy"),
    ("BLR", "Belarus"),
    ("BLZ", "Belize"),
    ("BMU", "Bermuda"),
    ("BOL", "Bolivia"),
    ("BRA", "Brazil"),
    ("BRB", "Barbados"),
    ("BRN", "Brunei"),
    ("BTN", "Bhutan"),
    ("BWA", "Botswana"),
    ("CAF", "Central African Republic"),
    ("CAN", "Canada"),
    ("CCK", "Cocos (Keeling) Islands"),
    ("CHE", "Switzerland"),
    ("CHL", "Chile"),
    ("CHN", "China"),
    ("CIV", "Côte d’Ivoire"),
    ("CMR", "Cameroon"),
    ("COD", "Congo (DRC)"),
    ("COG", "Congo"),
    ("COK", "Cook Islands"),
    ("COL", "Colombia"),
    ("COM", "Comoros"),
    ("CPV", "Cabo Verde"),
    ("CRI", "Costa Rica"),
    ("CUB", "Cuba"),
    ("CUW", "Curaçao"),
    ("CXR", "Christmas Island"),
    ("CYM", "Cayman Islands"),
    ("CYP", "Cyprus"),
    ("CZE", "Czechia"),
    ("DEU", "Germany"),
    ("DJI", "Djibouti"),
    ("DMA", "Dominica"),
    ("DNK", "Denmark"),
    ("DOM", "Dominican Republic"),
    ("DZA", "Algeria"),
    ("ECU", "Ecuador"),
    ("EGY", "Egypt"),
    ("ERI", "Eritrea"),
    ("ESP", "Spain"),
    ("EST", "Estonia"),
    ("ETH", "Ethiopia"),
    ("FIN", "Finland"),
    ("FJI", "Fiji"),
    ("FLK", "Falkland Islands"),
    ("FRA", "France"),
    ("FRO", "Faroe Islands"),
    ("FSM", "Micronesia"),
    ("GAB", "Gabon"),
    ("GBR", "United Kingdom"),
    ("GEO", "Georgia"),
    ("GGY", "Guernsey"),
    ("GHA", "Ghana"),
    ("GIB", "Gibraltar"),
    ("GIN", "Guinea"),
    ("GLP", "Guadeloupe"),
    ("GMB", "Gambia"),
    ("GNB", "Guinea-Bissau"),
    ("GNQ", "Equatorial Guinea"),
    ("GRC", "Greece"),
    ("GRD", "Grenada"),
    ("GRL", "Greenland"),
    ("GTM", "Guatemala"),
    ("GUF", "French Guiana"),
    ("GUM", "Guam"),
    ("GUY", "Guyana"),
    ("HKG", "Hong Kong SAR"),
    ("HND", "Honduras"),
    ("HRV", "Croatia"),
    ("HTI", "Haiti"),
    ("HUN", "Hungary"),
    ("IDN", "Indonesia"),
    ("IMN", "Isle of Man"),
    ("IND", "India"),
    ("IOT", "British Indian Ocean Territory"),
    ("IRL", "Ireland"),
    ("IRN", "Iran"),
    ("IRQ", "Iraq"),
    ("ISL", "Iceland"),
    ("ISR", "Israel"),
    ("ITA", "Italy"),
    ("JAM", "Jamaica"),
    ("JEY", "Jersey"),
    ("JOR", "Jordan"),
    ("JPN", "Japan"),
    ("KAZ", "Kazakhstan"),
    ("KEN", "Kenya"),
    ("KGZ", "Kyrgyzstan"),
    ("KHM", "Cambodia"),
    ("KIR", "Kiribati"),
    ("KNA", "St. Kitts & Nevis"),
    ("KOR", "Korea"),
    ("KWT", "Kuwait"),
    ("LAO", "Laos"),
    ("LBN", "Lebanon"),
    ("LBR", "Liberia"),
    ("LBY", "Libya"),
    ("LCA", "St. Lucia"),
    ("LIE", "Liechtenstein"),
    ("LKA", "Sri Lanka"),
    ("LSO", "Lesotho"),
    ("LTU", "Lithuania"),
    ("LUX", "Luxembourg"),
    ("LVA", "Latvia"),
    ("MAC", "Macao SAR"),
    ("MAF", "St. Martin"),
    ("MAR", "Morocco"),
    ("MCO", "Monaco"),
    ("MDA", "Moldova"),
    ("MDG", "Madagascar"),
    ("MDV", "Maldives"),
    ("MEX", "Mexico"),
    ("MHL", "Marshall Islands"),
    ("MKD", "North Macedonia"),
    ("MLI", "Mali"),
    ("MLT", "Malta"),
    ("MMR", "Myanmar"),
    ("MNE", "Montenegro"),
    ("MNG", "Mongolia"),
    ("MNP", "Northern Mariana Islands"),
    ("MOZ", "Mozambique"),
    ("MRT", "Mauritania"),
    ("MSR", "Montserrat"),
    ("MTQ", "Martinique"),
    ("MUS", "Mauritius"),
    ("MWI", "Malawi"),
    ("MYS", "Malaysia"),
    ("MYT", "Mayotte"),
    ("NAM", "Namibia"),
    ("NCL", "New Caledonia"),
    ("NER", "Niger"),
    ("NFK", "Norfolk Island"),
    ("NGA", "Nigeria"),
    ("NIC", "Nicaragua"),
    ("NIU", "Niue"),
    ("NLD", "Netherlands"),
    ("NOR", "Norway"),
    ("NPL", "Nepal"),
    ("NRU", "Nauru"),
    ("NZL", "New Zealand"),
    ("OMN", "Oman"),
    ("PAK", "Pakistan"),
    ("PAN", "Panama"),
    ("PCN", "Pitcairn Islands"),
    ("PER", "Peru"),
    ("PHL", "Philippines"),
    ("PLW", "Palau"),
    ("PNG", "Papua New Guinea"),
    ("POL", "Poland"),
    ("PRI", "Puerto Rico"),
    ("PRK", "North Korea"),
    ("PRT", "Portugal"),
    ("PRY", "Paraguay"),
    ("PSE", "Palestinian Authority"),
    ("PYF", "French Polynesia"),
    ("QAT", "Qatar"),
    ("REU", "Réunion"),
    ("ROU", "Romania"),
    ("RUS", "Russia"),
    ("RWA", "Rwanda"),
    ("SAU", "Saudi Arabia"),
    ("SDN", "Sudan"),
    ("SEN", "Senegal"),
    ("SGP", "Singapore"),
    ("SHN", "St Helena, Ascension, Tristan da Cunha"),
    ("SJM", "Svalbard & Jan Mayen"),
    ("SLB", "Solomon Islands"),
    ("SLE", "Sierra Leone"),
    ("SLV", "El Salvador"),
    ("SMR", "San Marino"),
    ("SOM", "Somalia"),
    ("SPM", "St. Pierre & Miquelon"),
    ("SRB", "Serbia"),
    ("SSD", "South Sudan"),
    ("STP", "São Tomé & Príncipe"),
    ("SUR", "Suriname"),
    ("SVK", "Slovakia"),
    ("SVN", "Slovenia"),
    ("SWE", "Sweden"),
    ("SWZ", "Eswatini"),
    ("SXM", "Sint Maarten"),
    ("SYC", "Seychelles"),
    ("SYR", "Syria"),
    ("TCA", "Turks & Caicos Islands"),
    ("TCD", "Chad"),
    ("TGO", "Togo"),
    ("THA", "Thailand"),
    ("TJK", "Tajikistan"),
    ("TKL", "Tokelau"),
    ("TKM", "Turkmenistan"),
    ("TLS", "Timor-Leste"),
    ("TON", "Tonga"),
    ("TTO", "Trinidad & Tobago"),
    ("TUN", "Tunisia"),
    ("TUR", "Türkiye"),
    ("TUV", "Tuvalu"),
    ("TWN", "Taiwan"),
    ("TZA", "Tanzania"),
    ("UGA", "Uganda"),
    ("UKR", "Ukraine"),
    ("UMI", "U.S. Outlying Islands"),
    ("URY", "Uruguay"),
    ("USA", "United States"),
    ("UZB", "Uzbekistan"),
    ("VAT", "Vatican City"),
    ("VCT", "St. Vincent & Grenadines"),
    ("VEN", "Venezuela"),
    ("VGB", "British Virgin Islands"),
    ("VIR", "U.S. Virgin Islands"),
    ("VNM", "Vietnam"),
    ("VUT", "Vanuatu"),
    ("WLF", "Wallis & Futuna"),
    ("WSM", "Samoa"),
    ("XKK", "Kosovo"),
    ("YEM", "Yemen"),
    ("ZAF", "South Africa"),
    ("ZMB", "Zambia"),
    ("ZWE", "Zimbabwe"),
];

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::json::NEW_LINE;

    fn car() -> AssettoCorsaGridCar {
        AssettoCorsaGridCar { id: "tatuusfa1".into(), display_name: "Tatuus FA01".into(), skin_ids: vec!["a_red".into(), "b_blue".into()] }
    }

    fn field() -> Vec<Driver> {
        // Out of order on purpose: the grid goes by id
        [(3, "José O'Neil", "ZZZ", 0.5412229, 0.9046199), (1, "Oliver Hartley", "GBR", 0.45122284, 0.8930679), (2, "Callum Price", "deu", 0.5412229, 0.8174769)]
            .into_iter()
            .map(|(id, name, country, skill, aggression)| {
                let mut d = Driver::new();
                d.set_id(id);
                d.set_name(name);
                d.set_country(country);
                d.set_race_skill(skill);
                d.set_aggression(aggression);
                d
            })
            .collect()
    }

    // The file is the C# program's (AssettoCorsaGrid.Serialize, .NET 10) for the same three drivers and car
    #[test]
    fn the_preset_is_the_one_the_csharp_writes() {
        let expected = [
            "{",
            "  \"ModeId\": \"custom\",",
            "  \"CarIds\": [",
            "    \"tatuusfa1\",",
            "    \"tatuusfa1\",",
            "    \"tatuusfa1\"",
            "  ],",
            "  \"Names\": [",
            "    \"Oliver Hartley\",",
            "    \"Callum Price\",",
            "    \"Jos\\u00E9 O\\u0027Neil\"",
            "  ],",
            "  \"Nationalities\": [",
            "    \"United Kingdom\",",
            "    \"Germany\",",
            "    \"ZZZ\"",
            "  ],",
            "  \"SkinIds\": [",
            "    \"a_red\",",
            "    \"b_blue\",",
            "    \"a_red\"",
            "  ],",
            "  \"AiLevels\": [",
            "    83.54,",
            "    86.24,",
            "    86.24",
            "  ],",
            "  \"AiAggressions\": [",
            "    89.31,",
            "    81.75,",
            "    90.46",
            "  ],",
            "  \"OpponentsNumber\": 3,",
            "  \"StartingPosition\": 4,",
            "  \"AiLevel\": 86.24,",
            "  \"AiLevelMin\": 83.54,",
            "  \"AiAggression\": 90.46,",
            "  \"AiAggressionMin\": 81.75,",
            "  \"AiLevelArrangeRandom\": 0,",
            "  \"AiLevelArrangeReverse\": false,",
            "  \"AiAggressionArrangeRandom\": 0,",
            "  \"AiAggressionArrangeReverse\": false,",
            "  \"ShuffleCandidates\": false",
            "}",
        ]
        .join(NEW_LINE);
        assert_eq!(serialize(&field(), &car()).unwrap(), expected);
    }

    #[test]
    fn a_grid_needs_a_car_with_skins_and_named_drivers() {
        let message = |result: Result<String, GridError>| result.unwrap_err().to_string();
        assert_eq!(message(serialize(&[], &car())), "An AC grid needs named drivers.");
        let mut nameless = field();
        nameless[0].set_name(" ");
        assert_eq!(message(serialize(&nameless, &car())), "An AC grid needs named drivers.");
        for bad in [
            AssettoCorsaGridCar { skin_ids: vec![], ..car() },
            AssettoCorsaGridCar { id: "..".into(), ..car() },
            AssettoCorsaGridCar { id: "a/b".into(), ..car() },
            AssettoCorsaGridCar { skin_ids: vec!["ok".into(), " ".into()], ..car() },
        ] {
            assert_eq!(message(serialize(&field(), &bad)), "The selected AC car needs a valid id and installed skins.");
        }
        assert_eq!(car().to_string(), "Tatuus FA01");
    }

    #[test]
    fn skills_map_onto_content_managers_ranges() {
        assert_eq!((unit(0.5), unit(-1.0), unit(2.0), unit(f32::NAN), unit(f32::INFINITY)), (0.5, 0.0, 1.0, 0.0, 0.0));
        let mut slow = Driver::new();
        slow.set_race_skill(0.0);
        slow.set_aggression(1.0);
        let text = serialize(&[slow], &car()).unwrap();
        assert!(text.contains("\"AiLevel\": 70,") && text.contains("\"AiAggression\": 100,") && text.contains("\"StartingPosition\": 2,"), "{text}");
        assert_eq!((nationality("NLD"), nationality("nld"), nationality("JPN"), nationality("Mars"), nationality("")), ("Netherlands", "Netherlands", "Japan", "Mars", ""));
        assert_eq!((REGIONS[0], REGIONS[243]), (("ABW", "Aruba"), ("ZWE", "Zimbabwe")));
    }

    // ── tools/ac-grid-test: every roster as a grid Content Manager takes ──
    #[test]
    fn every_roster_makes_a_grid_content_manager_reads() {
        use crate::championship::{ChampionshipEngine, DotNetRandom};
        let car = AssettoCorsaGridCar { id: "test_gt3".into(), display_name: "Test GT3".into(), skin_ids: vec!["01_red".into(), "02_blue".into()] };
        for language in ["nl", "en", "de", "fr", "es", "es-AR", "it", "pl", "ko", "ru", "pt", "ja"] {
            let drivers = ChampionshipEngine::generate_field(Some(language), 24, 5, &mut DotNetRandom::new(42));
            let serialized = serialize(&drivers, &car).unwrap();
            // CM's file-open importer uses this literal key to tell a race grid; it only reads the list in custom mode
            assert!(serialized.contains("\"AiLevelArrangeReverse\":"), "{language}");
            let data: serde_json::Value = serde_json::from_str(&serialized).unwrap();
            assert!(data["AiLevelArrangeReverse"] == false && data["AiAggressionArrangeReverse"] == false && data["ModeId"] == "custom", "{language}");
            let texts = |key: &str| data[key].as_array().unwrap().iter().map(|x| x.as_str().unwrap().to_string()).collect::<Vec<_>>();
            let numbers = |key: &str| data[key].as_array().unwrap().iter().map(|x| x.as_f64().unwrap()).collect::<Vec<_>>();
            assert!(data["OpponentsNumber"] == 24 && texts("CarIds").len() == 24 && texts("CarIds").iter().all(|x| x == "test_gt3"), "{language}");
            assert_eq!(texts("Names"), drivers.iter().map(|d| d.name().to_string()).collect::<Vec<_>>(), "{language} keeps the exact names");
            assert!(texts("Nationalities").iter().all(|x| !x.trim().is_empty() && x != drivers[0].country()), "{language}: full country names");
            assert!(texts("SkinIds").iter().all(|x| car.skin_ids.contains(x)), "{language} does not invent skins");
            let levels = numbers("AiLevels");
            assert!(levels.iter().all(|x| (70.0..=100.0).contains(x)) && levels.iter().any(|x| *x != levels[0]), "{language}");
            assert!(numbers("AiAggressions").iter().all(|x| (0.0..=100.0).contains(x)), "{language}");
        }
    }

    // ── tools/ac-grid-test: the file on disk ──
    #[test]
    fn the_grid_goes_by_driver_id_and_a_refused_export_leaves_the_preset() {
        let car = AssettoCorsaGridCar { id: "test_gt3".into(), display_name: "Test GT3".into(), skin_ids: vec!["01_red".into()] };
        let driver = |id, name: &str, country: &str, value: f32| {
            let mut d = Driver::new();
            d.set_id(id);
            d.set_name(name);
            d.set_country(country);
            d.set_race_skill(value);
            d.set_aggression(value);
            d
        };
        let mut field = vec![driver(2, "Zoë van Dijk", "NLD", 1.0), driver(1, "José Ruiz", "ESP", 0.0)];
        let dir = std::env::temp_dir().join(format!("pitcrew_rust_acgrid2_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let path = dir.join("Presets").join("Race Grids").join("PitCrew.cmpreset");
        export(&field, &car, &path).unwrap();
        let original = std::fs::read_to_string(&path).unwrap();
        let saved: serde_json::Value = serde_json::from_str(&original).unwrap();
        assert_eq!(saved["Names"][0], "José Ruiz", "stable by driver id, independent of standings");
        assert_eq!((saved["AiLevels"][0].as_f64(), saved["AiLevels"][1].as_f64()), (Some(70.0), Some(100.0)), "the full skill range");

        field[0].set_race_skill(0.6);
        export(&field, &car, &path).unwrap();
        let current = std::fs::read_to_string(&path).unwrap();
        assert!(std::fs::read_to_string(dir.join("Presets").join("Race Grids").join("PitCrew.cmpreset.bak")).unwrap() == original && current != original);

        let invalid = AssettoCorsaGridCar { id: "../other".into(), display_name: "Invalid".into(), skin_ids: vec!["01_red".into()] };
        assert!(matches!(export(&field, &invalid, &path), Err(GridError::Argument(_))));
        assert!(matches!(export(&[], &car, &path), Err(GridError::Argument(_))));
        assert_eq!(std::fs::read_to_string(&path).unwrap(), current, "a refused replacement leaves the working preset intact");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn export_writes_whole_files_and_keeps_the_one_before() {
        let dir = std::env::temp_dir().join(format!("pitcrew_rust_acgrid_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let path = dir.join("Presets").join("season.CMPRESET");
        export(&field(), &car(), &path).unwrap();
        let first = std::fs::read_to_string(&path).unwrap();
        assert_eq!(first, serialize(&field(), &car()).unwrap());
        assert!(!dir.join("Presets").join("season.CMPRESET.bak").exists());

        let mut other = field();
        other.truncate(2);
        export(&other, &car(), &path).unwrap();
        assert_eq!(std::fs::read_to_string(dir.join("Presets").join("season.CMPRESET.bak")).unwrap(), first);
        assert!(std::fs::read_to_string(&path).unwrap().contains("\"OpponentsNumber\": 2,"));
        let left: Vec<String> = std::fs::read_dir(dir.join("Presets")).unwrap().map(|e| e.unwrap().file_name().to_string_lossy().into_owned()).collect();
        assert_eq!(left.len(), 2, "no temporary file stays behind: {left:?}");

        assert_eq!(export(&field(), &car(), &dir.join("grid.json")).unwrap_err().to_string(), "A Content Manager preset must use .cmpreset.");
        assert!(matches!(export(&[], &car(), &path), Err(GridError::Argument(_))));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn installed_cars_with_skins_are_read() {
        let game = std::env::temp_dir().join(format!("pitcrew_rust_accars_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&game);
        let cars = game.join("content").join("cars");
        for (car, skins) in [("tatuusfa1", &["b_blue", "A_red", "c"][..]), ("no_skins", &[][..]), ("zonda", &["x"][..]), ("abarth500", &["one"][..])] {
            std::fs::create_dir_all(cars.join(car).join("skins")).unwrap();
            for skin in skins {
                std::fs::create_dir_all(cars.join(car).join("skins").join(skin)).unwrap();
            }
        }
        std::fs::create_dir_all(cars.join("no_skin_folder")).unwrap();
        std::fs::write(cars.join("tatuusfa1").join("skins").join("readme.txt"), "not a skin").unwrap();
        std::fs::write(cars.join("a_file.txt"), "not a car").unwrap();

        let name_in = |path: &Path| {
            assert!(path.ends_with(Path::new("ui").join("ui_car.json")));
            if path.to_string_lossy().contains("tatuusfa1") {
                Some("Tatuus FA01".to_string())
            } else if path.to_string_lossy().contains("zonda") {
                Some("pagani Zonda".to_string())
            } else {
                None
            }
        };
        let read = read_cars_with(&game, &name_in);
        let summary: Vec<(&str, &str, Vec<&str>)> = read.iter().map(|c| (c.id.as_str(), c.display_name.as_str(), c.skin_ids.iter().map(String::as_str).collect())).collect();
        assert_eq!(summary, [
            ("abarth500", "abarth500", vec!["one"]),
            ("zonda", "pagani Zonda", vec!["x"]),
            ("tatuusfa1", "Tatuus FA01", vec!["A_red", "b_blue", "c"]),
        ]);
        assert!(read_cars_with(&game.join("nowhere"), &name_in).is_empty());

        // The C# call, `ReadCars(gameDirectory)`: the names come from the cars' own ui_car.json, also one with a tab
        // in its description (no valid JSON, as Kunos' own).
        std::fs::create_dir_all(cars.join("tatuusfa1").join("ui")).unwrap();
        std::fs::write(cars.join("tatuusfa1").join("ui").join("ui_car.json"), "{\n\t\"name\": \"Tatuus FA01\",\n\t\"description\": \"a\tb\"\n}").unwrap();
        let named: Vec<(String, String)> = read_cars(&game).into_iter().map(|c| (c.id, c.display_name)).collect();
        let pair = |id: &str, name: &str| (id.to_string(), name.to_string());
        assert_eq!(named, [pair("abarth500", "abarth500"), pair("tatuusfa1", "Tatuus FA01"), pair("zonda", "zonda")]);
        std::fs::remove_dir_all(&game).unwrap();

        let presets = default_preset_directory();
        assert!(presets.ends_with(Path::new("AcTools Content Manager").join("Presets").join("Race Grids").join("PitCrew")));
    }
}
