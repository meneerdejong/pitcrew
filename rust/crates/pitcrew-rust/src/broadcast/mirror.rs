//! MainWindow.SpotterGlow.cs. A stable identity follows each car round the
//! edge. Distance controls the radius, closing traffic controls the colour.
use eframe::egui::{self, Color32, Pos2, Rect, Vec2};
use pitcrew_core::coaching::MirrorCar;
use pitcrew_services::engine::CoachingEngine;
use std::time::Instant;

#[derive(Default)]
pub struct Mirror {
    previous: Option<Instant>,
    cars: Vec<MirrorCar>,
}

impl Mirror {
    pub fn update(&mut self, coach: &CoachingEngine, enabled: bool) -> Vec<Glow> {
        if !enabled {
            self.cars.clear();
            self.previous = None;
            return Vec::new();
        }
        let now = Instant::now();
        let dt = self
            .previous
            .replace(now)
            .map_or(0.0, |t| (now - t).as_secs_f32());
        self.follow(coach.spotter_mirror(), dt.min(0.25));
        self.cars
            .iter()
            .filter(|car| car.strength >= 0.01)
            .map(|car| {
                let (x, y) = coach.spotter_mirror_point(car.lon, car.lat);
                Glow {
                    x,
                    y,
                    strength: car.strength,
                    near: car.near,
                }
            })
            .collect()
    }

    fn follow(&mut self, cars: &[MirrorCar], dt: f32) {
        let ease = |tau: f32| 1. - (-dt / tau).exp();
        let mut visible: Vec<_> = cars
            .iter()
            .filter(|car| {
                [car.lon, car.lat, car.strength, car.near]
                    .iter()
                    .all(|v| v.is_finite())
            })
            .collect();
        visible.sort_by(|a, b| b.strength.total_cmp(&a.strength));
        visible.truncate(6);
        for car in &visible {
            if !self.cars.iter().any(|old| old.key == car.key) {
                self.cars.push(MirrorCar {
                    strength: 0.,
                    ..(*car).clone()
                });
            }
        }
        self.cars.retain_mut(|old| {
            let Some(car) = visible.iter().find(|c| c.key == old.key) else {
                old.strength *= 1. - ease(0.4);
                return old.strength >= 0.01;
            };
            let k = if old.strength < 0.02 { 1. } else { ease(0.12) };
            old.lon += (car.lon - old.lon) * k;
            old.lat += (car.lat - old.lat) * k;
            old.near += (car.near.clamp(0., 1.) - old.near) * k;
            let target = car.strength.clamp(0., 1.);
            old.strength +=
                (target - old.strength) * ease(if target >= old.strength { 0.15 } else { 0.4 });
            true
        });
    }
}

#[derive(Clone, Debug)]
pub struct Glow {
    pub x: f32,
    pub y: f32,
    pub strength: f32,
    pub near: f32,
}

impl Glow {
    pub fn geometry(&self, rect: Rect) -> (Pos2, Vec2, Color32) {
        let center = rect.center() + rect.size() * egui::vec2(self.x, -self.y) * 0.5;
        let radius = 14. + self.near.clamp(0., 1.) * 66.;
        let t = self.strength.clamp(0., 1.);
        let smooth = |x: f32| x * x * (3. - 2. * x);
        let yellow = [255., 217., 61.];
        let (from, to, k) = if t < 0.4 {
            ([0.; 3], yellow, smooth(t / 0.4))
        } else {
            (yellow, [230., 57., 70.], smooth((t - 0.4) / 0.6))
        };
        let mix = |i: usize| (from[i] + (to[i] - from[i]) * k) as u8;
        let a = 230. * smooth((t / 0.3).min(1.));
        let color = Color32::from_rgba_unmultiplied(mix(0), mix(1), mix(2), a as u8);
        (center, egui::vec2(radius * 1.5, radius), color)
    }

    pub fn paint(&self, painter: &egui::Painter, rect: Rect) {
        let (at, radii, color) = self.geometry(rect);
        let mut mesh = egui::Mesh::default();
        mesh.colored_vertex(at, color);
        const N: u32 = 40;
        for i in 0..N {
            let offset = Vec2::angled(std::f32::consts::TAU * i as f32 / N as f32) * radii;
            mesh.colored_vertex(at + offset, Color32::TRANSPARENT);
        }
        for i in 0..N {
            mesh.add_triangle(0, i + 1, (i + 1) % N + 1);
        }
        painter.add(mesh);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn closest_six_move_and_fade_without_duplicating_a_car() {
        let mut mirror = Mirror::default();
        let mut cars = (1..=7)
            .map(|id| MirrorCar {
                key: id.to_string(),
                lon: 3.,
                lat: 1.,
                strength: id as f32 / 7.,
                near: 0.4,
            })
            .collect::<Vec<_>>();
        mirror.follow(&cars, 0.15);
        assert_eq!(mirror.cars.len(), 6);
        assert_eq!(mirror.cars[0].key, "7");
        cars[6].lon = -3.;
        mirror.follow(&cars, 0.12);
        assert_eq!(mirror.cars.len(), 6);
        assert!((-3.0..0.0).contains(&mirror.cars[0].lon));
        mirror.follow(&[], 0.1);
        assert_eq!(mirror.cars.len(), 6);
        for _ in 0..10 {
            mirror.follow(&[], 0.25);
        }
        assert!(mirror.cars.is_empty());
    }
}
