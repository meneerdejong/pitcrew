use super::{Gauges, Snapshot, RED};
use eframe::egui::{self, Align2, Color32, FontId, Pos2, Rect, Stroke, Vec2};
use pitcrew_core::models::SessionState;
use pitcrew_services::analysis::coach_report_formatter::format_time;
use pitcrew_services::phrases::L;

const TEAL: Color32 = Color32::from_rgb(78, 205, 196);
const GOLD: Color32 = Color32::from_rgb(255, 217, 61);
const DIM: Color32 = Color32::from_rgb(153, 154, 166);
const QUIET: Color32 = Color32::from_rgb(75, 77, 88);
const PANEL: Color32 = Color32::from_rgb(31, 32, 41);
const WHITE: Color32 = Color32::from_rgb(245, 245, 248);

fn heat(t: f32) -> Color32 {
    if !t.is_finite() || t <= 0. {
        QUIET
    } else if t < 50. {
        Color32::from_rgb(76, 166, 223)
    } else if t < 75. {
        TEAL
    } else if t < 100. {
        Color32::from_rgb(121, 211, 107)
    } else if t < 115. {
        GOLD
    } else {
        RED
    }
}
fn cell(ui: &mut egui::Ui, w: f32, h: f32) -> (Rect, egui::Painter) {
    let (r, _) = ui.allocate_exact_size(egui::vec2(w, h), egui::Sense::hover());
    (r, ui.painter().with_clip_rect(r))
}
fn text(
    p: &egui::Painter,
    at: Pos2,
    align: Align2,
    value: impl ToString,
    size: f32,
    color: Color32,
) {
    p.text(at, align, value, FontId::proportional(size), color);
}
fn mono(
    p: &egui::Painter,
    at: Pos2,
    align: Align2,
    value: impl ToString,
    size: f32,
    color: Color32,
) {
    p.text(at, align, value, FontId::monospace(size), color);
}
fn wheels(ui: &mut egui::Ui, g: Option<&Gauges>, right: bool) {
    let (r, p) = cell(ui, 38., 65.);
    for row in 0..2 {
        let i = row * 2 + usize::from(right);
        let y = r.top() + 10. + row as f32 * 34.;
        let x = r.left() + if right { 17. } else { 0. };
        let t = g
            .map(|v| v.tyre_temp[i])
            .filter(|t| t.is_finite() && *t > 0.);
        for z in 0..3 {
            let v = g
                .map(|g| g.tyre_zones[z][i])
                .filter(|t| t.is_finite() && *t > 0.)
                .or(t);
            p.rect_filled(
                Rect::from_min_size(egui::pos2(x + z as f32 * 7., y), egui::vec2(6., 17.)),
                1.,
                v.map(heat).unwrap_or(QUIET),
            );
        }
        text(
            &p,
            egui::pos2(x, y),
            Align2::LEFT_BOTTOM,
            t.map(|n| format!("{n:.0}°")).unwrap_or_else(|| "—".into()),
            9.,
            t.map(heat).unwrap_or(DIM),
        );
        let c = egui::pos2(r.left() + if right { 7. } else { 30. }, y + 8.5);
        p.circle(
            c,
            4.0,
            g.map(|g| heat(g.brake_temp[i] / 5.)).unwrap_or(QUIET),
            Stroke::new(0.6_f32, Color32::GRAY),
        );
    }
}
fn pedals(ui: &mut egui::Ui, samples: &[[f32; 2]], width: f32) {
    let (r, p) = cell(ui, width, 50.);
    p.rect_filled(r, 2., PANEL);
    for frac in [0.25, 0.5, 0.75] {
        let y = r.bottom() - r.height() * frac;
        p.line_segment(
            [egui::pos2(r.left(), y), egui::pos2(r.right(), y)],
            Stroke::new(0.5_f32, Color32::from_gray(52)),
        );
    }
    for (axis, col) in [(0, TEAL), (1, RED)] {
        let points = samples
            .iter()
            .enumerate()
            .filter(|(_, f)| f[axis].is_finite())
            .map(|(i, f)| {
                egui::pos2(
                    r.right() - (samples.len() - i - 1) as f32 / 99. * r.width(),
                    r.bottom() - 1. - f[axis].clamp(0., 1.) * (r.height() - 2.),
                )
            })
            .collect::<Vec<_>>();
        if points.len() > 1 {
            p.add(egui::Shape::line(points, Stroke::new(1.8_f32, col)));
        }
    }
    text(
        &p,
        r.left_top() + egui::vec2(2., 0.),
        Align2::LEFT_TOP,
        "T",
        9.,
        TEAL,
    );
    text(
        &p,
        r.left_bottom() + egui::vec2(2., 0.),
        Align2::LEFT_BOTTOM,
        "B",
        9.,
        RED,
    );
}
fn speed_and_rpm(ui: &mut egui::Ui, s: &Snapshot, g: Option<&Gauges>) {
    let (r, p) = cell(ui, 100., 62.);
    mono(
        &p,
        r.right_center() - egui::vec2(26., 0.),
        Align2::RIGHT_CENTER,
        format!("{:.0}", s.live.frame.as_ref().map_or(0., |f| f.speed_kph)),
        38.,
        WHITE,
    );
    text(
        &p,
        r.right_center() + egui::vec2(0., 10.),
        Align2::RIGHT_CENTER,
        "KM/H",
        9.,
        DIM,
    );
    let (r, p) = cell(ui, 30., 64.);
    let meter = Rect::from_center_size(r.center() - egui::vec2(0., 5.), egui::vec2(12., 47.));
    p.rect_filled(meter, 3., PANEL);
    let level = g.map_or(0., |v| v.rpm_ratio);
    if level > 0. {
        p.rect_filled(
            Rect::from_min_max(
                egui::pos2(meter.left(), meter.bottom() - meter.height() * level),
                meter.right_bottom(),
            ),
            2.,
            if level > 0.92 { RED } else { TEAL },
        );
    }
    mono(
        &p,
        r.center_bottom(),
        Align2::CENTER_BOTTOM,
        format!("{:.0}", g.map_or(0., |v| v.rpm)),
        9.,
        DIM,
    );
}
fn session_label(state: SessionState) -> String {
    L::get(match state {
        SessionState::Practice | SessionState::Test => "ui.session.practice",
        SessionState::Qualify => "ui.session.qualify",
        SessionState::Race => "ui.session.race",
        SessionState::FormationLap => "ui.session.formation",
        SessionState::TimeAttack => "ui.session.time_attack",
        SessionState::Invalid => return "—".into(),
    })
}
fn metadata(ui: &mut egui::Ui, s: &Snapshot, g: Option<&Gauges>) {
    let (r, p) = cell(ui, 124., 62.);
    let f = s.live.frame.as_ref();
    let track = f
        .map(|f| f.track.as_str())
        .filter(|t| !t.is_empty())
        .map(str::to_owned)
        .unwrap_or_else(|| L::get("ui.hud.no_track"));
    let car = f
        .map(|f| f.car.as_str())
        .filter(|t| !t.is_empty())
        .map(str::to_owned)
        .unwrap_or_else(|| L::get("ui.hud.no_car"));
    for (name, y, size, color) in [(track, 0., 13., WHITE), (car, 17., 10., DIM)] {
        let mut job =
            egui::text::LayoutJob::simple_singleline(name, FontId::proportional(size), color);
        job.wrap.max_width = r.width();
        job.wrap.max_rows = 1;
        job.wrap.break_anywhere = true;
        let galley = ui.fonts(|fonts| fonts.layout_job(job));
        p.galley(r.left_top() + egui::vec2(0., y), galley, color);
    }
    let position = g
        .filter(|v| v.position > 0)
        .map(|v| {
            if v.participants >= v.position {
                format!("P {}/{}", v.position, v.participants)
            } else {
                format!("P {}", v.position)
            }
        })
        .unwrap_or_else(|| "P —/—".into());
    text(
        &p,
        r.left_top() + egui::vec2(0., 32.),
        Align2::LEFT_TOP,
        position,
        13.,
        WHITE,
    );
    text(
        &p,
        r.left_bottom(),
        Align2::LEFT_BOTTOM,
        g.map(|v| session_label(v.session))
            .unwrap_or_else(|| "—".into()),
        10.,
        GOLD,
    );
}
fn fuel(ui: &mut egui::Ui, g: Option<&Gauges>) {
    let (r, p) = cell(ui, 82., 62.);
    let fuel = g.map(|v| v.fuel).unwrap_or_default();
    p.rect_filled(r, 4., PANEL);
    let at = |x, y| r.left_top() + egui::vec2(x, y);
    let stroke = Stroke::new(1.3_f32, DIM);
    // Fuel pump and hose, independent of the installed symbol fonts.
    p.rect_filled(Rect::from_min_max(at(7., 5.), at(15., 16.)), 1., DIM);
    p.rect_filled(Rect::from_min_max(at(8., 6.), at(14., 10.)), 1., PANEL);
    p.line_segment([at(6., 16.), at(16., 16.)], stroke);
    p.add(egui::Shape::line(vec![at(15., 11.), at(17., 11.), at(17., 15.),
        at(20., 15.), at(20., 8.), at(17., 5.)], stroke));
    mono(&p, at(77., 10.), Align2::RIGHT_CENTER, fuel.litres_label(), 12., WHITE);
    let tint = if fuel.laps.is_some() { TEAL } else { DIM };
    let laps = fuel.laps_label();
    let width = p.layout_no_wrap(laps.clone(), FontId::proportional(14.), tint).size().x;
    let size = 14. * (76. / width).min(1.);
    text(&p, at(41., 30.), Align2::CENTER_CENTER, laps, size, tint);
    mono(&p, at(41., 49.), Align2::CENTER_CENTER, fuel.time_label(), 16.,
        if fuel.seconds.is_some() { WHITE } else { DIM });
}
fn gear(ui: &mut egui::Ui, g: Option<&Gauges>, mini: bool) {
    let (r, p) = cell(
        ui,
        if mini { 36. } else { 49. },
        if mini { 41. } else { 49. },
    );
    let hot = g.is_some_and(|v| v.rpm_ratio > 0.95);
    p.rect_filled(
        r,
        6.,
        if hot {
            Color32::from_rgb(56, 168, 91)
        } else {
            RED
        },
    );
    let value = match g.map_or(0, |v| v.gear) {
        -1 => "R".into(),
        0 => "N".into(),
        n => n.to_string(),
    };
    mono(
        &p,
        r.center(),
        Align2::CENTER_CENTER,
        value,
        if mini { 27. } else { 34. },
        Color32::WHITE,
    );
}
fn timing(ui: &mut egui::Ui, s: &Snapshot, g: Option<&Gauges>, mini: bool) {
    if s.mode.draw_hud(ui, mini) { return; }
    let (r, p) = cell(ui, if mini { 91. } else { 98. }, 62.);
    text(
        &p,
        r.left_top(),
        Align2::LEFT_TOP,
        format!("Δ {}", L::get(crate::reference::tag(s.delta_mode))),
        9.,
        DIM,
    );
    if let Some(d) = s.live.frame.as_ref().and(s.delta).filter(|v| v.is_finite()) {
        mono(
            &p,
            r.left_top() + egui::vec2(0., 10.),
            Align2::LEFT_TOP,
            format!("{d:+.2}"),
            19.,
            if d > 0. { RED } else { TEAL },
        );
    }
    let f = s.live.frame.as_ref();
    if let Some(f) = f {
        mono(
            &p,
            r.right_top() + egui::vec2(0., 3.),
            Align2::RIGHT_TOP,
            format_time(f.lap_time),
            9.,
            DIM,
        );
    }
    for (ahead, y) in [(true, 35.), (false, 48.)] {
        let n = g.and_then(|g| if ahead { g.gap_ahead } else { g.gap_behind });
        let value = n.map(|v| format!("{v:.2}")).unwrap_or_else(|| "—".into());
        let at = r.left_top() + egui::vec2(0., y);
        text(
            &p,
            at,
            Align2::LEFT_TOP,
            if ahead { "▲" } else { "▼" },
            9.,
            DIM,
        );
        mono(
            &p,
            at + egui::vec2(12., -1.),
            Align2::LEFT_TOP,
            value,
            11.,
            if ahead { TEAL } else { RED },
        );
    }
}
pub(super) fn slip_angle([side, _, forward]: [f32; 3]) -> Option<f32> {
    (side.is_finite() && forward.is_finite() && forward.abs() > 1.)
        .then(|| side.atan2(forward.abs()).to_degrees().clamp(-90., 90.))
}
fn slip_car(ui: &mut egui::Ui, angle: Option<f32>) {
    let (r, p) = cell(ui, 50., 64.);
    let c = r.center() - egui::vec2(0., 6.);
    let a = angle.unwrap_or(0.).to_radians();
    let point =
        |x: f32, y: f32| c + egui::vec2(a.cos() * x - a.sin() * y, a.sin() * x + a.cos() * y);
    let polygon = |xy: &[(f32, f32)], fill, stroke| {
        p.add(egui::Shape::convex_polygon(
            xy.iter().map(|(x, y)| point(*x, *y)).collect(),
            fill,
            stroke,
        ));
    };
    p.arrow(
        c + egui::vec2(0., 11.),
        egui::vec2(0., -33.),
        Stroke::new(1_f32, TEAL.gamma_multiply(0.6)),
    );
    polygon(
        &[
            (-8., -20.),
            (8., -20.),
            (12., -14.),
            (12., 14.),
            (8., 20.),
            (-8., 20.),
            (-12., 14.),
            (-12., -14.),
        ],
        PANEL,
        Stroke::new(1_f32, DIM),
    );
    polygon(
        &[(-9., -12.), (9., -12.), (7., -4.), (-7., -4.)],
        QUIET,
        Stroke::NONE,
    );
    polygon(
        &[(-7., 8.), (7., 8.), (9., 13.), (-9., 13.)],
        QUIET,
        Stroke::NONE,
    );
    for x in [-15., 12.] {
        for y in [-13., 7.] {
            polygon(
                &[(x, y), (x + 3., y), (x + 3., y + 8.), (x, y + 8.)],
                DIM,
                Stroke::NONE,
            );
        }
    }
    mono(
        &p,
        r.center_bottom(),
        Align2::CENTER_BOTTOM,
        angle
            .map(|n| format!("{:.0}°", n.abs()))
            .unwrap_or_else(|| "—".into()),
        9.,
        DIM,
    );
}
fn history(ui: &mut egui::Ui, s: &Snapshot) {
    let w = ui.available_width().clamp(65., 280.);
    ui.allocate_ui_with_layout(
        egui::vec2(w, 60.),
        egui::Layout::top_down(egui::Align::Min),
        |ui| {
            ui.set_width(w);
            let timer = ui.make_persistent_id("hud-coach-reading-until");
            let now = ui.input(|input| input.time);
            let deadline = ui.data(|data| data.get_temp::<f64>(timer));
            let resume = deadline.is_some_and(|end| now >= end);
            let output = egui::ScrollArea::vertical()
                .id_salt("hud-coach-lines")
                .max_height(60.)
                .auto_shrink([false, false])
                .stick_to_bottom(true)
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 2.;
                    for (who, line) in s.messages.iter() {
                        ui.label(
                            egui::RichText::new(format!("{who}  {line}"))
                                .size(10.)
                                .color(DIM),
                        );
                    }
                    if resume {
                        ui.scroll_to_cursor(Some(egui::Align::BOTTOM));
                    }
                });
            let hovered = ui.rect_contains_pointer(output.inner_rect);
            let follows_latest = output.state.offset.y + output.inner_rect.height() + 2.0
                >= output.content_size.y;
            if hovered || follows_latest || resume {
                ui.data_mut(|data| data.remove::<f64>(timer));
            } else if deadline.is_none() {
                ui.data_mut(|data| data.insert_temp(timer, now + 10.0));
            }
        },
    );
}

pub(super) fn hud(ui: &mut egui::Ui, s: &Snapshot, mini: bool) {
    let frame = s.live.frame.as_ref();
    let g = frame.map(|_| &s.gauges);
    let area=ui.horizontal_centered(|ui| {
        ui.set_height(67.);
        ui.spacing_mut().item_spacing.x = if mini { 4. } else { 7. };
        if !mini {
            speed_and_rpm(ui, s, g);
            metadata(ui, s, g);
            fuel(ui, g);
            gear(ui, g, false);
        } else {
            timing(ui, s, g, true);
        }
        wheels(ui, g, false);
        if mini {
            gear(ui, g, true);
        } else {
            pedals(ui, if frame.is_some() { &s.pedals } else { &[] }, 128.);
        }
        wheels(ui, g, true);
        if mini {
            fuel(ui, g);
            let width = ui.available_width().clamp(30., 104.);
            pedals(ui, if frame.is_some() { &s.pedals } else { &[] }, width);
        } else {
            timing(ui, s, g, false);
            slip_car(ui, g.and_then(|v| v.slip));
            history(ui, s);
        }
    });
    s.broadcast.hud(ui,area.response.rect);
}

fn rail_button(ui: &mut egui::Ui, active: bool, settings: bool) -> egui::Response {
    let (r, response) = ui.allocate_exact_size(Vec2::splat(22.), egui::Sense::click());
    let p = ui.painter();
    let c = r.center();
    let color = if active {
        RED
    } else if response.hovered() {
        WHITE
    } else {
        DIM
    };
    if active || response.hovered() {
        p.rect_filled(r, 4., color.gamma_multiply(0.16));
    }
    if settings {
        let xy = (0..24)
            .map(|i| {
                let a = i as f32 * std::f32::consts::TAU / 24.;
                let radius = if i % 3 == 2 { 5.7 } else { 7.5 };
                c + egui::vec2(a.cos(), a.sin()) * radius
            })
            .collect();
        p.add(egui::Shape::closed_line(xy, Stroke::new(1.2_f32, color)));
        p.circle_stroke(c, 2.4, Stroke::new(1.1_f32, color));
    } else {
        for (i, height) in [5., 10., 7.].into_iter().enumerate() {
            p.rect_filled(
                Rect::from_min_size(
                    c + egui::vec2(-7. + i as f32 * 5., 5. - height),
                    egui::vec2(3.5, height),
                ),
                0.6,
                color,
            );
        }
        p.line_segment(
            [c + egui::vec2(-8., 7.), c + egui::vec2(7., 7.)],
            Stroke::new(1_f32, color),
        );
    }
    let label = L::get(if settings {
        "x.settings"
    } else {
        "x.dashboard"
    });
    response.widget_info(|| egui::WidgetInfo::labeled(egui::WidgetType::Button, true, &label));
    response.on_hover_text(label)
}
pub(super) fn dashboard_icon(ui: &mut egui::Ui, active: bool) -> egui::Response {
    rail_button(ui, active, false)
}
pub(super) fn settings_icon(ui: &mut egui::Ui, active: bool) -> egui::Response {
    rail_button(ui, active, true)
}

#[cfg(test)]
mod tests {
    #[test]
    fn slip_follows_lateral_velocity_and_ignores_stopped_telemetry() {
        assert_eq!(super::slip_angle([1., 0., 1.]), None);
        assert_eq!(super::slip_angle([f32::NAN, 0., 10.]), None);
        assert_eq!(super::slip_angle([5., 0., 5.]), Some(45.));
        assert_eq!(super::slip_angle([-5., 0., -5.]), Some(-45.));
    }
}
