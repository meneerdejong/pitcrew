//! Render just the driver's instruments. Desktop windows, account fields and game screenshots are never sampled.
use super::super::{brake_meter, fallback_fonts, Snapshot, L};
use ab_glyph::{point, Font, FontRef, PxScale, ScaleFont};
use eframe::egui::{pos2, Color32, Rect};
use pitcrew_core::coaching::{BrakeMeterPhase, BrakeMeterState, BrakeTraceSource};

pub const WIDTH: u32 = 624;
pub const HEIGHT: u32 = 100;
const TRAINER_HEIGHT: u32 = 22;

pub fn height(s: &Snapshot) -> u32 {
    HEIGHT + if s.brake_trainer { TRAINER_HEIGHT } else { 0 }
}

fn blend(pixel: &mut [u8], color: Color32) {
    let keep = 255 - u16::from(color.a());
    for (dst, src) in pixel.iter_mut().zip(color.to_array()).take(3) {
        *dst = (u16::from(*dst) * keep / 255 + u16::from(src)).min(255) as u8;
    }
}

fn meter(data: &mut [u8], font: &FontRef<'_>, m: &BrakeMeterState) {
    let own = L::get("ui.hud.brake_trainer_label");
    let reference = L::get("ui.hud.brake_trainer_label_ref");
    let name = if m.source == BrakeTraceSource::Reference {
        &reference
    } else {
        &own
    };
    let (value, color) = brake_meter::readout(m);
    let covers = |f: &FontRef<'_>| {
        name.chars()
            .chain(value.chars())
            .all(|ch| f.glyph_id(ch).0 != 0)
    };
    let alternate = if !covers(font) {
        fallback_fonts()
            .iter()
            .filter_map(|(_, data)| FontRef::try_from_slice(data).ok())
            .find(covers)
    } else {
        None
    };
    let font = alternate.as_ref().unwrap_or(font);
    let width = |s: &str, size: f32| {
        let scaled = font.as_scaled(size);
        s.chars()
            .map(|ch| scaled.h_advance(font.glyph_id(ch)))
            .sum::<f32>()
    };
    let left = width(&own, 14.).max(width(&reference, 14.)).ceil() + 10.;
    let right = WIDTH as f32 - width("100%", 16.).ceil() - 10.;
    let track = Rect::from_min_max(pos2(left, 4.), pos2(right, TRAINER_HEIGHT as f32 - 3.));
    label(data, font, name, 5., 16., 14.);
    brake_meter::bars(m, track, |bounds, _, color| {
        let limit = bounds.max.round();
        for y in bounds.top().round() as usize..(limit.y as usize).min(TRAINER_HEIGHT as usize) {
            for x in bounds.left().round() as usize..(limit.x as usize).min(WIDTH as usize) {
                let i = (y * WIDTH as usize + x) * 4;
                blend(&mut data[i..i + 4], color);
            }
        }
    });
    let x = if m.phase == BrakeMeterPhase::Result {
        track.center().x - width(&value, 16.) / 2.
    } else {
        WIDTH as f32 - width(&value, 16.) - 5.
    };
    tinted_label(data, font, &value, x, 16., 16., color);
}

fn label(data: &mut [u8], font: &FontRef<'_>, value: &str, x: f32, baseline: f32, size: f32) {
    tinted_label(
        data,
        font,
        value,
        x,
        baseline,
        size,
        Color32::from_gray(249),
    );
}

fn tinted_label(
    data: &mut [u8],
    font: &FontRef<'_>,
    value: &str,
    x: f32,
    baseline: f32,
    size: f32,
    color: Color32,
) {
    let scale = PxScale::from(size);
    let scaled = font.as_scaled(scale);
    let mut pen = x;
    for ch in value.chars() {
        let id = font.glyph_id(ch);
        let glyph = id.with_scale_and_position(scale, point(pen, baseline));
        pen += scaled.h_advance(id);
        if let Some(outline) = font.outline_glyph(glyph) {
            let at = outline.px_bounds().min;
            outline.draw(|px, py, a| {
                let x = at.x as i32 + px as i32;
                let y = at.y as i32 + py as i32;
                if x >= 0
                    && y >= 0
                    && x < WIDTH as i32
                    && y < (data.len() / (4 * WIDTH as usize)) as i32
                {
                    let i = 4 * (y as usize * WIDTH as usize + x as usize);
                    for (v, tint) in data[i..i + 3].iter_mut().zip(color.to_array()) {
                        *v = (*v as f32 + (tint as f32 - *v as f32) * a) as u8;
                    }
                }
            });
        }
    }
}

pub fn render(s: &Snapshot, mini: bool) -> Vec<u8> {
    let font =
        FontRef::try_from_slice(epaint_default_fonts::HACK_REGULAR).expect("bundled HUD font");
    let mut pixels = [17, 29, 48, 255].repeat(WIDTH as usize * height(s) as usize);
    let (header, px) = pixels.split_at_mut((height(s) - HEIGHT) as usize * 4 * WIDTH as usize);
    let Some(f) = &s.live.frame else {
        label(px, &font, "PitCrew", 16., 65., 56.);
        return pixels;
    };
    if let Some(m) = s.brake_meter.as_ref().filter(|_| s.brake_trainer) {
        meter(header, &font, m);
    }
    let gear = match s.gauges.gear {
        -1 => "R".into(),
        0 => "N".into(),
        n => n.to_string(),
    };
    let lap = (f.lap_time.max(0.).min(86400.) * 1000.) as u32;
    label(px, &font, &gear, 12., 69., 76.);
    label(
        px,
        &font,
        &format!("{:.0} km/h", f.speed_kph),
        81.,
        50.,
        50.,
    );
    label(
        px,
        &font,
        &format!("{}:{:02}.{:03}", lap / 60000, lap / 1000 % 60, lap % 1000),
        340.,
        50.,
        47.,
    );
    if !mini {
        label(
            px,
            &font,
            &format!("L{} S{}", f.lap, f.sector),
            78.,
            81.,
            22.,
        );
        if let Some(delta) = s.delta {
            label(px, &font, &format!("Δ {delta:+.2}"), 190., 81., 22.);
        }
    }
    // Hack has no CJK glyphs. A chequered flag labels the lap count in every language.
    let fuel = s.gauges.fuel;
    label(px, &font, &fuel.litres_label(), 313., 81., 22.);
    for y in 0..15 {
        for x in 0..17 {
            if x < 2 || (y < 12 && (x / 4 + y / 4) % 2 == 0) {
                let i = 4 * ((67 + y) * WIDTH as usize + 412 + x);
                px[i..i + 4].copy_from_slice(&[78, 205, 196, 255]);
            }
        }
    }
    label(px, &font, &fuel.lap_number(), 435., 81., 22.);
    label(px, &font, &fuel.time_label(), 525., 81., 22.);
    for (row, n, color) in [
        (88, s.gauges.throttle, [23, 184, 144, 255]),
        (95, s.gauges.brake, [230, 57, 70, 255]),
    ] {
        let length = (n.clamp(0., 1.) * WIDTH as f32) as usize;
        for y in row..row + 4 {
            for x in 0..length {
                let i = 4 * (y * WIDTH as usize + x);
                px[i..i + 4].copy_from_slice(&color);
            }
        }
    }
    let bounds = Rect::from_min_max(pos2(0., 0.), pos2(WIDTH as f32, height(s) as f32));
    for glow in &s.broadcast.glows {
        let (center, radii, color) = glow.geometry(bounds);
        let area = Rect::from_center_size(center, radii * 2.).intersect(bounds);
        for y in area.top() as usize..area.bottom() as usize {
            for x in area.left() as usize..area.right() as usize {
                let r = ((pos2(x as f32, y as f32) - center) / radii).length();
                if r < 1. {
                    let i = (y * WIDTH as usize + x) * 4;
                    blend(&mut pixels[i..i + 4], color.gamma_multiply(1. - r));
                }
            }
        }
    }
    pixels
}
