use eframe::egui::{self, Color32};
use pitcrew_core::{
    destruction::{StuntEvent, StuntEventKind as S},
    drift::{DriftEvent, DriftEventKind as D},
};
use pitcrew_services::phrases::L;
use std::time::{Duration, Instant};

use super::Glow;
#[derive(Clone, Copy, Debug, PartialEq)]
enum Effect {
    Spark,
    Spin,
    Shake,
    Debris,
}
#[derive(Clone, Debug)]
pub struct Burst {
    effect: Effect,
    text: String,
    started: Instant,
}
impl Burst {
    fn new(effect: Effect, key: &str, v: f32, part: Option<&str>) -> Self {
        let text = L::get(key);
        let amount = format!("{v:.0}");
        let text = if text.contains("{1}") {
            text.replace(
                "{0}",
                part.filter(|s| !s.is_empty())
                    .unwrap_or(&L::get("ui.drift.part")),
            )
            .replace("{1}", &amount)
        } else {
            text.replace("{0}", &amount)
        };
        Self {
            effect,
            text,
            started: Instant::now(),
        }
    }
    pub fn drift(e: &DriftEvent) -> Option<Self> {
        let (effect, key) = match e.kind {
            D::ChainBanked => (Effect::Spark, "ui.stunt.combo_banked"),
            D::NewBestChain => (Effect::Spark, "ui.stunt.new_best_combo"),
            D::ChainLostHit | D::ChainLostSpin => (Effect::Shake, "ui.stunt.combo_lost"),
            D::ChainLostCrash => (Effect::Shake, "ui.drift.crash"),
            D::Full360 => (Effect::Spin, "ui.stunt.donut"),
            D::PartLost => (Effect::Debris, "ui.drift.part_lost"),
            D::Contact if e.value > 0. => (Effect::Shake, "ui.drift.clean_touch"),
            _ => return None,
        };
        Some(Self::new(
            effect,
            key,
            if e.kind == D::Contact {
                e.value
            } else {
                e.points
            },
            e.text.as_deref(),
        ))
    }
    pub fn stunt(e: &StuntEvent) -> Self {
        let (effect, key) = match e.kind {
            S::Jump => (Effect::Spark, "jump"),
            S::BigAir => (Effect::Spark, "bigair"),
            S::Backflip => (Effect::Spin, "backflip"),
            S::Frontflip => (Effect::Spin, "frontflip"),
            S::BarrelRoll => (Effect::Spin, "barrelroll"),
            S::AirSpin => (Effect::Spin, "airspin"),
            S::Wheelie => (Effect::Spark, "wheelie"),
            S::NoseWheelie => (Effect::Spark, "nosewheelie"),
            S::TwoWheels => (Effect::Spark, "twowheels"),
            S::Donut => (Effect::Spin, "donut"),
            S::Save => (Effect::Spark, "save"),
            S::ComboBanked => (Effect::Spark, "combo_banked"),
            S::NewBestCombo => (Effect::Spark, "new_best_combo"),
            S::ComboLost => (Effect::Shake, "combo_lost"),
            S::CrashLanding => (Effect::Shake, "crash_landing"),
            S::Rollover => (Effect::Spin, "rollover"),
            S::PartLost => (Effect::Debris, "part_lost"),
            S::Crush => (Effect::Debris, "crush"),
            S::Wreck => (Effect::Debris, "wreck"),
        };
        let mut b = Self::new(
            effect,
            &format!("ui.stunt.{key}"),
            e.points,
            e.text.as_deref(),
        );
        if matches!(
            e.kind,
            S::Jump | S::BigAir | S::Wheelie | S::NoseWheelie | S::TwoWheels
        ) {
            b.text.push_str(&format!(" {:.1} s", e.value));
        }
        if matches!(
            e.kind,
            S::Backflip | S::Frontflip | S::BarrelRoll | S::AirSpin
        ) && e.value >= 2.
        {
            b.text.push_str(&format!(" ×{:.0}", e.value));
        }
        b
    }
    pub fn visible(&self) -> bool {
        self.started.elapsed() < Duration::from_millis(2500)
    }
}
pub fn paint(ui: &egui::Ui, rect: egui::Rect, glows: &[Glow], burst: Option<&Burst>) {
    let paint = ui.painter().with_clip_rect(rect);
    for glow in glows {
        glow.paint(&paint, rect);
    }
    let Some(b) = burst.filter(|b| b.visible()) else {
        return;
    };
    let t = b.started.elapsed().as_secs_f32();
    let alpha = ((2.5 - t) * 320.).clamp(0., 255.) as u8;
    let c = match b.effect {
        Effect::Spark => Color32::from_rgba_unmultiplied(255, 211, 97, alpha),
        Effect::Spin => Color32::from_rgba_unmultiplied(73, 205, 202, alpha),
        _ => Color32::from_rgba_unmultiplied(249, 104, 75, alpha),
    };
    let shake = if b.effect == Effect::Shake {
        (t * 44.).sin() * 6. * (-4. * t).exp()
    } else {
        0.
    };
    let at = rect.center() + egui::vec2(shake, 0.);
    let bounds = paint.text(
        at,
        egui::Align2::CENTER_CENTER,
        &b.text,
        egui::FontId::proportional(17.),
        c,
    );
    if t < 0.7 {
        for i in 0..12 {
            let theta = i as f32 * std::f32::consts::TAU / 12.
                + if b.effect == Effect::Spin { 5. * t } else { 0. };
            let dir = egui::vec2(theta.cos(), theta.sin());
            let distance = 12. + t * 40.;
            let p = at + dir * distance;
            if !bounds.contains(p) {
                if b.effect == Effect::Debris {
                    paint.rect_filled(egui::Rect::from_center_size(p, egui::vec2(4., 3.)), 0., c);
                } else {
                    paint.line_segment([p, p + dir * 4.], egui::Stroke::new(1.7_f32, c));
                }
            }
        }
    }
    ui.ctx().request_repaint_after(Duration::from_millis(30));
}
