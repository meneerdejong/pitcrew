use eframe::egui::{self, LayerId, Pos2, Rect, Ui, UiBuilder};
use pitcrew_services::{phrases::L, storage::LocalTelemetryStore};
const SIZES: [i32; 6] = [90, 100, 115, 130, 150, 175];
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) struct Scale {
    pub hud: i32,
    pub text: i32,
}
impl Scale {
    pub fn load(store: &LocalTelemetryStore) -> Self {
        let read = |key| {
            store
                .get_coach_setting(key)
                .ok()
                .flatten()
                .and_then(|s| s.parse().ok())
                .filter(|n| SIZES.contains(n))
                .unwrap_or(100)
        };
        Self {
            hud: read("ui_hud_scale"),
            text: read("ui_text_size"),
        }
    }
    /// The C# TextSizeCombo under its teal header, then (PitCrew RUST, where the C# HUD has its own size button)
    /// the HUD size the same way.
    pub fn settings(&mut self, ui: &mut Ui, store: &LocalTelemetryStore) -> Result<(), String> {
        use crate::account::look;
        for (key, label, tip, v) in [
            ("ui_text_size", "ui.settings.text_size", Some("ui.settings.text_size_tooltip"), &mut self.text),
            ("ui_hud_scale", "ui.hud.scale", None, &mut self.hud),
        ] {
            look::sub(ui, 8., L::get(label));
            let before = *v;
            let combo = egui::ComboBox::from_id_salt(key)
                .width(ui.available_width())
                .selected_text(format!("{v}%"))
                .show_ui(ui, |ui| {
                    for n in SIZES {
                        ui.selectable_value(v, n, format!("{n}%"));
                    }
                })
                .response;
            if let Some(tip) = tip {
                combo.on_hover_text(L::get(tip));
            }
            if before != *v {
                if let Err(e) = store.save_coach_setting(key, &v.to_string()) {
                    *v = before;
                    return Err(e.to_string());
                }
            }
        }
        Ok(())
    }
}
/// Use a transformed egui layer so painter-based graphs and normal widgets share the same coordinates for hit testing.
pub(super) fn at<T>(ui: &mut Ui, percent: i32, id: &str, draw: impl FnOnce(&mut Ui) -> T) -> T {
    if percent == 100 {
        return draw(ui);
    }
    let scale = percent as f32 / 100.;
    let outer = ui.available_rect_before_wrap();
    let layer = LayerId::new(ui.layer_id().order, ui.id().with(id));
    ui.ctx().set_sublayer(ui.layer_id(), layer);
    let transform = egui::emath::TSTransform::from_translation(outer.min.to_vec2())
        * egui::emath::TSTransform::from_scaling(scale);
    let parent = ui
        .ctx()
        .layer_transform_to_global(ui.layer_id())
        .unwrap_or_default();
    ui.ctx().set_transform_layer(layer, parent * transform);
    let mut child = ui.new_child(
        UiBuilder::new()
            .id_salt(id)
            .layer_id(layer)
            .max_rect(Rect::from_min_size(Pos2::ZERO, outer.size() / scale)),
    );
    child.set_clip_rect(transform.inverse() * ui.clip_rect());
    let result = draw(&mut child);
    ui.advance_cursor_after_rect(transform * child.min_rect());
    result
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn persisted_percentages_and_scaled_widgets_keep_their_pointer_coordinates() {
        let d = tempfile::tempdir().unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(d.path().to_str()));
        store.save_coach_setting("ui_text_size", "130").unwrap();
        store.save_coach_setting("ui_hud_scale", "2000").unwrap();
        let scale = Scale::load(&store);
        assert_eq!((scale.text, scale.hud), (130, 100));
        let ctx = egui::Context::default();
        let mut center = Pos2::ZERO;
        let mut click = false;
        for i in 0..3 {
            let mut raw = egui::RawInput {
                screen_rect: Some(Rect::from_min_size(Pos2::ZERO, egui::vec2(640., 400.))),
                ..Default::default()
            };
            if i > 0 {
                raw.events.push(egui::Event::PointerMoved(center));
                raw.events.push(egui::Event::PointerButton {
                    pos: center,
                    button: egui::PointerButton::Primary,
                    pressed: i == 1,
                    modifiers: Default::default(),
                });
            }
            let _ = ctx.run(raw, |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| {
                    at(ui, 150, "scaled-test", |ui| {
                        let r = ui.button("test");
                        let tf = ui.ctx().layer_transform_to_global(ui.layer_id()).unwrap();
                        assert_eq!(tf.scaling, 1.5);
                        center = tf * r.rect.center();
                        click |= r.clicked();
                    })
                });
            });
        }
        assert!(click);
    }
}
