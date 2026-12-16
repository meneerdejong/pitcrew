//! Port of `Championship/Ams2Verification.cs`.
//!
//! Compares the class/track of the running championship round with what AMS2's shared memory reports live
//! (`mCarClassName` / `mTrackLocation`+`mTrackVariation`). Those fields are readable English labels, not exact
//! internal keys like a class's file name or a track's key: hence a tolerant comparison (letters/digits only, lower
//! case, substring match) instead of an exact match.
//!
//! Deliberately "best effort, warn instead of block": a missed mismatch is harmless, a false mismatch would block a
//! valid result. On a mismatch the window asks for confirmation; the result is never refused in silence.

use super::dotnet::{is_white, letters_and_digits_lower};
use super::track_database;
use super::vehicle_classes;
use super::SeasonRound;

/// Outcome of comparing one field (class or track) between planning and live AMS2 session.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PlanMatch {
    Unknown,
    Match,
    Mismatch,
}

/// Result of [`verify`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VerificationResult {
    pub class_match: PlanMatch,
    pub track_match: PlanMatch,
    pub summary: String,
}

impl VerificationResult {
    /// True unless a CLEAR difference was found: missing information (no calendar planning, empty AMS2 field) is no
    /// mismatch.
    pub fn looks_ok(&self) -> bool {
        self.class_match != PlanMatch::Mismatch && self.track_match != PlanMatch::Mismatch
    }
}

pub fn verify(vehicle_class_file_name: &str, plan: Option<&SeasonRound>, car_class: &str, track_location: &str, track_variation: &str) -> VerificationResult {
    let class_match = match_class(vehicle_class_file_name, Some(car_class));
    let track_match = match plan {
        Some(p) if !is_white(&p.track_key) => match_track(&p.track_key, Some(track_location), Some(track_variation)),
        _ => PlanMatch::Unknown,
    };

    VerificationResult {
        class_match,
        track_match,
        summary: summarize(vehicle_class_file_name, plan, car_class, track_location, track_variation, class_match, track_match),
    }
}

pub(crate) fn match_class(vehicle_class_file_name: &str, live_car_class: Option<&str>) -> PlanMatch {
    let live = normalize(live_car_class);
    if live.is_empty() {
        return PlanMatch::Unknown;
    }

    let cls = vehicle_classes::find_by_file_name(vehicle_class_file_name);
    let mut candidates: Vec<String> = Vec::new();
    for candidate in [cls.map(|c| c.display_name), cls.map(|c| c.file_name), Some(vehicle_class_file_name)] {
        let c = normalize(candidate);
        if !c.is_empty() && !candidates.contains(&c) {
            candidates.push(c);
        }
    }

    if candidates.is_empty() {
        return PlanMatch::Unknown;
    }

    // First look whether ANOTHER class comes out exactly on this name. The comparison below is wide on purpose
    // (substring), and classes whose one name is inside the other trip over that: "Formula Vee" is in "Formula Vee
    // Gen2", so driving Gen2 while the field was written for Gen1 looked exactly right. That very pair is the easiest
    // to mix up (each has its own xml), so an exact hit elsewhere wins over a wide one here.
    let exact = vehicle_classes::ALL.iter().find(|c| normalize(Some(c.display_name)) == live || normalize(Some(c.file_name)) == live);
    if let Some(exact) = exact {
        return if candidates.contains(&normalize(Some(exact.file_name))) || candidates.contains(&normalize(Some(exact.display_name))) {
            PlanMatch::Match
        } else {
            PlanMatch::Mismatch
        };
    }

    if candidates.iter().any(|c| similar(c, &live)) {
        PlanMatch::Match
    } else {
        PlanMatch::Mismatch
    }
}

pub(crate) fn match_track(track_key: &str, live_location: Option<&str>, live_variation: Option<&str>) -> PlanMatch {
    let key = normalize(Some(track_key));
    if key.is_empty() {
        return PlanMatch::Unknown;
    }

    let combined = normalize(Some(&format!("{}{}", live_location.unwrap_or(""), live_variation.unwrap_or(""))));
    let location_only = normalize(live_location);
    if combined.is_empty() && location_only.is_empty() {
        return PlanMatch::Unknown;
    }

    if similar(&key, &combined) || similar(&key, &location_only) {
        PlanMatch::Match
    } else {
        PlanMatch::Mismatch
    }
}

// Normalised equal, or the one holds the other: with a floor so short abbreviations ("gt") do not happen to match
// inside everything.
fn similar(a: &str, b: &str) -> bool {
    if a.is_empty() || b.is_empty() {
        return false;
    }
    if a == b {
        return true;
    }
    a.encode_utf16().count() >= 3 && b.encode_utf16().count() >= 3 && (a.contains(b) || b.contains(a))
}

fn normalize(s: Option<&str>) -> String {
    s.map(letters_and_digits_lower).unwrap_or_default()
}

fn summarize(
    vehicle_class_file_name: &str,
    plan: Option<&SeasonRound>,
    car_class: &str,
    track_location: &str,
    track_variation: &str,
    class_match: PlanMatch,
    track_match: PlanMatch,
) -> String {
    let planned_class = vehicle_classes::find_by_file_name(vehicle_class_file_name).map_or(vehicle_class_file_name, |c| c.display_name);
    let planned_track: Option<String> = plan
        .filter(|p| !is_white(&p.track_key))
        .map(|p| track_database::find(Some(&p.track_key)).map_or_else(|| p.track_key.clone(), |t| t.display.clone()));
    let live_track = [track_location, track_variation].into_iter().filter(|s| !is_white(s)).collect::<Vec<_>>().join(" ");

    let mut issues: Vec<String> = Vec::new();
    if class_match == PlanMatch::Mismatch {
        issues.push(format!("klasse in AMS2 ('{car_class}') lijkt niet op de geplande klasse ('{planned_class}')"));
    }
    if track_match == PlanMatch::Mismatch {
        issues.push(format!("baan in AMS2 ('{live_track}') lijkt niet op de geplande baan ('{}')", planned_track.as_deref().unwrap_or("")));
    }

    if !issues.is_empty() {
        return format!("Mogelijk verkeerde sessie actief: {}.", issues.join("; "));
    }

    if class_match == PlanMatch::Match && track_match == PlanMatch::Match {
        return format!("Klasse en baan komen overeen met de planning ({planned_class}, {}).", planned_track.as_deref().unwrap_or(""));
    }

    if class_match == PlanMatch::Match {
        return if planned_track.is_none() {
            format!("Klasse komt overeen ({planned_class}); geen baan gepland voor deze ronde.")
        } else {
            "Klasse komt overeen; baan kon niet worden geverifieerd.".to_string()
        };
    }

    "Kon klasse/baan van de actieve AMS2-sessie niet verifiëren.".to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    // The outcomes and sentences are the C#'s for the same input
    #[test]
    fn classes_are_compared_widely_but_an_exact_other_class_wins() {
        let class = |planned: &str, live: &str| verify(planned, None, live, "", "").class_match;
        assert_eq!(class("F-Vee", "Formula Vee Gen2"), PlanMatch::Mismatch);
        assert_eq!(class("F-Vee", "Formula Vee"), PlanMatch::Match);
        assert_eq!(class("GT3_Gen2", "GT3 Gen2"), PlanMatch::Match);
        assert_eq!(class("GT3", "gt"), PlanMatch::Mismatch);
        assert_eq!(class("Nope", "Nope Cup"), PlanMatch::Match);
        assert_eq!(class("GT3", ""), PlanMatch::Unknown);
        assert_eq!(class("Carrera Cup", "Porsche Carrera Cup 4.0"), PlanMatch::Match);
        assert_eq!(match_class("GT3", None), PlanMatch::Unknown);
        assert_eq!(match_class("", Some("GT3")), PlanMatch::Unknown);
    }

    #[test]
    fn the_summary_says_what_differs() {
        let mut plan = SeasonRound::new(2, "OultonPark_Classic", Default::default());
        plan.set_laps(20);
        let wrong_track = verify("GT3_Gen2", Some(&plan), "GT3_Gen2", "Wrong Place", "GP");
        assert_eq!((wrong_track.class_match, wrong_track.track_match, wrong_track.looks_ok()), (PlanMatch::Match, PlanMatch::Mismatch, false));
        assert_eq!(wrong_track.summary, "Mogelijk verkeerde sessie actief: baan in AMS2 ('Wrong Place GP') lijkt niet op de geplande baan ('Oulton Park Classic').");

        let right = verify("GT3_Gen2", Some(&plan), "GT3_Gen2", "OultonPark_Classic", "");
        assert_eq!((right.class_match, right.track_match, right.looks_ok()), (PlanMatch::Match, PlanMatch::Match, true));
        assert_eq!(right.summary, "Klasse en baan komen overeen met de planning (GT3 Gen2, Oulton Park Classic).");

        let both = verify("GT3_Gen2", Some(&plan), "GT4", "X", "Y");
        assert_eq!(
            both.summary,
            "Mogelijk verkeerde sessie actief: klasse in AMS2 ('GT4') lijkt niet op de geplande klasse ('GT3 Gen2'); baan in AMS2 ('X Y') lijkt niet op de geplande baan ('Oulton Park Classic')."
        );

        let nothing = verify("GT3_Gen2", Some(&plan), "", "", "");
        assert_eq!((nothing.class_match, nothing.track_match, nothing.looks_ok()), (PlanMatch::Unknown, PlanMatch::Unknown, true));
        assert_eq!(nothing.summary, "Kon klasse/baan van de actieve AMS2-sessie niet verifiëren.");

        assert_eq!(verify("GT3_Gen2", None, "GT3 Gen2", "a", "b").summary, "Klasse komt overeen (GT3 Gen2); geen baan gepland voor deze ronde.");
        assert_eq!(verify("GT3_Gen2", Some(&plan), "GT3 Gen2", "", "").summary, "Klasse komt overeen; baan kon niet worden geverifieerd.");
    }

    #[test]
    fn tracks_match_on_location_with_or_without_the_layout() {
        assert_eq!(match_track("Hockenheim_GP", Some("Hockenheim"), Some("GP")), PlanMatch::Match);
        assert_eq!(match_track("Hockenheim_GP", Some("Hockenheim"), Some("Short")), PlanMatch::Match); // the place is in the key
        assert_eq!(match_track("Hockenheim_GP", Some("Imola"), Some("GP")), PlanMatch::Mismatch);
        assert_eq!(match_track("Hockenheim_GP", None, None), PlanMatch::Unknown);
        assert_eq!(match_track("", Some("Imola"), None), PlanMatch::Unknown);
        assert_eq!(match_track("ab", Some("a"), None), PlanMatch::Mismatch);
    }
}
