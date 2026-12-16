//! BrakeMeterControl.cs. Reserve a steady row while the trainer is on, but
//! leave it clear between braking zones. The VR texture uses the same scale.
use super::{L, RED};
use eframe::egui::{self, pos2, vec2, Align2, Color32, FontId, Rect};
use pitcrew_core::coaching::{BrakeMeterPhase as Phase, BrakeMeterState, BrakeTraceSource};

const GREEN: Color32 = Color32::from_rgb(57, 230, 78);
const YELLOW: Color32 = Color32::from_rgb(255, 217, 61);

pub(super) fn row_height(mini: bool, enabled: bool) -> f32 {
    if !enabled {
        0.
    } else if mini {
        15.
    } else {
        18.
    }
}

fn fraction(n: f32) -> f32 {
    if n.is_finite() {
        n.clamp(0., 1.)
    } else {
        0.
    }
}

pub(super) fn readout(m: &BrakeMeterState) -> (String, Color32) {
    if m.phase == Phase::Result {
        let percent = (fraction(m.score) * 100.).round_ties_even() as i32;
        return (
            L::get_args("ui.hud.brake_trainer_score", &[percent.into()]),
            Color32::WHITE,
        );
    }
    let percent = (fraction(m.pressure) * 100.).round_ties_even() as i32;
    (format!("{percent}%"), pedal_color(m))
}

fn pedal_color(m: &BrakeMeterState) -> Color32 {
    match m.verdict() {
        0 => GREEN,
        -1 => YELLOW,
        _ => RED,
    }
}

/// Each layer is a filled rectangle. On desktop these are rounded egui
/// shapes, on the separate OpenVR path they go straight into the RGBA image.
pub(super) fn bars(m: &BrakeMeterState, track: Rect, mut fill: impl FnMut(Rect, u8, Color32)) {
    if track.width() < 20. || track.height() < 6. {
        return;
    }
    let x = |p| track.left() + fraction(p) * track.width();
    let (top, bottom) = (track.top(), track.bottom());
    let rect = |x0, x1| Rect::from_min_max(pos2(x0, top), pos2(x1, bottom));
    let white = Color32::from_white_alpha(0x30);
    fill(track, 3, white);
    for p in [0.25, 0.5, 0.75] {
        fill(rect(x(p), x(p) + 1.).shrink2(vec2(0., 1.)), 0, white);
    }
    if m.phase == Phase::Result {
        let score = fraction(m.score);
        let color = if score >= 0.7 {
            GREEN
        } else if score >= 0.4 {
            YELLOW
        } else {
            RED
        };
        fill(rect(x(0.), x(score)), 3, color.gamma_multiply(0.34));
        return;
    }
    let zone = rect(x(m.low), x(m.high).max(x(m.low) + 2.));
    let braking = m.phase == Phase::Braking;
    let edge = if braking {
        GREEN
    } else {
        GREEN.gamma_multiply(0.75)
    };
    if braking {
        fill(zone, 2, GREEN.gamma_multiply(0.44));
    }
    for left in [zone.left(), zone.right() - 1.] {
        fill(rect(left, left + 1.), 0, edge);
    }
    for y in [top, bottom - 1.] {
        let width = if braking { zone.width() } else { 4. };
        let dashes = (zone.width() / (width + 2.)).ceil() as usize;
        for dash in 0..dashes.min(4096) {
            let left = zone.left() + dash as f32 * (width + 2.);
            fill(
                Rect::from_min_max(
                    pos2(left, y),
                    pos2((left + width).min(zone.right()), y + 1.),
                ),
                0,
                edge,
            );
        }
    }
    if m.pressure > 0.005 {
        let inset = (track.height() * 0.22).max(2.);
        let pedal = rect(x(0.), x(m.pressure).max(x(0.) + 2.)).shrink2(vec2(0., inset));
        fill(pedal, 2, pedal_color(m).gamma_multiply(0.75));
    }
    if braking {
        let target = rect(x(m.target) - 1., x(m.target) + 1.).expand2(vec2(0., 1.));
        fill(target, 0, Color32::WHITE);
        let movement = m.next - m.target;
        if movement.abs() >= 0.02 {
            let size = (track.height() * 0.45).min(5.).round() as i32;
            for step in 0..size {
                let left = x(m.next)
                    + if movement < 0. {
                        -(step + 1) as f32
                    } else {
                        step as f32
                    };
                let h = (size - step) as f32;
                fill(
                    Rect::from_min_size(pos2(left, track.center().y - h), vec2(1., h * 2.)),
                    0,
                    Color32::WHITE,
                );
            }
        }
    }
}

pub(super) fn paint(ui: &mut egui::Ui, row: Rect, meter: Option<BrakeMeterState>) {
    let Some(m) = meter else { return };
    let p = ui.painter().with_clip_rect(row);
    let muted = Color32::from_white_alpha(0x80);
    let label = |key| p.layout_no_wrap(L::get(key), FontId::proportional(9.), muted);
    let own = label("ui.hud.brake_trainer_label");
    let reference = label("ui.hud.brake_trainer_label_ref");
    let left = own.size().x.max(reference.size().x).ceil() + 6.;
    let right = p
        .layout_no_wrap("100%".into(), FontId::proportional(10.), Color32::WHITE)
        .size()
        .x
        .ceil()
        + 6.;
    let track = Rect::from_min_max(row.min + vec2(left, 3.), row.max - vec2(right, 3.));
    if track.width() < 20. {
        return;
    }

    let text = if m.source == BrakeTraceSource::Reference {
        reference
    } else {
        own
    };
    p.galley(
        row.left_center() - vec2(0., text.size().y * 0.5),
        text,
        muted,
    );
    bars(&m, track, |bounds, radius, color| {
        p.rect_filled(bounds, radius, color);
    });
    let (value, color) = readout(&m);
    let (at, align) = if m.phase == Phase::Result {
        (track.center(), Align2::CENTER_CENTER)
    } else {
        (row.right_center(), Align2::RIGHT_CENTER)
    };
    p.text(at, align, value, FontId::proportional(10.), color);
    ui.interact(row, ui.id().with("brake-meter"), egui::Sense::hover())
        .on_hover_text(L::get("ui.hud.brake_trainer_tip"));
}

/// Separate overlay window and demo. The main cockpit reserves this row
/// above the side buttons as well as the instruments.
pub(super) fn with_instruments(ui: &mut egui::Ui, s: &super::Snapshot, mini: bool) {
    if s.brake_trainer {
        ui.spacing_mut().item_spacing.y = 0.;
        let size = vec2(ui.available_width(), row_height(mini, true));
        let (row, _) = ui.allocate_exact_size(size, egui::Sense::hover());
        paint(ui, row, s.brake_meter);
    }
    super::instruments::hud(ui, s, mini);
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::desktop::{cockpit, overlays::texture, Snapshot};

    fn sample() -> BrakeMeterState {
        BrakeMeterState {
            phase: Phase::Braking,
            turn: 1,
            source: BrakeTraceSource::Reference,
            pressure: 0.6,
            low: 0.5,
            high: 0.7,
            target: 0.6,
            next: 0.4,
            progress: 0.5,
            score: f32::NAN,
        }
    }

    #[test]
    fn pedal_verdict_target_arrow_and_result_share_a_fixed_scale() {
        let mut m = sample();
        let track = Rect::from_min_size(pos2(0., 0.), vec2(200., 12.));
        assert_eq!(readout(&m), ("60%".into(), GREEN));
        m.pressure = 0.4;
        assert_eq!(readout(&m).1, YELLOW);
        m.pressure = 0.8;
        assert_eq!(readout(&m).1, RED);
        let mut shapes = Vec::new();
        bars(&m, track, |bounds, _, color| shapes.push((bounds, color)));
        let white = shapes
            .iter()
            .filter(|(_, c)| *c == Color32::WHITE)
            .collect::<Vec<_>>();
        assert_eq!(white[0].0.center().x.round(), 120.);
        assert!(white[1..].iter().all(|(r, _)| r.right() <= 80.));
        for (score, color) in [(0.8, GREEN), (0.5, YELLOW), (0.2, RED), (f32::NAN, RED)] {
            m.phase = Phase::Result;
            m.score = score;
            shapes.clear();
            bars(&m, track, |bounds, _, color| shapes.push((bounds, color)));
            let (fill, tint) = *shapes.last().unwrap();
            assert_eq!(fill.width(), fraction(score) * track.width());
            assert_eq!(tint, color.gamma_multiply(0.34));
        }
    }

    #[test]
    fn full_and_mini_hud_and_vr_reserve_the_row_between_corners() {
        use crate::live::FrameStatus;
        let mut s = Snapshot::default();
        s.live.frame = Some(FrameStatus {
            track: "Spa".into(),
            car: "GT".into(),
            lap: 3,
            sector: 1,
            speed_kph: 132.,
            lap_time: 18.,
        });
        for mini in [false, true] {
            s.brake_trainer = false;
            s.brake_meter = None;
            let base = texture::render(&s, mini);
            assert_eq!(
                cockpit::height(mini, true) - cockpit::height(mini, false),
                row_height(mini, true)
            );
            s.brake_trainer = true;
            let empty = texture::render(&s, mini);
            assert!(empty.len() > base.len());
            assert_eq!(
                empty.len(),
                (texture::height(&s) * texture::WIDTH * 4) as usize
            );
            let start = empty.len() - base.len();
            for phase in [Phase::Approach, Phase::Braking, Phase::Result] {
                s.brake_meter = Some(BrakeMeterState {
                    phase,
                    score: 0.85,
                    ..sample()
                });
                let live = texture::render(&s, mini);
                assert_eq!(live.len(), empty.len());
                assert_ne!(live[..start], empty[..start]);
                assert_eq!(live[start..], base[..]);
            }
        }
        let no_glow = texture::render(&s, true);
        s.broadcast.glows.push(crate::broadcast::Glow {
            x: 1.,
            y: 0.,
            near: 1.,
            strength: 1.,
        });
        let glow = texture::render(&s, true);
        let left = (texture::height(&s) / 2 * texture::WIDTH * 4) as usize;
        let right = left + (texture::WIDTH as usize - 1) * 4;
        assert_eq!(glow[left..left + 4], no_glow[left..left + 4]);
        assert!(glow[right] > 180 && glow[right] > glow[right + 1] * 2);
    }
}
