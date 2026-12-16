//! The C# dashboard's look in egui: the house colours, cards with a coloured left edge, small bold captions and the bars
//! of the corner and braking rows (MainWindow.xaml, DASH TAB 0 and 1).
use eframe::egui::{self, Color32, CornerRadius, FontId, Margin, Rect, RichText, Stroke};

pub(crate) const RED: Color32 = Color32::from_rgb(0xE6, 0x39, 0x46);
pub(crate) const TEAL: Color32 = Color32::from_rgb(0x4E, 0xCD, 0xC4);
pub(crate) const GOLD: Color32 = Color32::from_rgb(0xFF, 0xD9, 0x3D);
pub(crate) const CYAN: Color32 = Color32::from_rgb(0x00, 0xE5, 0xFF);
pub(crate) const PINK: Color32 = Color32::from_rgb(0xFF, 0x6B, 0x78);
pub(crate) const SOFT_RED: Color32 = Color32::from_rgb(0xFF, 0x6B, 0x6B);
pub(crate) const LIGHT_BLUE: Color32 = Color32::from_rgb(0xA8, 0xDA, 0xDC);
pub(crate) const GREY: Color32 = Color32::from_rgb(0x88, 0x88, 0x88);

/// A WPF "#AARRGGBB" colour.
pub(crate) fn argb(v: u32) -> Color32 {
    Color32::from_rgba_unmultiplied((v >> 16) as u8, (v >> 8) as u8, v as u8, (v >> 24) as u8)
}
pub(crate) fn white(alpha: u8) -> Color32 {
    Color32::from_white_alpha(alpha)
}

/// A rounded card; `edge` paints the WPF BorderThickness="3,0,0,0" left edge, `stroke` a 1 px border all round.
pub(crate) fn card<R>(
    ui: &mut egui::Ui,
    fill: Color32,
    radius: u8,
    margin: (i8, i8),
    edge: Option<Color32>,
    stroke: Option<Color32>,
    add: impl FnOnce(&mut egui::Ui) -> R,
) -> egui::InnerResponse<R> {
    let mut frame = egui::Frame::new()
        .fill(fill)
        .corner_radius(radius)
        .inner_margin(Margin::symmetric(margin.0, margin.1));
    if let Some(c) = stroke {
        frame = frame.stroke(Stroke::new(1.0_f32, c));
    }
    let inner = frame.show(ui, |ui| {
        ui.set_min_width(ui.available_width());
        add(ui)
    });
    if let Some(c) = edge {
        let r = inner.response.rect;
        ui.painter().rect_filled(
            Rect::from_min_size(r.min, egui::vec2(3., r.height())),
            CornerRadius { nw: radius, sw: radius, ne: 0, se: 0 },
            c,
        );
    }
    inner
}

/// A caption as the C# FontSize/FontWeight/Foreground triple.
pub(crate) fn text(text: impl Into<String>, size: f32, bold: bool, color: Color32) -> RichText {
    let t = RichText::new(text).size(size).color(color);
    if bold {
        t.strong()
    } else {
        t
    }
}
/// The Consolas figures of the dashboard cards.
pub(crate) fn mono(text: impl Into<String>, size: f32, color: Color32) -> RichText {
    RichText::new(text).font(FontId::monospace(size)).color(color).strong()
}
pub(crate) fn label(ui: &mut egui::Ui, rich: RichText) -> egui::Response {
    ui.add(egui::Label::new(rich).selectable(false))
}
pub(crate) fn wrapped(ui: &mut egui::Ui, rich: RichText) -> egui::Response {
    ui.add(egui::Label::new(rich).wrap())
}

/// A bar of `width` px on a `full` px #18FFFFFF track.
pub(crate) fn bar(ui: &mut egui::Ui, full: f32, height: f32, width: f32, color: Color32) {
    let (r, _) = ui.allocate_exact_size(egui::vec2(full, height), egui::Sense::hover());
    let radius = (height / 2.).round() as u8;
    ui.painter().rect_filled(r, radius, white(0x18));
    let w = width.clamp(0., full);
    ui.painter()
        .rect_filled(Rect::from_min_size(r.min, egui::vec2(w, height)), radius, color);
}

/// A table cell of a fixed width (the WPF ColumnDefinition Width="95").
pub(crate) fn cell(ui: &mut egui::Ui, width: f32, add: impl FnOnce(&mut egui::Ui)) {
    let height = ui.spacing().interact_size.y.max(14.);
    ui.allocate_ui_with_layout(
        egui::vec2(width, height),
        egui::Layout::left_to_right(egui::Align::Center),
        |ui| {
            ui.set_min_width(width);
            add(ui)
        },
    );
}

/// "1:23.456" or "45.678"; "—" for nothing (the C# dashboard's FormatLapTime).
pub(crate) fn lap_time(seconds: f32) -> String {
    if !(seconds > 0. && seconds <= 600.) {
        return "—".into();
    }
    let ms = (f64::from(seconds) * 1000.).round() as i64;
    let (m, s, f) = (ms / 60_000, (ms / 1000) % 60, ms % 1000);
    if m > 0 {
        format!("{m}:{s:02}.{f:03}")
    } else {
        format!("{s}.{f:03}")
    }
}

/// 1234 → "1.2K", 2345678 → "2.3M" (the C# FormatNumber).
pub(crate) fn short_number(n: i64) -> String {
    if n >= 1_000_000 {
        format!("{:.1}M", n as f64 / 1_000_000.)
    } else if n >= 1_000 {
        format!("{:.1}K", n as f64 / 1_000.)
    } else {
        n.to_string()
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn figures_read_as_on_the_windows_dashboard() {
        assert_eq!(super::lap_time(83.4561), "1:23.456");
        assert_eq!(super::lap_time(45.6784), "45.678");
        assert_eq!(super::lap_time(0.), "—");
        assert_eq!(super::lap_time(f32::NAN), "—");
        assert_eq!(super::short_number(999), "999");
        assert_eq!(super::short_number(12_345), "12.3K");
        assert_eq!(super::short_number(2_345_678), "2.3M");
        assert_eq!(super::argb(0x80FF_FFFF).to_srgba_unmultiplied(), [255, 255, 255, 0x80]);
    }
}
