//! The look of the C# settings pages TAB 3 (Voices & texts), TAB 4 (Sound) and TAB 6 (Coaches), MainWindow.xaml: section
//! headers 10 bold racing red, captions #80FFFFFF, cards #0CFFFFFF with corner 6, flat buttons and chips.
use eframe::egui::{self, Color32, RichText};

pub const RED: Color32 = Color32::from_rgb(0xE6, 0x39, 0x46);
pub const TEAL: Color32 = Color32::from_rgb(0x4E, 0xCD, 0xC4);
pub const PURPLE: Color32 = Color32::from_rgb(0x6C, 0x5C, 0xE7);

/// White at the C# alpha (#80FFFFFF is `white(0x80)`).
pub fn white(alpha: u8) -> Color32 {
    Color32::from_white_alpha(alpha)
}
/// A colour at the C# alpha (#30E63946 is `tint(RED, 0x30)`).
pub fn tint(c: Color32, alpha: u8) -> Color32 {
    Color32::from_rgba_unmultiplied(c.r(), c.g(), c.b(), alpha)
}

/// A section header: FontSize 10, Bold, #E63946, 8 below.
pub fn header(ui: &mut egui::Ui, text: impl Into<String>) {
    ui.add(egui::Label::new(RichText::new(text.into()).size(10.).strong().color(RED)).wrap());
    ui.add_space(4.);
}
/// A small header in another colour (the teal "BUTTONS" of the Sound tab).
pub fn subheader(ui: &mut egui::Ui, text: impl Into<String>, color: Color32) {
    ui.add(egui::Label::new(RichText::new(text.into()).size(9.).strong().color(color)).wrap());
}
/// A caption or hint: wrapped, in white at an alpha.
pub fn text(ui: &mut egui::Ui, text: impl Into<String>, size: f32, alpha: u8) -> egui::Response {
    ui.add(egui::Label::new(RichText::new(text.into()).size(size).color(white(alpha))).wrap())
}
/// A line in a colour (status lines are teal in the C#).
pub fn colored(ui: &mut egui::Ui, text: impl Into<String>, size: f32, color: Color32) -> egui::Response {
    ui.add(egui::Label::new(RichText::new(text.into()).size(size).color(color)).wrap())
}

/// A card: Background #0CFFFFFF, CornerRadius 6, Padding 12,10 (10,8 on the Coaches tab).
pub fn card<R>(ui: &mut egui::Ui, margin: (i8, i8), add: impl FnOnce(&mut egui::Ui) -> R) -> R {
    egui::Frame::new()
        .fill(white(0x0C))
        .corner_radius(6)
        .inner_margin(egui::Margin::symmetric(margin.0, margin.1))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            add(ui)
        })
        .inner
}

/// A flat C# button: no border, its own background and text colour.
pub fn button(ui: &mut egui::Ui, text: impl Into<String>, fill: Color32, color: Color32, size: f32, enabled: bool) -> egui::Response {
    let pad = if size >= 11. { egui::vec2(10., 5.) } else { egui::vec2(8., 4.) };
    ui.scope(|ui| {
        ui.spacing_mut().button_padding = pad;
        ui.add_enabled(
            enabled,
            egui::Button::new(RichText::new(crate::resources::caption(ui, text)).size(size).color(color))
                .fill(fill)
                .stroke(egui::Stroke::NONE)
                .corner_radius(3),
        )
    })
    .inner
    .on_hover_cursor(egui::CursorIcon::PointingHand)
}
/// The grey #40FFFFFF button with white text that most of these pages use.
pub fn grey(ui: &mut egui::Ui, text: impl Into<String>, size: f32, enabled: bool) -> egui::Response {
    button(ui, text, white(0x40), Color32::WHITE, size, enabled)
}

/// A chip: the chosen one white and semibold on `fill`, the others #80FFFFFF on nothing (the persona, sub-tab and
/// language buttons of Coach Beheer, the talk routes of Sound).
pub fn chip(ui: &mut egui::Ui, text: impl Into<String>, selected: bool, fill: Color32, size: f32, pad: (i8, i8)) -> bool {
    let caption = RichText::new(text.into()).size(size).color(if selected { Color32::WHITE } else { white(0x80) });
    let caption = if selected { caption.strong() } else { caption };
    let inner = egui::Frame::new()
        .fill(if selected { fill } else { Color32::TRANSPARENT })
        .corner_radius(3)
        .inner_margin(egui::Margin::symmetric(pad.0, pad.1))
        .show(ui, |ui| ui.add(egui::Label::new(caption).selectable(false)));
    let id = inner.inner.id.with("chip");
    ui.interact(inner.response.rect, id, egui::Sense::click())
        .on_hover_cursor(egui::CursorIcon::PointingHand)
        .clicked()
}

/// A C# slider row: a label of a fixed width, the slider, the value of a fixed width. True when it moved.
pub fn slider<N: egui::emath::Numeric>(
    ui: &mut egui::Ui,
    label: &str,
    label_width: f32,
    value: &mut N,
    range: std::ops::RangeInclusive<N>,
    step: f64,
    shown: String,
    value_width: f32,
) -> bool {
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = 4.;
        if label_width > 0. {
            ui.add_sized(
                [label_width, 16.],
                egui::Label::new(RichText::new(label).size(if label_width < 30. { 9. } else { 10. }).color(white(0x80))),
            );
        }
        ui.spacing_mut().slider_width = (ui.available_width() - value_width - 8.).max(40.);
        let mut s = egui::Slider::new(value, range).show_value(false).trailing_fill(true);
        if step > 0. {
            s = s.step_by(step);
        }
        let moved = ui.add(s).changed();
        ui.add_sized([value_width, 16.], egui::Label::new(RichText::new(shown).size(9.).color(white(0x80))));
        moved
    })
    .inner
}

/// A combo box the C# way: white text on the dark field, as wide as `width`.
pub fn combo(id: impl std::hash::Hash, selected: impl Into<String>, width: f32) -> egui::ComboBox {
    egui::ComboBox::from_id_salt(id)
        .width(width)
        .selected_text(RichText::new(selected.into()).size(10.).color(Color32::WHITE))
}

/// Columns of equal width with a 1-px #20FFFFFF rule between them (the Sound tab's Rectangle columns).
pub fn ruled_columns<R>(ui: &mut egui::Ui, n: usize, rule: bool, add: impl FnOnce(&mut [egui::Ui]) -> R) -> R {
    ui.columns(n, |cols| {
        let out = add(cols);
        if rule {
            let top = cols.iter().map(|c| c.min_rect().top()).fold(f32::INFINITY, f32::min);
            let bottom = cols.iter().map(|c| c.min_rect().bottom()).fold(f32::NEG_INFINITY, f32::max);
            for c in cols.iter().skip(1) {
                let x = c.min_rect().left() - c.spacing().item_spacing.x / 2.;
                c.painter().vline(x, top..=bottom, egui::Stroke::new(1_f32, white(0x20)));
            }
        }
        out
    })
}
