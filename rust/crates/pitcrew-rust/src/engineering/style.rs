//! The look of the C# coach pages (MainWindow.xaml, DASH TAB 2 and 3) for Carlo's and Fred's pages: the house colours,
//! the cards (#12FFFFFF, rounded 8, a coloured bar on the left), the small bold section titles and the sub-tab buttons.
use eframe::egui::{self, Color32, CornerRadius, Margin, RichText, Stroke};

pub(crate) const TEAL: Color32 = Color32::from_rgb(0x4E, 0xCD, 0xC4);
pub(crate) const RED: Color32 = Color32::from_rgb(0xE6, 0x39, 0x46);
pub(crate) const GOLD: Color32 = Color32::from_rgb(0xFF, 0xD9, 0x3D);
pub(crate) const PINK: Color32 = Color32::from_rgb(0xFF, 0x6B, 0x78);
pub(crate) const CORAL: Color32 = Color32::from_rgb(0xFF, 0x6B, 0x6B);
pub(crate) const CYAN: Color32 = Color32::from_rgb(0x00, 0xE5, 0xFF);
pub(crate) const PALE: Color32 = Color32::from_rgb(0xA8, 0xDA, 0xDC);
pub(crate) const ED_BLUE: Color32 = Color32::from_rgb(0x5B, 0xC0, 0xEB);
pub(crate) const GREY: Color32 = Color32::from_rgb(0x88, 0x88, 0x88);

/// A colour with the alpha of a XAML #AARRGGBB.
pub(crate) fn alpha(c: Color32, a: u8) -> Color32 {
    Color32::from_rgba_unmultiplied(c.r(), c.g(), c.b(), a)
}
/// #AAFFFFFF.
pub(crate) fn white(a: u8) -> Color32 {
    Color32::from_white_alpha(a)
}
/// #AA000000.
pub(crate) fn black(a: u8) -> Color32 {
    Color32::from_black_alpha(a)
}

pub(crate) fn text(s: impl Into<String>, size: f32, color: Color32) -> RichText {
    RichText::new(s).size(size).color(color)
}

/// A TextBlock with TextWrapping="Wrap".
pub(crate) fn wrap(ui: &mut egui::Ui, s: impl Into<String>, size: f32, color: Color32) -> egui::Response {
    ui.add(egui::Label::new(text(s, size, color)).wrap())
}

/// The bold 10 pt title of a card, with the margin below it.
pub(crate) fn title(ui: &mut egui::Ui, s: impl Into<String>, color: Color32, below: f32) {
    ui.add(egui::Label::new(text(s, 10., color).strong()).wrap());
    ui.add_space(below);
}

/// A Border: background, an optional 1 px outline, an optional 3 px bar on the left, rounded corners and padding. The
/// card takes the full width; `below` is its bottom margin.
pub(crate) struct Card {
    pub fill: Color32,
    pub outline: Option<Color32>,
    pub bar: Option<Color32>,
    pub bar_width: f32,
    pub radius: u8,
    pub padding: (i8, i8),
    pub below: f32,
}
impl Card {
    /// Background #12FFFFFF, rounded 8, padding 14,10, 12 below: most of Carlo's cards.
    pub(crate) fn new() -> Self {
        Self { fill: white(0x12), outline: None, bar: None, bar_width: 3., radius: 8, padding: (14, 10), below: 12. }
    }
    pub(crate) fn fill(mut self, c: Color32) -> Self {
        self.fill = c;
        self
    }
    pub(crate) fn outline(mut self, c: Color32) -> Self {
        self.outline = Some(c);
        self
    }
    pub(crate) fn bar(mut self, c: Color32) -> Self {
        self.bar = Some(c);
        self
    }
    pub(crate) fn bar_width(mut self, w: f32) -> Self {
        self.bar_width = w;
        self
    }
    pub(crate) fn radius(mut self, r: u8) -> Self {
        self.radius = r;
        self
    }
    pub(crate) fn padding(mut self, x: i8, y: i8) -> Self {
        self.padding = (x, y);
        self
    }
    pub(crate) fn below(mut self, b: f32) -> Self {
        self.below = b;
        self
    }
    pub(crate) fn show<R>(self, ui: &mut egui::Ui, add: impl FnOnce(&mut egui::Ui) -> R) -> R {
        let bar = self.bar.map_or(0., |_| self.bar_width);
        let mut frame = egui::Frame::new()
            .fill(self.fill)
            .corner_radius(self.radius)
            .inner_margin(Margin {
                left: self.padding.0.saturating_add(bar as i8),
                right: self.padding.0,
                top: self.padding.1,
                bottom: self.padding.1,
            });
        if let Some(c) = self.outline {
            frame = frame.stroke(Stroke::new(1.0_f32, c));
        }
        let inner = frame.show(ui, |ui| {
            ui.set_min_width(ui.available_width());
            add(ui)
        });
        if let Some(c) = self.bar {
            let r = inner.response.rect;
            let edge = egui::Rect::from_min_max(r.min, egui::pos2(r.min.x + bar, r.max.y));
            ui.painter().rect_filled(
                edge,
                CornerRadius { nw: self.radius, sw: self.radius, ne: 0, se: 0 },
                c,
            );
        }
        if self.below > 0. {
            ui.add_space(self.below);
        }
        inner.inner
    }
}

/// A small figure card: a 8-9 pt bold label in #80FFFFFF over a big value (the KPI tiles and Fred's report tiles).
pub(crate) fn tile(ui: &mut egui::Ui, fill: Color32, label: &str, label_size: f32, value: RichText) {
    egui::Frame::new()
        .fill(fill)
        .corner_radius(if label_size < 9. { 6 } else { 8 })
        .inner_margin(Margin::symmetric(10, 6))
        .show(ui, |ui| {
            ui.set_min_width(ui.available_width());
            ui.add(egui::Label::new(text(label, label_size, white(0x80)).strong()).truncate());
            ui.add(egui::Label::new(value).truncate());
        });
}

/// A sub-tab button as FredSubTabReports / FredSubTabRaces (Padding 14,6, FontSize 11): the chosen one white and
/// semibold on #30E63946, the other #80FFFFFF on nothing.
pub(crate) fn sub_tab(ui: &mut egui::Ui, caption: &str, selected: bool) -> bool {
    let label = text(caption, 11., if selected { Color32::WHITE } else { white(0x80) });
    let label = if selected { label.strong() } else { label };
    let inner = egui::Frame::new()
        .fill(if selected { alpha(RED, 0x30) } else { Color32::TRANSPARENT })
        .inner_margin(Margin::symmetric(14, 6))
        .show(ui, |ui| ui.add(egui::Label::new(label).selectable(false)));
    ui.interact(inner.response.rect, ui.id().with(("coach-sub-tab", caption)), egui::Sense::click())
        .on_hover_cursor(egui::CursorIcon::PointingHand)
        .clicked()
}

/// A Button with a transparent background and coloured text ("← Back to sessions").
pub(crate) fn link(ui: &mut egui::Ui, caption: &str, color: Color32) -> bool {
    ui.add(egui::Label::new(text(caption, 11., color)).sense(egui::Sense::click()))
        .on_hover_cursor(egui::CursorIcon::PointingHand)
        .clicked()
}

/// Severity → brush, as SeverityToBrush: red, yellow, else teal.
pub(crate) fn severity(s: &str) -> Color32 {
    match s {
        "red" => RED,
        "yellow" => GOLD,
        _ => TEAL,
    }
}
