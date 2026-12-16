//! The look of the C# settings pages (MainWindow.xaml, TAB 0, 1, 2 and 5): section headers in racing red at 10 pt,
//! sub-headers in teal at 9 pt, hints in white with alpha, flat buttons with padding 12,5 and two columns with a
//! 1-pixel #20FFFFFF line between them. Shared by the Account, General, AI and VR pages.
use eframe::egui::{self, Align, Color32, Layout, Margin, Response, RichText, Stroke, Ui};

pub const RED: Color32 = Color32::from_rgb(0xE6, 0x39, 0x46);
pub const TEAL: Color32 = Color32::from_rgb(0x4E, 0xCD, 0xC4);
pub const YELLOW: Color32 = Color32::from_rgb(0xFF, 0xD9, 0x3D);
pub const CORAL: Color32 = Color32::from_rgb(0xFF, 0x6B, 0x6B);

/// White with the alpha of a WPF #AAFFFFFF brush.
pub fn white(alpha: u8) -> Color32 {
    Color32::from_white_alpha(alpha)
}

/// The page frame: the C# Grid's Margin 15 (the drawer already has 8 at the sides).
pub fn page<R>(ui: &mut Ui, draw: impl FnOnce(&mut Ui) -> R) -> R {
    egui::Frame::new()
        .inner_margin(Margin { left: 7, right: 7, top: 15, bottom: 7 })
        .show(ui, draw)
        .inner
}

/// Two equal columns, 15 apart from a 1-pixel #20FFFFFF line, as the C# Grid with columns *, Auto, *.
pub fn columns(ui: &mut Ui, mut draw: impl FnMut(&mut Ui, usize)) {
    let spacing = ui.spacing().item_spacing;
    let width = ui.available_width();
    let column = ((width - 31.) / 2.).max(140.);
    let top = ui.cursor().min.y;
    let (line, height) = ui
        .horizontal_top(|ui| {
            ui.spacing_mut().item_spacing.x = 0.;
            let mut side = |ui: &mut Ui, index: usize| {
                ui.allocate_ui_with_layout(egui::vec2(column, 0.), Layout::top_down(Align::Min), |ui| {
                    ui.spacing_mut().item_spacing = spacing;
                    ui.set_width(column);
                    draw(ui, index);
                })
                .response
                .rect
                .height()
            };
            let left = side(ui, 0);
            ui.add_space(15.);
            let line = ui.cursor().min.x;
            ui.add_space(16.);
            let right = side(ui, 1);
            (line, left.max(right))
        })
        .inner;
    ui.painter()
        .vline(line + 0.5, top..=top + height, Stroke::new(1_f32, white(0x20)));
}

/// A section header (FontSize 10, bold) and the 8 below it.
pub fn header(ui: &mut Ui, text: impl Into<String>, color: Color32) {
    ui.add(egui::Label::new(RichText::new(text).size(10.).strong().color(color)).wrap());
    ui.add_space(5.);
}

/// A section header that follows other content (the C# Margin top 12 or 16).
pub fn header_at(ui: &mut Ui, top: f32, text: impl Into<String>, color: Color32) {
    ui.add_space(top);
    header(ui, text, color);
}

/// A teal sub-header (FontSize 9, bold), with the space the C# keeps above it.
pub fn sub(ui: &mut Ui, top: f32, text: impl Into<String>) {
    ui.add_space(top);
    ui.add(egui::Label::new(RichText::new(text).size(9.).strong().color(TEAL)).wrap());
    ui.add_space(1.);
}

/// Text in white with alpha that wraps, at the given size.
pub fn text(ui: &mut Ui, text: impl Into<String>, size: f32, alpha: u8) -> Response {
    ui.add(egui::Label::new(RichText::new(text).size(size).color(white(alpha))).wrap())
}

/// Coloured text that wraps.
pub fn colored(ui: &mut Ui, text: impl Into<String>, size: f32, color: Color32) -> Response {
    ui.add(egui::Label::new(RichText::new(text).size(size).color(color)).wrap())
}

/// A flat C# button: no border, the given background and text colour, padding 12,5.
pub fn button(ui: &mut Ui, text: impl Into<String>, fill: Color32, color: Color32) -> Response {
    button_sized(ui, text, fill, color, 11., egui::vec2(12., 5.))
}

/// A flat button with its own font size and padding (the C# 10-point buttons have padding 10,5 or 10,6).
pub fn button_sized(
    ui: &mut Ui,
    text: impl Into<String>,
    fill: Color32,
    color: Color32,
    size: f32,
    padding: egui::Vec2,
) -> Response {
    ui.scope(|ui| {
        ui.spacing_mut().button_padding = padding;
        ui.add(
            egui::Button::new(RichText::new(crate::resources::caption(ui, text)).size(size).color(color))
                .fill(fill)
                .stroke(Stroke::NONE)
                .corner_radius(2),
        )
    })
    .inner
    .on_hover_cursor(egui::CursorIcon::PointingHand)
}

/// A button that is only text (Background Transparent, BorderThickness 0).
pub fn link(ui: &mut Ui, text: impl Into<String>, size: f32, color: Color32) -> Response {
    ui.add(egui::Button::new(RichText::new(crate::resources::caption(ui, text)).size(size).color(color)).frame(false))
        .on_hover_cursor(egui::CursorIcon::PointingHand)
}

/// A one-line text box on #20FFFFFF with padding 8,5, as the C# TextBox and PasswordBox.
pub fn field<'t>(text: &'t mut dyn egui::TextBuffer) -> egui::TextEdit<'t> {
    egui::TextEdit::singleline(text)
        .background_color(white(0x20))
        .margin(Margin::symmetric(8, 5))
        .font(egui::FontId::proportional(11.))
        .desired_width(f32::INFINITY)
}

/// A 1-pixel #20FFFFFF line across the column (the C# Rectangle Height="1").
pub fn rule(ui: &mut Ui, above: f32, below: f32) {
    ui.add_space(above);
    let x = ui.available_rect_before_wrap().x_range();
    let y = ui.cursor().min.y;
    ui.painter().hline(x, y, Stroke::new(1_f32, white(0x20)));
    ui.add_space(below + 1.);
}

/// A small filled circle before a line of text (the C# Ellipse).
pub fn dot(ui: &mut Ui, size: f32, color: Color32) {
    let (rect, _) = ui.allocate_exact_size(egui::vec2(size, size), egui::Sense::hover());
    ui.painter().circle_filled(rect.center(), size / 2., color);
}

/// A rounded box (the C# Border with CornerRadius 4 and padding 8,6).
pub fn panel<R>(ui: &mut Ui, fill: Color32, draw: impl FnOnce(&mut Ui) -> R) -> R {
    egui::Frame::new()
        .fill(fill)
        .corner_radius(4)
        .inner_margin(Margin::symmetric(8, 6))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            draw(ui)
        })
        .inner
}
