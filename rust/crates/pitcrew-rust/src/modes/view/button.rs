//! A small monochrome button. Draw its four symbols directly since emoji
//! coverage differs between the two desktop font sets.
use super::{ModeChoice, ModeSnapshot};
use eframe::egui::{self, Color32, Sense, Shape, Stroke};
use pitcrew_services::phrases::L;

impl ModeSnapshot {
    pub fn mode_button(&self, ui: &mut egui::Ui, choice: ModeChoice) -> egui::Response {
        let (r, response) = ui.allocate_exact_size(egui::vec2(17., 17.), Sense::click());
        let mode = choice.effective(self.mode);
        let auto = choice == ModeChoice::Auto;
        let fg = if auto && !response.hovered() {
            Color32::from_white_alpha(155)
        } else {
            Color32::WHITE
        };
        let draw = ui.painter_at(r);
        let pos = |x, y| r.center() + egui::vec2(x, y);
        let stroke = Stroke::new(1.3_f32, fg);
        if response.hovered() {
            draw.rect_filled(r, 3., Color32::from_white_alpha(32));
        }
        match mode {
            ModeChoice::Race | ModeChoice::Auto => {
                draw.line_segment([pos(-5., -6.), pos(-5., 6.)], stroke);
                for i in 0..4 {
                    for j in 0..3 {
                        if (i + j) % 2 == 0 {
                            draw.rect_filled(
                                egui::Rect::from_min_size(
                                    pos(-4. + i as f32 * 2.5, -6. + j as f32 * 2.5),
                                    egui::vec2(2.5, 2.5),
                                ),
                                0.,
                                fg,
                            );
                        }
                    }
                }
            }
            ModeChoice::Drift => {
                let spiral = (0..=32).map(|i| {
                    let t = i as f32 / 32.;
                    r.center() + egui::Vec2::angled(t * 11.) * (0.8 + t * 5.8)
                });
                draw.add(Shape::line(spiral.collect(), stroke));
            }
            ModeChoice::Destruction => {
                let spark = (0..16).map(|i| {
                    r.center()
                        + egui::Vec2::angled(i as f32 * std::f32::consts::FRAC_PI_8)
                            * if i % 2 == 0 { 7. } else { 3. }
                });
                draw.add(Shape::closed_line(spark.collect(), stroke));
            }
            ModeChoice::Rally => {
                draw.add(Shape::closed_line(
                    vec![
                        pos(-7., 5.),
                        pos(-1., -6.),
                        pos(2., -1.),
                        pos(4., -3.),
                        pos(7., 5.),
                    ],
                    stroke,
                ));
                draw.line_segment([pos(-3., -2.), pos(1., -2.)], stroke);
            }
        }
        let key = if auto {
            "ui.mode.tooltip_auto"
        } else {
            "ui.mode.tooltip"
        };
        response
            .on_hover_cursor(egui::CursorIcon::PointingHand)
            .on_hover_text(L::get_args(key, &[mode.label().into()]))
    }
}
