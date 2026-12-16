//! Port of `Setup/TyreGripStats.cs`.

use super::text::fixed;

const CORNER_ACCEL: f32 = 8.0;
const STRAIGHT_ACCEL: f32 = 1.0;

/// The tyres per wheel over a stint, from the grip channels a game gives (slip angle, load, camber; see
/// `GripChannels`), as the ground for Carlo's camber and balance advice once drives show what the numbers do
/// (26 October 2026). Not spoken yet, only in Carlo's stint log line:
///  - camber on the straight and in the middle of a corner on the loaded wheel of each axle (the one with the most
///    load: the outside wheel, whatever side the game calls left), time-weighted;
///  - the size of the slip angle per axle in the middle of a corner (neither braking nor full throttle): a front axle
///    that slips more than the rear at the limit is understeer, a rear that slips more oversteer.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct TyreGripStats {
    straight_camber: [f64; 4],
    straight_weight: [f64; 4],
    loaded_camber: [f64; 2],
    loaded_weight: [f64; 2],
    slip: [f64; 2],
    slip_weight: f64,
    any_load: bool,
    any_camber: bool,
    any_slip: bool,
}

impl TyreGripStats {
    pub fn new() -> Self {
        Self::default()
    }

    /// `lateral`: m/s² across the car. The three channels: four wheels each, or `None` when the game gives none.
    #[allow(clippy::too_many_arguments)]
    pub fn add(
        &mut self,
        slip: Option<&[f32]>,
        load: Option<&[f32]>,
        camber: Option<&[f32]>,
        lateral: f32,
        steering: f32,
        throttle: f32,
        brake: f32,
        dt: f32,
    ) {
        if dt <= 0.0 {
            return;
        }
        let lat = lateral.abs();
        let corner = lat >= CORNER_ACCEL;
        let straight = lat < STRAIGHT_ACCEL && steering.abs() < 0.03 && brake < 0.05;
        let load = load.filter(|l| l.len() == 4 && l.iter().any(|l| *l > 0.0 && l.is_finite()));
        let camber = camber.filter(|c| c.len() == 4 && c.iter().any(|c| *c != 0.0 && c.is_finite()));
        let slip = slip.filter(|s| s.len() == 4 && s.iter().any(|s| *s != 0.0 && s.is_finite()));
        self.any_load |= load.is_some();
        self.any_camber |= camber.is_some();
        self.any_slip |= slip.is_some();

        if let (Some(camber), true) = (camber, straight) {
            for w in 0..4 {
                self.straight_camber[w] += f64::from(camber[w] * dt);
                self.straight_weight[w] += f64::from(dt);
            }
        }
        if let (Some(camber), Some(load), true) = (camber, load, corner) {
            for axle in 0..2 {
                let (a, b) = (axle * 2, axle * 2 + 1);
                let loaded = if load[a] >= load[b] { a } else { b };
                self.loaded_camber[axle] += f64::from(camber[loaded] * dt);
                self.loaded_weight[axle] += f64::from(dt);
            }
        }
        if let (Some(slip), true) = (slip, corner && brake < 0.05 && throttle < 0.9) {
            self.slip[0] += f64::from((slip[0].abs() + slip[1].abs()) / 2.0 * dt);
            self.slip[1] += f64::from((slip[2].abs() + slip[3].abs()) / 2.0 * dt);
            self.slip_weight += f64::from(dt);
        }
    }

    pub fn has_any(&self) -> bool {
        self.any_load || self.any_camber || self.any_slip
    }

    /// Camber of a wheel on the straight (degrees), NaN without data.
    pub fn straight_camber(&self, wheel: usize) -> f32 {
        if self.straight_weight[wheel] > 1.0 {
            (self.straight_camber[wheel] / self.straight_weight[wheel]) as f32
        } else {
            f32::NAN
        }
    }

    /// Camber of the loaded wheel of an axle (0 front, 1 rear) in the corners (degrees), NaN without data.
    pub fn loaded_camber(&self, axle: usize) -> f32 {
        if self.loaded_weight[axle] > 1.0 {
            (self.loaded_camber[axle] / self.loaded_weight[axle]) as f32
        } else {
            f32::NAN
        }
    }

    /// The size of the slip angle of an axle (0 front, 1 rear) in mid-corner, as the game gives it; NaN without data.
    pub fn mid_corner_slip(&self, axle: usize) -> f32 {
        if self.slip_weight > 1.0 {
            (self.slip[axle] / self.slip_weight) as f32
        } else {
            f32::NAN
        }
    }

    /// For Carlo's stint log line; empty when the game gives none of it.
    pub fn describe(&self) -> String {
        if !self.has_any() {
            return String::new();
        }
        let n = |v: f32| if v.is_nan() { "-".to_owned() } else { fixed(f64::from(v), 1) };
        format!(
            "camber recht {}/{}/{}/{}, belaste wiel in de bocht voor {} achter {}; slip midden bocht voor {} achter {}{}{}{}",
            n(self.straight_camber(0)),
            n(self.straight_camber(1)),
            n(self.straight_camber(2)),
            n(self.straight_camber(3)),
            n(self.loaded_camber(0)),
            n(self.loaded_camber(1)),
            n(self.mid_corner_slip(0)),
            n(self.mid_corner_slip(1)),
            if self.any_load { "" } else { " (geen belasting)" },
            if self.any_camber { "" } else { " (geen camber)" },
            if self.any_slip { "" } else { " (geen sliphoek)" },
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::setup::text::tests::assert_lines;

    fn near(a: f32, b: f32, tolerance: f32) -> bool {
        (a - b).abs() <= tolerance
    }

    // tools/grip-test, "Carlo's tyres per wheel over a stint"
    #[test]
    fn camber_and_slip_per_wheel_over_a_stint() {
        let mut tyres = TyreGripStats::new();
        for _ in 0..100 {
            // straight: static camber; right-hand corner (load on the left) and left-hand corner (load on the right)
            tyres.add(
                Some(&[0.0, 0.0, 0.0, 0.0]),
                Some(&[4000.0, 4000.0, 4500.0, 4500.0]),
                Some(&[-3.5, -3.4, -2.2, -2.1]),
                0.3,
                0.0,
                1.0,
                0.0,
                0.05,
            );
            tyres.add(
                Some(&[5.0, 5.0, 3.0, 3.0]),
                Some(&[7000.0, 1500.0, 7500.0, 2000.0]),
                Some(&[-0.8, -5.5, -0.5, -4.0]),
                14.0,
                0.2,
                0.4,
                0.0,
                0.05,
            );
            tyres.add(
                Some(&[-5.0, -5.0, -3.0, -3.0]),
                Some(&[1500.0, 7000.0, 2000.0, 7500.0]),
                Some(&[-5.5, -0.8, -4.0, -0.5]),
                -14.0,
                -0.2,
                0.4,
                0.0,
                0.05,
            );
        }
        assert!(near(tyres.straight_camber(0), -3.5, 0.01) && near(tyres.straight_camber(3), -2.1, 0.01));
        assert!(near(tyres.loaded_camber(0), -0.8, 0.01) && near(tyres.loaded_camber(1), -0.5, 0.01), "{}", tyres.describe());
        assert!(near(tyres.mid_corner_slip(0), 5.0, 0.01) && near(tyres.mid_corner_slip(1), 3.0, 0.01));

        let mut none = TyreGripStats::new();
        none.add(None, None, None, 14.0, 0.2, 0.4, 0.0, 0.05);
        assert!(!none.has_any() && none.describe().is_empty(), "a game without the channels leaves the log line out");

        // A game with slip angles only, and too little of them to say anything.
        let mut slip_only = TyreGripStats::new();
        for _ in 0..10 {
            slip_only.add(Some(&[2.0, -2.5, 1.0, 1.5]), Some(&[0.0; 4]), Some(&[0.0, 0.0, 0.0]), 9.0, 0.1, 0.5, 0.0, 0.05);
        }
        let mut wide_open = TyreGripStats::new();
        for _ in 0..40 {
            wide_open.add(Some(&[2.0, -2.5, 1.0, 1.5]), None, None, 9.0, 0.1, 0.95, 0.0, 0.05);
            wide_open.add(Some(&[2.0, -2.5, 1.0, 1.5]), None, None, 9.0, 0.1, 0.5, 0.0, 0.05);
        }
        assert_lines(&[tyres.describe(), slip_only.describe(), wide_open.describe()], "tyre grip stats");
    }
}
