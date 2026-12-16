//! Port of `Championship/TrackDatabase.cs`.
//!
//! Loads the track catalogue from `Data\ams2_tracks.psv` (source: enum-gg/ams2-server-docs tracks.json, the same
//! public, verified source as the livery catalogue). Only for the season calendar: the track name is not exported to
//! the game, so a difference breaks nothing in AMS2 itself.

use super::data;
use super::dotnet::{eq_ignore_case, ignore_case_key, is_white, letters_and_digits_lower};
use std::collections::HashMap;
use std::fmt;
use std::sync::OnceLock;

/// One AMS2 track layout. `key` is the internal name as AMS2 uses it; `display` is a readable form of it (no separate
/// source, see `Data\ams2_tracks.psv`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TrackVariation {
    pub key: String,
    pub display: String,
    pub grid_size: i32,
}

impl fmt::Display for TrackVariation {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.display)
    }
}

/// The catalogue with its indexes.
#[derive(Debug, Default)]
pub struct TrackCatalogue {
    all: Vec<TrackVariation>,
    by_key: HashMap<String, usize>,
    // Normalised key -> tracks. A list, because two keys can fall together after normalising; then the match is not
    // unambiguous and nothing is chosen.
    by_normalised: HashMap<String, Vec<usize>>,
}

/// Place names as AMS2 puts them in shared memory, next to the name the catalogue knows the track by.
///
/// The catalogue comes from Reiza's own server data and uses the formal name there; shared memory reports the short
/// one. A track missing here is therefore not necessarily absent: look first whether it is in `Data\ams2_tracks.psv`
/// under another name. A new one shows up as ChampTrackUnmatched in the log.
const LOCATION_ALIASES: [(&str, &str); 1] = [
    // Shared memory reports "Barcelona"; the catalogue knows the circuit as Circuit de Catalunya.
    ("Barcelona", "Circuit_de_Catalunya"),
];

impl TrackCatalogue {
    /// The catalogue from the text of the file: `key|display|grid_size` per line.
    pub fn parse(text: &str) -> Self {
        let mut catalogue = Self::default();
        for line in data::data_lines(text) {
            let parts: Vec<&str> = line.split('|').collect();
            if parts.len() < 3 || parts[0] == "key" {
                continue; // header line
            }

            let key = parts[0].trim();
            if key.is_empty() {
                continue;
            }

            let display = parts[1].trim();
            let grid_size = parts[2].trim().parse::<i32>().unwrap_or(0);

            let index = catalogue.all.len();
            catalogue.all.push(TrackVariation {
                key: key.to_string(),
                display: if display.is_empty() { key } else { display }.to_string(),
                grid_size,
            });
            catalogue.by_key.insert(ignore_case_key(key), index);
            catalogue.by_normalised.entry(normalise(key)).or_default().push(index);
        }
        catalogue
    }

    pub fn all(&self) -> &[TrackVariation] {
        &self.all
    }

    pub fn find(&self, key: Option<&str>) -> Option<&TrackVariation> {
        let key = key.filter(|k| !is_white(k))?;
        self.by_key.get(&ignore_case_key(key)).map(|i| &self.all[*i])
    }

    /// See [`match_track`].
    pub fn match_track(&self, track_name: Option<&str>, track_variation: Option<&str>) -> Option<&TrackVariation> {
        // AMS2 sometimes writes literally "None" here instead of nothing.
        let variation = track_variation.filter(|v| !is_white(v) && !eq_ignore_case(v, "None"));

        let alias = track_name.and_then(|name| LOCATION_ALIASES.iter().find(|(short, _)| eq_ignore_case(short, name)).map(|(_, formal)| *formal));

        let candidates: [Option<String>; 5] = [
            variation.map(str::to_string),
            match (variation, track_name) {
                (Some(v), Some(name)) if !is_white(name) => Some(format!("{name}_{v}")),
                _ => None,
            },
            match (alias, variation) {
                (Some(a), Some(v)) => Some(format!("{a}_{v}")),
                _ => None,
            },
            alias.map(str::to_string),
            track_name.map(str::to_string),
        ];
        for candidate in candidates.iter().flatten() {
            if is_white(candidate) {
                continue;
            }
            if let Some(hits) = self.by_normalised.get(&normalise(candidate)) {
                if hits.len() == 1 {
                    return Some(&self.all[hits[0]]);
                }
            }
        }

        None
    }
}

/// Lower case, letters and digits only: so "Spa_Francorchamps" and "SpaFrancorchamps" are the same.
fn normalise(value: &str) -> String {
    letters_and_digits_lower(value)
}

/// The catalogue next to the program, read once (see [`data`]).
pub fn catalogue() -> &'static TrackCatalogue {
    static CATALOGUE: OnceLock<TrackCatalogue> = OnceLock::new();
    CATALOGUE.get_or_init(|| data::read_catalogue(data::TRACKS_FILE).map(|text| TrackCatalogue::parse(&text)).unwrap_or_default())
}

pub fn all() -> &'static [TrackVariation] {
    catalogue().all()
}

pub fn find(key: Option<&str>) -> Option<&'static TrackVariation> {
    catalogue().find(key)
}

/// Finds the track AMS2 is running at this moment, from what shared memory reports.
///
/// Those two fields are not called the same there as here. The variation is mostly literally the key of the catalogue
/// ("Monza_2020", "Spa_Francorchamps_1993"), the track name often a shorter form ("SpaFrancorchamps"). Sometimes the
/// variation is only the layout ("GP"), and then usable only together with the name: Hockenheim + GP.
///
/// On the twenty AMS2 tracks that occur in real sessions this is all right. There is never a guess: when a variation
/// is too vague to choose from ("Snetterton" without a layout can be three) the answer is `None` and the user chooses
/// himself.
///
/// Meant for AMS2 only. PitCrew reads more games and those have their own names; Assetto Corsa's "mugello" and
/// "ks_brands_hatch" should not be laid against this catalogue. So the caller first looks which game is running.
pub fn match_track(track_name: Option<&str>, track_variation: Option<&str>) -> Option<&'static TrackVariation> {
    catalogue().match_track(track_name, track_variation)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_catalogue_of_the_csharp_tree_loads() {
        assert_eq!(all().len(), 222);
        let spa = find(Some("spa_francorchamps_1993")).unwrap();
        assert_eq!(spa.key, "Spa_Francorchamps_1993");
        assert_eq!(find(Some("OultonPark_Classic")).unwrap().to_string(), "Oulton Park Classic");
        assert!(find(None).is_none() && find(Some("  ")).is_none() && find(Some("nowhere")).is_none());
        assert!(all().iter().all(|t| t.grid_size > 0 && !t.display.is_empty()));
    }

    // Expected: TrackDatabase.Match in the C# for the same names
    #[test]
    fn matches_what_shared_memory_reports() {
        let key = |name: Option<&str>, variation: Option<&str>| match_track(name, variation).map(|t| t.key.as_str());
        assert_eq!(key(Some("SpaFrancorchamps"), Some("Spa_Francorchamps_1993")), Some("Spa_Francorchamps_1993"));
        assert_eq!(key(Some("Hockenheim"), Some("GP")), Some("Hockenheim_GP"));
        assert_eq!(key(Some("Barcelona"), Some("GP")), Some("Circuit_de_Catalunya_GP"));
        assert_eq!(key(Some("barcelona"), Some("gp")), Some("Circuit_de_Catalunya_GP"));
        assert_eq!(key(Some("Monza"), Some("Monza_2020")), Some("Monza_2020"));
        assert_eq!(key(Some("Snetterton"), None), None);
        assert_eq!(key(Some("Barcelona"), Some("None")), None);
        assert_eq!(key(Some("Interlagos"), Some("")), None);
        assert_eq!(key(None, None), None);
    }

    #[test]
    fn parse_skips_the_header_and_broken_lines() {
        let c = TrackCatalogue::parse("# c\nkey|display|grid_size\nA_B|A B|20\nA-B|Other|x\n|none|3\nshort|line\nC||12\n");
        let keys: Vec<_> = c.all().iter().map(|t| (t.key.as_str(), t.display.as_str(), t.grid_size)).collect();
        assert_eq!(keys, [("A_B", "A B", 20), ("A-B", "Other", 0), ("C", "C", 12)]);
        // "A_B" and "A-B" are the same after normalising: no match by that name
        assert!(c.match_track(Some("ab"), None).is_none());
        assert_eq!(c.match_track(Some("c"), None).unwrap().key, "C");
        assert_eq!(c.find(Some("a-b")).unwrap().display, "Other");
    }
}
