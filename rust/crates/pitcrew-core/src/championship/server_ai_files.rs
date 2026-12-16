//! Port of `Championship/ServerAiFiles.cs`.
//!
//! The AI drivers of the PitCrew AMS2 server as custom AI files (18 October 2026: "add these AI drivers to the online
//! races"). The dedicated server only fills the grid with AI and knows no names or skills; AMS2 takes those from
//! `UserData\CustomAIDrivers\<class>.xml` in the game folder, per livery. The admin page decides who drives which
//! livery in which class (server: routes/server_ai_routes.py), the app writes the files here.
//!
//! A file this module did not write (a championship's, the player's own) is never touched: ours start with
//! [`MARKER`]. A class that left the server's list loses its file again, but only ours.

use super::dotnet::{f4, is_white};
use super::driver_fields::{self, FieldKind};
use super::xml::{self, XmlElement};
use std::collections::HashMap;
use std::path::Path;

pub const MARKER: &str = "PitCrew server AI";

/// One driver in one livery: the name, the country, the livery and the skills by their XML name.
#[derive(Debug, Clone, PartialEq)]
pub struct Entry {
    pub name: String,
    pub country: String,
    pub livery_name: String,
    pub skills: HashMap<String, f64>,
}

/// What [`write`] did, per class.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct WriteResult {
    pub written: Vec<String>,
    pub unchanged: Vec<String>,
    pub kept_own: Vec<String>,
    pub removed: Vec<String>,
}

/// The XML AMS2 reads, with the marker comment first. An error when a name holds a character XML cannot (the C# throws
/// there).
pub fn xml(entries: &[Entry]) -> Result<String, String> {
    let mut root = XmlElement::new("custom_ai_drivers");
    root.add_comment(&format!(
        " {MARKER}: written by the PitCrew app from the PitCrew AMS2 server's list. Edited by hand? It is written again at the next start of PitCrew; remove this comment to keep your own file. "
    ));
    for e in entries {
        let mut d = XmlElement::new("driver").with_attribute("livery_name", &e.livery_name);
        if !is_white(&e.name) {
            d.add_text_element("name", &e.name);
        }
        if !is_white(&e.country) {
            d.add_text_element("country", &e.country);
        }
        for f in driver_fields::game_xml().iter().filter(|f| f.kind == FieldKind::Decimal) {
            let tag = f.xml.expect("a game field has a tag");
            if let Some(v) = e.skills.get(tag) {
                d.add_text_element(tag, &f4(*v));
            }
        }
        root.add(d);
    }
    xml::write_document(&root)
}

/// Writes one file per class into `dir` (CustomAIDrivers). A class name must be a plain file name. `classes` in the
/// order the lists of the result should have.
pub fn write(dir: &Path, classes: &[(String, Vec<Entry>)]) -> std::io::Result<WriteResult> {
    let mut result = WriteResult::default();
    std::fs::create_dir_all(dir)?;
    for (cls, entries) in classes {
        if entries.is_empty() || !safe_name(cls) {
            continue;
        }
        let path = dir.join(format!("{cls}.xml"));
        let text = xml(entries).map_err(|message| std::io::Error::new(std::io::ErrorKind::InvalidData, message))?;
        if path.is_file() {
            let old = read_text(&path)?;
            if !old.contains(MARKER) {
                result.kept_own.push(cls.clone());
                continue;
            }
            if old == text {
                result.unchanged.push(cls.clone());
                continue;
            }
        }
        let tmp = dir.join(format!("{cls}.xml.tmp"));
        std::fs::write(&tmp, &text)?;
        std::fs::rename(&tmp, &path)?;
        result.written.push(cls.clone());
    }
    // Ours, for a class the server no longer has: gone
    // By the exact name, as the C# dictionary: "gt3.xml" of ours is not the class "GT3"
    let wanted: Vec<&str> = classes.iter().filter(|(_, entries)| !entries.is_empty()).map(|(cls, _)| cls.as_str()).collect();
    for file in xml_files(dir)? {
        let Some(cls) = file.file_stem().map(|s| s.to_string_lossy().into_owned()) else {
            continue;
        };
        if wanted.contains(&cls.as_str()) {
            continue;
        }
        // A file that does not read or is held open stays
        if read_text(&file).is_ok_and(|text| text.contains(MARKER)) && std::fs::remove_file(&file).is_ok() {
            result.removed.push(cls);
        }
    }
    Ok(result)
}

/// The .xml files of a folder, by name (the C# takes them in the order of the file system).
pub(crate) fn xml_files(dir: &Path) -> std::io::Result<Vec<std::path::PathBuf>> {
    let mut files: Vec<std::path::PathBuf> = std::fs::read_dir(dir)?
        .filter_map(Result::ok)
        .map(|entry| entry.path())
        .filter(|path| path.is_file() && path.extension().is_some_and(|ext| if cfg!(windows) { ext.eq_ignore_ascii_case("xml") } else { ext == "xml" }))
        .collect();
    files.sort();
    Ok(files)
}

/// The text of a file, without a byte order mark (`File.ReadAllText`).
fn read_text(path: &Path) -> std::io::Result<String> {
    let bytes = std::fs::read(path)?;
    let text = String::from_utf8_lossy(&bytes);
    Ok(text.strip_prefix('\u{feff}').unwrap_or(&text).to_string())
}

/// The characters a file name cannot hold on this system (`Path.GetInvalidFileNameChars`).
pub(crate) fn is_invalid_file_name_char(c: char) -> bool {
    if cfg!(windows) {
        (c as u32) < 32 || matches!(c, '"' | '<' | '>' | '|' | ':' | '*' | '?' | '\\' | '/')
    } else {
        matches!(c, '\0' | '/')
    }
}

fn safe_name(cls: &str) -> bool {
    let length = cls.encode_utf16().count();
    (1..=64).contains(&length) && !cls.chars().any(is_invalid_file_name_char) && cls.trim() == cls && cls != "." && cls != ".."
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::json::NEW_LINE;
    use crate::championship::xml_service;

    fn entry(name: &str, livery: &str, skills: &[(&str, f64)]) -> Entry {
        Entry { name: name.into(), country: "NLD".into(), livery_name: livery.into(), skills: skills.iter().map(|(k, v)| (k.to_string(), *v)).collect() }
    }

    // The text is the C# program's (ServerAiFiles.Xml, .NET 10) for the same entries
    #[test]
    fn the_file_starts_with_the_marker_comment() {
        let entries = [
            entry("Jan & Co", "Livery #1", &[("race_skill", 0.62345), ("aggression", 0.00015), ("defending", 1.0), ("unknown", 3.0)]),
            Entry { name: " ".into(), country: String::new(), livery_name: "L2".into(), skills: HashMap::new() },
        ];
        let expected = [
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "<custom_ai_drivers>",
            "  <!-- PitCrew server AI: written by the PitCrew app from the PitCrew AMS2 server's list. Edited by hand? It is written again at the next start of PitCrew; remove this comment to keep your own file. -->",
            "  <driver livery_name=\"Livery #1\">",
            "    <name>Jan &amp; Co</name>",
            "    <country>NLD</country>",
            "    <race_skill>0.6234</race_skill>",
            "    <aggression>0.0001</aggression>",
            "    <defending>1.0000</defending>",
            "  </driver>",
            "  <driver livery_name=\"L2\" />",
            "</custom_ai_drivers>",
        ]
        .join(NEW_LINE);
        assert_eq!(xml(&entries).unwrap(), expected);
        // The game's importer reads it
        let drivers = xml_service::import_from_str(&expected, "x.xml").unwrap();
        assert_eq!((drivers.len(), drivers[0].name(), drivers[0].race_skill(), drivers[1].livery_name()), (2, "Jan & Co", 0.6234, "L2"));
        assert!(xml(&[entry("bad\u{1}name", "L", &[])]).is_err());
    }

    #[test]
    fn writes_ours_keeps_theirs_and_removes_what_left_the_list() {
        let dir = std::env::temp_dir().join(format!("pitcrew_rust_serverai_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let gt3 = vec![entry("A", "L1", &[("race_skill", 0.5)])];
        let gt4 = vec![entry("B", "L2", &[("race_skill", 0.6)])];
        let classes = vec![
            ("GT3".to_string(), gt3.clone()),
            ("GT4".to_string(), gt4.clone()),
            ("Empty".to_string(), Vec::new()),
            ("bad/name".to_string(), gt3.clone()),
            (" spaced".to_string(), gt3.clone()),
            ("..".to_string(), gt3.clone()),
        ];
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("GT4.xml"), "<custom_ai_drivers><!-- my own --></custom_ai_drivers>").unwrap();
        std::fs::write(dir.join("Mine.xml"), "<custom_ai_drivers/>").unwrap();
        std::fs::write(dir.join("Old.xml"), xml(&gt3).unwrap()).unwrap();
        std::fs::write(dir.join("Empty.xml"), xml(&gt3).unwrap()).unwrap();
        std::fs::write(dir.join("notes.txt"), MARKER).unwrap();

        let first = write(&dir, &classes).unwrap();
        assert_eq!(first, WriteResult { written: vec!["GT3".into()], unchanged: vec![], kept_own: vec!["GT4".into()], removed: vec!["Empty".into(), "Old".into()] });
        assert_eq!(std::fs::read_to_string(dir.join("GT3.xml")).unwrap(), xml(&gt3).unwrap());
        assert!(dir.join("Mine.xml").exists() && dir.join("notes.txt").exists() && !dir.join("GT3.xml.tmp").exists());
        assert!(std::fs::read_to_string(dir.join("GT4.xml")).unwrap().contains("my own"));

        let second = write(&dir, &classes).unwrap();
        assert_eq!(second, WriteResult { written: vec![], unchanged: vec!["GT3".into()], kept_own: vec!["GT4".into()], removed: vec![] });

        // Another driver in the class: written again; a file with a byte order mark still counts as ours
        std::fs::write(dir.join("GT3.xml"), format!("\u{feff}{}", xml(&gt3).unwrap())).unwrap();
        assert_eq!(write(&dir, &classes).unwrap().unchanged, ["GT3"]);
        let changed = vec![("GT3".to_string(), gt4)];
        assert_eq!(write(&dir, &changed).unwrap().written, ["GT3"]);
        assert_eq!(write(&dir, &[]).unwrap().removed, ["GT3"]);
        let bad = vec![("GT3".to_string(), vec![entry("bad\u{1}name", "L", &[])])];
        assert_eq!(write(&dir, &bad).unwrap_err().kind(), std::io::ErrorKind::InvalidData);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn a_class_name_must_be_a_plain_file_name() {
        assert!(safe_name("Group C") && safe_name("F-Vee_Gen2"));
        for bad in ["", ".", "..", " GT3", "GT3 ", "a/b", &"x".repeat(65)] {
            assert!(!safe_name(bad), "{bad:?}");
        }
        assert_eq!(safe_name("a:b"), !cfg!(windows));
    }
}
