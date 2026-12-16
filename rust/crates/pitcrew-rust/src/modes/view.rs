mod button;
mod hud;
use super::{feedback::Feedback, ModeController};
use eframe::egui;
use pitcrew_core::rally::{CarCondition, ConditionArea};
use pitcrew_services::phrases::L;
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum ModeChoice {
    #[default]
    Auto,
    Race,
    Drift,
    Destruction,
    Rally,
}
impl ModeChoice {
    const ALL: [Self; 5] = [
        Self::Auto,
        Self::Race,
        Self::Drift,
        Self::Destruction,
        Self::Rally,
    ];

    pub fn next(self) -> Self {
        Self::ALL[(self as usize + 1) % Self::ALL.len()]
    }

    pub(super) fn effective(self, automatic: Self) -> Self {
        match (self, automatic) {
            (Self::Auto, Self::Auto) => Self::Race,
            (Self::Auto, value) => value,
            (value, _) => value,
        }
    }
    fn label(self) -> String {
        L::get(match self {
            Self::Auto => "ui.drift.mode_auto",
            Self::Race => "ui.drift.mode_race",
            Self::Drift => "ui.drift.mode_drift",
            Self::Rally => "ui.drift.mode_rally",
            Self::Destruction => "ui.drift.mode_destruction",
        })
    }
    pub fn picker(&mut self, ui: &mut egui::Ui) -> bool {
        let before = *self;
        egui::ComboBox::from_id_salt("hud-mode")
            .width(ui.available_width())
            .selected_text(self.label())
            .show_ui(ui, |ui| {
                for option in Self::ALL {
                    ui.selectable_value(self, option, option.label());
                }
            });
        *self != before
    }
}

#[derive(Clone, Debug, Default)]
pub struct ModeSnapshot {
    mode: ModeChoice,
    feedback: Feedback,
    drift_phase: pitcrew_core::drift::DriftState,
    drift_points: f32,
    chain: f32,
    multiplier: f32,
    slip: f32,
    best_chain: f32,
    wall: Option<f32>,
    other: Option<f32>,
    stunt_data: bool,
    destruction: f32,
    style: f32,
    meter: f32,
    air: Option<f32>,
    combo: Option<(i32, f32)>,
    rally_waiting: bool,
    rally_finished: bool,
    area: ConditionArea,
    rally_time: f32,
    distance: f32,
    length: Option<f32>,
    delta: Option<f32>,
    split: Option<(usize, f32)>,
    condition: Option<CarCondition>,
    pacenote: String,
}

impl ModeSnapshot {
    pub fn idle(mode: ModeChoice) -> Self {
        Self {
            mode: mode.effective(ModeChoice::Race),
            rally_waiting: true,
            ..Self::default()
        }
    }

    pub fn switched(choice: ModeChoice, automatic: ModeChoice) -> String {
        let key = if choice == ModeChoice::Auto {
            "ui.mode.switched_auto"
        } else {
            "ui.mode.switched"
        };
        L::get_args(key, &[choice.effective(automatic).label().into()])
    }
}

impl ModeController {
    pub fn snapshot(&self) -> ModeSnapshot {
        use pitcrew_core::{destruction::DestructionScorer, rally::StageState};
        let finite = |v: f32| v.is_finite().then_some(v);
        let prox = self.last_input.proximity;
        ModeSnapshot {
            mode: self.mode,
            feedback: self.feedback.clone(),
            drift_phase: self.drift.phase(),
            drift_points: self.drift.stats().total_points,
            chain: self.drift.chain_points(),
            multiplier: self.drift.multiplier(),
            slip: self.drift.slip_angle_deg(),
            best_chain: self.drift.stats().best_chain_points,
            wall: finite(prox.wall_nearest),
            other: finite(prox.other_gap),
            stunt_data: self.last_input.stunt.is_some(),
            destruction: self.destruction.stats().destruction_points,
            style: self.destruction.stats().style_points,
            meter: self.destruction.destruction_meter(),
            air: self
                .destruction
                .in_air()
                .then(|| self.destruction.air_time()),
            combo: self.destruction.combo_active().then(|| {
                (
                    self.destruction.combo_tricks(),
                    self.destruction.combo_time_left() * DestructionScorer::COMBO_GAP_SECONDS,
                )
            }),
            rally_waiting: self.rally.phase() == StageState::Waiting,
            rally_finished: self.rally.phase() == StageState::Finished,
            area: self.rally.condition_area(),
            rally_time: self.rally.time(),
            distance: self.rally.distance(),
            length: finite(self.rally.length()),
            delta: finite(if self.rally.phase() == StageState::Finished {
                self.rally.stats().delta_to_best
            } else {
                self.rally.live_delta()
            }),
            split: finite(self.rally.last_split_delta()).map(|d| (self.rally.splits().len(), d)),
            condition: self
                .last_input
                .reports_damage
                .then(|| self.rally.condition()),
            pacenote: self.last_input.pacenote.clone(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mode_button_cycles_the_settings_order_and_hud_renders_in_both_sizes() {
        let mut selected = ModeChoice::Auto;
        let ctx = egui::Context::default();
        for expected in [
            ModeChoice::Race,
            ModeChoice::Drift,
            ModeChoice::Destruction,
            ModeChoice::Rally,
            ModeChoice::Auto,
        ] {
            selected = selected.next();
            assert_eq!(selected, expected);
            let mode = ModeSnapshot::idle(selected);
            let special = !matches!(selected, ModeChoice::Race | ModeChoice::Auto);
            for mini in [false, true] {
                let frame = ctx.run(Default::default(), |ctx| {
                    egui::CentralPanel::default().show(ctx, |ui| {
                        let _ = mode.mode_button(ui, selected);
                        assert_eq!(mode.draw_hud(ui, mini), special);
                    });
                });
                assert!(!frame.shapes.is_empty());
            }
        }
        assert_eq!(
            ModeChoice::Auto.effective(ModeChoice::Destruction),
            ModeChoice::Destruction
        );
    }
}
