//! Use the driver's PitCrew race reports in a question about real motorsport.
use pitcrew_services::{api::PitCrewApiClient, storage::DateTime};
use serde_json::Value;
use std::sync::{atomic::AtomicBool, Mutex};
use std::time::{Duration, Instant};
#[derive(Default)]
pub(super) struct Reports(Mutex<Option<(String, Instant, String)>>);
fn relevant(coach: &str, question: &str) -> bool {
    if coach == "Fred" {
        return true;
    }
    let words = question
        .to_lowercase()
        .split(|c: char| !c.is_alphanumeric())
        .filter(|w| !w.is_empty())
        .map(str::to_string)
        .collect::<Vec<_>>();
    words.iter().any(|w| {
        matches!(
            w.as_str(),
            "f1" | "gp"
                | "verstappen"
                | "hamilton"
                | "leclerc"
                | "norris"
                | "piastri"
                | "russell"
                | "alonso"
                | "antonelli"
                | "sainz"
        ) || w.starts_with("wereldkampioen")
    }) || words.windows(2).any(|w| {
        matches!(
            (w[0].as_str(), w[1].as_str()),
            ("grand", "prix")
                | ("formel", "1" | "eins")
                | ("formula", "1" | "one")
                | ("formule", "1" | "een")
                | ("real", "race")
                | ("echte", "race")
                | ("world", "champion" | "championship")
        )
    })
}
fn text(row: &Value, key: &str, max: usize) -> String {
    match &row[key] {
        Value::String(s) => s.chars().take(max).collect(),
        Value::Number(n) => n.to_string(),
        _ => String::new(),
    }
}
fn context(last: Option<&Value>, preview: Option<&Value>, next: Option<&Value>) -> Option<String> {
    let mut sections = Vec::new();
    if let Some(report) = last {
        sections.push(format!(
            "Last F1 race: {} at {} ({}).",
            text(report, "race_name", 150),
            text(report, "circuit_name", 150),
            text(report, "date", 35)
        ));
        if let Some(results) = report["results"].as_array() {
            let rows = results
                .iter()
                .take(10)
                .map(|r| {
                    format!(
                        "{} {} ({}) {}",
                        text(r, "position", 8),
                        text(r, "driver", 100),
                        text(r, "constructor", 80),
                        text(r, "time", 32)
                    )
                })
                .collect::<Vec<_>>();
            sections.push(rows.join("; "));
        }
        sections.push(text(report, "fred_commentary", 1500));
    }
    if let Some(row) = next {
        sections.push(format!(
            "Next F1 race: {} at {} ({}).",
            text(row, "race_name", 150),
            text(row, "circuit_name", 150),
            text(row, "date", 35)
        ));
    }
    if let Some(report) = preview {
        sections.push(text(report, "fred_commentary", 800));
    }
    if sections.is_empty() {
        return None;
    }
    Some(format!("Real racing. PitCrew's race reports and commentary follow. Use these results when answering, and acknowledge anything they do not establish.\n{}",sections.join("\n")))
}
impl Reports {
    pub fn get(
        &self,
        api: &PitCrewApiClient,
        coach: &str,
        question: &str,
        lang: &str,
        cancel: &AtomicBool,
    ) -> Option<String> {
        if !api.is_logged_in() || !relevant(coach, question) {
            return None;
        }
        if let Some((_, _, saved)) = self
            .0
            .lock()
            .unwrap()
            .as_ref()
            .filter(|(l, t, _)| l == lang && t.elapsed() < Duration::from_secs(1800))
        {
            return Some(saved.clone());
        }
        let year = DateTime::utc_now()
            .to_seconds_text()
            .get(..4)?
            .parse::<i32>()
            .ok()?;
        let races = |season| {
            api.get_real_races("f1", season, Some(cancel))
                .ok()
                .flatten()
                .and_then(|v| v.get("races")?.as_array().cloned())
                .unwrap_or_default()
        };
        let current = races(year);
        let winner = |row: &&Value| {
            row["status"].as_str().unwrap_or("completed") == "completed"
                && row["winner"].as_str().is_some_and(|s| !s.is_empty())
        };
        let mut last = current.iter().rev().find(winner).cloned();
        if last.is_none() {
            last = races(year - 1).iter().rev().find(winner).cloned();
        }
        let next = current.iter().find(|r| r["status"] == "upcoming");
        let report = |row: &Value| {
            api.get_real_race_report(row["race_id"].as_str()?, Some(lang), Some(cancel))
                .ok()
                .flatten()?
                .get("report")
                .filter(|r| r.is_object())
                .cloned()
        };
        let result = context(
            last.as_ref().and_then(report).as_ref(),
            next.and_then(report).as_ref(),
            next,
        )?;
        *self.0.lock().unwrap() = Some((lang.into(), Instant::now(), result.clone()));
        Some(result)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn learns_the_podium_only_from_the_report_and_limits_commentary() {
        let last = serde_json::json!({"race_name":"Monza","date":"2026-09-01","results":[{"position":1,"driver":"Fixture","time":"+2s"}],"fred_commentary":"x".repeat(2000)});
        assert!(relevant("Carlo", "wie won de vorige Formule 1?"));
        assert!(!relevant("Jack", "how much fuel?"));
        assert!(relevant("Fred", "standings?"));
        let prompt = context(Some(&last), None, None).unwrap();
        assert!(prompt.contains("1 Fixture"));
        assert!(!prompt.contains(&"x".repeat(1501)));
    }
}
