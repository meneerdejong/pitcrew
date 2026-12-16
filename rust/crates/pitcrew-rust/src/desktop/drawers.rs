//! A tab of the dashboard or the settings drawer, as the C# tab buttons (Padding 12,8, FontSize 11): the chosen tab
//! white and semibold on #30E63946, the others #80FFFFFF on nothing. The Community tab carries a red unread badge.
use eframe::egui;

pub(super) fn tab(ui: &mut egui::Ui, caption: &str, badge: usize, selected: bool) -> bool {
    let text = egui::RichText::new(crate::resources::caption(ui, caption)).size(11.).color(if selected {
        egui::Color32::WHITE
    } else {
        egui::Color32::from_white_alpha(0x80)
    });
    let text = if selected { text.strong() } else { text };
    let fill = if selected {
        egui::Color32::from_rgba_unmultiplied(0xE6, 0x39, 0x46, 0x30)
    } else {
        egui::Color32::TRANSPARENT
    };
    let inner = egui::Frame::new()
        .fill(fill)
        .inner_margin(egui::Margin::symmetric(12, 8))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                ui.add(egui::Label::new(text).selectable(false));
                if badge > 0 {
                    egui::Frame::new()
                        .fill(egui::Color32::from_rgb(0xE6, 0x39, 0x46))
                        .corner_radius(7)
                        .inner_margin(egui::Margin::symmetric(4, 0))
                        .show(ui, |ui| {
                            ui.add(egui::Label::new(egui::RichText::new(badge.to_string()).size(9.).strong().color(egui::Color32::WHITE)).selectable(false));
                        });
                }
            });
        });
    ui.interact(inner.response.rect, ui.id().with(("drawer-tab", caption)), egui::Sense::click())
        .on_hover_cursor(egui::CursorIcon::PointingHand)
        .clicked()
}
