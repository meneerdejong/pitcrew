//! Carlo's setup drawing. The numbers and marks come from the selected session.
//! A local model supplies geometry only. Without one the axes and floor are schematic.
use crate::engineering::style::{self, GOLD, RED, TEAL};
use eframe::egui::{
    self, pos2, vec2, Align2, Color32 as C, FontId, Pos2, Rect, Stroke, TextureHandle,
};
use pitcrew_core::setup::heat_colors;
use pitcrew_services::{
    analysis::car_setup_picture::{
        CarSetupMark as Mark, CarSetupPicture as Picture, CarSetupWheel as Wheel,
    },
    phrases::L,
};
use std::path::PathBuf;
use std::thread::JoinHandle;

const TEXT: C = C::from_rgb(231, 235, 244);
const DIM: C = C::from_rgb(160, 172, 192);
const EDGE: C = C::from_rgb(74, 86, 111);
const BG: C = C::from_rgb(12, 16, 28);

struct Model {
    name: String,
    source: Option<String>,
    top: TextureHandle,
    side: TextureHandle,
    min: [f32; 3],
    max: [f32; 3],
    front: f32,
    rear: f32,
    radius: f32,
    ground: f32,
    track: f32,
}
impl Model {
    fn caption(&self) -> String {
        match &self.source {
            None => L::get_args("ui.carlo.car.model", &[(&self.name).into()]),
            Some(from) => L::get_args(
                "ui.carlo.car.model_from",
                &[(&self.name).into(), from.into()],
            ),
        }
    }
}

fn rgb((r, g, b): heat_colors::Rgb) -> C {
    C::from_rgb(r, g, b)
}
fn heat(t: f32) -> C {
    if t.is_finite() {
        rgb(heat_colors::tyre(t.into()))
    } else {
        C::from_rgb(42, 48, 61)
    }
}
fn severity(m: &Mark) -> C {
    if m.severity == "red" {
        RED
    } else {
        GOLD
    }
}
fn number(value: f32, precision: usize) -> String {
    format!("{value:.precision$}").replace('.', L::culture().decimal)
}
fn label(key: &str, v: f32, precision: usize) -> String {
    L::get_args(key, &[number(v, precision).into()])
}

struct Canvas<'a> {
    paint: egui::Painter,
    rect: Rect,
    scale: f32,
    pic: &'a Picture,
    model: Option<&'a Model>,
}
impl Canvas<'_> {
    fn at(&self, x: f32, y: f32) -> Pos2 {
        self.rect.min + vec2(x, y) * self.scale
    }
    fn rect(&self, x: f32, y: f32, w: f32, h: f32) -> Rect {
        Rect::from_min_size(self.at(x, y), vec2(w, h) * self.scale)
    }
    fn stroke(&self, from: [f32; 2], to: [f32; 2], color: C, width: f32) {
        self.paint.line_segment(
            [self.at(from[0], from[1]), self.at(to[0], to[1])],
            Stroke::new(width * self.scale, color),
        );
    }
    fn text(
        &self,
        x: f32,
        y: f32,
        align: Align2,
        text: impl Into<String>,
        color: C,
        size: f32,
        max: f32,
    ) {
        let s = text.into();
        let calc = |points| {
            self.paint
                .layout_no_wrap(s.clone(), FontId::proportional(points), color)
        };
        let mut galley = calc(size * self.scale);
        let width = max * self.scale;
        if galley.size().x > width {
            galley = calc(size * self.scale * width / galley.size().x);
        }
        let r = align.anchor_size(self.at(x, y), galley.size());
        self.paint.galley(r.min, galley, color);
    }
    fn mark(&self, keys: &[&str], fallback: C) -> C {
        self.pic.mark_for(keys).map_or(fallback, severity)
    }
    fn wheel(&self, i: usize, x: f32, y: f32, w: f32, h: f32) {
        let wheel = &self.pic.wheels[i];
        let sign = if i % 2 == 0 { 1. } else { -1. };
        let ty = self.rect(x - w / 2., y - h / 2., w, h);
        let temps = [wheel.left_temp, wheel.middle_temp, wheel.right_temp];
        for (j, t) in temps.into_iter().enumerate() {
            let rect = self.rect(x - w / 2. + j as f32 * w / 3., y - h / 2., w / 3. + 0.25, h);
            self.paint.rect_filled(rect, 1., heat(t));
        }
        let border = self.mark(&["tyre_pressure"], EDGE);
        self.paint.rect_stroke(
            ty,
            3.,
            Stroke::new(if border == EDGE { 1f32 } else { 2f32 }, border),
            egui::StrokeKind::Outside,
        );
        let spring = self.mark(&[if i < 2 { "spring_front" } else { "spring_rear" }], DIM);
        let coil = x + sign * (w / 2. + 9.);
        let mut prev = [coil, y - 13.];
        for n in 1..=7 {
            let pt = [
                coil + if n % 2 == 0 { -3. } else { 3. },
                y - 13. + n as f32 * 3.8,
            ];
            self.stroke(prev, pt, spring, 1.35);
            prev = pt;
        }
        let brake = if wheel.brake_temp.is_finite() {
            rgb(heat_colors::brake(wheel.brake_temp.into(), i >= 2))
        } else {
            EDGE
        };
        self.paint.circle_stroke(
            self.at(coil + sign * 16., y),
            5. * self.scale,
            Stroke::new(2f32, self.mark(&["brake_duct"], brake)),
        );
        let anchor = if sign > 0. {
            Align2::RIGHT_CENTER
        } else {
            Align2::LEFT_CENTER
        };
        let tx = x - sign * (w / 2. + 13.);
        let rows = wheel_rows(wheel, brake);
        let start = y - 7. * (rows.len().max(1) - 1) as f32;
        for (row, (value, color)) in rows.into_iter().enumerate() {
            self.text(
                tx,
                start + 14. * row as f32,
                anchor,
                value,
                color,
                if row == 0 { 11.5 } else { 10. },
                tx.min(500. - tx) - 7.,
            );
        }
    }

    fn top(&self) {
        let p = self.pic;
        self.text(
            250.,
            17.,
            Align2::CENTER_CENTER,
            L::get("ui.carlo.car.top"),
            TEAL,
            12.,
            470.,
        );
        let (cx, front, rear, track, w, h) = if let Some(m) = self.model {
            let scale = (242. / (m.max[2] - m.min[2])).min(175. / (m.max[0] - m.min[0]));
            let width = (m.max[0] - m.min[0]) * scale;
            let rect = self.rect(250. - width / 2., 35., width, (m.max[2] - m.min[2]) * scale);
            self.image(&m.top, rect);
            (
                250. - width / 2. - m.min[0] * scale,
                35. + (m.front - m.min[2]) * scale,
                35. + (m.rear - m.min[2]) * scale,
                m.track * scale,
                (0.30 * scale).max(10.),
                2. * m.radius * scale,
            )
        } else {
            self.stroke([250., 84.], [250., 222.], EDGE, 2.);
            (250., 84., 222., 72., 24., 47.)
        };
        for (axle, y) in [front, rear].into_iter().enumerate() {
            let arb = self.mark(&[if axle == 0 { "arb_front" } else { "arb_rear" }], EDGE);
            self.stroke([cx - track, y], [cx + track, y], arb, 2.);
            self.wheel(2 * axle, cx - track, y, w, h);
            self.wheel(2 * axle + 1, cx + track, y, w, h);
        }
        let mut labels = Vec::new();
        if p.brake_bias.is_finite() {
            labels.push((
                label("ui.carlo.car.brake_bias", p.brake_bias, 1),
                self.mark(&["brake_bias"], TEXT),
            ));
        }
        let mut aids = vec![];
        if p.traction_control >= 0 {
            aids.push(L::get_args("ui.carlo.car.tc", &[p.traction_control.into()]));
        }
        if p.anti_lock >= 0 {
            aids.push(L::get_args("ui.carlo.car.abs", &[p.anti_lock.into()]));
        }
        if !aids.is_empty() {
            labels.push((aids.join("    "), self.mark(&["traction_control"], TEAL)));
        }
        let y = (front + rear) / 2.;
        for (row, (s, c)) in labels.iter().enumerate() {
            let y = y + (row as f32 - (labels.len() - 1) as f32 / 2.) * 20.;
            self.paint
                .rect_filled(self.rect(cx - 74., y - 9., 148., 18.), 4., BG);
            self.text(cx, y, Align2::CENTER_CENTER, s, *c, 11., 142.);
        }
    }
    fn image(&self, texture: &TextureHandle, rect: Rect) {
        self.paint.image(
            texture.id(),
            rect,
            Rect::from_min_max(pos2(0., 0.), pos2(1., 1.)),
            C::WHITE,
        );
    }

    fn side(&self) {
        let p = self.pic;
        self.text(
            250.,
            17.,
            Align2::CENTER_CENTER,
            L::get("ui.carlo.car.side"),
            TEAL,
            12.,
            470.,
        );
        let ground = 195.;
        self.stroke([18., ground], [482., ground], EDGE, 1.);
        let (rear, front, radius) = if let Some(m) = self.model {
            let scale = (412. / (m.max[2] - m.min[2])).min(125. / (m.max[1] - m.ground));
            let w = (m.max[2] - m.min[2]) * scale;
            let x = |z| 250. - w / 2. + (m.max[2] - z) * scale;
            self.image(
                &m.side,
                self.rect(
                    250. - w / 2.,
                    ground - (m.max[1] - m.ground) * scale,
                    w,
                    (m.max[1] - m.min[1]) * scale,
                ),
            );
            (x(m.rear), x(m.front), m.radius * scale)
        } else {
            let height = |value: f32, setting: f32| {
                let v = if value.is_finite() { value } else { setting };
                ground
                    - if v.is_finite() {
                        (4. + v * 0.35).clamp(4., 40.)
                    } else {
                        12.
                    }
            };
            let rear = height(p.ride_rear_mm, p.setup_ride_rear_mm);
            let front = height(p.ride_front_mm, p.setup_ride_front_mm);
            self.stroke([48., rear], [452., front], DIM, 3.);
            if p.wing_rear.is_finite() {
                self.stroke([51., rear], [58., 97.], EDGE, 3.);
            }
            (109., 390., 31.)
        };
        for x in [rear, front] {
            let c = self.at(x, ground - radius);
            self.paint
                .circle(c, radius * self.scale, BG, Stroke::new(3f32, DIM));
            self.paint
                .circle(c, radius * 0.59 * self.scale, EDGE, Stroke::new(2f32, TEXT));
            self.paint.circle_filled(c, radius * 0.16 * self.scale, BG);
        }
        for (x, y, wing, key, setting) in [
            (56., 95., p.wing_rear, "ui.carlo.car.wing_rear", "wing_rear"),
            (
                445.,
                182.,
                p.wing_front,
                "ui.carlo.car.wing_front",
                "wing_front",
            ),
        ] {
            let c = self.mark(&[setting], TEAL);
            if wing.is_finite() {
                self.text(
                    if x < 250. { 115. } else { 385. },
                    47.,
                    Align2::CENTER_CENTER,
                    label(key, wing, usize::from(wing.fract() != 0.)),
                    c,
                    11.5,
                    205.,
                );
            }
            if wing.is_finite() || p.mark_for(&[setting]).is_some() {
                self.stroke([x - 21., y], [x + 21., y - 2.], c, 4.);
            }
        }
        for (x, avg, min, set, mark) in [
            (
                rear,
                p.ride_rear_mm,
                p.ride_rear_min_mm,
                p.setup_ride_rear_mm,
                ["ride_height_rear", "spring_rear"],
            ),
            (
                front,
                p.ride_front_mm,
                p.ride_front_min_mm,
                p.setup_ride_front_mm,
                ["ride_height_front", "spring_front"],
            ),
        ] {
            let c = self.mark(&mark, TEXT);
            for (row, (v, key)) in [
                (avg, "ui.carlo.car.ride_height"),
                (min, "ui.carlo.car.ride_lowest"),
                (set, "ui.carlo.car.ride_set"),
            ]
            .into_iter()
            .filter(|(v, _)| v.is_finite())
            .enumerate()
            {
                self.text(
                    if x < 250. { 115. } else { 385. },
                    211. + row as f32 * 14.,
                    Align2::CENTER_CENTER,
                    label(key, v, 0),
                    if row == 0 { c } else { DIM },
                    11.,
                    209.,
                );
            }
        }
        let rake = p.rake_mm();
        if rake.is_finite() {
            let value = format!("{rake:+.0}");
            self.text(
                250.,
                265.,
                Align2::CENTER_CENTER,
                L::get_args("ui.carlo.car.rake", &[value.into()]),
                TEXT,
                11.,
                455.,
            );
        }
        if p.bottoming_pct >= 0.5 {
            self.text(
                250.,
                282.,
                Align2::CENTER_CENTER,
                label("ui.carlo.car.bottoming", p.bottoming_pct, 1),
                if p.bottoming_pct >= 5. { RED } else { GOLD },
                11.,
                455.,
            );
        }
    }
}

fn wheel_rows(w: &Wheel, brake: C) -> Vec<(String, C)> {
    let mut rows = Vec::new();
    if w.hot_pressure_bar.is_finite() {
        rows.push((label("ui.carlo.car.pressure", w.hot_pressure_bar, 2), TEXT));
    }
    if w.setup_pressure_bar.is_finite() {
        rows.push((
            label("ui.carlo.car.pressure_set", w.setup_pressure_bar, 2),
            DIM,
        ));
    }
    if w.has_temps() {
        let values = [w.left_temp, w.middle_temp, w.right_temp].map(|v| {
            if v.is_finite() {
                format!("{v:.0}")
            } else {
                "—".to_string()
            }
        });
        rows.push((format!("{} °C", values.join("  ")), DIM));
    }
    if w.wear_pct.is_finite() {
        rows.push((label("ui.carlo.car.wear", w.wear_pct, 1), DIM));
    }
    if w.brake_temp.is_finite() {
        rows.push((label("ui.carlo.car.brake_temp", w.brake_temp, 0), brake));
    }
    rows
}

fn render(ui: &mut egui::Ui, pic: &Picture, model: Option<&Model>) {
    if !pic.has_anything() {
        return;
    }
    style::title(ui, L::get("ui.carlo.car.title"), TEAL, 6.);
    egui::Frame::new()
        .fill(BG)
        .corner_radius(8.)
        .inner_margin(egui::Margin::same(8))
        .show(ui, |ui| {
            ui.set_min_width(ui.available_width());
            let count = pic.has_top_view() as usize + pic.has_side_view() as usize;
            let side_by_side = count == 2 && ui.available_width() >= 780.;
            let space = ui.available_width() / if side_by_side { 2. } else { 1. };
            let scale = (space / 500.).min(1.16);
            let width = 500. * scale;
            let height = 300. * scale;
            let (r, _) = ui.allocate_exact_size(
                vec2(
                    ui.available_width(),
                    height * if side_by_side { 1. } else { count as f32 },
                ),
                egui::Sense::hover(),
            );
            if ui.is_rect_visible(r) {
                let mut slot = 0;
                for (top, show) in [(true, pic.has_top_view()), (false, pic.has_side_view())] {
                    if !show {
                        continue;
                    }
                    let x = r.left()
                        + (space - width) / 2.
                        + if side_by_side {
                            space * slot as f32
                        } else {
                            0.
                        };
                    let y = r.top()
                        + if side_by_side {
                            0.
                        } else {
                            height * slot as f32
                        };
                    let rect = Rect::from_min_size(pos2(x, y), vec2(width, height));
                    let view = Canvas {
                        paint: ui.painter_at(rect),
                        rect,
                        scale,
                        pic,
                        model,
                    };
                    if top {
                        view.top();
                    } else {
                        view.side();
                    }
                    slot += 1;
                }
            }
            if !pic.marks.is_empty() {
                ui.horizontal_wrapped(|ui| {
                    style::wrap(ui, L::get("ui.carlo.car.legend_marks"), 10., TEXT);
                    for (_, mark) in &pic.marks {
                        if !mark.label.is_empty() {
                            style::wrap(ui, format!("● {}", mark.label), 10.5, severity(mark));
                        }
                    }
                });
            }
            ui.horizontal_wrapped(|ui| {
                if pic.wheels.iter().any(Wheel::has_temps) {
                    let (r, _) = ui.allocate_exact_size(vec2(45., 9.), egui::Sense::hover());
                    for (i, t) in [50., 75., 90., 110., 135.].into_iter().enumerate() {
                        ui.painter().rect_filled(
                            Rect::from_min_size(r.min + vec2(i as f32 * 9., 0.), vec2(9., 9.)),
                            0.,
                            heat(t),
                        );
                    }
                    style::wrap(ui, L::get("ui.carlo.car.legend_tyres"), 9.5, DIM);
                }
                if pic.has_side_view() && model.is_none() {
                    style::wrap(ui, L::get("ui.carlo.car.legend_scale"), 9.5, DIM);
                }
                if let Some(model) = model {
                    style::wrap(ui, model.caption(), 9.5, DIM);
                }
            });
        });
}

#[derive(Default)]
pub(super) struct Drawing {
    cached: Option<(String, String, Option<Model>)>,
    pending: Option<JoinHandle<(String, String, Option<Model>)>>,
}
impl Drawing {
    pub(super) fn ui(
        &mut self,
        ui: &mut egui::Ui,
        profile: PathBuf,
        game: &str,
        car: &str,
        pic: &Picture,
    ) {
        if self.pending.as_ref().is_some_and(JoinHandle::is_finished) {
            self.cached = self.pending.take().unwrap().join().ok();
        }
        let cached = self
            .cached
            .as_ref()
            .filter(|(g, c, _)| g == game && c == car);
        if cached.is_none() && self.pending.is_none() && !car.is_empty() {
            let game = game.to_owned();
            let car = car.to_owned();
            let ctx = ui.ctx().clone();
            self.pending = Some(std::thread::spawn(move || {
                let model = load(&ctx, profile, &game, &car);
                ctx.request_repaint();
                (game, car, model)
            }));
        }
        render(ui, pic, cached.and_then(|(_, _, view)| view.as_ref()));
    }
}

fn load(ctx: &egui::Context, profile: PathBuf, game: &str, car: &str) -> Option<Model> {
    let m = crate::paint::car_model(&profile, game, car)?;
    if !(0..3).all(|i| (m.max[i] - m.min[i]).is_finite() && m.min[i] < m.max[i])
        || !(m.ground_y.is_finite()
            && m.ground_y < m.max[1]
            && m.front_axle_z.is_finite()
            && m.rear_axle_z.is_finite()
            && m.front_axle_z < m.rear_axle_z
            && m.wheel_radius.is_finite()
            && m.wheel_radius > 0.
            && m.half_track.is_finite()
            && m.half_track > 0.)
    {
        return None;
    }
    Some(Model {
        name: m.model_name,
        source: (!m.same_game).then_some(m.source_name),
        top: ctx.load_texture("car-top", m.top, egui::TextureOptions::LINEAR),
        side: ctx.load_texture("car-side", m.side, egui::TextureOptions::LINEAR),
        min: m.min,
        max: m.max,
        front: m.front_axle_z,
        rear: m.rear_axle_z,
        radius: m.wheel_radius,
        ground: m.ground_y,
        track: m.half_track,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn wheel_data_distinguishes_zero_wear_from_unreported_sensors() {
        let mut wheel = Wheel::default();
        assert!(wheel_rows(&wheel, EDGE).is_empty());
        wheel.wear_pct = 0.;
        assert_eq!(wheel_rows(&wheel, EDGE).len(), 1);
        wheel.hot_pressure_bar = 1.96;
        wheel.brake_temp = 380.;
        wheel.left_temp = 88.;
        wheel.right_temp = 92.;
        let lines = wheel_rows(&wheel, GOLD);
        assert_eq!(lines.len(), 4);
        assert_eq!(lines.last().unwrap().1, GOLD);
        assert_eq!(lines[1].0, "88  —  92 °C");
        assert_ne!(heat(50.), heat(90.));
        assert_ne!(heat(90.), heat(135.));
    }
    #[test]
    fn draws_only_available_views_and_marks_on_wide_and_narrow_panels() {
        crate::resources::initialize_tool_language("en");
        let ctx = egui::Context::default();
        for width in [340., 1020.] {
            for data in 0..4 {
                let mut p = Picture::default();
                if data & 1 != 0 {
                    p.wheels[0].hot_pressure_bar = 2.2;
                    p.marks.push((
                        "tyre_pressure".into(),
                        Mark {
                            severity: "red".into(),
                            label: "Pressure +".into(),
                            ..Default::default()
                        },
                    ));
                }
                if data & 2 != 0 {
                    p.ride_front_mm = 76.;
                    p.ride_rear_mm = 85.;
                    p.bottoming_pct = 2.;
                }
                let out = ctx.run(
                    egui::RawInput {
                        screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(width, 940.))),
                        ..Default::default()
                    },
                    |ctx| {
                        egui::CentralPanel::default().show(ctx, |ui| render(ui, &p, None));
                    },
                );
                let text = out
                    .shapes
                    .iter()
                    .filter_map(|s| {
                        if let egui::Shape::Text(t) = &s.shape {
                            Some(t.galley.text())
                        } else {
                            None
                        }
                    })
                    .collect::<Vec<_>>()
                    .join(" ");
                assert!(!text.contains("NaN"));
                assert_eq!(text.contains("Pressure +"), data & 1 != 0);
                assert_eq!(text.contains(&L::get("ui.carlo.car.top")), data & 1 != 0);
                assert_eq!(text.contains(&L::get("ui.carlo.car.side")), data & 2 != 0);
            }
        }
    }
}
