//! Port of `CoachAdviceBuilder.cs`: Jack's and Carlo's advice on the dashboard, from the numbers of the server's
//! session analysis, in the chosen language.
//!
//! The server wrote this advice in Dutch only, so the English app showed Dutch under Carlo, and Jack's advice failed
//! outright for a session analysed before its laps arrived. The judgement (which numbers matter, the thresholds)
//! follows the server's formatter.

use super::dotnet::{FmtArg, NEW_LINE};
use super::json::Json;
use super::l::L;
use std::cmp::Ordering;

static MISSING: Json = Json::Null;

pub fn jack(analysis: &Json) -> String {
    let mut lines: Vec<String> = Vec::new();
    let dm = obj(analysis, "driving_metrics");
    let sm = obj(analysis, "safety_metrics");
    let bench = obj(analysis, "benchmark_context");

    let best = num(dm, "best_lap");
    let has_best = matches!(best, Some(b) if b > 0.0);
    if has_best {
        lines.push(get(
            "advice.jack.laps",
            &[
                lap_text(best.unwrap_or(0.0)).into(),
                lap_text(num(dm, "average_lap").unwrap_or(0.0)).into(),
                lap_text(num(dm, "worst_lap").unwrap_or(0.0)).into(),
                (num(analysis, "valid_laps").unwrap_or(0.0) as i32).into(),
            ],
        ));
    } else {
        lines.push(L::get("advice.jack.no_laps"));
    }

    let track = obj(bench, "track_benchmark");
    if let Some(pct) = num(track, "player_percentile").filter(|p| *p > 0.0) {
        if let (Some(pos), Some(total)) = (num(track, "player_position"), num(track, "total_ranked_drivers")) {
            if total >= 3.0 {
                lines.push(get("advice.jack.rank", &[(pos as i32).into(), (total as i32).into(), pct.into()]));
            }
        }
        if let Some(delta) = num(track, "delta_to_top10_pct") {
            lines.push(if delta <= 0.0 {
                L::get("advice.jack.top10")
            } else {
                get(if delta < 2.0 { "advice.jack.top10_close" } else { "advice.jack.top10_far" }, &[delta.into()])
            });
        }
    }

    if let Some(std) = num(dm, "lap_consistency_std") {
        if has_best {
            lines.push(if std > 5.0 {
                get("advice.jack.consistency_low", &[std.into()])
            } else if std < 2.0 {
                get("advice.jack.consistency_great", &[std.into()])
            } else {
                get("advice.jack.consistency_ok", &[std.into()])
            });
        }
    }

    if let Some(trend) = num(dm, "improvement_trend") {
        if trend < -1.0 {
            lines.push(get("advice.jack.trend_better", &[(-trend).into()]));
        } else if trend > 1.0 {
            lines.push(get("advice.jack.trend_worse", &[trend.into()]));
        }
    }

    if let Some(overlap) = num(dm, "throttle_brake_overlap_pct").filter(|o| *o > 0.0) {
        if overlap > 2.0 {
            lines.push(get("advice.jack.overlap_high", &[overlap.into()]));
        } else if overlap < 1.0 {
            lines.push(get("advice.jack.overlap_clean", &[overlap.into()]));
        }
    }

    if let Some(off_track) = num(sm, "off_track_pct").filter(|o| *o > 5.0) {
        lines.push(get("advice.jack.off_track", &[off_track.into()]));
    }

    let ba = obj(analysis, "braking_analysis");
    if let Some(tb) = num(ba, "trail_braking_ratio") {
        let key = if tb > 60.0 {
            "advice.jack.trail_good"
        } else if tb > 30.0 {
            "advice.jack.trail_some"
        } else {
            "advice.jack.trail_none"
        };
        lines.push(get(key, &[tb.into()]));
    }
    if matches!(num(ba, "light_braking_pct"), Some(v) if v > 40.0) {
        lines.push(L::get("advice.jack.light_braking"));
    }

    let ta = obj(analysis, "throttle_analysis");
    if let Some(coast) = num(ta, "coasting_pct").filter(|c| *c > 15.0) {
        lines.push(get("advice.jack.coasting", &[coast.into()]));
    }
    if let Some(thr) = num(ta, "avg_throttle_when_accelerating").filter(|t| *t > 0.0 && *t < 70.0) {
        lines.push(get("advice.jack.throttle_soft", &[thr.into()]));
    }

    if let Some(angle) = num(obj(analysis, "steering_analysis"), "max_steering_angle").filter(|a| *a > 80.0) {
        lines.push(get("advice.jack.steering_high", &[angle.into()]));
    }

    if let Some(lat) = num(obj(analysis, "gforce_analysis"), "max_lateral_g").filter(|l| *l > 0.0 && *l < 1.5) {
        lines.push(get("advice.jack.lateral_low", &[lat.into()]));
    }

    // The sector with the largest gap between best and average.
    let sd = obj(dm, "sector_deltas");
    if sd.is_object() {
        struct Sector {
            name: String,
            delta: f64,
            best: f64,
            avg: f64,
        }
        let sectors: Vec<Sector> = sd
            .properties()
            .iter()
            .map(|(name, value)| Sector {
                name: name.replace("sector", ""),
                delta: num(value, "delta").unwrap_or(0.0),
                best: num(value, "best").unwrap_or(0.0),
                avg: num(value, "average").or_else(|| num(value, "avg")).unwrap_or(0.0),
            })
            .filter(|s| s.best > 0.0)
            .collect();
        if let Some(worst) = first_highest(&sectors, |s| s.delta) {
            lines.push(if worst.delta > 0.5 {
                get(
                    "advice.jack.sector_worst",
                    &[worst.name.as_str().into(), worst.best.into(), worst.avg.into(), worst.delta.into()],
                )
            } else {
                get("advice.jack.sectors_consistent", &[worst.delta.into()])
            });
        }
    }

    // The three corners that cost the most time per lap, with what to do about them.
    if let Json::Array(corners) = obj(dm, "corner_analysis") {
        for c in corners.iter().filter(|c| num(c, "time_delta").unwrap_or(0.0) > 0.0).take(3) {
            let entry = num(c, "avg_entry_speed").unwrap_or(0.0);
            let min = num(c, "avg_min_speed").unwrap_or(0.0);
            let exit = num(c, "avg_exit_speed").unwrap_or(0.0);
            lines.push(get(
                "advice.jack.corner",
                &[
                    corner_number(c).into(),
                    num(c, "time_delta").unwrap_or(0.0).into(),
                    entry.into(),
                    min.into(),
                    exit.into(),
                ],
            ));
            if entry > 0.0 && min > 0.0 {
                if entry - min > 80.0 {
                    lines.push(get("advice.jack.corner_speed_loss", &[(entry - min).into()]));
                }
                if exit > 0.0 && exit - min < 30.0 {
                    lines.push(get("advice.jack.corner_slow_exit", &[(exit - min).into()]));
                }
                if num(c, "trail_braking_pct").unwrap_or(0.0) < 20.0 {
                    lines.push(L::get("advice.jack.corner_no_trail"));
                }
            }
        }
    }

    // Where the fastest drivers of the community gain the most on you.
    if let Json::Array(cb) = obj(bench, "corner_benchmarks") {
        struct Gain<'a> {
            c: &'a Json,
            entry: f64,
            exit: f64,
        }
        let gains: Vec<Gain> = cb
            .iter()
            .map(|c| Gain {
                c,
                entry: num(c, "community_p90_entry").unwrap_or(0.0) - num(c, "player_entry_speed").unwrap_or(0.0),
                exit: num(c, "community_p90_exit").unwrap_or(0.0) - num(c, "player_exit_speed").unwrap_or(0.0),
            })
            .filter(|g| g.entry > 5.0 || g.exit > 5.0)
            .collect();
        if let Some(top) = first_highest(&gains, |g| g.entry + g.exit).filter(|g| g.c.is_object()) {
            let mut tips: Vec<String> = Vec::new();
            if top.entry > 5.0 {
                tips.push(get("advice.jack.opp_entry", &[top.entry.into()]));
            }
            if top.exit > 5.0 {
                tips.push(get("advice.jack.opp_exit", &[top.exit.into()]));
            }
            if num(top.c, "community_trail_braking").unwrap_or(0.0) > 70.0
                && num(top.c, "player_trail_braking").unwrap_or(0.0) < 30.0
            {
                tips.push(L::get("advice.jack.opp_trail"));
            }
            lines.push(get("advice.jack.opportunity", &[corner_number(top.c).into(), tips.join(", ").into()]));
        }
    }

    lines.join(NEW_LINE)
}

pub fn carlo(analysis: &Json) -> String {
    let mut lines: Vec<String> = Vec::new();
    let cm = obj(analysis, "car_management");
    let wheel = |e: &Json, w: &str| num(e, w).unwrap_or(0.0);

    let tt = obj(cm, "tyre_temp_avg");
    if tt.is_object() && matches!(num(tt, "fl"), Some(v) if v > 0.0) {
        lines.push(get(
            "advice.carlo.tyre_temps",
            &[wheel(tt, "fl").into(), wheel(tt, "fr").into(), wheel(tt, "rl").into(), wheel(tt, "rr").into()],
        ));
    }

    if let Some(lr) = num(cm, "tyre_balance_lr").filter(|v| v.abs() > 5.0) {
        lines.push(get(
            if lr > 0.0 { "advice.carlo.balance_left" } else { "advice.carlo.balance_right" },
            &[lr.abs().into()],
        ));
    }
    if let Some(fr) = num(cm, "tyre_balance_fr").filter(|v| v.abs() > 5.0) {
        lines.push(get(if fr > 0.0 { "advice.carlo.front_hot" } else { "advice.carlo.rear_hot" }, &[fr.abs().into()]));
    }

    let bt = obj(cm, "brake_temp_max");
    if bt.is_object() {
        let max = highest(bt.properties().iter().map(|(_, v)| v.as_f64().unwrap_or(0.0))).unwrap_or(0.0);
        if max > 800.0 {
            lines.push(get("advice.carlo.brakes_critical", &[max.into()]));
        } else if max > 600.0 {
            lines.push(get("advice.carlo.brakes_hot", &[max.into()]));
        }
    }

    if let Some(fpl) = num(cm, "fuel_per_lap_liters").filter(|v| *v > 0.0) {
        lines.push(get(
            "advice.carlo.fuel",
            &[
                fpl.into(),
                num(cm, "fuel_capacity_liters").unwrap_or(0.0).into(),
                num(cm, "fuel_start_liters").unwrap_or(0.0).into(),
                num(cm, "fuel_end_liters").unwrap_or(0.0).into(),
            ],
        ));
        if num(cm, "fuel_end_liters").unwrap_or(99.0) / fpl < 2.0 {
            lines.push(L::get("advice.carlo.fuel_low"));
        }
    }

    let tp = obj(cm, "tyre_pressure_avg");
    if tp.is_object() {
        let pressures: Vec<f64> = ["fl", "fr", "rl", "rr"].iter().map(|w| wheel(tp, w)).filter(|v| *v > 0.0).collect();
        if pressures.len() > 1 {
            let spread = spread(&pressures);
            if spread > 3.0 {
                lines.push(get("advice.carlo.pressure_spread", &[spread.into()]));
            }
        }
    }

    let td = obj(analysis, "tyre_degradation");
    if obj(td, "per_lap_tyre_temps").items().len() > 1 {
        let trend = num(td, "tyre_temp_trend").unwrap_or(0.0);
        lines.push(if trend > 10.0 {
            get("advice.carlo.temp_trend_up", &[trend.into()])
        } else if trend > 5.0 {
            get("advice.carlo.temp_trend_warm", &[trend.into()])
        } else if trend < -5.0 {
            get("advice.carlo.temp_trend_down", &[(-trend).into()])
        } else {
            L::get("advice.carlo.temp_stable")
        });
    }
    let wear = obj(td, "total_wear");
    if wear.is_object() {
        let w: Vec<f64> = ["fl", "fr", "rl", "rr"].iter().map(|k| wheel(wear, k)).collect();
        if w.iter().any(|v| *v > 0.0) {
            lines.push(get("advice.carlo.wear", &[w[0].into(), w[1].into(), w[2].into(), w[3].into()]));
            let worn: Vec<f64> = w.iter().copied().filter(|v| *v > 0.0).collect();
            if spread(&worn) > 5.0 {
                lines.push(L::get("advice.carlo.wear_uneven"));
            }
        }
    }

    let rha = obj(analysis, "ride_height_analysis");
    if rha.is_object() && rha.get("possible_bottoming") == Some(&Json::Bool(true)) {
        lines.push(L::get("advice.carlo.bottoming"));
    }

    if let Some(lat) = num(obj(analysis, "gforce_analysis"), "max_lateral_g").filter(|l| *l > 2.0) {
        lines.push(get("advice.carlo.lateral_high", &[lat.into()]));
    }

    if lines.is_empty() {
        lines.push(L::get("advice.carlo.nothing"));
    }
    lines.join(NEW_LINE)
}

fn get(key: &str, args: &[FmtArg]) -> String {
    L::get_args(key, args)
}

fn obj<'a>(e: &'a Json, name: &str) -> &'a Json {
    e.get(name).unwrap_or(&MISSING)
}

/// A number, or `None` when it is missing, null or not a number (the server stores None for "no laps yet").
fn num(e: &Json, name: &str) -> Option<f64> {
    e.number(name)
}

fn corner_number(c: &Json) -> String {
    c.get("corner_number").map_or_else(|| "?".to_owned(), Json::text)
}

/// `Comparer<double>.Default`: a NaN is below every number.
fn compare(a: f64, b: f64) -> Ordering {
    a.partial_cmp(&b).unwrap_or_else(|| b.is_nan().cmp(&a.is_nan()))
}

/// `OrderByDescending(key).First()`: of equal ones the first.
fn first_highest<T>(items: &[T], key: impl Fn(&T) -> f64) -> Option<&T> {
    let mut best: Option<&T> = None;
    for item in items {
        if best.is_none_or(|b| compare(key(item), key(b)) == Ordering::Greater) {
            best = Some(item);
        }
    }
    best
}

fn highest(values: impl Iterator<Item = f64>) -> Option<f64> {
    values.fold(None, |best: Option<f64>, v| Some(best.map_or(v, |b| if v > b { v } else { b })))
}

/// `Max() - Min()`.
fn spread(values: &[f64]) -> f64 {
    let max = values.iter().copied().fold(f64::NEG_INFINITY, f64::max);
    let min = values.iter().copied().fold(f64::INFINITY, f64::min);
    max - min
}

fn lap_text(seconds: f64) -> String {
    if seconds <= 0.0 {
        return "—".to_owned();
    }
    // 124.32 is 124.3199999... as a double
    let ms = (seconds * 1000.0).round_ties_even() as i64;
    format!("{}:{:02}.{:03}", ms / 60_000, ms / 1000 % 60, ms % 1000)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::phrases::localization_service::test_guard;

    #[test]
    fn a_session_without_laps_still_gets_advice() {
        let _guard = test_guard();
        let empty = Json::parse("{}").unwrap();
        assert_eq!(jack(&empty), L::get("advice.jack.no_laps"));
        assert_eq!(carlo(&empty), L::get("advice.carlo.nothing"));
        assert_eq!(jack(&Json::parse(r#"{"driving_metrics": {"best_lap": null}}"#).unwrap()), L::get("advice.jack.no_laps"));
    }

    #[test]
    fn the_numbers_of_an_analysis_become_lines() {
        let _guard = test_guard();
        let analysis = Json::parse(
            r#"{"valid_laps": 7, "driving_metrics": {"best_lap": 124.32, "average_lap": "125.5", "worst_lap": 0,
                 "lap_consistency_std": 1.2,
                 "corner_analysis": [{"corner_number": 4, "time_delta": 0.31, "avg_entry_speed": 210, "avg_min_speed": 90,
                                      "avg_exit_speed": 110, "trail_braking_pct": 5}]},
                "car_management": {"fuel_per_lap_liters": 2.5, "fuel_end_liters": 3}}"#,
        )
        .unwrap();
        let said = jack(&analysis);
        let lines: Vec<&str> = said.split(NEW_LINE).collect();
        assert_eq!(
            lines[0],
            L::get_args("advice.jack.laps", &["2:04.320".into(), "2:05.500".into(), "—".into(), 7.into()])
        );
        assert_eq!(lines[1], L::get_args("advice.jack.consistency_great", &[1.2.into()]));
        assert_eq!(lines[2], L::get_args("advice.jack.corner", &["4".into(), 0.31.into(), 210.0.into(), 90.0.into(), 110.0.into()]));
        assert_eq!(lines[3], L::get_args("advice.jack.corner_speed_loss", &[120.0.into()]));
        assert_eq!(lines[4], L::get_args("advice.jack.corner_slow_exit", &[20.0.into()]));
        assert_eq!(lines[5], L::get("advice.jack.corner_no_trail"));
        assert_eq!(lines.len(), 6);
        let said = carlo(&analysis);
        assert!(said.ends_with(&L::get("advice.carlo.fuel_low")), "{said}");
    }
}
