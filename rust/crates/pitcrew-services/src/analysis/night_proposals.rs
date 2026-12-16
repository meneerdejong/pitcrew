//! Port of `NightProposals.cs`.
//!
//! What the night's agent proposed (Server/tools/archive/night.py step 6): a debrief, points for the next sessions
//! and changes to the coaches' lines, one file per night in [`NightProposalStore::default_folder`]`/proposals/`
//! `yyyy-MM-dd.json`. The app shows them in Coach settings > Proposals; a change the user takes goes into his own
//! lines (the user layer of the response manager), nothing changes by itself. On the owner's game PC the folder is a
//! junction to the archive; a player in the Lokaal mode gets it from his own PitCrew.Night. Without the folder there
//! is nothing to show.

use super::stand_ins::current_coach;
use crate::storage::dotnet::debug_line;
use crate::storage::DateTime;
use pitcrew_core::championship::dotnet::to_lower_invariant;
use serde_json::Value;
use std::path::{Path, PathBuf};

pub struct NightProposalStore {
    folder: PathBuf,
}

impl NightProposalStore {
    /// How many nights back the list goes: older proposals are about lines the player has long heard since.
    pub const NIGHTS: usize = 14;

    /// `%LOCALAPPDATA%\PitCrew\Night`; outside Windows `$XDG_DATA_HOME` (or `~/.local/share`) `/PitCrew/Night`.
    pub fn default_folder() -> PathBuf {
        let var = |name: &str| std::env::var_os(name).filter(|v| !v.is_empty()).map(PathBuf::from);
        let base = if cfg!(windows) {
            var("LOCALAPPDATA")
        } else {
            var("XDG_DATA_HOME").or_else(|| var("HOME").map(|home| home.join(".local").join("share")))
        };
        base.unwrap_or_default().join("PitCrew").join("Night")
    }

    /// `None` (or a folder of blanks): the default folder.
    pub fn new(folder: Option<&Path>) -> Self {
        let folder = match folder {
            Some(folder) if !folder.as_os_str().to_string_lossy().trim().is_empty() => folder.to_path_buf(),
            _ => Self::default_folder(),
        };
        NightProposalStore { folder }
    }

    pub fn folder(&self) -> &Path {
        &self.folder
    }

    pub fn proposals_folder(&self) -> PathBuf {
        self.folder.join("proposals")
    }

    pub fn available(&self) -> bool {
        self.proposals_folder().is_dir()
    }

    /// The nights with proposals, newest first, at most [`Self::NIGHTS`]. An unreadable file is left out.
    pub fn all(&self) -> Vec<NightProposalSet> {
        let mut list = Vec::new();
        if !self.available() {
            return list;
        }
        let Ok(entries) = std::fs::read_dir(self.proposals_folder()) else { return list };
        // (`EnumerateFiles(folder, "????-??-??.json")`, the names from the last to the first)
        let mut names: Vec<String> = Vec::new();
        for entry in entries {
            let Ok(entry) = entry else { return Vec::new() };
            let name = entry.file_name().to_string_lossy().into_owned();
            if is_night_file(&name) && entry.file_type().is_ok_and(|kind| !kind.is_dir()) {
                names.push(name);
            }
        }
        names.sort_by(|a, b| b.cmp(a));
        names.truncate(Self::NIGHTS);
        for name in names {
            let path = self.proposals_folder().join(&name);
            let read = std::fs::read(&path).map_err(|e| e.to_string()).and_then(|bytes| {
                let text = String::from_utf8_lossy(&bytes);
                serde_json::from_str::<Value>(text.trim_start_matches('\u{feff}')).map_err(|e| e.to_string())
            });
            match read {
                Ok(root) => {
                    // (`Path.GetFileNameWithoutExtension`)
                    let date = name.rsplit_once('.').map_or(name.as_str(), |(stem, _)| stem);
                    if let Some(set) = Self::parse(date, &root) {
                        list.push(set);
                    }
                }
                Err(e) => debug_line(&format!("[NightProposals] {}: {e}", path.display())),
            }
        }
        list
    }

    /// One night's file as the app sees it; `None` when it holds nothing to show.
    pub fn parse(date: &str, root: &Value) -> Option<NightProposalSet> {
        let Value::Object(_) = root else { return None };
        fn s(e: &Value, key: &str) -> String {
            e.get(key).and_then(Value::as_str).map_or_else(String::new, |v| v.trim().to_string())
        }
        fn items<'v>(e: &'v Value, key: &str) -> &'v [Value] {
            e.get(key).and_then(Value::as_array).map_or(&[], Vec::as_slice)
        }

        let points: Vec<NightPoint> = items(root, "aandachtspunten")
            .iter()
            .filter(|p| p.is_object())
            .map(|p| NightPoint { game: s(p, "game"), track: s(p, "baan"), car: s(p, "auto"), point: s(p, "punt"), why: s(p, "waarom") })
            .filter(|p| !p.point.is_empty())
            .collect();
        let mut texts: Vec<NightProposal> = Vec::new();
        for (i, p) in items(root, "tekstvoorstellen").iter().filter(|p| p.is_object()).enumerate() {
            let proposal = NightProposal {
                id: format!("{date}|{}|{}|{}|{i}", s(p, "coach"), s(p, "trigger"), s(p, "taal")),
                date: date.to_string(),
                coach: current_coach(&s(p, "coach")).to_string(),
                trigger: s(p, "trigger"),
                lang: to_lower_invariant(&s(p, "taal")),
                current: s(p, "huidige_tekst"),
                proposed: s(p, "voorstel"),
                why: s(p, "waarom"),
            };
            if proposal.coach.is_empty()
                || proposal.trigger.is_empty()
                || proposal.lang.is_empty()
                || proposal.current.is_empty()
                || proposal.proposed.is_empty()
                || proposal.proposed == proposal.current
            {
                continue;
            }
            texts.push(proposal);
        }
        let observations: Vec<String> = items(root, "observaties")
            .iter()
            .filter_map(Value::as_str)
            .map(|o| o.trim().to_string())
            .filter(|o| !o.is_empty())
            .collect();
        let debrief = s(root, "debrief");
        if points.is_empty() && texts.is_empty() && debrief.is_empty() {
            return None;
        }
        Some(NightProposalSet { date: date.to_string(), debrief, points, texts, observations })
    }

    /// The lines of a trigger after taking a proposal: the one line the night quoted is replaced, the others stay.
    /// `None` when that line is not there any more (the user or a server update changed it since): then the proposal
    /// is stale.
    pub fn apply(lines: &[String], current: &str, proposed: &str) -> Option<Vec<String>> {
        let at = lines.iter().position(|line| line.trim() == current.trim())?;
        let mut result = lines.to_vec();
        result[at] = proposed.trim().to_string();
        Some(result)
    }
}

/// A file name that fits "????-??-??.json" the way `Directory.EnumerateFiles` reads a pattern (the rules of DOS, on
/// every system): a question mark is one character, or nothing where the name has come to a dot ("2026-11-6.json"
/// fits). Windows does not look at the case of the letters, the other systems do.
fn is_night_file(name: &str) -> bool {
    fn fits(pattern: &[char], name: &[char]) -> bool {
        let Some((first, rest)) = pattern.split_first() else { return name.is_empty() };
        match (first, name.split_first()) {
            ('?', None) | ('?', Some(('.', _))) => fits(rest, name),
            ('?', Some((_, more))) => fits(rest, more),
            (c, Some((n, more))) => (c == n || (cfg!(windows) && c.eq_ignore_ascii_case(n))) && fits(rest, more),
            (_, None) => false,
        }
    }
    let pattern: Vec<char> = "????-??-??.json".chars().collect();
    let name: Vec<char> = name.chars().collect();
    fits(&pattern, &name)
}

/// A point the agent raised for the next sessions, as the night wrote it (the agent writes in the owner's language).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct NightPoint {
    pub game: String,
    pub track: String,
    pub car: String,
    pub point: String,
    pub why: String,
}

/// One proposed change to a coach's line: the line as the night saw it and the wording it proposes.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct NightProposal {
    pub id: String,
    pub date: String,
    pub coach: String,
    pub trigger: String,
    pub lang: String,
    pub current: String,
    pub proposed: String,
    pub why: String,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct NightProposalSet {
    pub date: String,
    pub debrief: String,
    pub points: Vec<NightPoint>,
    pub texts: Vec<NightProposal>,
    pub observations: Vec<String>,
}

impl NightProposalSet {
    /// The night's date as year, month and day, when the file name is one ("yyyy-MM-dd" to the letter).
    pub fn date_parts(&self) -> Option<(i32, u32, u32)> {
        let b = self.date.as_bytes();
        if b.len() != 10 || b[4] != b'-' || b[7] != b'-' {
            return None;
        }
        let number = |from: usize, to: usize| -> Option<u32> {
            b[from..to].iter().try_fold(0u32, |n, c| c.is_ascii_digit().then(|| n * 10 + u32::from(c - b'0')))
        };
        let (year, month, day) = (number(0, 4)?, number(5, 7)?, number(8, 10)?);
        let leap = year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
        let month_days = [31, if leap { 29 } else { 28 }, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
        (year >= 1 && (1..=12).contains(&month) && day >= 1 && day <= month_days[month as usize - 1])
            .then_some((year as i32, month, day))
    }

    /// The night's date for a label, in the app's culture ("1 november 2026"); the file name when it is not a date.
    /// The C# takes a `CultureInfo` and writes the date with its long pattern (`ToString("D", culture)`); here the
    /// caller brings that as `long_date(year, month, day)`.
    pub fn date_label(&self, long_date: impl Fn(i32, u32, u32) -> String) -> String {
        match self.date_parts() {
            Some((year, month, day)) => long_date(year, month, day),
            None => self.date.clone(),
        }
    }
}

/// What the user did with a proposal, kept per profile (the user's lines are per profile too). Taken: the lines
/// before the change are kept, so Undo puts them back (`None`: the trigger had no own lines, Undo removes it from the
/// user layer).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct NightDecision {
    /// "taken", "left", "gone" (the quoted line was not there any more) or "refused" (the coach cannot say the new
    /// line).
    pub status: String,
    pub when: DateTime,
    pub previous_own: Option<Vec<String>>,
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    /// The cases of `tools/loc-test` (the night's proposals).
    #[test]
    fn a_proposals_file_is_read_and_a_proposal_replaces_one_line() {
        let night = json!({
            "date": "2026-11-01", "status": "voorgesteld", "debrief": "Een rustige nacht.",
            "aandachtspunten": [{"game": "AMS2", "baan": "Monza", "auto": "GT1", "punt": "Later remmen", "waarom": "4 herhalingen"}],
            "tekstvoorstellen": [
                {"coach": "Jack", "trigger": "cc_instr_brake", "taal": "nl", "huidige_tekst": "{0}. {1} op de rem.", "voorstel": "{0}. Rem {1}.", "waarom": "korter"},
                {"coach": "Max", "trigger": "spot_clear", "taal": "EN", "huidige_tekst": "Clear.", "voorstel": "Clear.", "waarom": "gelijk: valt weg"},
                {"coach": "Fred", "trigger": "", "taal": "nl", "huidige_tekst": "a", "voorstel": "b", "waarom": "geen trigger: valt weg"}],
            "afgewezen": [], "observaties": ["Carlo zei niets."]
        });
        let set = NightProposalStore::parse("2026-11-01", &night).unwrap();
        assert_eq!(set.debrief, "Een rustige nacht.");
        assert_eq!((set.points.len(), set.observations.len()), (1, 1));
        assert_eq!(set.points[0].track, "Monza");
        assert_eq!(set.date_parts(), Some((2026, 11, 1)));
        assert_eq!(set.date_label(|y, m, d| format!("{d}-{m}-{y}")), "1-11-2026");
        assert_eq!(set.texts.len(), 1);
        assert_eq!(set.texts[0].id, "2026-11-01|Jack|cc_instr_brake|nl|0");
        assert_eq!((set.texts[0].coach.as_str(), set.texts[0].lang.as_str()), ("Jack", "nl"));

        let lines = ["Eerste.".to_string(), "{0}. {1} op de rem.".to_string(), "Derde.".to_string()];
        assert_eq!(
            NightProposalStore::apply(&lines, "{0}. {1} op de rem.", "{0}. Rem {1}.").unwrap(),
            ["Eerste.", "{0}. Rem {1}.", "Derde."]
        );
        assert_eq!(NightProposalStore::apply(&lines[..1], "{0}. {1} op de rem.", "{0}. Rem {1}."), None);
        let nowhere = std::env::temp_dir().join("pitcrew-no-night");
        assert!(!NightProposalStore::new(Some(&nowhere)).available());
        assert!(NightProposalStore::new(Some(&nowhere)).all().is_empty());
    }

    #[test]
    fn a_file_with_nothing_to_show_is_no_night() {
        assert_eq!(NightProposalStore::parse("2026-11-02", &json!([])), None);
        assert_eq!(NightProposalStore::parse("2026-11-02", &json!({ "observaties": ["alleen dit"] })), None);
        let set = NightProposalStore::parse("vannacht", &json!({ "debrief": "  Kort.  ", "aandachtspunten": [3, {"punt": " "}] })).unwrap();
        assert_eq!(set.debrief, "Kort.");
        assert!(set.points.is_empty());
        assert_eq!(set.date_parts(), None);
        assert_eq!(set.date_label(|_, _, _| String::new()), "vannacht");
        // Max's line is Jack's now, and the number in the id counts every proposal of the file
        let merged = NightProposalStore::parse(
            "2026-11-03",
            &json!({ "tekstvoorstellen": [
                {"coach": "Ed", "trigger": "t", "taal": "nl", "huidige_tekst": "a", "voorstel": "a"},
                "geen voorstel",
                {"coach": " Max ", "trigger": "t", "taal": "NL", "huidige_tekst": "a", "voorstel": "b"}] }),
        )
        .unwrap();
        assert_eq!(merged.texts.len(), 1);
        assert_eq!(merged.texts[0].id, "2026-11-03|Max|t|NL|1");
        assert_eq!((merged.texts[0].coach.as_str(), merged.texts[0].lang.as_str()), ("Jack", "nl"));
    }

    #[test]
    fn only_files_named_as_a_night_are_read() {
        assert!(is_night_file("2026-11-01.json"));
        assert!(is_night_file("abcd-ef-gh.json"));
        assert!(!is_night_file("2026-11-01.jsonx"));
        assert!(is_night_file("2026-11-1.json"), "a question mark is nothing before the dot");
        assert!(!is_night_file("2026-1-11.json"));
        assert!(!is_night_file("nacht-11-07.json"));
        assert!(!is_night_file("20261101.json"));
        assert_eq!(is_night_file("2026-11-01.JSON"), cfg!(windows));
    }
}
