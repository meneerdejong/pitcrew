use super::*;
use egui::{Align, Align2, FontId, Layout, Rect, Sense, Stroke, UiBuilder, ViewportCommand};

fn dot(ui: &mut egui::Ui, on: bool, key: &str) {
    let (area, response) = ui.allocate_exact_size(egui::vec2(12., 12.), Sense::hover());
    ui.painter().circle_filled(
        area.center(),
        4.,
        if on {
            Color32::from_rgb(78, 205, 135)
        } else {
            Color32::from_rgb(178, 79, 84)
        },
    );
    response.on_hover_text(L::get(key));
}
fn short_game(name: &str) -> &str {
    match name {
        "Automobilista 2" => "AMS2",
        "Assetto Corsa" => "AC",
        "Assetto Corsa Competizione" => "ACC",
        "Le Mans Ultimate" => "LMU",
        "RaceRoom Racing Experience" | "RaceRoom" => "R3E",
        "DiRT Rally 2.0" => "DR2",
        "BeamNG.drive" => "BNG",
        "Richard Burns Rally" => "RBR",
        _ => name,
    }
}
/// Height of the HUD bar before the HUD size is applied.
pub(super) fn height(mini: bool, trainer: bool) -> f32 {
    let base = if mini { 91. } else { 105. };
    base + brake_meter::row_height(mini, trainer)
}
impl Desktop {
    pub(super) fn apply_hud_mode(&mut self) {
        let json = serde_json::to_string(&self.mode).expect("mode enum");
        if let Err(e) = resources::save_setting(&self.root, "hud-mode.json", &json) {
            self.error = Some(e.to_string());
        }
        let _ = self.worker.stop.send(WorkerCommand::Mode(self.mode));
    }

    pub(super) fn cockpit(&mut self, ui: &mut egui::Ui, s: &Snapshot) {
        let size = egui::vec2(ui.available_width(), height(self.mini, self.coaches.brake_trainer));
        let (outer, grip) = ui.allocate_exact_size(size, Sense::drag());
        if grip.drag_started_by(egui::PointerButton::Primary) {
            ui.ctx().send_viewport_cmd(ViewportCommand::StartDrag);
        }
        // The bar fills the window's width; it is rounded only where no drawer is against it (desktop/window.rs).
        let panel = outer;
        let corners = super::window::hud_corners(self.dashboard, self.settings);
        ui.painter().rect_filled(panel, corners, super::window::HUD_FILL);
        ui.painter().rect_stroke(
            panel,
            corners,
            Stroke::new(1_f32, super::window::EDGE),
            egui::StrokeKind::Inside,
        );
        let mut inner = panel.shrink2(egui::vec2(8., 4.));
        let row = brake_meter::row_height(self.mini, self.coaches.brake_trainer);
        if row > 0. {
            let rect = Rect::from_min_size(inner.min, egui::vec2(inner.width(), row));
            brake_meter::paint(ui, rect, s.brake_meter);
            inner.min.y += row;
        }
        let rail = Rect::from_min_size(
            egui::pos2(inner.left(), inner.center().y - 34.),
            egui::vec2(34., 68.),
        );
        ui.scope_builder(
            UiBuilder::new()
                .max_rect(rail)
                .layout(Layout::top_down(Align::Center)),
            |ui| {
                ui.spacing_mut().item_spacing.y = 1.;
                if instruments::dashboard_icon(ui, self.dashboard)
                    .on_hover_text(L::get("x.dashboard"))
                    .clicked()
                {
                    self.dashboard = !self.dashboard;
                    self.mini = false;
                }
                ui.label(
                    RichText::new(s.live.game.map(short_game).unwrap_or("—"))
                        .size(9.)
                        .color(Color32::GRAY),
                );
                if instruments::settings_icon(ui, self.settings)
                    .on_hover_text(L::get("ui.settings.general"))
                    .clicked()
                {
                    self.settings = !self.settings;
                    self.mini = false;
                }
            },
        );
        ui.painter().vline(
            rail.right() + 1.,
            rail.y_range(),
            Stroke::new(1_f32, Color32::from_white_alpha(28)),
        );
        let actions_width = if self.mini { 39. } else { 88. };
        let meters = Rect::from_min_max(
            egui::pos2(rail.right() + 6., inner.center().y - 34.),
            egui::pos2(inner.right() - actions_width - 5., inner.center().y + 34.),
        );
        ui.scope_builder(UiBuilder::new().max_rect(meters), |ui| {
            ui.set_clip_rect(meters);
            instruments::hud(ui, s, self.mini);
        });
        let buttons = Rect::from_min_max(
            egui::pos2(inner.right() - actions_width, inner.top()),
            inner.max,
        );
        ui.scope_builder(
            UiBuilder::new()
                .max_rect(buttons)
                .layout(Layout::top_down(Align::Center)),
            |ui| {
                ui.set_width(actions_width);
                ui.spacing_mut().item_spacing = egui::vec2(2., 2.);
                if !self.mini {
                    ui.add_space(9.);
                }
                let draw = |ui: &mut egui::Ui| {
                    if s.mode.mode_button(ui, self.mode).clicked() {
                        self.mode = self.mode.next();
                        self.apply_hud_mode();
                    }
                    if ui
                        .small_button(if self.mini { "⊞" } else { "▬" })
                        .on_hover_text(L::get(if self.mini {
                            "ui.hud.tooltip_full"
                        } else {
                            "ui.hud.tooltip_mini"
                        }))
                        .clicked()
                    {
                        self.mini = !self.mini;
                        self.dashboard = false;
                        self.settings = false;
                    }
                    if ui
                        .small_button("−")
                        .on_hover_text(L::get("ui.window.minimize"))
                        .clicked()
                    {
                        ui.ctx().send_viewport_cmd(ViewportCommand::Minimized(true));
                    }
                    if ui
                        .small_button("×")
                        .on_hover_text(L::get("ui.window.close"))
                        .clicked()
                    {
                        ui.ctx().send_viewport_cmd(ViewportCommand::Close);
                    }
                };
                let mini = actions_width < 40.;
                if mini {
                    ui.vertical_centered(draw);
                } else {
                    ui.horizontal(draw);
                    ui.horizontal(|ui| {
                        ui.add_space(15.);
                        dot(ui, s.live.connected, "x.game_connection");
                        dot(ui, self.account.api.is_logged_in(), "x.server_connection");
                        dot(ui, s.session_id > 0, "x.recording");
                    });
                    ui.painter().text(
                        egui::pos2(buttons.center().x, buttons.center().y + 18.),
                        Align2::CENTER_CENTER,
                        crate::NAME,
                        FontId::proportional(9.),
                        Color32::from_rgb(201, 91, 99),
                    );
                }
            },
        );
    }
}
