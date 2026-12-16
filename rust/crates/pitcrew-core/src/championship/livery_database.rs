//! Port of `Championship/LiveryDatabase.cs`.
//!
//! Loads the REAL, verified AMS2 livery catalogue from `Data\ams2_liveries.psv`.
//!
//! Origin of that file: enum-gg/ams2-server-docs (a dump of Reiza's own dedicated server, AMS2 version 1.6.x), so no
//! guesswork but the actual, case-sensitive livery_name values per vehicle class.
//!
//! Format per line: `class_name|xml_name|livery_name|livery_id|display`. Lines that start with '#' are comments and
//! are skipped.

use super::data;
use super::dotnet::ignore_case_key;
use super::Driver;
use std::collections::HashMap;
use std::sync::OnceLock;

/// The liveries per class (the class name compared ignoring case).
#[derive(Debug, Default)]
pub struct LiveryCatalogue {
    by_class: HashMap<String, Vec<String>>,
}

impl LiveryCatalogue {
    pub fn parse(text: &str) -> Self {
        let mut by_class: HashMap<String, Vec<String>> = HashMap::new();
        for line in data::data_lines(text) {
            let parts: Vec<&str> = line.split('|').collect();
            if parts.len() < 3 {
                continue;
            }
            if parts[0] == "class_name" {
                continue; // header line
            }

            let class_name = parts[0].trim();
            let livery_name = parts[2].trim();
            if class_name.is_empty() || livery_name.is_empty() {
                continue;
            }

            let list = by_class.entry(ignore_case_key(class_name)).or_default();
            if !list.iter().any(|l| l == livery_name) {
                list.push(livery_name.to_string());
            }
        }
        Self { by_class }
    }

    pub fn has_liveries(&self, class_file_name: &str) -> bool {
        !self.get_liveries(class_file_name).is_empty()
    }

    pub fn get_liveries(&self, class_file_name: &str) -> &[String] {
        self.by_class.get(&ignore_case_key(class_file_name)).map_or(&[], Vec::as_slice)
    }
}

/// The catalogue next to the program, read once (see [`data`]). It stays empty when the file is missing; see
/// [`has_liveries`].
pub fn catalogue() -> &'static LiveryCatalogue {
    static CATALOGUE: OnceLock<LiveryCatalogue> = OnceLock::new();
    CATALOGUE.get_or_init(|| data::read_catalogue(data::LIVERIES_FILE).map(|text| LiveryCatalogue::parse(&text)).unwrap_or_default())
}

/// True when verified liveries are known for this class.
pub fn has_liveries(class_file_name: &str) -> bool {
    catalogue().has_liveries(class_file_name)
}

/// The verified liveries for this class, or an empty list when the class is not in the catalogue (because the data
/// file is missing, or the class is not in the source yet).
pub fn get_liveries(class_file_name: &str) -> &'static [String] {
    catalogue().get_liveries(class_file_name)
}

/// Gives every driver (in order) a verified livery, going round when there are more drivers than liveries. Does
/// nothing and returns false when no verified liveries are known for this class.
pub fn try_assign_liveries(class_file_name: &str, drivers: &mut [Driver]) -> bool {
    assign(get_liveries(class_file_name), drivers)
}

fn assign(liveries: &[String], drivers: &mut [Driver]) -> bool {
    if liveries.is_empty() {
        return false;
    }

    for (i, driver) in drivers.iter_mut().enumerate() {
        driver.set_livery_name(&liveries[i % liveries.len()]);
    }

    true
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::vehicle_classes;

    // The counts and names are what the C# reads from the same file
    #[test]
    fn the_catalogue_of_the_csharp_tree_loads() {
        let gt3 = get_liveries("GT3_Gen2");
        assert_eq!(gt3.len(), 48);
        assert_eq!((gt3[0].as_str(), gt3[47].as_str()), ("AMR Vantage GT3 Evo #23 (IMSA 2024)", "AMR Vantage GT3 Evo #999"));
        assert_eq!(get_liveries("gt3_gen2").len(), 48);
        assert!(has_liveries("KartRental") && !has_liveries("Nope") && get_liveries("Nope").is_empty());
        assert_eq!(vehicle_classes::ALL.iter().filter(|c| has_liveries(c.file_name)).count(), 109);
    }

    #[test]
    fn liveries_go_round_when_there_are_more_drivers() {
        let c = LiveryCatalogue::parse("class_name|xml_name|livery_name|livery_id|display\n# c\nA|a|One|1|x\nA|a|Two|2|x\nA|a|One|3|x\na|a|Three|4|x\nB|b||5|x\nshort|line\n");
        assert_eq!(c.get_liveries("A"), ["One", "Two", "Three"]);
        assert!(!c.has_liveries("B"));
        let mut drivers = vec![Driver::new(); 4];
        assert!(assign(c.get_liveries("a"), &mut drivers));
        let names: Vec<_> = drivers.iter().map(Driver::livery_name).collect();
        assert_eq!(names, ["One", "Two", "Three", "One"]);
        assert!(!assign(c.get_liveries("B"), &mut drivers));
        assert!(try_assign_liveries("GT4", &mut drivers) && !try_assign_liveries("Nope", &mut drivers));
    }
}
