//! For the screen and the AI chat: the state of the strategy as a snapshot with a readable summary.

use super::RaceEngineer;
use crate::championship::dotnet::custom_fixed_f32;
use crate::strategy::engineer_sample::EngineerSample;
use crate::strategy::engineer_values::{EngineerOutput, FuelSourceKind, StrategySnapshot};
use crate::strategy::maxf;
use crate::strategy::race_plan::{RaceLength, WeatherForecast};
use crate::strategy::strategy_calculator::{self, PlannedStop, StrategyResult};
use crate::strategy::tyre_compounds::CompoundKind;

/// `Environment.NewLine`, which `StringBuilder.AppendLine` puts after every line.
pub(super) const NEW_LINE: &str = if cfg!(windows) { "\r\n" } else { "\n" };

/// A float in a C# custom format with `decimals` fixed decimals ("0.00"), invariant culture.
fn en(value: f32, decimals: usize) -> String {
    custom_fixed_f32(value, decimals)
}

/// The same in Dutch (nl-NL): a decimal comma.
fn nl(value: f32, decimals: usize) -> String {
    custom_fixed_f32(value, decimals).replace('.', ",")
}

/// The C# custom format "0.#": one decimal, left out when it is zero.
fn up_to_one_decimal(value: f32) -> String {
    let text = custom_fixed_f32(value, 1);
    text.strip_suffix(".0").map_or(text.clone(), str::to_owned)
}

fn describe_stop_nl(s: &PlannedStop) -> String {
    let mut parts: Vec<String> = Vec::new();
    if s.fuel_to_add > 0.0 {
        parts.push(format!("{} l", en(s.fuel_to_add, 0)));
    }
    if s.change_tyres {
        parts.push(
            match s.compound {
                CompoundKind::Soft => "softs",
                CompoundKind::Medium => "mediums",
                CompoundKind::Hard => "hards",
                CompoundKind::Inter => "inters",
                CompoundKind::Wet => "regenbanden",
                _ => "nieuwe banden",
            }
            .to_owned(),
        );
    }
    if parts.is_empty() {
        parts.push("alleen de verplichte stop".to_owned());
    }
    parts.join(" + ")
}

fn describe_stop_en(s: &PlannedStop) -> String {
    let mut parts: Vec<String> = Vec::new();
    if s.fuel_to_add > 0.0 {
        parts.push(format!("{} L fuel", en(s.fuel_to_add, 0)));
    }
    if s.change_tyres {
        parts.push(if s.compound == CompoundKind::Unknown {
            "fresh tyres".to_owned()
        } else {
            format!("{} tyres", s.compound)
        });
    }
    if parts.is_empty() {
        parts.push("mandatory stop only".to_owned());
    }
    parts.join(" + ")
}

/// A lap time as `m:ss.t`, the way the C# takes it from a `TimeSpan` (whole ticks, nothing rounded up).
fn lap_time(seconds: f32) -> String {
    let ticks = (f64::from(seconds) * 10_000_000.0) as i64;
    let total_minutes = (ticks as f64 / 600_000_000.0) as i32;
    let secs = (ticks / 10_000_000) % 60;
    let millis = (ticks / 10_000) % 1000;
    format!("{}:{:02}.{}", total_minutes, secs, millis / 100)
}

impl<O: EngineerOutput> RaceEngineer<O> {
    pub(super) fn publish(&mut self, s: Option<&EngineerSample>) {
        let lpl = self.litres_per_lap();
        let live = self.race_like() && s.is_some_and(|s| s.race_started);
        let mut result: Option<StrategyResult> = None;
        let mut total = 0.0f32;

        if let Some(race) = self.race.as_ref().filter(|_| self.race_like()) {
            total = race.total_laps;
            result = Some(race.clone());
        } else if lpl > 0.0 && self.plan.is_set() {
            total = self.race_total_laps(None).0;
            if total > 0.0 {
                result = Some(strategy_calculator::plan(&self.input(None, total, true)));
            }
        }

        let mut nl_lines: Vec<String> = Vec::new();
        let mut en_lines: Vec<String> = Vec::new();
        nl_lines.push(format!(
            "Plan: {}{}",
            self.plan.describe(),
            if self.plan.source.is_empty() { String::new() } else { format!(" ({})", self.plan.source) }
        ));
        en_lines.push(format!("Race plan: {}", self.describe_english()));

        if lpl > 0.0 {
            nl_lines.push(format!("Verbruik: {} l/ronde ({})", nl(lpl, 2), self.fuel_source()));
            en_lines.push(format!(
                "Fuel use: {} L/lap ({})",
                en(lpl, 2),
                if self.fuel.has_estimate() { "measured this session" } else { "from earlier sessions" }
            ));
        } else {
            nl_lines.push(format!("Verbruik: {}", self.fuel_source()));
            en_lines.push("Fuel use: not measured yet".to_owned());
        }
        if self.avg_lap_time() > 0.0 {
            nl_lines.push(format!("Rondetijd: {}", lap_time(self.avg_lap_time())));
            en_lines.push(format!("Average lap: {}", lap_time(self.avg_lap_time())));
        }
        if self.tyre_wear_per_lap() > 0.0 {
            let wear = self.tyre_wear_per_lap() * 100.0;
            nl_lines.push(format!("Banden: {}% slijtage per ronde (slechtste band)", nl(wear, 2)));
            en_lines.push(format!("Tyre wear: {}% per lap (worst tyre)", en(wear, 2)));
        }

        if let Some(result) = result.as_ref() {
            if !result.pre_race {
                let fuel_now = s.map_or(self.last_fuel, |s| s.fuel_litres);
                let in_progress = s.map_or((self.last_laps + 1).max(1), |s| s.lap_in_progress());
                let lap = in_progress.min(total.ceil() as i32);
                nl_lines.push(format!("Nu: {} l in de tank, ronde {} van {}", nl(fuel_now, 1), lap, nl(total, 0)));
                en_lines.push(format!("Now: {} L in the tank, lap {} of {}", en(fuel_now, 1), lap, en(total, 0)));
            } else {
                nl_lines.push(format!("Race: {} ronden → start met {} l", nl(total, 0), nl(result.start_fuel, 0)));
                en_lines.push(format!("Race: {} laps, start with {} L", en(total, 0), en(result.start_fuel, 0)));
            }

            if result.fuel_save_per_lap > 0.0 {
                nl_lines.push(format!(
                    "Te kort: {} l → {} l per ronde besparen",
                    nl(result.litres_short_without_stop, 1),
                    nl(result.fuel_save_per_lap, 2)
                ));
                en_lines.push(format!(
                    "Short by {} L: save {} L per lap",
                    en(result.litres_short_without_stop, 1),
                    en(result.fuel_save_per_lap, 2)
                ));
            } else if result.stops.is_empty() {
                let margin = maxf(0.0, result.margin_at_flag);
                nl_lines.push(format!("Geen stop nodig, {} l over aan de finish", nl(margin, 1)));
                en_lines.push(format!("No stop needed, {} L left at the flag", en(margin, 1)));
            }
            for stop in &result.stops {
                nl_lines.push(format!("Stop ronde {}: {}", stop.lap, describe_stop_nl(stop)));
                en_lines.push(format!("Stop at the end of lap {}: {}", stop.lap, describe_stop_en(stop)));
            }
        }
        if self.pit_loss_measured {
            nl_lines.push(format!("Tijdverlies pitstop: {} s", en(self.pit_loss, 0)));
            en_lines.push(format!("Pit stop time loss: {} s", en(self.pit_loss, 0)));
        }

        let mut now_lap = 0;
        if result.as_ref().is_some_and(|r| !r.pre_race) {
            now_lap = s.map_or((self.last_laps + 1).max(1), |s| s.lap_in_progress()).min(total.ceil() as i32);
        }
        let source_kind = if self.plan.fuel_multiplier <= 0.0 {
            FuelSourceKind::Off
        } else if self.fuel.has_estimate() {
            FuelSourceKind::Measured
        } else if self.history.as_ref().is_some_and(|h| h.litres_per_lap > 0.0) {
            FuelSourceKind::History
        } else {
            FuelSourceKind::None
        };

        // `AppendLine` after every line and `TrimEnd()` over the whole.
        let join = |lines: &[String]| lines.join(NEW_LINE).trim_end().to_owned();
        let snapshot = StrategySnapshot {
            plan: self.plan.clone(),
            result,
            litres_per_lap: lpl,
            fuel_source: self.fuel_source(),
            avg_lap_time: self.avg_lap_time(),
            tyre_wear_per_lap: self.tyre_wear_per_lap(),
            live,
            fuel_now: s.map_or(self.last_fuel, |s| s.fuel_litres),
            lap_in_progress: s.map_or(0, |s| s.lap_in_progress()),
            summary: join(&nl_lines),
            summary_english: join(&en_lines),
            fuel_source_kind: source_kind,
            history_source: self.history.as_ref().map_or(String::new(), |h| h.source.clone()),
            total_laps: total,
            now_lap,
            pit_loss: if self.pit_loss_measured { self.pit_loss } else { 0.0 },
        };
        self.out.strategy_ready(&snapshot);
        self.latest_snapshot = Some(snapshot);
    }

    fn describe_english(&self) -> String {
        let plan = &self.plan;
        if !plan.is_set() {
            return "not set".to_owned();
        }
        let mut p = vec![if plan.length_kind == RaceLength::Laps {
            format!("{} laps", plan.laps)
        } else {
            format!("{} minutes", plan.minutes)
        }];
        if plan.fuel_multiplier != 1.0 {
            p.push(format!("fuel usage {}x", up_to_one_decimal(plan.fuel_multiplier)));
        }
        if plan.tyre_wear_multiplier != 1.0 {
            p.push(format!("tyre wear {}x", up_to_one_decimal(plan.tyre_wear_multiplier)));
        }
        if !plan.refuelling_allowed {
            p.push("no refuelling".to_owned());
        }
        if plan.mandatory_stops > 0 {
            p.push(format!("{} mandatory stop(s)", plan.mandatory_stops));
        }
        if plan.weather == WeatherForecast::RainExpected {
            p.push(if plan.weather_change_lap > 0 {
                format!("rain expected around lap {}", plan.weather_change_lap)
            } else {
                "rain expected".to_owned()
            });
        }
        if plan.weather == WeatherForecast::Wet {
            p.push("wet race".to_owned());
        }
        p.join(", ")
    }
}
