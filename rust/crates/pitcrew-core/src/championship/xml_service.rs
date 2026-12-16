//! Port of `Championship/XmlService.cs`: the export to and the import from AMS2's custom AI format.
//!
//! The REAL AMS2 custom AI format, as documented by Reiza Studios itself ("Information for Customizing AI drivers in
//! AMS2", forum.reizastudios.com):
//!
//! ```xml
//! <custom_ai_drivers>
//!   <driver livery_name="Ministry Motorsport #51">
//!     <name>John Smith</name>
//!     <country>USA</country>
//!     <race_skill>0.75</race_skill>
//!     ...
//!   </driver>
//! </custom_ai_drivers>
//! ```
//!
//! Important: livery_name is an ATTRIBUTE on `<driver>`; all other fields are CHILD ELEMENTS. The file must be in
//! `UserData\CustomAIDrivers\` and be named exactly as the vehicle class (see `vehicle_classes`).

use super::dotnet::{clamp_f32, eq_ignore_case, f4, is_white, parse_float_invariant};
use super::driver_fields::{self, FieldKind};
use super::xml::{self, XmlElement};
use super::Driver;
use std::fmt;
use std::path::Path;

const ROOT_TAG: &str = "custom_ai_drivers";
const DRIVER_TAG: &str = "driver";

/// What went wrong with an AI file.
#[derive(Debug)]
pub enum AiXmlError {
    /// An invalid or unexpected XML format (`AiXmlFormatException`).
    Format(String),
    /// The file path is empty (`ArgumentException`).
    Argument(String),
    /// The file is not there (`FileNotFoundException`).
    NotFound(String),
    /// Reading or writing failed; passed on as it is.
    Io(std::io::Error),
}

impl fmt::Display for AiXmlError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            AiXmlError::Format(m) | AiXmlError::Argument(m) | AiXmlError::NotFound(m) => f.write_str(m),
            AiXmlError::Io(e) => e.fmt(f),
        }
    }
}

impl std::error::Error for AiXmlError {}

fn empty_path() -> AiXmlError {
    AiXmlError::Argument("Bestandspad mag niet leeg zijn.".to_string())
}

/// The file as text: the drivers in AMS2's format.
pub fn export_to_string(drivers: &[Driver]) -> Result<String, AiXmlError> {
    let mut root = XmlElement::new(ROOT_TAG);

    for d in drivers {
        // livery_name is an attribute; everything else comes from the field table.
        let mut driver_element = XmlElement::new(DRIVER_TAG).with_attribute("livery_name", d.livery_name());

        for f in driver_fields::game_xml() {
            let tag = f.xml.expect("a game field has a tag");
            match f.kind {
                FieldKind::Text => {
                    // name/country: only written when something is filled in.
                    let text = f.get_text(d);
                    if !is_white(text) {
                        driver_element.add_text_element(tag, text);
                    }
                }
                FieldKind::DecimalNullable => {
                    // Advanced fields: only written when set on purpose, so the game otherwise falls back on the
                    // original driver.
                    if let Some(value) = f.get_nullable_float(d) {
                        driver_element.add_text_element(tag, &f4(value as f64));
                    }
                }
                _ => driver_element.add_text_element(tag, &f4(f.get_float(d) as f64)), // Decimal: always a value.
            }
        }

        root.add(driver_element);
    }

    xml::write_document(&root)
        .map_err(|message| AiXmlError::Format(format!("Onverwachte fout bij het exporteren van de XML: {message}")))
}

/// Writes the drivers to `file_path`. First to a temporary file, moved only on success, in one step (no moment in
/// which the target file is missing). Without a byte order mark: AMS2 writes its own files without one, and those
/// three bytes in front are not visible but do stand before the XML declaration.
pub fn export(drivers: &[Driver], file_path: &Path) -> Result<(), AiXmlError> {
    if is_white(&file_path.to_string_lossy()) {
        return Err(empty_path());
    }

    let text = export_to_string(drivers)?;

    let mut temp_path = file_path.as_os_str().to_owned();
    temp_path.push(".tmp");
    std::fs::write(&temp_path, text).map_err(AiXmlError::Io)?;
    std::fs::rename(&temp_path, file_path).map_err(AiXmlError::Io)
}

/// Imports an existing AMS2 custom AI file. Fields that are not in the game file (career statistics, backstory) get
/// fresh default values: they are not part of the game's format and so cannot be read.
pub fn import(file_path: &Path) -> Result<Vec<Driver>, AiXmlError> {
    if is_white(&file_path.to_string_lossy()) {
        return Err(empty_path());
    }

    if !file_path.is_file() {
        return Err(AiXmlError::NotFound("Het geselecteerde XML-bestand kon niet worden gevonden.".to_string()));
    }

    let bytes = std::fs::read(file_path).map_err(AiXmlError::Io)?;
    let file_name = file_path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
    import_from_str(&String::from_utf8_lossy(&bytes), &file_name)
}

/// The drivers in the text of an AI file; `file_name` is only for the message when it is no XML.
pub fn import_from_str(text: &str, file_name: &str) -> Result<Vec<Driver>, AiXmlError> {
    let root = xml::parse_document(text)
        .map_err(|message| AiXmlError::Format(format!("Het bestand '{file_name}' is geen geldig XML-bestand:\n{message}")))?;

    if !eq_ignore_case(root.local_name(), ROOT_TAG) {
        return Err(AiXmlError::Format(format!(
            "Onverwacht XML-formaat: root-element '<{ROOT_TAG}>' niet gevonden. Gevonden root: '<{}>'.\n\n\
             Let op: sommige oudere/zelfgemaakte exports gebruiken per ongeluk '<custom_auto_input>' — dat is geen geldig AMS2-formaat.",
            root.local_name()
        )));
    }

    let mut result = Vec::new();
    let mut errors: Vec<String> = Vec::new();
    let mut index = 0;

    // Ids are deliberately NOT given here: the caller is the only authority on ids and renumbers the imported drivers
    // without clashes.
    for element in root.elements(DRIVER_TAG) {
        index += 1;
        match parse_driver(element) {
            Ok(driver) => result.push(driver),
            Err(message) => errors.push(format!("Coureur #{index}: {message}")),
        }
    }

    if !errors.is_empty() {
        return Err(AiXmlError::Format(format!("{} van de {index} coureur(s) konden niet worden ingelezen:\n{}", errors.len(), errors.join("\n"))));
    }

    Ok(result)
}

fn parse_driver(element: &XmlElement) -> Result<Driver, String> {
    let livery_name = element.attribute("livery_name").filter(|l| !is_white(l)).ok_or("Verplicht attribuut 'livery_name' ontbreekt of is leeg.")?;

    let mut driver = Driver::new();
    driver.set_livery_name(livery_name);

    for f in driver_fields::game_xml() {
        let tag = f.xml.expect("a game field has a tag");
        match f.kind {
            FieldKind::Text => f.set_text(&mut driver, &get_child_text(element, tag, f.import_text)),
            FieldKind::DecimalNullable => f.set_nullable_float(&mut driver, get_child_float_or_null(element, tag)?),
            _ => f.set_float(&mut driver, get_child_float(element, tag, f.import_default, f.import_clamp)?), // Decimal
        }
    }

    // Career fields do not exist in the game's format: fresh default values.
    driver.set_base_skill_level(driver.race_skill());
    driver.set_volatility(0.03);
    Ok(driver)
}

fn get_child_text(element: &XmlElement, tag_name: &str, default_value: &str) -> String {
    match element.element(tag_name).map(XmlElement::value) {
        Some(value) if !is_white(&value) => value,
        _ => default_value.to_string(),
    }
}

fn parse_number(tag_name: &str, value: &str) -> Result<f32, String> {
    parse_float_invariant(value).ok_or_else(|| format!("Element '<{tag_name}>' bevat geen geldig getal ('{value}')."))
}

fn get_child_float(element: &XmlElement, tag_name: &str, default_value: f32, clamp: bool) -> Result<f32, String> {
    let Some(child) = element.element(tag_name) else {
        return Ok(default_value);
    };

    let value = parse_number(tag_name, &child.value())?;

    Ok(if clamp { clamp_f32(value, 0.00, 1.00) } else { value })
}

fn get_child_float_or_null(element: &XmlElement, tag_name: &str) -> Result<Option<f32>, String> {
    let Some(child) = element.element(tag_name) else {
        return Ok(None);
    };

    parse_number(tag_name, &child.value()).map(Some)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::json::NEW_LINE;

    fn sample() -> Vec<Driver> {
        let mut first = Driver::new();
        first.set_name("Oliver Hartley");
        first.set_country("GBR");
        first.set_livery_name("AMR Vantage GT3 Evo #23 (IMSA 2024)");
        let values: [(&str, f32); 15] = [
            ("RaceSkill", 0.45122284),
            ("QualifyingSkill", 0.45122284),
            ("Aggression", 0.8975),
            ("Defending", 0.9485),
            ("Consistency", 0.4512),
            ("WetSkill", 0.4433),
            ("StartReactions", 0.4355),
            ("TyreManagement", 0.4944),
            ("Stamina", 0.4102),
            ("FuelManagement", 0.4643),
            ("BlueFlagConceding", 0.4030),
            ("WeatherTyreChanges", 0.4249),
            ("AvoidanceOfMistakes", 0.4512),
            ("AvoidanceOfForcedMistakes", 0.4603),
            ("VehicleReliability", 0.98),
        ];
        for (prop, value) in values {
            driver_fields::by_prop(prop).unwrap().set_float(&mut first, value);
        }
        let mut second = first.clone();
        second.set_name("A & B <\"x\"> 'y'");
        second.set_livery_name("Liv \"1\" & <2>\t'q'");
        second.set_country("");
        second.set_weight_scalar(Some(0.95));
        vec![first, second]
    }

    // The layout is the C# program's file (XmlExporter.Export, .NET 10) for the same two drivers
    #[test]
    fn exports_the_file_ams2_reads() {
        let expected = [
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "<custom_ai_drivers>",
            "  <driver livery_name=\"AMR Vantage GT3 Evo #23 (IMSA 2024)\">",
            "    <name>Oliver Hartley</name>",
            "    <country>GBR</country>",
            "    <race_skill>0.4512</race_skill>",
            "    <qualifying_skill>0.4512</qualifying_skill>",
            "    <aggression>0.8975</aggression>",
            "    <defending>0.9485</defending>",
            "    <consistency>0.4512</consistency>",
            "    <wet_skill>0.4433</wet_skill>",
            "    <start_reactions>0.4355</start_reactions>",
            "    <tyre_management>0.4944</tyre_management>",
            "    <stamina>0.4102</stamina>",
            "    <fuel_management>0.4643</fuel_management>",
            "    <blue_flag_conceding>0.4030</blue_flag_conceding>",
            "    <weather_tyre_changes>0.4249</weather_tyre_changes>",
            "    <avoidance_of_mistakes>0.4512</avoidance_of_mistakes>",
            "    <avoidance_of_forced_mistakes>0.4603</avoidance_of_forced_mistakes>",
            "    <vehicle_reliability>0.9800</vehicle_reliability>",
            "  </driver>",
            "  <driver livery_name=\"Liv &quot;1&quot; &amp; &lt;2&gt;&#x9;'q'\">",
            "    <name>A &amp; B &lt;\"x\"&gt; 'y'</name>",
            "    <race_skill>0.4512</race_skill>",
            "    <qualifying_skill>0.4512</qualifying_skill>",
            "    <aggression>0.8975</aggression>",
            "    <defending>0.9485</defending>",
            "    <consistency>0.4512</consistency>",
            "    <wet_skill>0.4433</wet_skill>",
            "    <start_reactions>0.4355</start_reactions>",
            "    <tyre_management>0.4944</tyre_management>",
            "    <stamina>0.4102</stamina>",
            "    <fuel_management>0.4643</fuel_management>",
            "    <blue_flag_conceding>0.4030</blue_flag_conceding>",
            "    <weather_tyre_changes>0.4249</weather_tyre_changes>",
            "    <avoidance_of_mistakes>0.4512</avoidance_of_mistakes>",
            "    <avoidance_of_forced_mistakes>0.4603</avoidance_of_forced_mistakes>",
            "    <vehicle_reliability>0.9800</vehicle_reliability>",
            "    <weight_scalar>0.9500</weight_scalar>",
            "  </driver>",
            "</custom_ai_drivers>",
        ]
        .join(NEW_LINE);
        assert_eq!(export_to_string(&sample()).unwrap(), expected);
        assert_eq!(export_to_string(&[]).unwrap(), format!("<?xml version=\"1.0\" encoding=\"utf-8\"?>{NEW_LINE}<custom_ai_drivers />"));
    }

    #[test]
    fn a_file_goes_out_and_comes_back() {
        let dir = std::env::temp_dir().join(format!("pitcrew_rust_xml_{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("GT3_Gen2.xml");
        export(&sample(), &path).unwrap();
        let bytes = std::fs::read(&path).unwrap();
        assert!(bytes.starts_with(b"<?xml"), "no byte order mark");
        assert!(!dir.join("GT3_Gen2.xml.tmp").exists());

        // What the C# reads back from its own file of these drivers
        let back = import(&path).unwrap();
        assert_eq!(back.len(), 2);
        assert_eq!((back[1].name(), back[1].livery_name(), back[1].country()), ("A & B <\"x\"> 'y'", "Liv \"1\" & <2>\t'q'", "NLD"));
        assert_eq!((back[0].race_skill(), back[0].base_skill_level(), back[1].weight_scalar(), back[0].weight_scalar()), (0.4512, 0.4512, Some(0.95), None));
        assert_eq!((back[0].id(), back[0].volatility(), back[0].current_morale(), back[0].title_role()), (0, 0.03, 1.0, ""));

        assert!(matches!(import(&dir.join("missing.xml")), Err(AiXmlError::NotFound(m)) if m == "Het geselecteerde XML-bestand kon niet worden gevonden."));
        assert!(matches!(import(Path::new(" ")), Err(AiXmlError::Argument(m)) if m == "Bestandspad mag niet leeg zijn."));
        assert!(matches!(export(&[], Path::new("")), Err(AiXmlError::Argument(_))));
        assert!(matches!(export(&[], &dir.join("no_such_folder").join("x.xml")), Err(AiXmlError::Io(_))));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    // The same odd file through the C# importer gave these drivers
    #[test]
    fn imports_what_others_wrote() {
        let text = "\u{feff}<?xml version='1.0'?>\n<!-- c -->\n<CUSTOM_AI_DRIVERS>\n <driver livery_name='A&amp;B'><name><![CDATA[C <D>]]> &#65;&#x42;</name>\
                    <race_skill> 1.5 </race_skill><vehicle_reliability>-0.25</vehicle_reliability><weight_scalar>2e0</weight_scalar><country/></driver>\n \
                    <other/><driver livery_name=\"Z\"><aggression>.5</aggression><name>  </name></driver></CUSTOM_AI_DRIVERS>";
        let odd = import_from_str(text, "odd.xml").unwrap();
        assert_eq!(odd.len(), 2);
        assert_eq!((odd[0].name(), odd[0].livery_name(), odd[0].country()), ("C <D> AB", "A&B", "NLD"));
        assert_eq!((odd[0].race_skill(), odd[0].vehicle_reliability(), odd[0].weight_scalar()), (1.0, -0.25, Some(1.1)));
        assert_eq!((odd[1].name(), odd[1].aggression(), odd[1].race_skill(), odd[1].fuel_management()), ("", 0.5, 0.8, 0.5));
        assert_eq!((odd[1].defending(), odd[1].stamina(), odd[1].vehicle_reliability(), odd[1].base_skill_level()), (0.5, 0.8, 0.9, 0.8));
    }

    // The messages are the C# ones (but for the XML parser's own sentence in the first)
    #[test]
    fn says_what_is_wrong_with_a_file() {
        let message = |text: &str| match import_from_str(text, "bad.xml") {
            Err(AiXmlError::Format(m)) => m,
            other => panic!("{other:?}"),
        };
        assert!(message("<custom_ai_drivers><driver>").starts_with("Het bestand 'bad.xml' is geen geldig XML-bestand:\n"));
        assert_eq!(
            message("<x/>"),
            "Onverwacht XML-formaat: root-element '<custom_ai_drivers>' niet gevonden. Gevonden root: '<x>'.\n\nLet op: sommige oudere/zelfgemaakte exports gebruiken per ongeluk '<custom_auto_input>' — dat is geen geldig AMS2-formaat."
        );
        assert_eq!(
            message("<custom_ai_drivers><driver livery_name=''/><driver livery_name='a'><race_skill>abc</race_skill></driver></custom_ai_drivers>"),
            "2 van de 2 coureur(s) konden niet worden ingelezen:\nCoureur #1: Verplicht attribuut 'livery_name' ontbreekt of is leeg.\nCoureur #2: Element '<race_skill>' bevat geen geldig getal ('abc')."
        );
        assert_eq!(
            message("<custom_ai_drivers><driver livery_name='a'><race_skill>inf</race_skill></driver></custom_ai_drivers>"),
            "1 van de 1 coureur(s) konden niet worden ingelezen:\nCoureur #1: Element '<race_skill>' bevat geen geldig getal ('inf')."
        );
        assert_eq!(
            message("<custom_ai_drivers><driver livery_name='a'><race_skill>Infinity</race_skill><stamina>NaN</stamina><aggression>1,5</aggression></driver></custom_ai_drivers>"),
            "1 van de 1 coureur(s) konden niet worden ingelezen:\nCoureur #1: Element '<aggression>' bevat geen geldig getal ('1,5')."
        );
        assert_eq!(import_from_str("<custom_ai_drivers/>", "x").unwrap().len(), 0);
        let nulls = message("<custom_ai_drivers><driver livery_name='a'><drag_scalar>x</drag_scalar></driver></custom_ai_drivers>");
        assert!(nulls.ends_with("Element '<drag_scalar>' bevat geen geldig getal ('x')."));
    }

    #[test]
    fn a_character_xml_cannot_hold_fails_the_export() {
        let mut d = Driver::new();
        d.set_name("bad\u{2}name");
        assert!(matches!(export_to_string(&[d]), Err(AiXmlError::Format(m)) if m.starts_with("Onverwachte fout bij het exporteren van de XML: ")));
    }
}
