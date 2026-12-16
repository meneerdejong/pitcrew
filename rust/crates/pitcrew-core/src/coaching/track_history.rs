//! Port of `Coaching/TrackHistory.cs`.

use std::collections::HashMap;
use std::sync::OnceLock;

use super::json::Json;
use super::text::{base_letter, is_letter_or_digit};
use super::track_guides::TrackGuides;

/// A few pieces of history per circuit, in every language, for Fred and Ed to tell when nothing happens in the race
/// (the owner, 18 October 2026). PitCrew's own short sentences, embedded (Coaching/TrackHistory/track_history.json in
/// the C# tree), so they work offline. A circuit is found the way the track guides find theirs
/// ([`TrackGuides::find`]); circuits without a guide (most of AMS2's Brazilian tracks) carry their own name words in
/// the file. A language without a sentence gets nothing: Fred does not switch to English in the middle of a German
/// broadcast.
pub struct TrackHistory;

const SOURCE: &str = include_str!("../../../../../PitCrew.Core/Coaching/TrackHistory/track_history.json");

struct Entry {
    id: String,
    keys: Vec<String>,
    facts: Vec<HashMap<String, String>>,
}

/// The circuits in the order of the file.
fn entries() -> &'static [Entry] {
    static ENTRIES: OnceLock<Vec<Entry>> = OnceLock::new();
    ENTRIES.get_or_init(|| {
        let mut result: Vec<Entry> = Vec::new();
        let Ok(root) = Json::parse(SOURCE) else {
            return result;
        };
        let Some(tracks) = root.get("tracks") else {
            return result;
        };
        for (id, track) in tracks.members() {
            let keys = track
                .get("keys")
                .map(|k| k.items().iter().map(|x| key(x.as_str().unwrap_or(""))).filter(|x| x.len() >= 3).collect())
                .unwrap_or_default();
            // A circuit without facts, or with a fact that is no text: the file stops being read there, as in the C#
            let Some(list) = track.get("facts") else {
                break;
            };
            let mut facts = Vec::new();
            let mut whole = true;
            for fact in list.items() {
                let mut by_lang = HashMap::new();
                for (lang, text) in fact.members() {
                    match text {
                        Json::String(s) => by_lang.insert(lang.clone(), s.clone()),
                        Json::Null => by_lang.insert(lang.clone(), String::new()),
                        _ => {
                            whole = false;
                            None
                        }
                    };
                }
                facts.push(by_lang);
            }
            if !whole {
                break;
            }
            let entry = Entry { id: id.clone(), keys, facts };
            match result.iter_mut().find(|e| e.id == *id) {
                Some(known) => *known = entry,
                None => result.push(entry),
            }
        }
        result
    })
}

impl TrackHistory {
    /// The history sentences for a track in a language ("en", "nl", ...), or none.
    pub fn facts(track: &str, variation: &str, lang: &str) -> Vec<String> {
        let entries = entries();
        let by_guide = TrackGuides::find(track, variation).and_then(|id| entries.iter().find(|e| e.id == id));
        let entry = by_guide.or_else(|| {
            let key = key(&format!("{track} {variation}"));
            if key.len() < 3 {
                None
            } else {
                entries.iter().find(|e| e.keys.iter().any(|k| key.contains(k.as_str())))
            }
        });
        let Some(entry) = entry else {
            return Vec::new();
        };
        let code = lang.split('-').next().unwrap_or("").to_lowercase();
        entry.facts.iter().filter_map(|f| f.get(&code)).filter(|text| !text.trim().is_empty()).cloned().collect()
    }

    /// Every circuit in the file, for the tests: id, and the facts per language.
    pub fn all() -> Vec<(&'static str, &'static [HashMap<String, String>])> {
        entries().iter().map(|e| (e.id.as_str(), e.facts.as_slice())).collect()
    }
}

/// Letters and digits only, lower case, accents off: "Santa Cruz do Sul" → "santacruzdosul".
fn key(text: &str) -> String {
    text.chars()
        .map(base_letter)
        .filter(|&c| is_letter_or_digit(c) && (c as u32) < 128)
        .map(|c| c.to_ascii_lowercase())
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    const LANGUAGES: [&str; 10] = ["en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt"];

    #[test]
    fn the_embedded_file_parses_and_every_circuit_has_its_facts() {
        let root = Json::parse(SOURCE).expect("the file parses");
        let in_file = root.get("tracks").expect("tracks").members().len();
        let all = TrackHistory::all();
        assert_eq!(all.len(), in_file, "every circuit of the file is read");
        assert!(all.len() >= 50, "{}", all.len());
        assert_eq!(all[0].0, "adelaide", "in the order of the file");
        for (id, facts) in &all {
            assert!(!facts.is_empty(), "{id}");
            for fact in facts.iter() {
                assert!(fact.get("en").is_some_and(|text| text.len() > 20), "{id}");
            }
            // Found by a guide of that name or by its own name words
            let known = TrackGuides::find(&id.replace('_', " "), "") == Some(*id)
                || entries().iter().any(|e| e.id == *id && !e.keys.is_empty());
            assert!(known, "{id} cannot be found by any name");
        }
    }

    #[test]
    fn a_circuit_is_found_as_the_guides_find_it_or_by_its_own_words() {
        let adelaide = TrackHistory::facts("Adelaide", "Historic", "en");
        assert!(adelaide[0].starts_with("Adelaide's street circuit ran through the city's parklands"));
        let dutch = TrackHistory::facts("adelaide", "", "nl-NL");
        assert_eq!(dutch.len(), adelaide.len());
        assert!(dutch[0].starts_with("Het stratencircuit van Adelaide") && dutch[0].ends_with("Australië."));
        // Every game's own name for the circuit
        assert_eq!(TrackHistory::facts("Circuit de Spa-Francorchamps", "", "en"), TrackHistory::facts("SpaFrancorchamps", "Spa_Francorchamps_2022", "EN"));
        assert!(!TrackHistory::facts("Autodromo Nazionale Monza", "", "ko").is_empty());
        assert!(TrackHistory::facts("Monza", "", "ja").is_empty(), "no Japanese sentences yet: nothing, not English");
        // A language without a sentence gets nothing, and so does a track nobody wrote about
        assert!(TrackHistory::facts("Adelaide", "", "xx").is_empty());
        assert!(TrackHistory::facts("A Track Nobody Knows", "", "en").is_empty());
        assert!(TrackHistory::facts("", "", "en").is_empty());
        for lang in LANGUAGES {
            assert!(!TrackHistory::facts("Monza", "", lang).is_empty(), "{lang}");
        }
        // A circuit without a guide is found by the name words the file gives it
        let own = entries().iter().find(|e| !e.keys.is_empty() && TrackGuides::find(&e.keys[0], "").is_none());
        if let Some(entry) = own {
            assert!(!TrackHistory::facts(&entry.keys[0], "", "en").is_empty(), "{}", entry.id);
        }
        assert_eq!(key("Santa Cruz do Sul"), "santacruzdosul");
        assert_eq!(key("Autódromo José Carlos Pace 2"), "autodromojosecarlospace2");
        assert_eq!(key("鈴鹿 Suzuka"), "suzuka");
    }
}
