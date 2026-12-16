//! Port of `Experiments/ExperimentDefinition.cs`.
//!
//! The server's answer is read from parsed JSON (`serde_json::Value`, the C# `JsonElement`) with the server's
//! property names. Times are seconds since 1970 (UTC), read from the ISO texts the server sends; the C#
//! `DateTime.TryParse` also takes other spellings of a date, which the server does not send.

use crate::championship::dotnet::parse_utc_iso;
use serde_json::Value;
use std::collections::HashMap;

/// A proef as the server sends it (GET /api/experiment/current, Server/routes/experiment_routes.py): what to do, in
/// which corner, and what to measure. The ids are those of Docs/experiments/season-1.json.
#[derive(Debug, Clone, PartialEq)]
pub struct ExperimentDefinition {
    pub slug: String,
    pub kind: String,
    pub rung: Option<String>,
    pub level: String,
    pub games: String,
    /// Which corner: "braked" (all braking corners), "one_heavy_braking", "one_slow" or "one_onto_straight".
    pub corners: String,
    pub detector: String,
    /// The two variants, A first; none for a score (the same brake point).
    pub variants: Vec<String>,
    /// What is compared, the first one decides.
    pub measures: Vec<String>,
    pub order: String,
    /// Counted passes per variant (or laps, for a score) before the proef is done.
    pub min_passes_each: i32,
}

impl Default for ExperimentDefinition {
    fn default() -> Self {
        Self {
            slug: String::new(),
            kind: String::new(),
            rung: None,
            level: "corner".to_owned(),
            games: "circuit".to_owned(),
            corners: "braked".to_owned(),
            detector: String::new(),
            variants: Vec::new(),
            measures: Vec::new(),
            order: "alternate".to_owned(),
            min_passes_each: 6,
        }
    }
}

impl ExperimentDefinition {
    /// The detectors the app can run (Fase 1: the four technique proeven); the others wait for Fase 2.
    pub const RUNNABLE: [&'static str; 4] = ["brake_point_spread", "brake_style", "apex_speed", "throttle_timing"];

    pub fn has_variants(&self) -> bool {
        self.variants.len() == 2
    }

    pub fn can_run(&self) -> bool {
        Self::RUNNABLE.contains(&self.detector.as_str()) && (self.has_variants() || self.detector == "brake_point_spread")
    }

    pub fn from_json(e: &Value) -> ExperimentDefinition {
        ExperimentDefinition {
            slug: str_of(e, "slug", ""),
            kind: str_of(e, "kind", ""),
            rung: e.get("rung").and_then(Value::as_str).map(str::to_owned),
            level: str_of(e, "level", "corner"),
            games: str_of(e, "games", "circuit"),
            corners: str_of(e, "corners", "braked"),
            detector: str_of(e, "detector", ""),
            variants: strings(e, "variants"),
            measures: strings(e, "measures"),
            order: str_of(e, "order", "alternate"),
            // A whole number that fits an int (`TryGetInt32`); anything else is the default.
            min_passes_each: e
                .get("min_passes_each")
                .and_then(Value::as_i64)
                .and_then(|n| i32::try_from(n).ok())
                .map_or(6, |n| n.max(1)),
        }
    }
}

fn str_of(e: &Value, name: &str, fallback: &str) -> String {
    e.get(name).and_then(Value::as_str).unwrap_or(fallback).to_owned()
}

fn strings(e: &Value, name: &str) -> Vec<String> {
    e.get(name)
        .and_then(Value::as_array)
        .map(|items| items.iter().filter_map(Value::as_str).map(str::to_owned).collect())
        .unwrap_or_default()
}

/// The week of a proef: when it runs, its texts in the app's language, and the group result so far.
#[derive(Debug, Clone, PartialEq)]
pub struct ExperimentWeek {
    /// The Monday the week starts on, as the server sends it ("2026-10-26").
    pub week_start: String,
    pub starts_at_utc: f64,
    pub ends_at_utc: f64,
    pub accept_until_utc: f64,
    pub closed: bool,
    pub experiment: ExperimentDefinition,
    /// title, question, steps, why, a_label, b_label.
    pub texts: HashMap<String, String>,
    /// The group result as the server sent it ({"drivers", "games": [...]}), raw.
    pub summary: Option<Value>,
}

impl ExperimentWeek {
    pub fn text(&self, field: &str) -> &str {
        self.texts.get(field).map_or("", String::as_str)
    }

    /// The label of a variant ("Brake straight"), or the id when the texts have none.
    pub fn label(&self, variant: &str) -> String {
        let text = match self.experiment.variants.iter().position(|v| v == variant) {
            Some(0) => self.text("a_label"),
            Some(1) => self.text("b_label"),
            _ => "",
        };
        if text.is_empty() { variant } else { text }.to_owned()
    }

    pub fn is_on(&self, utc: f64) -> bool {
        utc >= self.starts_at_utc && utc < self.ends_at_utc
    }

    /// The "week" object of the server's answer; `None` when it is missing or not a week.
    pub fn from_json(week: &Value) -> Option<ExperimentWeek> {
        let exp = week.as_object()?.get("experiment")?;
        let week_start = week.get("week_start")?.as_str()?;
        // The date alone: midnight of that day
        let start = if week_start.len() == 10 { parse_utc_iso(week_start)? } else { return None };
        let mut texts = HashMap::new();
        if let Some(t) = week.get("texts").and_then(Value::as_object) {
            for (name, value) in t {
                if let Some(text) = value.as_str() {
                    texts.insert(name.clone(), text.to_owned());
                }
            }
        }
        const DAY: f64 = 86_400.0;
        Some(ExperimentWeek {
            week_start: week_start.to_owned(),
            starts_at_utc: utc(week, "starts_at").unwrap_or(start),
            ends_at_utc: utc(week, "ends_at").unwrap_or(start + 7.0 * DAY),
            accept_until_utc: utc(week, "accept_until").unwrap_or(start + 8.0 * DAY + 12.0 * 3600.0),
            closed: week.get("closed").and_then(Value::as_bool) == Some(true),
            experiment: ExperimentDefinition::from_json(exp),
            texts,
            summary: week.get("summary").filter(|s| s.is_object()).cloned(),
        })
    }
}

fn utc(e: &Value, name: &str) -> Option<f64> {
    e.get(name).and_then(Value::as_str).and_then(parse_utc_iso)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    // The two reading checks of the C# `tools/proef-run --check`.
    #[test]
    fn a_definition_from_the_server_reads_back() {
        let parsed = ExperimentDefinition::from_json(&json!({
            "slug": "apex-speed", "kind": "technique", "detector": "apex_speed", "corners": "one_slow",
            "variants": ["normal", "faster"], "measures": ["tech_time", "exit_speed"], "min_passes_each": 8
        }));
        assert!(parsed.can_run() && parsed.min_passes_each == 8 && parsed.variants[1] == "faster");
        assert_eq!((parsed.slug.as_str(), parsed.kind.as_str(), parsed.corners.as_str()), ("apex-speed", "technique", "one_slow"));
        assert_eq!((parsed.level.as_str(), parsed.games.as_str(), parsed.order.as_str(), &parsed.rung), ("corner", "circuit", "alternate", &None));
        assert_eq!(parsed.measures, ["tech_time", "exit_speed"]);
    }

    #[test]
    fn what_is_missing_or_of_another_kind_keeps_the_default() {
        assert_eq!(ExperimentDefinition::from_json(&json!({})), ExperimentDefinition::default());
        assert_eq!(ExperimentDefinition::from_json(&json!(7)), ExperimentDefinition::default());
        let odd = ExperimentDefinition::from_json(&json!({
            "slug": 5, "rung": "trail_braking", "level": null, "variants": ["a", 2, "b", null], "measures": "tech_time",
            "min_passes_each": 0
        }));
        assert_eq!((odd.slug.as_str(), odd.rung.as_deref(), odd.level.as_str()), ("", Some("trail_braking"), "corner"));
        assert_eq!(odd.variants, ["a", "b"]);
        assert!(odd.measures.is_empty());
        assert_eq!(odd.min_passes_each, 1, "at least one");
        for (value, expected) in [(json!(-4), 1), (json!(6.5), 6), (json!("9"), 6), (json!(5_000_000_000i64), 6), (json!(12), 12)] {
            assert_eq!(ExperimentDefinition::from_json(&json!({ "min_passes_each": value })).min_passes_each, expected);
        }

        // Which proeven the app can run
        let def = |detector: &str, variants: &[&str]| ExperimentDefinition {
            detector: detector.to_owned(),
            variants: variants.iter().map(|v| v.to_string()).collect(),
            ..Default::default()
        };
        assert!(def("brake_style", &["straight", "trail"]).can_run());
        assert!(!def("brake_style", &[]).can_run(), "a comparison needs its two variants");
        assert!(def("brake_point_spread", &[]).can_run(), "the score proef has none");
        assert!(!def("brake_bias", &["base", "forward"]).can_run(), "waits for Fase 2");
        assert!(!def("brake_style", &["a", "b", "c"]).has_variants());
    }

    #[test]
    fn a_week_reads_back_with_its_labels() {
        let week = ExperimentWeek::from_json(&json!({
            "week_start": "2026-10-26", "starts_at": "2026-10-26T00:00:00Z", "ends_at": "2026-11-02T00:00:00Z",
            "experiment": {"slug": "x", "detector": "brake_style", "variants": ["straight", "trail"]},
            "texts": {"title": "T", "a_label": "Brake straight", "steps": 3}
        }))
        .unwrap();
        assert!(week.label("straight") == "Brake straight" && week.label("trail") == "trail" && week.label("other") == "other");
        // 1 November 2026 23:00:00 and 2 November 00:00:01, UTC
        let nov1_23 = parse_utc_iso("2026-11-01T23:00:00Z").unwrap();
        assert!(week.is_on(nov1_23) && !week.is_on(nov1_23 + 3601.0));
        assert!(!week.is_on(week.starts_at_utc - 1.0) && week.is_on(week.starts_at_utc));
        assert_eq!((week.text("title"), week.text("steps"), week.text("why")), ("T", "", ""));
        assert_eq!(week.week_start, "2026-10-26");
        // Not sent: a day and a half after the end
        assert_eq!(week.accept_until_utc, parse_utc_iso("2026-11-03T12:00:00Z").unwrap());
        assert!(!week.closed && week.summary.is_none());
        assert_eq!(week.experiment.slug, "x");
    }

    #[test]
    fn a_week_without_times_runs_seven_days_from_its_monday() {
        let week = ExperimentWeek::from_json(&json!({
            "week_start": "2026-10-26", "experiment": {}, "closed": true, "starts_at": 5, "ends_at": "soon",
            "accept_until": "2026-11-03T10:00:00+02:00", "summary": {"drivers": 12, "games": []}, "texts": []
        }))
        .unwrap();
        let monday = parse_utc_iso("2026-10-26").unwrap();
        assert_eq!((week.starts_at_utc, week.ends_at_utc), (monday, monday + 7.0 * 86_400.0));
        assert_eq!(week.accept_until_utc, parse_utc_iso("2026-11-03T08:00:00Z").unwrap());
        assert!(week.closed && week.texts.is_empty());
        assert_eq!(week.summary, Some(json!({"drivers": 12, "games": []})));

        for not_a_week in [
            json!(null),
            json!([]),
            json!({"week_start": "2026-10-26"}),
            json!({"experiment": {}}),
            json!({"experiment": {}, "week_start": null}),
            json!({"experiment": {}, "week_start": 20261026}),
            json!({"experiment": {}, "week_start": "next week"}),
            json!({"experiment": {}, "week_start": "2026-02-30"}),
        ] {
            assert_eq!(ExperimentWeek::from_json(&not_a_week), None, "{not_a_week}");
        }
        let summary_not_an_object = json!({"experiment": {}, "week_start": "2026-10-26", "summary": [1], "closed": "yes"});
        let week = ExperimentWeek::from_json(&summary_not_an_object).unwrap();
        assert!(week.summary.is_none() && !week.closed);
    }
}
