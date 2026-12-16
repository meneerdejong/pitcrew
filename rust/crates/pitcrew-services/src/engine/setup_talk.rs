//! Port of `CoachingEngine.SetupTalk.cs`: the driver tells Carlo what the car's setup can do, in its setup screen:
//! "rear camber is at the maximum", "no traction control on this car", "the tyre pressure can't go lower", or just
//! "it's already at the max" about the change he asked for last.
//!
//! Carlo takes it into the profile of the car he works with now, so his advice leaves it out at once, and into the
//! player's additions for this car (`setup_overrides`), so it holds every session after. A limit goes again by itself
//! when he advises the other way, and "it is adjustable" takes a setting back.

use pitcrew_core::coaching::{SetupFact, SetupFactKind};
use pitcrew_core::setup::{setup_overrides, Axle, SetupLimit, SetupParam, Slot};

use crate::phrases::dotnet::{self, FmtArg};
use crate::phrases::L;

use super::core::safe_format;
use super::CoachingEngine;

/// Settings that are set per axle; the others (a wing, TC, the diff) are one setting whatever axle is said.
fn per_axle(p: SetupParam) -> bool {
    matches!(
        p,
        SetupParam::TyrePressure
            | SetupParam::Camber
            | SetupParam::Toe
            | SetupParam::Caster
            | SetupParam::Springs
            | SetupParam::AntiRollBar
            | SetupParam::SlowBump
            | SetupParam::SlowRebound
            | SetupParam::FastBump
            | SetupParam::FastRebound
            | SetupParam::RideHeight
            | SetupParam::Packers
            | SetupParam::BrakeDucts
    )
}

/// A setting's name as the Carlo tab shows it (ui.setup.param.*), TC and ABS as they are.
fn setting_name(p: SetupParam) -> String {
    match p {
        SetupParam::TractionControl => "TC".to_string(),
        SetupParam::Abs => "ABS".to_string(),
        _ => {
            let mut key = String::from("ui.setup.param.");
            for (i, c) in p.name().chars().enumerate() {
                if i > 0 && dotnet::is_upper(c) {
                    key.push('_');
                }
                key.push_str(&dotnet::to_lower_invariant(&c.to_string()));
            }
            L::get(&key)
        }
    }
}

fn join_names(names: &[String]) -> String {
    match names {
        [] => String::new(),
        [one] => one.clone(),
        [first @ .., last] => L::get_args("speech.work_and", &[first.join(", ").into(), last.as_str().into()]),
    }
}

/// "the rear camber", "camber op de achteras", "the dampers": the settings as Carlo says them back.
fn settings_phrase(settings: &[Slot]) -> String {
    let mut ps: Vec<SetupParam> = Vec::new();
    for (p, _) in settings {
        if !ps.contains(p) {
            ps.push(*p);
        }
    }
    let is = |set: &[SetupParam]| ps.len() == set.len() && set.iter().all(|p| ps.contains(p));
    let name = if is(&[SetupParam::SlowBump, SetupParam::SlowRebound, SetupParam::FastBump, SetupParam::FastRebound]) {
        L::get("speech.setup_dampers")
    } else if is(&[SetupParam::DiffPower, SetupParam::DiffCoast, SetupParam::DiffPreload]) {
        L::get("speech.setup_diff")
    } else if is(&[SetupParam::FinalDrive, SetupParam::GearRatios]) {
        L::get("speech.setup_gearing")
    } else {
        join_names(&ps.iter().map(|p| setting_name(*p)).collect::<Vec<_>>())
    };
    let mut axles: Vec<Axle> = Vec::new();
    for (_, a) in settings {
        if !axles.contains(a) {
            axles.push(*a);
        }
    }
    if axles.len() != 1 || axles[0] == Axle::Both {
        return name;
    }
    let axle = L::get(if axles[0] == Axle::Front { "speech.axle_front" } else { "speech.axle_rear" });
    L::get_args("speech.setup_on_axle", &[name.into(), axle.into()])
}

impl CoachingEngine {
    /// What the driver said about the setup. Returns what Carlo answered, or "" when he is off.
    pub fn tell_setup(&mut self, fact: &SetupFact) -> String {
        self.pump();
        if !self.carlo_enabled() {
            return String::new();
        }
        self.ensure_engineer();
        let named = self.engineer.as_ref().and_then(|e| e.car()).map(|c| c.car.clone()).filter(|c| !c.is_empty());
        let car_name = named.unwrap_or_else(|| self.talk_back_tick.as_ref().map(|t| t.car_name.clone()).unwrap_or_default());
        let mut settings: Vec<Slot> = Vec::new();
        if !fact.params.is_empty() {
            for p in &fact.params {
                let slot = (*p, if per_axle(*p) { fact.axle } else { Axle::Both });
                if !settings.contains(&slot) {
                    settings.push(slot);
                }
            }
        } else if let Some(last) = self.engineer.as_ref().and_then(|e| e.last_advised()) {
            settings.push((last.param, last.axle));
        }
        if settings.is_empty() || car_name.is_empty() {
            self.sync_log(format!(
                "TalkBack: setup {}, but {}",
                fact.kind.name(),
                if car_name.is_empty() { "no car" } else { "no setting named and none advised" }
            ));
            return self.carlo_says("talk_setup_which", "");
        }

        let limit = match fact.kind {
            SetupFactKind::AtMax => Some(SetupLimit::AtMax),
            SetupFactKind::AtMin => Some(SetupLimit::AtMin),
            SetupFactKind::Fixed => Some(SetupLimit::Fixed),
            _ => None,
        };
        let adjustable = fact.kind == SetupFactKind::Adjustable;
        if let Some(car) = self.engineer.as_mut().and_then(|e| e.car_mut()) {
            for &(p, a) in &settings {
                if adjustable {
                    car.adjustable.insert(p);
                    setup_overrides::clear_evidence(car, p);
                    let keys: Vec<Slot> = car.limits.keys().filter(|k| k.0 == p).copied().collect();
                    for key in keys {
                        car.limits.remove(&key);
                    }
                } else if limit == Some(SetupLimit::Fixed) && a == Axle::Both {
                    car.adjustable.remove(&p);
                } else if let Some(l) = limit {
                    car.limits.insert((p, a), l);
                }
            }
        }
        setup_overrides::remember(&self.carlo_overrides_path, &car_name, limit, adjustable, &settings);
        let listed: Vec<String> = settings.iter().map(|(p, a)| format!("{p} {a}")).collect();
        self.sync_log(format!(
            "TalkBack: setup of {car_name}: {} {}{}",
            listed.join(", "),
            fact.kind.name(),
            if fact.params.is_empty() { " (the change advised last)" } else { "" }
        ));

        let trigger = match fact.kind {
            SetupFactKind::AtMax => "talk_setup_max",
            SetupFactKind::AtMin => "talk_setup_min",
            SetupFactKind::Fixed => "talk_setup_fixed",
            _ => "talk_setup_has",
        };
        let phrase = settings_phrase(&settings);
        self.carlo_says(trigger, &phrase)
    }

    /// Every engineer tick: a limit Carlo let go (he advised the other way) is let go in the saved additions too.
    pub(super) fn save_setup_limits_if_changed(&mut self) {
        let Some(car) = self.engineer.as_mut().and_then(|e| e.car_mut()).filter(|car| car.limits_changed) else {
            return;
        };
        car.limits_changed = false;
        if !car.car.is_empty() {
            setup_overrides::save_limits(&self.carlo_overrides_path, &car.car, &car.limits);
        }
    }

    fn carlo_says(&mut self, trigger: &str, setting: &str) -> String {
        let template = self.response("Carlo", trigger);
        if template.is_empty() {
            return String::new();
        }
        let text = safe_format(&template, &[FmtArg::from(setting)]).unwrap_or_default();
        if self.say_reply(&text, "Carlo") {
            text
        } else {
            String::new()
        }
    }
}
