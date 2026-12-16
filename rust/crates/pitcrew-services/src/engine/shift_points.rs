//! Port of `CoachingEngine.ShiftPoints.cs`: where to shift up in this car. The engine's measured power curve
//! (`CarPower`) and the gear ratios as this session shows them (`DrivenRatios`).
//!
//!  - The HUD's gear box flashes at the shift point of the gear when that lies before the limiter (`upshift_rpm`).
//!  - Carlo answers "when do I shift?".
//!  - Once a session, in practice, qualifying and time trial, Carlo says so when the driver holds the gears clearly
//!    too long or shifts clearly too early (`ShiftAdvice`, judged in power given away, not in rpm).
//!
//! Not on a rally stage, in drift or in the destruction mode. The log says what was found ("Awareness" lines).

use std::sync::Arc;

use pitcrew_core::coaching::{
    CarLimits, CarPower, DrivenRatios, LimitConfidence, ShiftAdvice, ShiftPlan, ShiftVerdictKind, TalkBackFacts,
};
use pitcrew_core::models::{GameState, SessionState, TelemetryData};
use pitcrew_core::strategy::{EngineerMessage, EngineerValue};

use super::CoachingEngine;

/// `{value:0}` inside `string.Create(CultureInfo.InvariantCulture, ...)`: the custom format of a whole number (seven
/// significant digits of the float, then a half upwards), not `F0` (the exact value, a half to even): 6450.5 rpm is
/// "6451" in the C#.
fn whole(value: f32) -> String {
    pitcrew_core::dotnet::number::custom_f32(value, 1, 0, 0)
}

const HUD_GEARS: i32 = 12;

/// `ShiftRatio`: what the next gear drops the engine speed to: from this session's own ratios once both gears were
/// driven, else the night's.
fn shift_ratio(ratios: &DrivenRatios, power: Option<&Arc<CarPower>>, gear: i32) -> Option<f32> {
    if let (Some(here), Some(next)) = (ratios.of(gear), ratios.of(gear + 1)) {
        if here > 0.0 {
            return Some(next / here);
        }
    }
    let power = power?;
    match (power.gears.get(&gear), power.gears.get(&(gear + 1))) {
        (Some(&k0), Some(&k1)) if k0 > 0.0 => Some(k1 / k0),
        _ => None,
    }
}

impl CoachingEngine {
    /// The measured engine of this session's car, or `None` when it has none good enough to speak of.
    pub fn car_power(&self) -> Option<&Arc<CarPower>> {
        self.car_power.as_ref()
    }

    /// From `adopt_car_limit` (session start).
    pub(super) fn adopt_car_power(&mut self, t: &TelemetryData, game_name: &str) {
        self.gear_ratios.reset();
        self.shift_watch.reset();
        self.shift_advice_said = false;
        self.shift_lap = -1;
        self.shift_published_at = f32::NEG_INFINITY;
        self.hud_shift_rpm = Vec::new();
        let power =
            if self.rally_mode || self.drift_mode || self.destruction_mode { None } else { CarLimits::power(game_name, &t.car_name) };
        self.car_power = power.clone().filter(|p| p.confidence >= LimitConfidence::Medium);
        let Some(p) = self.car_power.clone() else {
            let only = power.map(|p| format!(" (measured, but only {:?})", p.confidence)).unwrap_or_default();
            self.awareness_log(format!("Engine: none for {game_name} / {}{only}", t.car_name));
            return;
        };
        self.publish_shift_points();
        self.awareness_log(format!("Engine: {p}; shift with the usual ratios: {}", self.shift_text()));
    }

    /// Per gear that has a next gear: the engine speed to shift at, or `None` for "to the limiter".
    fn shift_points_now(&self) -> Vec<(i32, Option<f32>)> {
        let mut points = Vec::new();
        let Some(p) = self.car_power.as_ref() else {
            return points;
        };
        for gear in 2..HUD_GEARS {
            if let Some(ratio) = shift_ratio(&self.gear_ratios, Some(p), gear) {
                points.push((gear, p.shift_rpm(ratio)));
            }
        }
        points
    }

    fn shift_text(&self) -> String {
        let points = self.shift_points_now();
        if points.is_empty() {
            return "no ratios yet".to_string();
        }
        points
            .iter()
            .map(|(gear, rpm)| format!("{gear}>{} {}", gear + 1, rpm.map_or("limiter".to_string(), whole)))
            .collect::<Vec<_>>()
            .join(", ")
    }

    fn publish_shift_points(&mut self) {
        let mut table = vec![f32::NAN; HUD_GEARS as usize];
        for (gear, rpm) in self.shift_points_now() {
            if let Some(r) = rpm {
                table[gear as usize] = r;
            }
        }
        self.hud_shift_rpm = table;
    }

    /// For the HUD: the engine speed at which this gear is best left, or `None` when the car's engine is not known or
    /// this gear goes to the limiter (the HUD then keeps its own rule, just under the maximum).
    pub fn upshift_rpm(&self, gear: i32) -> Option<f32> {
        usize::try_from(gear).ok().and_then(|g| self.hud_shift_rpm.get(g)).copied().filter(|rpm| !rpm.is_nan())
    }

    /// Every telemetry frame (`analyze_telemetry`).
    pub(super) fn update_shift_points(&mut self, t: &TelemetryData) {
        if self.car_power.is_none() || t.game_state != GameState::IngamePlaying {
            return;
        }
        let now = self.core().coach_now_f32();
        self.gear_ratios.add(t.gear, t.rpm, t.speed, t.throttle, t.brake);
        self.shift_watch.add(now, t.gear, t.rpm, t.speed, t.throttle, t.brake);
        if now - self.shift_published_at >= 2.0 || now < self.shift_published_at {
            self.shift_published_at = now;
            self.publish_shift_points();
        }
        if t.laps_completed == self.shift_lap {
            return;
        }
        let first = self.shift_lap < 0;
        self.shift_lap = t.laps_completed;
        if !first {
            self.say_shift_advice(t);
        }
    }

    fn say_shift_advice(&mut self, t: &TelemetryData) {
        if self.shift_advice_said || !self.carlo_enabled() {
            return;
        }
        let Some(p) = self.car_power.clone() else {
            return;
        };
        if !matches!(
            t.session_state,
            SessionState::Practice | SessionState::Test | SessionState::Qualify | SessionState::TimeAttack
        ) {
            return;
        }
        let verdict =
            ShiftAdvice::judge(&p, |gear| shift_ratio(&self.gear_ratios, Some(&p), gear), self.shift_watch.shifts(), t.max_rpm);
        if verdict.kind == ShiftVerdictKind::None {
            return;
        }
        self.shift_advice_said = true;
        let (best, driven) = (ShiftPlan::hundred(verdict.best_rpm), ShiftPlan::hundred(verdict.driven_rpm));
        self.awareness_log(format!(
            "Carlo shift advice: {:?} out of gear {}: best {}, driven {} over {} shifts, {}% of the power given away at the shift",
            verdict.kind,
            verdict.gear,
            whole(verdict.best_rpm),
            whole(verdict.driven_rpm),
            verdict.shifts,
            whole(verdict.cost * 100.0)
        ));
        if best == driven {
            return;
        }
        let key = if verdict.kind == ShiftVerdictKind::Late { "ce_shift_late" } else { "ce_shift_early" };
        self.enqueue_carlo(EngineerMessage::new(1, "shift", 45.0).add(key, vec![EngineerValue::Int(best), EngineerValue::Int(driven)]));
    }

    /// For Carlo's answer to "when do I shift?".
    pub(super) fn fill_shift_facts(&self, f: &mut TalkBackFacts) {
        if self.car_power.is_none() {
            return;
        }
        f.shift = ShiftPlan::from(&self.shift_points_now());
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn the_shift_log_rounds_as_the_csharp_custom_format() {
        // "{x:0}" in the C#: a half goes up; "F0" would give 6450
        assert_eq!(super::whole(6450.5), "6451");
        assert_eq!(super::whole(6449.4), "6449");
        assert_eq!(super::whole(12.5), "13");
    }
}
