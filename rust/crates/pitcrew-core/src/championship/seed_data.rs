//! Port of `Championship/SeedData.cs`.
//!
//! Starting grid of 30 fictional Dutch drivers, taken over from the earlier C++ prototype (drivers_data.h) and turned
//! into drivers. Used when a new championship starts as the default season grid. The livery name is a placeholder
//! ("Custom Livery #NN"): change it to a livery that really exists for the chosen vehicle class in AMS2.

use super::data::AI_ROSTERS_JSON;
use super::dotnet::{eq_ignore_case, ignore_case_key, is_white};
use super::Driver;
use serde::de::{MapAccess, Visitor};
use serde::Deserialize;
use std::sync::LazyLock;

/// The 30 drivers in the player's language: the same archetypes (skills) as the Dutch grid below, with names, roles
/// and stories from ai_rosters.json. "es-AR" is its own grid; a language without one ("es-MX") falls back to its base
/// language, anything else to English. October 2026: "we have 30 Dutch AI players, we need 30 for every language".
pub fn get_initial_drivers(language: Option<&str>) -> Vec<Driver> {
    let mut drivers = get_initial_dutch_drivers();
    let Some(roster) = find_roster(language) else {
        return drivers;
    };
    for (driver, entry) in drivers.iter_mut().zip(&roster.entries) {
        driver.set_name(&entry.name);
        driver.set_title_role(&entry.role);
        driver.set_backstory(&entry.story);
        driver.set_country(&roster.country);
    }
    drivers
}

/// The language a grid was made in, from its drivers' country ("NLD" -> "nl"); `None` when unknown.
pub fn language_of_country(country: Option<&str>) -> Option<&'static str> {
    let country = country.filter(|c| !c.is_empty())?;
    ROSTERS.iter().find(|r| eq_ignore_case(&r.country, country)).map(|r| r.language.as_str())
}

fn find_roster(language: Option<&str>) -> Option<&'static Roster> {
    let by_language = |lang: &str| {
        let key = ignore_case_key(lang);
        ROSTERS.iter().find(|r| ignore_case_key(&r.language) == key)
    };
    let lang = match language {
        Some(l) if !is_white(l) => l.trim(),
        _ => "en",
    };
    if let Some(exact) = by_language(lang) {
        return Some(exact);
    }
    if let Some(dash) = lang.find('-').filter(|d| *d > 0) {
        if let Some(basis) = by_language(&lang[..dash]) {
            return Some(basis);
        }
    }
    by_language("en")
}

#[derive(Debug)]
struct Roster {
    language: String,
    country: String,
    entries: Vec<RosterEntry>,
}

#[derive(Debug)]
struct RosterEntry {
    name: String,
    role: String,
    story: String,
}

/// The rosters in the order of the file (the first language with a country is that country's language).
static ROSTERS: LazyLock<Vec<Roster>> = LazyLock::new(|| load_rosters(AI_ROSTERS_JSON));

/// The file as a list of its properties in order: every language an object with "country" and "drivers"; anything
/// else ("_notes") is skipped. A file that does not read gives no rosters (the grid is then the Dutch one).
fn load_rosters(text: &str) -> Vec<Roster> {
    struct InOrder(Vec<(String, serde_json::Value)>);

    impl<'de> Deserialize<'de> for InOrder {
        fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
            struct Entries;
            impl<'de> Visitor<'de> for Entries {
                type Value = InOrder;

                fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                    f.write_str("an object of rosters per language")
                }

                fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<InOrder, M::Error> {
                    let mut entries = Vec::new();
                    while let Some(entry) = map.next_entry::<String, serde_json::Value>()? {
                        entries.push(entry);
                    }
                    Ok(InOrder(entries))
                }
            }
            deserializer.deserialize_map(Entries)
        }
    }

    let Ok(InOrder(languages)) = serde_json::from_str::<InOrder>(text.strip_prefix('\u{feff}').unwrap_or(text)) else {
        return Vec::new();
    };
    let mut result: Vec<Roster> = Vec::new();
    for (language, value) in languages {
        if !value.is_object() {
            continue; // "_notes"
        }
        let text_of = |v: &serde_json::Value, key: &str| v.get(key).map(|t| t.as_str().unwrap_or("").to_string());
        let (Some(country), Some(drivers)) = (text_of(&value, "country"), value.get("drivers").and_then(|d| d.as_array())) else {
            return result; // as the C#: the rosters read so far stay
        };
        let mut entries = Vec::with_capacity(drivers.len());
        for d in drivers {
            let (Some(name), Some(role), Some(story)) = (text_of(d, "name"), text_of(d, "role"), text_of(d, "story")) else {
                return result;
            };
            entries.push(RosterEntry { name, role, story });
        }
        // The same language twice: the last one counts, in the place of the first
        let key = ignore_case_key(&language);
        match result.iter_mut().find(|r| ignore_case_key(&r.language) == key) {
            Some(existing) => {
                existing.country = country;
                existing.entries = entries;
            }
            None => result.push(Roster { language, country, entries }),
        }
    }
    result
}

struct Seed {
    id: i32,
    name: &'static str,
    title_role: &'static str,
    backstory: &'static str,
    /// base_skill_level, volatility, race_skill, qualifying_skill, aggression, defending, stamina, consistency,
    /// start_reactions, wet_skill, tyre_management, fuel_management, blue_flag_conceding, weather_tyre_changes,
    /// avoidance_of_mistakes, avoidance_of_forced_mistakes, vehicle_reliability
    values: [f32; 17],
}

/// The Dutch grid, in four groups: 1-5 the top class and title candidates, 6-15 the challengers and specialists,
/// 16-25 the midfield, 26-30 the back of the field and pay drivers.
#[rustfmt::skip]
static SEEDS: [Seed; 30] = [
    Seed { id: 1, name: "Lars van der Berg", title_role: "De Veteraan",
        backstory: "38 jaar. Buitengewoon ervaren, extreem constant onder alle omstandigheden en een rots in de branding.",
        values: [0.93, 0.015, 0.93, 0.92, 0.82, 0.90, 0.94, 0.96, 0.88, 0.94, 0.92, 0.91, 0.85, 0.95, 0.95, 0.93, 0.98] },
    Seed { id: 2, name: "Milan de Jong", title_role: "Het Ruwe Talent",
        backstory: "20 jaar. Razendsnel in de kwalificatie en agressief bij het inhalen, maar maakt onder druk af en toe een fout.",
        values: [0.94, 0.065, 0.94, 0.97, 0.95, 0.84, 0.88, 0.82, 0.92, 0.86, 0.83, 0.82, 0.80, 0.85, 0.80, 0.78, 0.92] },
    Seed { id: 3, name: "Sven Bakker", title_role: "Het Kanon",
        backstory: "Beroemd om zijn compromisloze inhaalacties. Maximale agressie, laat zich niet zomaar voorbijrijden.",
        values: [0.90, 0.040, 0.90, 0.89, 0.98, 0.96, 0.89, 0.85, 0.91, 0.87, 0.84, 0.83, 0.78, 0.88, 0.82, 0.81, 0.90] },
    Seed { id: 4, name: "Jasper Hoogendoorn", title_role: "Kwalificatie-Koning",
        backstory: "Perst er op verse banden altijd een bizarre ronde uit, maar worstelt in de race soms met zware brandstof.",
        values: [0.91, 0.045, 0.88, 0.96, 0.86, 0.85, 0.81, 0.86, 0.89, 0.85, 0.82, 0.81, 0.85, 0.87, 0.88, 0.86, 0.93] },
    Seed { id: 5, name: "Niek Lindeman", title_role: "De Tacticus",
        backstory: "Rijdt puur op verstand. Spaart banden en brandstof als geen ander en slaat genadeloos toe tijdens pitstops.",
        values: [0.89, 0.020, 0.89, 0.87, 0.78, 0.88, 0.93, 0.94, 0.85, 0.89, 0.98, 0.97, 0.90, 0.96, 0.93, 0.92, 0.96] },
    Seed { id: 6, name: "Bram van Leeuwen", title_role: "Regenspecialist",
        backstory: "Gemiddeld op een droge baan, maar verandert in een onverslaanbare meester zodra het begint te regenen.",
        values: [0.86, 0.035, 0.85, 0.84, 0.83, 0.85, 0.87, 0.86, 0.84, 0.99, 0.85, 0.86, 0.85, 0.98, 0.87, 0.86, 0.91] },
    Seed { id: 7, name: "Ruben 's-Gravenmade", title_role: "De Simracer",
        backstory: "Overgestapt uit de e-sports. Rijdt chirurgisch strakke en constante lijnen, maar zoekt nog naar vertrouwen in fysieke duels.",
        values: [0.88, 0.035, 0.88, 0.90, 0.76, 0.78, 0.90, 0.96, 0.88, 0.85, 0.89, 0.88, 0.88, 0.89, 0.92, 0.88, 0.94] },
    Seed { id: 8, name: "Luuk Zonneveld", title_role: "Rookie van het Jaar",
        backstory: "Wild en onvoorspelbaar. Kan op een goede dag zomaar naar het podium rijden, maar kent ook diepe dalen.",
        values: [0.84, 0.075, 0.85, 0.87, 0.91, 0.80, 0.82, 0.76, 0.80, 0.81, 0.79, 0.80, 0.82, 0.81, 0.75, 0.74, 0.89] },
    Seed { id: 9, name: "Stijn Meijer", title_role: "Mr. Consistency",
        backstory: "Valt zelden op in de samenvattingen, maar finisht dankzij nul fouten vrijwel elke race solide in de punten.",
        values: [0.86, 0.010, 0.86, 0.85, 0.79, 0.87, 0.91, 0.97, 0.86, 0.86, 0.88, 0.88, 0.90, 0.90, 0.97, 0.95, 0.96] },
    Seed { id: 10, name: "Floris van Dieren", title_role: "Pechvogel",
        backstory: "Snel genoeg voor de top 5, maar wordt met regelmaat achtervolgd door mechanische pech en vreemde incidenten.",
        values: [0.87, 0.050, 0.87, 0.88, 0.85, 0.84, 0.86, 0.83, 0.87, 0.85, 0.83, 0.84, 0.82, 0.84, 0.81, 0.80, 0.72] },
    Seed { id: 11, name: "Thijs Visser", title_role: "Middenveld Strijder",
        backstory: "Geeft geen millimeter ruimte op de baan. IJzersterk in verdedigen; hard tegen hard maar eerlijk.",
        values: [0.85, 0.035, 0.85, 0.84, 0.88, 0.95, 0.86, 0.85, 0.86, 0.84, 0.83, 0.83, 0.80, 0.85, 0.86, 0.85, 0.91] },
    Seed { id: 12, name: "Niels Kuipers", title_role: "Endurance Specialist",
        backstory: "Hoe langer de race duurt, hoe sneller hij wordt. Buitengewoon fysieke conditie en bliksemsnelle startreacties.",
        values: [0.86, 0.020, 0.86, 0.84, 0.82, 0.86, 0.98, 0.91, 0.96, 0.86, 0.90, 0.89, 0.87, 0.88, 0.91, 0.90, 0.95] },
    Seed { id: 13, name: "Joost de Ruiter", title_role: "Koude Kikker",
        backstory: "Laat zich door niets of niemand gek maken. Ongevoelig voor druk van achteren en behoudt altijd de rust.",
        values: [0.85, 0.015, 0.85, 0.84, 0.80, 0.92, 0.89, 0.93, 0.85, 0.86, 0.87, 0.87, 0.88, 0.89, 0.93, 0.91, 0.94] },
    Seed { id: 14, name: "Koen Wessels", title_role: "Bandenfluisteraar",
        backstory: "Rijdt extreem vloeiend. Zorgt steevast dat zijn banden 5 ronden langer meegaan dan bij de directe concurrentie.",
        values: [0.85, 0.030, 0.85, 0.83, 0.79, 0.84, 0.87, 0.90, 0.83, 0.85, 0.99, 0.92, 0.86, 0.91, 0.90, 0.89, 0.93] },
    Seed { id: 15, name: "Martijn Evers", title_role: "Street Circuit Specialist",
        backstory: "Excelleert op krappe banen waar muren dichtbij staan. Nul angst voor de opvangrail en uiterst precies.",
        values: [0.84, 0.055, 0.84, 0.87, 0.89, 0.86, 0.84, 0.82, 0.85, 0.83, 0.82, 0.81, 0.83, 0.84, 0.88, 0.86, 0.90] },
    Seed { id: 16, name: "Gijs van Amstel", title_role: "Korte Banen Specialist",
        backstory: "IJzersterk op technische, korte circuits. Hanteert een hele directe stuurstijl.",
        values: [0.83, 0.030, 0.83, 0.84, 0.82, 0.83, 0.84, 0.85, 0.83, 0.82, 0.83, 0.84, 0.85, 0.84, 0.85, 0.84, 0.90] },
    Seed { id: 17, name: "Bas Hendriks", title_role: "Clean Air Specialist",
        backstory: "Vliegt zodra hij vrije baan voor zich heeft, maar verliest veel ritme wanneer hij vastzit in het verkeer.",
        values: [0.83, 0.040, 0.83, 0.86, 0.78, 0.77, 0.83, 0.86, 0.84, 0.82, 0.83, 0.83, 0.86, 0.84, 0.86, 0.83, 0.91] },
    Seed { id: 18, name: "Wouter Bos", title_role: "Kartkampioen",
        backstory: "Oud-kartkampioen. Pakt bij de start steevast 2 of 3 posities dankzij razendsnelle reacties, maar zakt later wat weg.",
        values: [0.82, 0.035, 0.82, 0.83, 0.86, 0.82, 0.78, 0.81, 0.97, 0.82, 0.80, 0.80, 0.82, 0.83, 0.83, 0.81, 0.89] },
    Seed { id: 19, name: "Timon Klaassen", title_role: "De Analist",
        backstory: "Extreem bezig met afstellingen en data. Kent een wisselvallig seizoen omdat hij soms te veel blijft zoeken.",
        values: [0.82, 0.050, 0.82, 0.84, 0.80, 0.81, 0.83, 0.80, 0.81, 0.83, 0.85, 0.86, 0.85, 0.86, 0.82, 0.81, 0.90] },
    Seed { id: 20, name: "Rens Mulder", title_role: "Stugge Verdediger",
        backstory: "Moeilijk voorbij te steken. Neemt soms te veel risico met verdedigen en krijgt af en toe een straf.",
        values: [0.81, 0.035, 0.81, 0.80, 0.89, 0.94, 0.82, 0.81, 0.82, 0.80, 0.81, 0.80, 0.75, 0.81, 0.80, 0.79, 0.88] },
    Seed { id: 21, name: "Daan Schipper", title_role: "Omzichtige Overlever",
        backstory: "Houdt zijn auto altijd heel. Blijft bewust uit het gedrang in bocht 1 en profiteert van de uitvallers voor hem.",
        values: [0.81, 0.020, 0.81, 0.80, 0.75, 0.82, 0.84, 0.89, 0.81, 0.82, 0.84, 0.84, 0.91, 0.86, 0.93, 0.91, 0.95] },
    Seed { id: 22, name: "Kester de Wit", title_role: "Mentaal Gevoelig",
        backstory: "Enorm snel als het meezit, maar een enkele crash of tegenslag kost hem drie races aan zelfvertrouwen.",
        values: [0.83, 0.080, 0.83, 0.85, 0.82, 0.78, 0.76, 0.74, 0.83, 0.80, 0.81, 0.80, 0.83, 0.81, 0.74, 0.72, 0.87] },
    Seed { id: 23, name: "Olav Hermans", title_role: "Oude Stempel",
        backstory: "Rijdt puur op gevoel zonder al te veel data. Neiging tot verremmen bij het ingaan van de bocht.",
        values: [0.80, 0.040, 0.80, 0.79, 0.85, 0.83, 0.80, 0.79, 0.80, 0.81, 0.79, 0.78, 0.81, 0.80, 0.78, 0.76, 0.86] },
    Seed { id: 24, name: "Joris Veenstra", title_role: "Sprint Specialist",
        backstory: "Kwalificeert verrassend goed en vecht fel in de openingsronden, maar verliest gaandeweg de race tempo.",
        values: [0.81, 0.040, 0.80, 0.85, 0.84, 0.83, 0.75, 0.78, 0.84, 0.80, 0.78, 0.77, 0.82, 0.81, 0.81, 0.80, 0.88] },
    Seed { id: 25, name: "Pim van Schaik", title_role: "Behoedzame Stoïcijn",
        backstory: "Neemt geen enkel onnodig risico. Vrijwel altijd schadevrij over de finish, al mist hij daardoor soms de aansluiting.",
        values: [0.80, 0.015, 0.80, 0.79, 0.72, 0.82, 0.83, 0.90, 0.80, 0.81, 0.83, 0.83, 0.92, 0.85, 0.94, 0.92, 0.96] },
    Seed { id: 26, name: "Robin Groen", title_role: "De Pay-Driver",
        backstory: "Binnengekomen dankzij royale sponsorgelden. Wisselt verrassend snelle sectoren af met knullige spinpartijen.",
        values: [0.79, 0.085, 0.79, 0.81, 0.83, 0.75, 0.74, 0.70, 0.78, 0.76, 0.75, 0.74, 0.80, 0.78, 0.71, 0.69, 0.85] },
    Seed { id: 27, name: "Quint van Dijk", title_role: "De Benjamin",
        backstory: "18 jaar en de jongste van het veld. Buitengewoon leergierig en wordt met elke race een fractie sneller.",
        values: [0.78, 0.060, 0.78, 0.80, 0.81, 0.76, 0.77, 0.76, 0.80, 0.77, 0.76, 0.75, 0.84, 0.79, 0.76, 0.75, 0.88] },
    Seed { id: 28, name: "Stef Blok", title_role: "Dienstbare Veteraan",
        backstory: "Ervaren achterhoedrijder. Zeer hoffelijk bij blauwe vlaggen; verstoort het gevecht aan de kop van het veld nooit.",
        values: [0.79, 0.020, 0.79, 0.78, 0.72, 0.80, 0.81, 0.85, 0.79, 0.80, 0.80, 0.81, 0.98, 0.83, 0.87, 0.86, 0.92] },
    Seed { id: 29, name: "Maarten Kool", title_role: "Stille Kracht",
        backstory: "Zelden op de radar van de tv-camera's, maar pakt door crashes voor hem af en toe verrassend een puntje mee.",
        values: [0.78, 0.030, 0.78, 0.77, 0.74, 0.79, 0.80, 0.82, 0.78, 0.79, 0.80, 0.80, 0.88, 0.81, 0.84, 0.83, 0.90] },
    Seed { id: 30, name: "Arjan Timmermans", title_role: "Wildcard Hekkensluiter",
        backstory: "Hekkensluiter op een droge baan, maar toont af en toe geniale ingevingen op een kletsnatte baan.",
        values: [0.77, 0.065, 0.77, 0.76, 0.82, 0.76, 0.76, 0.72, 0.77, 0.92, 0.76, 0.75, 0.82, 0.90, 0.73, 0.71, 0.86] },
];

pub fn get_initial_dutch_drivers() -> Vec<Driver> {
    SEEDS
        .iter()
        .map(|s| {
            let v = &s.values;
            let mut d = Driver::new();
            d.set_id(s.id);
            d.set_name(s.name);
            d.set_country("NLD");
            d.set_livery_name(&format!("Custom Livery #{:02}", s.id));
            d.set_title_role(s.title_role);
            d.set_backstory(s.backstory);
            d.set_base_skill_level(v[0]);
            d.set_volatility(v[1]);
            d.set_race_skill(v[2]);
            d.set_qualifying_skill(v[3]);
            d.set_aggression(v[4]);
            d.set_defending(v[5]);
            d.set_stamina(v[6]);
            d.set_consistency(v[7]);
            d.set_start_reactions(v[8]);
            d.set_wet_skill(v[9]);
            d.set_tyre_management(v[10]);
            d.set_fuel_management(v[11]);
            d.set_blue_flag_conceding(v[12]);
            d.set_weather_tyre_changes(v[13]);
            d.set_avoidance_of_mistakes(v[14]);
            d.set_avoidance_of_forced_mistakes(v[15]);
            d.set_vehicle_reliability(v[16]);
            d
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::dotnet::letters_and_digits_lower;
    use std::collections::HashSet;

    #[test]
    fn the_dutch_grid() {
        let d = get_initial_dutch_drivers();
        assert_eq!(d.len(), 30);
        let lars = &d[0];
        assert_eq!((lars.id(), lars.name(), lars.country(), lars.livery_name(), lars.title_role()), (1, "Lars van der Berg", "NLD", "Custom Livery #01", "De Veteraan"));
        assert_eq!((lars.base_skill_level(), lars.volatility(), lars.race_skill(), lars.qualifying_skill(), lars.aggression(), lars.defending()), (0.93, 0.015, 0.93, 0.92, 0.82, 0.90));
        assert_eq!((lars.stamina(), lars.consistency(), lars.start_reactions(), lars.wet_skill(), lars.tyre_management(), lars.fuel_management()), (0.94, 0.96, 0.88, 0.94, 0.92, 0.91));
        assert_eq!((lars.blue_flag_conceding(), lars.weather_tyre_changes(), lars.avoidance_of_mistakes(), lars.avoidance_of_forced_mistakes(), lars.vehicle_reliability()), (0.85, 0.95, 0.95, 0.93, 0.98));
        let arjan = &d[29];
        assert_eq!((arjan.id(), arjan.name(), arjan.livery_name(), arjan.wet_skill(), arjan.vehicle_reliability()), (30, "Arjan Timmermans", "Custom Livery #30", 0.92, 0.86));
        assert_eq!(d[6].name(), "Ruben 's-Gravenmade");
        assert_eq!(d[9].vehicle_reliability(), 0.72);
    }

    // The first driver and country per language: what the C# gives
    #[test]
    fn a_roster_per_language_with_fallbacks() {
        let first = |language: Option<&str>| {
            let d = get_initial_drivers(language);
            format!("{}/{}", d[0].name(), d[0].country())
        };
        let expected = [
            ("nl", "Lars van der Berg/NLD"),
            ("en", "Oliver Hartley/GBR"),
            ("de", "Lukas Brenner/DEU"),
            ("fr", "Julien Marchand/FRA"),
            ("es", "Javier Montero/ESP"),
            ("es-AR", "Martín Echeverría/ARG"),
            ("es-MX", "Javier Montero/ESP"),
            ("it", "Marco Bellandi/ITA"),
            ("pl", "Tomasz Wójcik/POL"),
            ("ko", "Kim Do-hyun/KOR"),
            ("ru", "Dmitri Sokolov/RUS"),
            ("pt", "Ricardo Albuquerque/BRA"),
            ("ja", "Kaito Mizuno/JPN"),
            ("ja-JP", "Kaito Mizuno/JPN"),
            ("JA", "Kaito Mizuno/JPN"),
            ("xx", "Oliver Hartley/GBR"),
            (" ", "Oliver Hartley/GBR"),
        ];
        for (language, driver) in expected {
            assert_eq!(first(Some(language)), driver, "{language}");
        }
        assert_eq!(first(None), "Oliver Hartley/GBR");
        // Only the name, role, story and country differ: the skills are the archetype's
        let german = get_initial_drivers(Some("de"));
        let dutch = get_initial_dutch_drivers();
        assert!(german.iter().zip(&dutch).all(|(g, n)| g.race_skill() == n.race_skill() && g.id() == n.id() && g.livery_name() == n.livery_name()));
        assert!(german[0].title_role() != dutch[0].title_role() && !german[0].backstory().is_empty());
    }

    #[test]
    fn the_language_of_a_country() {
        assert_eq!(language_of_country(Some("NLD")), Some("nl"));
        assert_eq!(language_of_country(Some("esp")), Some("es"));
        assert_eq!(language_of_country(Some("ARG")), Some("es-AR"));
        assert_eq!(language_of_country(Some("JPN")), Some("ja"));
        assert_eq!(language_of_country(Some("XXX")), None);
        assert_eq!(language_of_country(Some("")), None);
        assert_eq!(language_of_country(None), None);
    }

    // tools/champ-sim "Rosters": names the game can carry and tell apart
    #[test]
    fn every_roster_has_thirty_names_the_game_can_tell_apart() {
        for lang in ["nl", "en", "de", "fr", "es", "es-AR", "it", "pl", "ko", "ru", "pt", "ja"] {
            let drivers = get_initial_drivers(Some(lang));
            let keys: HashSet<String> = drivers.iter().map(|d| letters_and_digits_lower(d.name())).collect();
            let ids: HashSet<i32> = drivers.iter().map(Driver::id).collect();
            assert_eq!((drivers.len(), keys.len(), ids.len()), (30, 30, 30), "{lang}");
            assert!(keys.iter().all(|k| !k.is_empty()), "{lang}");
            // AMS2's name field holds 63 bytes
            assert!(drivers.iter().all(|d| d.name().len() <= 63), "{lang}");
        }
        let japanese = get_initial_drivers(Some("ja-JP"));
        assert!(japanese.len() == 30 && japanese[0].name() == "Kaito Mizuno" && japanese.iter().all(|d| d.country() == "JPN"));
    }

    #[test]
    fn a_broken_roster_file_gives_none() {
        assert!(load_rosters("not json").is_empty());
        assert!(load_rosters(r#"{"nl":{"country":"NLD"}}"#).is_empty());
        let rosters = load_rosters(r#"{"_notes":"x","b":{"country":"BBB","drivers":[{"name":"N","role":"R","story":"S"}]},"a":{"country":"AAA","drivers":[]}}"#);
        assert_eq!(rosters.iter().map(|r| r.language.as_str()).collect::<Vec<_>>(), ["b", "a"]);
        assert_eq!((rosters[0].entries[0].name.as_str(), rosters[0].entries[0].role.as_str(), rosters[0].entries[0].story.as_str()), ("N", "R", "S"));
    }
}
