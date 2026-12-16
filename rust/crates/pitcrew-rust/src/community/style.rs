//! The look of the C# Community, Leaderboard and Quiz pages (MainWindow.xaml, DASH TAB 4, 5 and 10): the house colours,
//! the flat sub-tab buttons, the translucent cards and the small flat buttons the code-behind builds.
use eframe::egui::{self, Color32, RichText};
use pitcrew_services::{phrases::L, storage::DateTime};

pub(crate) const RED: Color32 = Color32::from_rgb(0xE6, 0x39, 0x46);
pub(crate) const TEAL: Color32 = Color32::from_rgb(0x4E, 0xCD, 0xC4);
/// #FFD166, the titles of the gallery, the fastest laps and the championship.
pub(crate) const YELLOW: Color32 = Color32::from_rgb(0xFF, 0xD1, 0x66);
/// #FFD93D, the Paddock's heading and Fred's colour.
pub(crate) const GOLD: Color32 = Color32::from_rgb(0xFF, 0xD9, 0x3D);
pub(crate) const PURPLE: Color32 = Color32::from_rgb(0xA7, 0x8B, 0xFA);
/// #FF6B6B, a list that did not load.
pub(crate) const ERROR: Color32 = Color32::from_rgb(0xFF, 0x6B, 0x6B);

/// White with alpha, as the XAML writes #80FFFFFF.
pub(crate) fn white(alpha: u8) -> Color32 {
    Color32::from_white_alpha(alpha)
}
/// A colour with alpha, as #30E63946.
pub(crate) fn alpha(color: Color32, a: u8) -> Color32 {
    Color32::from_rgba_unmultiplied(color.r(), color.g(), color.b(), a)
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

/// A sub-tab button (Padding 14,6, FontSize 11): the chosen one white on #30E63946, the others #80FFFFFF on nothing.
pub(crate) fn sub_tab(ui: &mut egui::Ui, caption: &str, badge: usize, selected: bool) -> bool {
    let inner = egui::Frame::new()
        .fill(if selected { alpha(RED, 0x30) } else { Color32::TRANSPARENT })
        .inner_margin(egui::Margin::symmetric(14, 6))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                let color = if selected { Color32::WHITE } else { white(0x80) };
                ui.add(egui::Label::new(text(caption, 11., color)).selectable(false));
                if badge > 0 {
                    egui::Frame::new().fill(RED).corner_radius(7).inner_margin(egui::Margin::symmetric(4, 0)).show(ui, |ui| {
                        let n = if badge > 99 { "99+".to_owned() } else { badge.to_string() };
                        ui.add(egui::Label::new(text(n, 9., Color32::WHITE).strong()).selectable(false));
                    });
                }
            });
        });
    ui.interact(inner.response.rect, ui.id().with(("sub-tab", caption)), egui::Sense::click())
        .on_hover_cursor(egui::CursorIcon::PointingHand)
        .clicked()
}

/// A row of sub-tabs with 4 between them; returns the index clicked.
pub(crate) fn sub_tabs(ui: &mut egui::Ui, tabs: &[(String, usize)], selected: usize) -> Option<usize> {
    let mut clicked = None;
    ui.horizontal_wrapped(|ui| {
        ui.spacing_mut().item_spacing = egui::vec2(4., 4.);
        for (i, (caption, badge)) in tabs.iter().enumerate() {
            if sub_tab(ui, caption, *badge, i == selected) {
                clicked = Some(i);
            }
        }
    });
    clicked
}

/// The height a two-column sub-tab fills: what is left of the drawer, at least `least` (and something sane inside a
/// scroll area, where the height has no end).
pub(crate) fn page_height(ui: &egui::Ui, least: f32) -> f32 {
    let h = ui.available_height();
    if h.is_finite() { h.max(least) } else { least.max(400.) }
}

/// A Border: fill, corner radius and padding.
pub(crate) fn card(fill: Color32, radius: u8, pad_x: i8, pad_y: i8) -> egui::Frame {
    egui::Frame::new().fill(fill).corner_radius(radius).inner_margin(egui::Margin::symmetric(pad_x, pad_y))
}

/// A flat button: white text on a fill, no border (the C# buttons with BorderThickness 0).
pub(crate) fn button(ui: &mut egui::Ui, caption: impl Into<String>, size: f32, fill: Color32, pad: (f32, f32)) -> egui::Response {
    button_colored(ui, caption, size, fill, Color32::WHITE, pad, true)
}

pub(crate) fn button_colored(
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

/// The Social page's button (Padding 8,3, FontSize 10): #30E63946 when it is the strong one, else #20FFFFFF.
pub(crate) fn small(ui: &mut egui::Ui, caption: impl Into<String>, strong: bool) -> egui::Response {
    button(ui, caption, 10., if strong { alpha(RED, 0x30) } else { white(0x20) }, (8., 3.))
}
/// The same button, greyed out: a label that cannot be clicked ("Friend", "Sent", "Member").
pub(crate) fn small_off(ui: &mut egui::Ui, caption: impl Into<String>) {
    button_colored(ui, caption, 10., white(0x20), white(0x80), (8., 3.), false);
}

/// A list entry as the C# builds it from a Button (HorizontalContentAlignment Left, the panel's whole width).
pub(crate) fn list_button(ui: &mut egui::Ui, caption: impl Into<String>, size: f32, fill: Color32, pad: (i8, i8)) -> egui::Response {
    let caption = caption.into();
    let inner = egui::Frame::new()
        .fill(fill)
        .corner_radius(3)
        .inner_margin(egui::Margin::symmetric(pad.0, pad.1))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.add(egui::Label::new(text(caption.clone(), size, Color32::WHITE)).truncate().selectable(false));
        });
    let id = ui.id().with(("list-button", &caption, inner.response.rect.min.y as i32));
    let response = ui.interact(inner.response.rect, id, egui::Sense::click()).on_hover_cursor(egui::CursorIcon::PointingHand);
    if response.hovered() {
        ui.painter().rect_filled(inner.response.rect, 3, white(0x10));
    }
    response
}

/// A button that is only its text (the Paddock's Like, Comments and Follow).
pub(crate) fn flat(ui: &mut egui::Ui, caption: impl Into<String>, size: f32, color: Color32) -> egui::Response {
    ui.add(egui::Label::new(text(caption, size, color)).selectable(false).sense(egui::Sense::click()))
        .on_hover_cursor(egui::CursorIcon::PointingHand)
}

/// The ChipRadio of the Paddock filter: #20FFFFFF with a #30FFFFFF rim, chosen #40FFD93D with a #FFD93D rim.
pub(crate) fn chip(ui: &mut egui::Ui, caption: &str, selected: bool) -> bool {
    let inner = egui::Frame::new()
        .fill(if selected { alpha(GOLD, 0x40) } else { white(0x20) })
        .stroke(egui::Stroke::new(1.0_f32, if selected { GOLD } else { white(0x30) }))
        .corner_radius(12)
        .inner_margin(egui::Margin::symmetric(10, 3))
        .show(ui, |ui| {
            ui.add(egui::Label::new(text(caption, 10., if selected { Color32::WHITE } else { white(0xB0) })).selectable(false));
        });
    ui.interact(inner.response.rect, ui.id().with(("chip", caption)), egui::Sense::click())
        .on_hover_cursor(egui::CursorIcon::PointingHand)
        .clicked()
}

/// A text box on a translucent field, as the C# boxes with Background #15FFFFFF and no border.
pub(crate) fn field(ui: &mut egui::Ui, edit: egui::TextEdit<'_>, fill: Color32) -> egui::Response {
    egui::Frame::new()
        .fill(fill)
        .corner_radius(4)
        .inner_margin(egui::Margin::symmetric(8, 5))
        .show(ui, |ui| ui.add(edit.frame(false).text_color(Color32::WHITE)))
        .inner
}

/// A round disc with the writer's initials in their colour (the Paddock's avatar).
pub(crate) fn avatar(ui: &mut egui::Ui, name: &str, color: Color32, size: f32) {
    let initials: String = name
        .split_whitespace()
        .filter_map(|w| w.chars().next().filter(|c| c.is_alphabetic()))
        .take(2)
        .flat_map(char::to_uppercase)
        .collect();
    let (rect, _) = ui.allocate_exact_size(egui::vec2(size, size), egui::Sense::hover());
    ui.painter().circle_filled(rect.center(), size / 2., color);
    ui.painter().text(
        rect.center(),
        egui::Align2::CENTER_CENTER,
        if initials.is_empty() { "?".into() } else { initials },
        egui::FontId::proportional((size * 0.36).round()),
        Color32::WHITE,
    );
}

/// The local date and time of a server time, as "yyyy-MM-ddTHH:mm:ss" (the server's times are UTC).
fn local_parts(iso: &str) -> Option<(String, f64)> {
    let at = DateTime::try_parse_universal(iso)?.unix_seconds();
    let local = pitcrew_services::ai::text::local_seconds(at);
    Some((DateTime::from_unix_seconds(local).to_seconds_text(), at))
}

/// The short date ("d") in the app's language.
fn date_in(value: &str, language: &str) -> String {
    let (year, month, day) = (&value[..4], &value[5..7], &value[8..10]);
    let m = month.trim_start_matches('0');
    let d = day.trim_start_matches('0');
    match language {
        "en" => format!("{m}/{d}/{year}"),
        "es" => format!("{d}/{m}/{year}"),
        "ja" => format!("{year}/{month}/{day}"),
        "ko" => format!("{year}. {m}. {d}."),
        "de" | "ru" => format!("{day}.{month}.{year}"),
        "pl" => format!("{d}.{month}.{year}"),
        "nl" => format!("{day}-{month}-{year}"),
        _ => format!("{day}/{month}/{year}"),
    }
}

/// Date and time as the chat and the forum show them ("d HH:mm" in the app's language); "" for no time.
pub(crate) fn date_time(iso: &str) -> String {
    match local_parts(iso) {
        Some((v, _)) => format!("{} {}", date_in(&v, &L::lang()), &v[11..16]),
        None => String::new(),
    }
}

/// The Paddock's moment in words: now, minutes, hours or days ago, else the date.
pub(crate) fn moment(iso: &str) -> String {
    let Some((value, at)) = local_parts(iso) else { return String::new() };
    let now = DateTime::utc_now().unix_seconds();
    let ago = (now - at).max(0.);
    if ago < 60. {
        L::get("ui.paddock.now")
    } else if ago < 3600. {
        L::get_args("ui.paddock.minutes_ago", &[((ago / 60.) as i32).into()])
    } else if ago < 86_400. {
        L::get_args("ui.paddock.hours_ago", &[((ago / 3600.) as i32).into()])
    } else if ago < 7. * 86_400. {
        L::get_args("ui.paddock.days_ago", &[((ago / 86_400.) as i32).into()])
    } else {
        date_in(&value, &L::lang())
    }
}

/// A whole number with the group separator of the app's language ("N0").
pub(crate) fn n0(value: i64) -> String {
    let culture = pitcrew_services::phrases::dotnet::Culture::of(&L::lang());
    pitcrew_services::phrases::dotnet::int_to_string(value, "N0", culture).unwrap_or_else(|_| value.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn dates_follow_the_language_and_bad_times_stay_empty() {
        assert_eq!(date_in("2026-03-04T05:06:07", "en"), "3/4/2026");
        assert_eq!(date_in("2026-03-04T05:06:07", "nl"), "04-03-2026");
        assert_eq!(date_time("not a time"), "");
        assert_eq!(moment(""), "");
    }
}
