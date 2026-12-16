//! The look of the C# Championship, PaintBooth and Betting pages (MainWindow.xaml, DASH TAB 6, 7 and 9, and the lists
//! MainWindow.Betting.cs builds): the house colours, the translucent cards, the flat buttons, the column grids of the
//! builder and the Consolas lines the code-behind lines up with spaces.
use eframe::egui::{self, Color32, RichText};
use pitcrew_services::phrases::{dotnet, L};

pub(crate) const TEAL: Color32 = Color32::from_rgb(0x4E, 0xCD, 0xC4);
/// #FFD166, the championship's titles.
pub(crate) const YELLOW: Color32 = Color32::from_rgb(0xFF, 0xD1, 0x66);
pub(crate) const RED: Color32 = Color32::from_rgb(0xE6, 0x39, 0x46);
pub(crate) const PURPLE: Color32 = Color32::from_rgb(0xA7, 0x8B, 0xFA);

/// White with alpha, as the XAML writes #80FFFFFF.
pub(crate) fn white(alpha: u8) -> Color32 {
    Color32::from_white_alpha(alpha)
}
/// A colour with alpha, as #30E63946.
pub(crate) fn alpha(color: Color32, a: u8) -> Color32 {
    Color32::from_rgba_unmultiplied(color.r(), color.g(), color.b(), a)
}
/// #60FFFFFF, the "Muted" brush.
pub(crate) fn muted() -> Color32 {
    white(0x60)
}
/// #C0FFFFFF, the "Normal" brush.
pub(crate) fn normal() -> Color32 {
    white(0xC0)
}

pub(crate) fn text(s: impl Into<String>, size: f32, color: Color32) -> RichText {
    RichText::new(s).size(size).color(color)
}
/// A TextBlock: wraps, cannot be selected.
pub(crate) fn label(ui: &mut egui::Ui, s: impl Into<String>, size: f32, color: Color32) -> egui::Response {
    ui.add(egui::Label::new(text(s, size, color)).wrap().selectable(false))
}
/// A bold TextBlock.
pub(crate) fn bold(ui: &mut egui::Ui, s: impl Into<String>, size: f32, color: Color32) -> egui::Response {
    ui.add(egui::Label::new(text(s, size, color).strong()).wrap().selectable(false))
}
/// One of the code-behind's Consolas lines (`Line(text, brush, size, bold)`): no wrapping, the columns are spaces.
pub(crate) fn line(ui: &mut egui::Ui, s: impl Into<String>, color: Color32, size: f32, strong: bool) -> egui::Response {
    let mut t = text(s, size, color).monospace();
    if strong {
        t = t.strong();
    }
    ui.add(egui::Label::new(t).extend().selectable(false))
}

/// A Border: fill, corner radius and padding.
pub(crate) fn card(fill: Color32, radius: u8, pad_x: i8, pad_y: i8) -> egui::Frame {
    egui::Frame::new().fill(fill).corner_radius(radius).inner_margin(egui::Margin::symmetric(pad_x, pad_y))
}

/// A flat button (BorderThickness 0): its text colour on its fill, with the button's padding.
pub(crate) fn button(
    ui: &mut egui::Ui,
    caption: impl Into<String>,
    size: f32,
    fill: Color32,
    color: Color32,
    pad: (f32, f32),
    enabled: bool,
) -> egui::Response {
    ui.scope(|ui| {
        ui.spacing_mut().button_padding = egui::vec2(pad.0, pad.1);
        let b = egui::Button::new(text(caption, size, color)).fill(fill).stroke(egui::Stroke::NONE).corner_radius(3);
        ui.add_enabled(enabled, b)
    })
    .inner
    .on_hover_cursor(egui::CursorIcon::PointingHand)
}
/// The red button: white on #30E63946, Padding 12,6, FontSize 11.
pub(crate) fn red(ui: &mut egui::Ui, caption: impl Into<String>, enabled: bool) -> egui::Response {
    button(ui, caption, 11., alpha(RED, 0x30), Color32::WHITE, (12., 6.), enabled)
}
/// A button in its own colour on #18 of it (#18FFD166 / #FFD166, #184ECDC4 / #4ECDC4), Padding 12,6, FontSize 11.
pub(crate) fn tinted(ui: &mut egui::Ui, caption: impl Into<String>, color: Color32, enabled: bool) -> egui::Response {
    button(ui, caption, 11., alpha(color, 0x18), color, (12., 6.), enabled)
}

/// A sub-tab button (Padding 14,6, FontSize 11): the chosen one white and semi-bold on #30E63946, the others #80FFFFFF on nothing.
pub(crate) fn sub_tab(ui: &mut egui::Ui, caption: &str, selected: bool) -> bool {
    let mut t = text(caption, 11., if selected { Color32::WHITE } else { white(0x80) });
    if selected {
        t = t.strong();
    }
    ui.scope(|ui| {
        ui.spacing_mut().button_padding = egui::vec2(14., 6.);
        ui.add(
            egui::Button::new(t)
                .fill(if selected { alpha(RED, 0x30) } else { Color32::TRANSPARENT })
                .stroke(egui::Stroke::NONE)
                .corner_radius(3),
        )
    })
    .inner
    .on_hover_cursor(egui::CursorIcon::PointingHand)
    .clicked()
}

/// A text box as the WPF TextBox of the builder: a fixed width, FontSize 11.
pub(crate) fn text_box(ui: &mut egui::Ui, value: &mut String, width: f32) -> egui::Response {
    ui.add(egui::TextEdit::singleline(value).desired_width(width).font(egui::FontId::proportional(11.)))
}

/// A row of a DataGrid: cells of fixed widths (`None` takes what is left), its background, the line under it.
pub(crate) struct Grid {
    pub widths: Vec<Option<f32>>,
    pub height: f32,
}
impl Grid {
    /// The width every column gets in a row `total` wide.
    pub fn columns(&self, total: f32, spacing: f32) -> Vec<f32> {
        let fixed: f32 = self.widths.iter().flatten().sum();
        let stars = self.widths.iter().filter(|w| w.is_none()).count().max(1) as f32;
        let gaps = spacing * self.widths.len().saturating_sub(1) as f32;
        let star = ((total - fixed - gaps) / stars).max(60.);
        self.widths.iter().map(|w| w.unwrap_or(star)).collect()
    }
    /// Keep a single horizontal offset for the header and the independently scrolling rows.
    pub fn table(
        &self,
        ui: &mut egui::Ui,
        id: &'static str,
        min_flexible: f32,
        captions: &[(String, Option<String>)],
        rows: impl FnOnce(&mut egui::Ui),
    ) {
        let minimum = self.widths.iter().map(|w| w.unwrap_or(min_flexible)).sum::<f32>()
            + Self::GAP * self.widths.len().saturating_sub(1) as f32;
        let width = (ui.available_width() - ui.spacing().scroll.allocated_width()).max(minimum);
        egui::ScrollArea::horizontal()
            .id_salt((id, "columns"))
            .show(ui, |ui| {
                ui.set_width(width);
                self.header(ui, captions);
                egui::ScrollArea::vertical()
                    .id_salt(id)
                    .max_height(360.)
                    .min_scrolled_height(180.)
                    .show(ui, |ui| {
                        ui.set_width(width);
                        rows(ui);
                    });
            });
    }
    const GAP: f32 = 4.;

    /// Reserve the whole row once. A wide widget (e.g. a DragValue in edit mode)
    /// must never stretch later cells or change the width offered to the next row.
    pub fn row(&self, ui: &mut egui::Ui, fill: Color32, mut cell: impl FnMut(&mut egui::Ui, usize)) {
        let (rect, response) = ui.allocate_exact_size(egui::vec2(ui.available_width(), self.height), egui::Sense::hover());
        ui.painter().rect_filled(rect, 0., fill);
        ui.painter().hline(rect.x_range(), rect.max.y, egui::Stroke::new(1_f32, white(0x14)));
        let mut x = rect.left();
        for (i, w) in self.columns(rect.width(), Self::GAP).into_iter().enumerate() {
            let bounds = egui::Rect::from_min_size(egui::pos2(x, rect.top()), egui::vec2(w, rect.height()));
            let mut column = ui.new_child(egui::UiBuilder::new()
                .id_salt(response.id.with(i))
                .max_rect(bounds)
                .layout(egui::Layout::left_to_right(egui::Align::Center)));
            column.shrink_clip_rect(bounds);
            column.add_space(4.);
            cell(&mut column, i);
            x += w + Self::GAP;
        }
    }
    /// The header row (ChampColumnHeader): #A0FFFFFF, FontSize 10, on #18FFFFFF; a header may carry a tooltip.
    pub fn header(&self, ui: &mut egui::Ui, captions: &[(String, Option<String>)]) {
        self.row(ui, white(0x18), |ui, i| {
            if let Some((caption, tip)) = captions.get(i) {
                let r = ui.add(egui::Label::new(text(caption, 10., white(0xA0))).truncate().selectable(false));
                if let Some(tip) = tip {
                    r.on_hover_text(tip);
                }
            }
        });
    }
    /// The alternating row background of the grids: #06FFFFFF, then #0CFFFFFF.
    pub fn stripe(index: usize) -> Color32 {
        white(if index % 2 == 0 { 0x06 } else { 0x0C })
    }
}

/// A number in the app's language with .NET's format ("N2", "N4"): how the C# grids and lists print it.
pub(crate) fn number(value: f64, spec: &str) -> String {
    dotnet::f64_to_string(value, spec, dotnet::Culture::of(&L::lang())).unwrap_or_else(|_| format!("{value:.2}"))
}

/// Cut to a column's width, the code-behind's `Trim`: "Long name…".
pub(crate) fn trim(s: &str, max: usize) -> String {
    if s.chars().count() <= max {
        s.to_owned()
    } else {
        s.chars().take(max.saturating_sub(1)).chain(['…']).collect()
    }
}
/// `{text,-width}`: padded on the right.
pub(crate) fn left(s: &str, width: usize) -> String {
    let n = s.chars().count();
    format!("{s}{}", " ".repeat(width.saturating_sub(n)))
}
/// `{text,width}`: padded on the left.
pub(crate) fn right(s: &str, width: usize) -> String {
    let n = s.chars().count();
    format!("{}{s}", " ".repeat(width.saturating_sub(n)))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn columns_trim_and_pad_like_the_csharp_lines() {
        assert_eq!(trim("Interlagos Historic", 10), "Interlago…");
        assert_eq!(trim("Spa", 10), "Spa");
        assert_eq!(left("Pos", 5), "Pos  ");
        assert_eq!(right("12", 5), "   12");
        let g = Grid { widths: vec![Some(52.), None, Some(58.)], height: 22. };
        let w = g.columns(400., 4.);
        assert_eq!(w[0], 52.);
        assert_eq!(w[1], 400. - 52. - 58. - 8.);
    }
}
