use super::super::feedback::{condition, delta, number, points, stage_time, Tone};
use super::{ModeChoice, ModeSnapshot};
use eframe::egui::{self, Color32, FontId, Rect, Sense, Shape, Stroke, Vec2};
use pitcrew_core::{
    drift::{DriftScorer, DriftState},
    rally::CarCondition,
};
use pitcrew_services::phrases::L;
use std::time::Instant;

const TEAL: Color32 = Color32::from_rgb(78, 205, 196);
const GOLD: Color32 = Color32::from_rgb(255, 217, 61);
const RED: Color32 = Color32::from_rgb(230, 57, 70);
const DIM: Color32 = Color32::from_gray(169);

fn ink(tone: Tone) -> Color32 {
    match tone {
        Tone::Success => TEAL,
        Tone::Warning => Color32::from_rgb(255, 140, 66),
        Tone::Bonus => GOLD,
        Tone::Loss => RED,
    }
}

struct Panel {
    painter: egui::Painter,
    rect: Rect,
}

impl Panel {
    fn line(&self, x: f32, y: f32, value: impl ToString, size: f32, color: Color32) {
        self.fit(x, y, self.rect.width() - x, value, size, color);
    }

    fn fit(&self, x: f32, y: f32, width: f32, value: impl ToString, size: f32, color: Color32) {
        use egui::text::{LayoutJob, TextWrapping};
        let text = value.to_string();
        let font = FontId::proportional(size);
        let mut line = self.painter.layout_no_wrap(text.clone(), font, color);
        if line.size().x > width {
            let fitted = (size * width / line.size().x).max(8.);
            let mut job = LayoutJob::simple_singleline(text, FontId::proportional(fitted), color);
            job.wrap = TextWrapping::truncate_at_width(width);
            line = self.painter.layout_job(job);
        }
        self.painter
            .galley(self.rect.min + egui::vec2(x, y), line, color);
    }
    fn bar(&self, fraction: f32, color: Color32) {
        let start = self.rect.left_bottom() - egui::vec2(0., 4.);
        let width = self.rect.width();
        self.painter.rect_filled(
            Rect::from_min_size(start, egui::vec2(width, 3.)),
            1.5,
            Color32::from_gray(53),
        );
        if fraction.is_finite() && fraction > 0. {
            self.painter.rect_filled(
                Rect::from_min_size(start, egui::vec2(width * fraction.min(1.), 3.)),
                1.5,
                color,
            );
        }
    }
    fn car(&self, degrees: f32, color: Color32, now: f64) {
        let center = self.rect.right_top() + egui::vec2(-16., 21.);
        let rotation = egui::emath::Rot2::from_angle(degrees.clamp(-80., 80.).to_radians());
        let points = [
            (-5., -10.),
            (4., -10.),
            (6., -7.),
            (6., 9.),
            (-6., 9.),
            (-6., -7.),
        ];
        let body = points
            .into_iter()
            .map(|(x, y)| center + rotation * Vec2::new(x, y))
            .collect();
        self.painter
            .add(Shape::convex_polygon(body, color, Stroke::NONE));
        self.painter.line_segment(
            [
                center + rotation * Vec2::new(-4., -3.),
                center + rotation * Vec2::new(4., -3.),
            ],
            Stroke::new(2.0_f32, Color32::from_gray(65)),
        );
        if degrees.abs() >= 12. {
            for i in 0..4 {
                let t = (now as f32 * 2.8 + i as f32 * 0.25).fract();
                let side = if i % 2 == 0 { -4. } else { 4. };
                let pos = center + rotation * Vec2::new(side, 10. + t * 9.);
                self.painter.circle_filled(
                    pos,
                    1. + t * 2.,
                    Color32::from_white_alpha((65. * (1. - t)) as u8),
                );
            }
        }
    }
}

impl ModeSnapshot {
    fn rally_distance(&self) -> String {
        if self.rally_waiting && self.distance <= 0. {
            return L::get("ui.rally.waiting");
        }
        let km = |metres: f32| number(metres / 1000., "0.0");
        match self.length.filter(|n| *n > 0.) {
            Some(n) => L::get_args(
                "ui.rally.distance_of",
                &[km(self.distance).into(), km(n).into()],
            ),
            None => L::get_args("ui.rally.distance", &[km(self.distance).into()]),
        }
    }

    /// Special-event instruments occupy the lap timer's cell in both cockpit sizes.
    pub fn draw_hud(&self, ui: &mut egui::Ui, mini: bool) -> bool {
        if matches!(self.mode, ModeChoice::Auto | ModeChoice::Race) {
            return false;
        }
        let (rect, response) = ui.allocate_exact_size(
            egui::vec2(if mini { 124. } else { 130. }, 62.),
            Sense::hover(),
        );
        let p = Panel {
            painter: ui.painter_at(rect),
            rect,
        };
        let now = Instant::now();
        let notice = self.feedback.notice(now);
        // Keep the last impact or trick visible across duplicate telemetry frames.
        let pulse = self.feedback.effect.map_or(0., |(_, at)| {
            (1. - now.saturating_duration_since(at).as_secs_f32() / 0.4).clamp(0., 1.)
        });
        let details = match self.mode {
            ModeChoice::Drift => {
                let active = self.drift_phase != DriftState::Idle;
                let (score, color) = match self.drift_phase {
                    DriftState::Idle => self
                        .feedback
                        .chain
                        .filter(|(_, _, until)| now < *until)
                        .map_or((0., DIM), |(score, tone, _)| (score, ink(tone))),
                    DriftState::Drifting => (self.chain, TEAL),
                    DriftState::Linking => (self.chain, GOLD),
                };
                p.fit(0., 0., 59., self.mode.label(), 9., DIM);
                if active && self.multiplier > 1. {
                    p.fit(
                        60.,
                        0.,
                        41.,
                        format!("×{}", number(self.multiplier, "0.##")),
                        11.,
                        GOLD,
                    );
                }
                let shake = if color == RED {
                    pulse * 2. * (pulse * 27.).sin()
                } else {
                    0.
                };
                p.fit(
                    shake.max(0.),
                    9.,
                    94.,
                    points(score),
                    21. + pulse * 2.,
                    color,
                );
                p.car(
                    if active { self.slip } else { 0. },
                    color,
                    ui.input(|i| i.time),
                );
                let angled = self.slip.abs() >= DriftScorer::END_ANGLE_DEG;
                p.fit(
                    0.,
                    34.,
                    if angled {
                        rect.width() - 29.
                    } else {
                        rect.width()
                    },
                    format!(
                        "Σ {}   ★ {}",
                        points(self.drift_points),
                        points(self.best_chain)
                    ),
                    11.,
                    DIM,
                );
                if angled {
                    p.line(
                        rect.width() - 28.,
                        34.,
                        format!("{:.0}°", self.slip.abs()),
                        10.,
                        DIM,
                    );
                }
                let mut proximity = String::new();
                if let Some(n) = self
                    .wall
                    .filter(|n| *n >= 0. && *n < DriftScorer::WALL_BONUS_DISTANCE)
                {
                    proximity.push_str(&format!("▐ {} m   ", number(n, "0.0")));
                }
                if let Some(n) = self
                    .other
                    .filter(|n| *n >= 0. && *n <= DriftScorer::TANDEM_MAX_GAP)
                {
                    proximity.push_str(&format!("» {} m", number(n, "0.0")));
                }
                if let Some((text, tone)) = notice {
                    p.line(0., 47., text, 11., ink(tone));
                    format!("{text}\n{proximity}")
                } else {
                    p.line(0., 47., &proximity, 11., GOLD);
                    proximity
                }
            }
            ModeChoice::Destruction => {
                let meter = L::get_args(
                    "ui.destruction.meter",
                    &[number(self.meter * 100., "0").into()],
                );
                p.fit(0., 0., 57., self.mode.label(), 9., DIM);
                p.line(59., 0., &meter, 9., DIM);
                p.fit(
                    0.,
                    10.,
                    65.,
                    points(self.destruction),
                    19. + pulse * 2.,
                    Color32::WHITE,
                );
                p.line(
                    66.,
                    14.,
                    format!("★ {}", points(self.style)),
                    13. + pulse,
                    GOLD,
                );
                let mut lines = vec![meter];
                if !self.stunt_data {
                    let text = L::get("ui.destruction.needs_beamng");
                    p.line(0., 38., &text, 10., RED);
                    lines.push(text);
                } else {
                    let air = self
                        .air
                        .map(|t| L::get_args("ui.stunt.in_air", &[number(t, "0.0").into()]));
                    let combo = self.combo.map(|(count, t)| {
                        L::get_args(
                            "ui.stunt.combo_running",
                            &[count.into(), number(t, "0.0").into()],
                        )
                    });
                    if let Some(info) = combo.or(air) {
                        p.line(0., 32., &info, 10., GOLD);
                        lines.push(info);
                    }
                    if let Some((text, tone)) = notice {
                        p.line(0., 43., text, 11. + pulse, ink(tone));
                        lines.push(text.to_owned());
                    }
                }
                p.bar(self.meter, RED);
                lines.join("\n")
            }
            ModeChoice::Rally => {
                let delta_color =
                    self.delta
                        .map_or(Color32::WHITE, |d| if d > 0. { RED } else { TEAL });
                let clock_color = if self.rally_waiting {
                    DIM
                } else if self.rally_finished {
                    delta_color
                } else {
                    Color32::WHITE
                };
                let notice_or_damage =
                    notice.is_some() || self.condition.is_some_and(|c| c != CarCondition::Good);
                let has_note = !self.pacenote.is_empty();
                // Do not hide a co-driver call behind a simultaneous warning.
                if has_note && notice_or_damage {
                    p.line(0., 0., &self.pacenote, 9., GOLD);
                } else {
                    p.line(0., 0., self.mode.label(), 9., DIM);
                }
                p.fit(0., 10., 74., stage_time(self.rally_time), 18., clock_color);
                if let Some(d) = self.delta {
                    p.line(76., 13., delta(d), 13., delta_color);
                }
                let distance = self.rally_distance();
                let mut lines = vec![distance.clone()];
                if let Some((i, d)) = self.split.filter(|(i, d)| *i > 0 && d.is_finite()) {
                    let split = L::get_args("ui.rally.split_short", &[i.into(), delta(d).into()]);
                    p.fit(0., 31., 68., distance, 10., DIM);
                    p.line(70., 31., &split, 10., if d > 0. { RED } else { TEAL });
                    lines.push(split);
                } else {
                    p.line(0., 31., distance, 10., DIM);
                }
                let damage = self.condition.map(|state| condition(state, self.area));
                if has_note {
                    lines.push(self.pacenote.clone());
                }
                if let Some((text, tone)) = notice {
                    p.line(0., 43., text, 11., ink(tone));
                    lines.push(text.to_owned());
                } else if has_note && !notice_or_damage {
                    p.line(0., 43., &self.pacenote, 11., GOLD);
                } else if let Some((text, tone)) = &damage {
                    p.line(0., 43., text, 11., ink(*tone));
                }
                if let Some((text, _)) = damage {
                    lines.push(text);
                }
                p.bar(
                    self.length
                        .filter(|n| *n > 0.)
                        .map_or(0., |n| self.distance / n),
                    TEAL,
                );
                lines.join("\n")
            }
            _ => unreachable!(),
        };
        if !details.is_empty() {
            response.on_hover_text(details);
        }
        true
    }
}

#[cfg(debug_assertions)]
impl ModeSnapshot {
    pub fn preview(mode: ModeChoice, t: f32) -> Self {
        let mut sample = Self {
            mode,
            ..Self::default()
        };
        match mode {
            ModeChoice::Drift => {
                let cycle = t % 6.;
                if cycle < 4.5 {
                    sample.drift_phase = DriftState::Drifting;
                    sample.chain = cycle * 420.;
                    sample.multiplier = 1. + 0.5 * (cycle / 1.1).floor();
                    sample.slip = 35. * (cycle * 1.6).sin();
                }
                sample.drift_points = (t / 6.).floor() * 5400.;
                sample.best_chain = 8250.;
            }
            ModeChoice::Destruction => {
                let cycle = t % 10.;
                sample.stunt_data = true;
                sample.meter = (cycle / 9.).min(1.);
                sample.destruction = (cycle / 0.7).floor() * 320.;
                sample.style = (cycle / 2.5).floor() * 900.;
                sample.air = (1.5..3.2)
                    .contains(&(cycle % 5.))
                    .then_some(cycle % 5. - 1.5);
            }
            ModeChoice::Rally => {
                sample.rally_time = t % 14. + 60.;
                sample.distance = t % 14. * 800.;
                sample.length = Some(11200.);
                sample.delta = Some((t * 0.5).sin() * 1.8);
                sample.split = Some(((sample.distance / 1000.) as usize, -0.27));
                sample.condition = Some(if t % 14. < 8. {
                    CarCondition::Good
                } else {
                    CarCondition::Damaged
                });
                sample.area = pitcrew_core::rally::ConditionArea::Suspension;
            }
            ModeChoice::Race | ModeChoice::Auto => {}
        }
        sample
    }
}
