//! Values for the trial card. Keep these separate from the server payload so
//! changing the language also re-labels the driver's progress and last result.
use super::{fmt, utc_iso, ExperimentOutcome, ExperimentWeek, L};
use pitcrew_core::{
    coaching::TrackTurn,
    experiments::{ExperimentMeasures, ExperimentRunner},
};
use pitcrew_services::phrases::{
    dotnet::{f32_to_string, Culture},
    CornerCoachPhrases,
};
use serde::{Deserialize, Serialize};

pub(super) enum Progress {
    Laps(i32),
    Choosing,
    Reference(TrackTurn),
    Passes(TrackTurn, i32, i32, String),
}

impl From<&ExperimentRunner> for Progress {
    fn from(r: &ExperimentRunner) -> Self {
        if r.is_score() {
            Self::Laps(r.laps_done())
        } else if let Some(t) = r.turn() {
            match r.next() {
                Some(next) => Self::Passes(t.clone(), r.count_a(), r.count_b(), next.into()),
                None => Self::Reference(t.clone()),
            }
        } else {
            Self::Choosing
        }
    }
}

impl Progress {
    pub(super) fn text(&self, w: &ExperimentWeek) -> String {
        let target = w.experiment.min_passes_each.to_string();
        match self {
            Self::Laps(n) => fmt("ui.experiment.status.laps", &[n.to_string(), target]),
            Self::Choosing => L::get("ui.experiment.status.choosing"),
            Self::Passes(turn, a, b, next) if w.experiment.has_variants() => fmt(
                "ui.experiment.status.progress",
                &[
                    CornerCoachPhrases::short_name(turn),
                    w.label(&w.experiment.variants[0]),
                    a.to_string(),
                    target,
                    w.label(&w.experiment.variants[1]),
                    b.to_string(),
                    w.label(next),
                ],
            ),
            Self::Reference(turn) | Self::Passes(turn, ..) => fmt(
                "ui.experiment.status.reference",
                &[CornerCoachPhrases::short_name(turn)],
            ),
        }
    }
}

#[derive(Clone, Serialize, Deserialize)]
pub(super) enum ResultDisplay {
    Score {
        metres: f32,
        under: i32,
        corners: i32,
    },
    Ahead {
        variant: String,
        difference: f32,
        measure: String,
    },
    Unclear,
}

fn number(value: f32, unit: &str, culture: Culture) -> String {
    let digits = if unit == "s" { "0.00" } else { "0.0" };
    let value = f32_to_string(value, digits, culture).unwrap_or_default();
    format!("{value} {unit}")
}

impl ResultDisplay {
    pub(super) fn new(w: &ExperimentWeek, o: &ExperimentOutcome) -> Self {
        if let Some(metres) = o.score.filter(|v| v.is_finite()) {
            Self::Score {
                metres,
                under: o.corners_under,
                corners: o.corners,
            }
        } else if let (Some(best), Some(p)) = (
            o.better(&w.experiment),
            o.primary.as_ref().filter(|p| p.difference.is_finite()),
        ) {
            Self::Ahead {
                variant: best.into(),
                difference: p.difference.abs(),
                measure: p.measure.clone(),
            }
        } else {
            Self::Unclear
        }
    }

    pub(super) fn text(&self, w: &ExperimentWeek) -> String {
        match self {
            Self::Score {
                metres,
                under,
                corners,
            } => fmt(
                "ui.experiment.status.done_score",
                &[
                    number(*metres, "m", L::culture()),
                    under.to_string(),
                    corners.to_string(),
                ],
            ),
            Self::Ahead {
                variant,
                difference,
                measure,
            } => fmt(
                "ui.experiment.status.done_clear",
                &[
                    w.label(variant),
                    number(*difference, ExperimentMeasures::unit(measure), L::culture()),
                ],
            ),
            // The card shows the upload state separately, including conflicts and refusals.
            Self::Unclear => L::get("ui.experiment.status.done_unclear_private"),
        }
    }
}

/// "dddd d MMMM" of the last UTC day, including month names in the genitive.
/// Measured with DateTime.ToString and CultureInfo.GetCultureInfo on .NET 10.
pub(super) fn last_day(w: &ExperimentWeek, culture: Culture) -> String {
    let (days, months) = match culture.name {
        "nl" => ("maandag|dinsdag|woensdag|donderdag|vrijdag|zaterdag|zondag", "januari|februari|maart|april|mei|juni|juli|augustus|september|oktober|november|december"),
        "de" => ("Montag|Dienstag|Mittwoch|Donnerstag|Freitag|Samstag|Sonntag", "Januar|Februar|März|April|Mai|Juni|Juli|August|September|Oktober|November|Dezember"),
        "fr" => ("lundi|mardi|mercredi|jeudi|vendredi|samedi|dimanche", "janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre"),
        "es" => ("lunes|martes|miércoles|jueves|viernes|sábado|domingo", "enero|febrero|marzo|abril|mayo|junio|julio|agosto|septiembre|octubre|noviembre|diciembre"),
        "it" => ("lunedì|martedì|mercoledì|giovedì|venerdì|sabato|domenica", "gennaio|febbraio|marzo|aprile|maggio|giugno|luglio|agosto|settembre|ottobre|novembre|dicembre"),
        "pl" => ("poniedziałek|wtorek|środa|czwartek|piątek|sobota|niedziela", "stycznia|lutego|marca|kwietnia|maja|czerwca|lipca|sierpnia|września|października|listopada|grudnia"),
        "ko" => ("월요일|화요일|수요일|목요일|금요일|토요일|일요일", "1월|2월|3월|4월|5월|6월|7월|8월|9월|10월|11월|12월"),
        "ru" => ("понедельник|вторник|среда|четверг|пятница|суббота|воскресенье", "января|февраля|марта|апреля|мая|июня|июля|августа|сентября|октября|ноября|декабря"),
        "pt" => ("segunda-feira|terça-feira|quarta-feira|quinta-feira|sexta-feira|sábado|domingo", "janeiro|fevereiro|março|abril|maio|junho|julho|agosto|setembro|outubro|novembro|dezembro"),
        "ja" => ("月曜日|火曜日|水曜日|木曜日|金曜日|土曜日|日曜日", "1月|2月|3月|4月|5月|6月|7月|8月|9月|10月|11月|12月"),
        _ => ("Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday", "January|February|March|April|May|June|July|August|September|October|November|December"),
    };
    let seconds = (w.ends_at_utc as i64).saturating_sub(1);
    let date = utc_iso(seconds, 0);
    let weekday = (seconds.div_euclid(86400) + 3).rem_euclid(7);
    let month = date[5..7].parse::<usize>().unwrap_or_default();
    let day = date[8..10].trim_start_matches('0');
    let name = days.split('|').nth(weekday as usize).unwrap_or_default();
    let month = months
        .split('|')
        .nth(month.saturating_sub(1))
        .unwrap_or_default();
    format!("{name} {day} {month}")
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn trial_card_matches_dotnet_numbers_and_last_utc_day() {
        let nl = Culture::of("nl");
        let en = Culture::of("en");
        assert_eq!(number(2.4, "s", nl), "2,40 s");
        assert_eq!(number(2.4, "km/h", nl), "2,4 km/h");
        assert_eq!(number(2.4, "m/s²", en), "2.4 m/s²");
        assert_eq!(number(2., "m", en), "2.0 m");
        let w = ExperimentWeek::from_json(&json!({"week_start":"2026-11-30", "experiment":{}}))
            .unwrap();
        assert_eq!(last_day(&w, nl), "zondag 6 december");
        assert_eq!(last_day(&w, en), "Sunday 6 December");
        assert_eq!(last_day(&w, Culture::of("pl")), "niedziela 6 grudnia");
    }
}
