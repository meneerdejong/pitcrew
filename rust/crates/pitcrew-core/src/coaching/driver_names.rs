//! Port of `Coaching/DriverNames.cs`.

use std::sync::OnceLock;

use regex::Regex;

/// How a coach says a driver's name.
pub struct DriverNames;

const PARTICLES: [&str; 22] = [
    "van", "de", "der", "den", "te", "ten", "ter", "in", "'t", "von", "zu", "da", "di", "del", "della", "do", "dos",
    "das", "du", "le", "la", "st.",
];

/// The markers a game puts after the name of a computer driver: AMS2 online "Pete Townsend (AI)".
const AI_MARKERS: [&str; 4] = ["(AI)", "[AI]", "(Bot)", "[Bot]"];

fn tracker_suffix() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\s+\[[^\]\s]*:[^\]\s]*\](\s+\d+)?$").expect("a fixed pattern"))
}

impl DriverNames {
    /// The name without the game's AI marker. On the 15 October races on the PitCrew server every AI driver was
    /// "Name (AI)": Jack said "Stay close to (AI)" and "In range of (AI)" (the surname was the marker), and Fred read
    /// "(AI)" after every name.
    pub fn clean(name: &str) -> String {
        let n = name.trim();
        // Two cars with one name get the game's id after it in the field (ParticipantTracker.UniqueName: "Bortolotti
        // [RR:27]"): that is for telling them apart, not for saying. RaceRoom's DTM field of 28 October 2026 had 38
        // cars for fewer names, and Fred said "[RR:27] makes short work of [RR:8]" all race.
        let n = tracker_suffix().replace(n, "");
        for marker in AI_MARKERS {
            if n.chars().count() > marker.len() && n.len() >= marker.len() && n.is_char_boundary(n.len() - marker.len()) {
                let (head, tail) = n.split_at(n.len() - marker.len());
                if tail.eq_ignore_ascii_case(marker) {
                    return head.trim_end().to_string();
                }
            }
        }
        n.into_owned()
    }

    /// "André de Jong" becomes "de Jong", "Max Verstappen" becomes "Verstappen".
    pub fn surname(full: &str) -> String {
        let clean = Self::clean(full);
        let parts: Vec<&str> = clean.split(' ').filter(|p| !p.is_empty()).collect();
        if parts.len() <= 1 {
            return clean;
        }
        for i in 1..parts.len() - 1 {
            if PARTICLES.iter().any(|p| p.to_uppercase() == parts[i].to_uppercase()) {
                return parts[i..].join(" ");
            }
        }
        parts[parts.len() - 1].to_string()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_ai_marker_and_the_trackers_id_are_not_said() {
        assert_eq!(DriverNames::clean("Pete Townsend (AI)"), "Pete Townsend");
        assert_eq!(DriverNames::clean("  Pete Townsend [ai] "), "Pete Townsend");
        assert_eq!(DriverNames::clean("Pete Townsend(Bot)"), "Pete Townsend");
        assert_eq!(DriverNames::clean("(AI)"), "(AI)", "a name that is only the marker stays");
        assert_eq!(DriverNames::clean("Bortolotti [RR:27]"), "Bortolotti");
        assert_eq!(DriverNames::clean("Bortolotti [RR:27] 2"), "Bortolotti");
        assert_eq!(DriverNames::clean("Mirko Bortolotti [RR:27] (AI)"), "Mirko Bortolotti [RR:27]", "the id is only cut at the end");
        assert_eq!(DriverNames::clean("Team [Red Bull]"), "Team [Red Bull]");
        assert_eq!(DriverNames::clean(""), "");
    }

    #[test]
    fn the_surname_keeps_its_particles() {
        assert_eq!(DriverNames::surname("André de Jong"), "de Jong");
        assert_eq!(DriverNames::surname("Max Verstappen"), "Verstappen");
        assert_eq!(DriverNames::surname("Giedo van der Garde"), "van der Garde");
        assert_eq!(DriverNames::surname("Carlos Sainz Vázquez de Castro"), "de Castro");
        assert_eq!(DriverNames::surname("Sebastian VON Vettel"), "VON Vettel");
        assert_eq!(DriverNames::surname("Verstappen"), "Verstappen");
        assert_eq!(DriverNames::surname("De Vries"), "Vries", "a first word is a first name, a last word a surname");
        assert_eq!(DriverNames::surname("Pete  Townsend (AI)"), "Townsend");
        assert_eq!(DriverNames::surname("Jean Le"), "Le");
        assert_eq!(DriverNames::surname(""), "");
    }
}
