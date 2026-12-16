//! Port of `CarSetupPicture.cs`.

use super::local_setup_advisor::SetupAdviceResult;
use super::post_session_analyzer::{pressure_bar, SessionAnalysis};

/// What Carlo's drawing of the car shows for one session: the setup the game reported (pressures, wings, ride
/// heights, brake bias, TC and ABS) next to what the car did with it (tyre temperatures across the tread, wear, brake
/// temperatures, ride height on the move and bottoming), and the settings Carlo would change. A value the game did
/// not give stays NaN and is left out of the drawing: a zero there read as a setting (15 November 2026: ACC gives no
/// wings or ride heights).
#[derive(Debug, Clone, PartialEq)]
pub struct CarSetupPicture {
    /// Front left, front right, rear left, rear right.
    pub wheels: [CarSetupWheel; 4],

    pub brake_bias: f32,
    pub wing_front: f32,
    pub wing_rear: f32,
    /// The setup's ride heights, per axle (mm).
    pub setup_ride_front_mm: f32,
    pub setup_ride_rear_mm: f32,
    /// Ride height on the move above 30 km/h, per axle (mm): the average and the lowest.
    pub ride_front_mm: f32,
    pub ride_rear_mm: f32,
    pub ride_front_min_mm: f32,
    pub ride_rear_min_mm: f32,
    /// Share of the time a corner of the car was under 5 mm (%).
    pub bottoming_pct: f32,
    pub traction_control: i32,
    pub anti_lock: i32,

    /// What Carlo would change, by setting (tyre_pressure, brake_bias, wing_rear, spring_front, ...), in the order
    /// his advice first names them.
    pub marks: Vec<(String, CarSetupMark)>,
}

impl Default for CarSetupPicture {
    fn default() -> Self {
        CarSetupPicture {
            wheels: Default::default(),
            brake_bias: f32::NAN,
            wing_front: f32::NAN,
            wing_rear: f32::NAN,
            setup_ride_front_mm: f32::NAN,
            setup_ride_rear_mm: f32::NAN,
            ride_front_mm: f32::NAN,
            ride_rear_mm: f32::NAN,
            ride_front_min_mm: f32::NAN,
            ride_rear_min_mm: f32::NAN,
            bottoming_pct: f32::NAN,
            traction_control: -1,
            anti_lock: -1,
            marks: Vec::new(),
        }
    }
}

/// `CarSetupPicture.Has`: the game gave this value.
pub fn has(v: f32) -> bool {
    !v.is_nan()
}

fn given(v: f32) -> f32 {
    if v > 0.0 {
        v
    } else {
        f32::NAN
    }
}

fn axle(left: f32, right: f32) -> f32 {
    if has(left) && has(right) {
        (left + right) / 2.0
    } else if has(left) {
        left
    } else {
        right
    }
}

fn min_of(left: f32, right: f32) -> f32 {
    match (left > 0.0, right > 0.0) {
        (true, true) => super::text::min(left, right),
        (true, false) => left,
        (false, true) => right,
        (false, false) => f32::NAN,
    }
}

impl CarSetupPicture {
    /// Rear minus front, from the ride height on the move, else from the setup (mm).
    pub fn rake_mm(&self) -> f32 {
        if has(self.ride_front_mm) && has(self.ride_rear_mm) {
            self.ride_rear_mm - self.ride_front_mm
        } else if has(self.setup_ride_front_mm) && has(self.setup_ride_rear_mm) {
            self.setup_ride_rear_mm - self.setup_ride_front_mm
        } else {
            f32::NAN
        }
    }

    pub fn has_top_view(&self) -> bool {
        self.wheels.iter().any(CarSetupWheel::has_anything) || has(self.brake_bias) || self.traction_control >= 0 || self.anti_lock >= 0
    }

    pub fn has_side_view(&self) -> bool {
        has(self.wing_front)
            || has(self.wing_rear)
            || has(self.setup_ride_front_mm)
            || has(self.setup_ride_rear_mm)
            || has(self.ride_front_mm)
            || has(self.ride_rear_mm)
    }

    pub fn has_anything(&self) -> bool {
        self.has_top_view() || self.has_side_view()
    }

    fn mark(&self, setting: &str) -> Option<&CarSetupMark> {
        self.marks.iter().find(|(name, _)| name == setting).map(|(_, mark)| mark)
    }

    /// The mark for one of these settings, the most severe first; `None` when Carlo would change none of them.
    pub fn mark_for(&self, settings: &[&str]) -> Option<&CarSetupMark> {
        let mut best: Option<&CarSetupMark> = None;
        for s in settings {
            if let Some(m) = self.mark(s) {
                if best.is_none_or(|b| m.rank() < b.rank()) {
                    best = Some(m);
                }
            }
        }
        best
    }

    /// The picture of a measured session, with the marks of Carlo's advice on it (`None`: no marks). A value counts
    /// when the game gave it: a setup value of 0 is "not given" (no car runs 0 bar, 0 mm or no wing at all in a game
    /// that reports it).
    pub fn build(a: &SessionAnalysis, advice: Option<&SetupAdviceResult>) -> CarSetupPicture {
        let mut p = CarSetupPicture::default();

        // The front share: Assetto Corsa gives a fraction (0.7), the others a percentage
        if a.setup_brake_bias > 0.0 && a.setup_brake_bias <= 1.0 {
            p.brake_bias = a.setup_brake_bias * 100.0;
        } else if a.setup_brake_bias > 1.0 && a.setup_brake_bias < 100.0 {
            p.brake_bias = a.setup_brake_bias;
        }
        p.wing_front = given(a.setup_wing_front);
        p.wing_rear = given(a.setup_wing_rear);
        // The setup's ride heights are in cm (LocalSetupAdvisor.DiagnoseAero)
        p.setup_ride_front_mm = axle(given(a.setup_ride_height_fl), given(a.setup_ride_height_fr)) * 10.0;
        p.setup_ride_rear_mm = axle(given(a.setup_ride_height_rl), given(a.setup_ride_height_rr)) * 10.0;
        if a.setup_traction_control > 0 {
            p.traction_control = a.setup_traction_control;
        }
        if a.setup_anti_lock > 0 {
            p.anti_lock = a.setup_anti_lock;
        }

        let setup_pressure = [a.setup_tyre_pressure_fl, a.setup_tyre_pressure_fr, a.setup_tyre_pressure_rl, a.setup_tyre_pressure_rr];
        for (wheel, pressure) in p.wheels.iter_mut().zip(setup_pressure) {
            if pressure > 0.0 {
                wheel.setup_pressure_bar = pressure_bar(pressure);
            }
        }

        // The analyzer lists the wheels FL, FR, RL, RR, and skips a wheel without temperatures
        if let Some(surface) = a.tyre_surface_analysis.as_ref().map(|t| &t.wheels).filter(|w| w.len() == 4) {
            for (wheel, w) in p.wheels.iter_mut().zip(surface) {
                if w.inner_temp > 0.0 && w.center_temp > 0.0 && w.outer_temp > 0.0 {
                    // The analyzer's "inner" is the game's left column, its "outer" the right one
                    wheel.left_temp = w.inner_temp;
                    wheel.middle_temp = w.center_temp;
                    wheel.right_temp = w.outer_temp;
                }
                if w.pressure > 0.0 {
                    wheel.hot_pressure_bar = w.pressure;
                }
            }
        }

        if let Some(deg) = a.tyre_degradation.as_ref().filter(|d| d.per_lap_data.len() >= 2) {
            let wear = [deg.total_wear_fl, deg.total_wear_fr, deg.total_wear_rl, deg.total_wear_rr];
            for (wheel, wear) in p.wheels.iter_mut().zip(wear) {
                if wear > 0.0 && wear <= 100.0 {
                    wheel.wear_pct = wear;
                }
            }
        }

        if let Some(bt) = &a.brake_temperatures {
            let brake = [bt.avg_fl, bt.avg_fr, bt.avg_rl, bt.avg_rr];
            // Assetto Corsa reports its brakes at the air temperature all session (26 °C at Spa, 15 November 2026): a
            // brake that never got above 60 °C on average was not measured
            for (wheel, brake) in p.wheels.iter_mut().zip(brake) {
                if brake >= 60.0 {
                    wheel.brake_temp = brake;
                }
            }
        }

        if let Some(rh) = a.ride_height_analysis.as_ref().filter(|rh| rh.avg_fl_mm > 0.0 || rh.avg_rl_mm > 0.0) {
            p.ride_front_mm = axle(given(rh.avg_fl_mm), given(rh.avg_fr_mm));
            p.ride_rear_mm = axle(given(rh.avg_rl_mm), given(rh.avg_rr_mm));
            p.ride_front_min_mm = min_of(rh.min_fl_mm, rh.min_fr_mm);
            p.ride_rear_min_mm = min_of(rh.min_rl_mm, rh.min_rr_mm);
            p.bottoming_pct = rh.bottoming_pct;
        }

        if let Some(advice) = advice {
            for rec in advice.categories.iter().flat_map(|c| &c.recommendations) {
                let Some(adjustments) = &rec.adjustments else { continue };
                if rec.severity != "red" && rec.severity != "yellow" {
                    continue;
                }
                for adj in adjustments {
                    if adj.setting.is_empty() {
                        continue;
                    }
                    let mark = CarSetupMark {
                        severity: rec.severity.clone(),
                        direction: adj.direction.clone(),
                        label: adj.label.clone(),
                    };
                    match p.marks.iter_mut().find(|(name, _)| *name == adj.setting) {
                        Some(had) => {
                            if mark.rank() < had.1.rank() {
                                had.1 = mark;
                            }
                        }
                        None => p.marks.push((adj.setting.clone(), mark)),
                    }
                }
            }
        }
        p
    }
}

/// One wheel of [`CarSetupPicture`]; NaN where the game gave nothing.
#[derive(Debug, Clone, PartialEq)]
pub struct CarSetupWheel {
    pub setup_pressure_bar: f32,
    /// The average pressure on the move above 30 km/h (bar).
    pub hot_pressure_bar: f32,
    /// Tread temperature across the tyre as the game gives it: its left, middle and right column (°C).
    pub left_temp: f32,
    pub middle_temp: f32,
    pub right_temp: f32,
    /// Wear over the session (%).
    pub wear_pct: f32,
    /// Average brake temperature (°C).
    pub brake_temp: f32,
}

impl Default for CarSetupWheel {
    fn default() -> Self {
        CarSetupWheel {
            setup_pressure_bar: f32::NAN,
            hot_pressure_bar: f32::NAN,
            left_temp: f32::NAN,
            middle_temp: f32::NAN,
            right_temp: f32::NAN,
            wear_pct: f32::NAN,
            brake_temp: f32::NAN,
        }
    }
}

impl CarSetupWheel {
    pub fn has_temps(&self) -> bool {
        has(self.left_temp)
    }

    pub fn has_anything(&self) -> bool {
        self.has_temps() || has(self.setup_pressure_bar) || has(self.hot_pressure_bar) || has(self.wear_pct) || has(self.brake_temp)
    }
}

/// A setting Carlo would change: "red" or "yellow", the way ("up", "down", ...), and his words for it.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CarSetupMark {
    pub severity: String,
    pub direction: String,
    pub label: String,
}

impl CarSetupMark {
    pub fn rank(&self) -> i32 {
        if self.severity == "red" {
            0
        } else {
            1
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_value_the_game_did_not_give_is_left_out() {
        let empty = CarSetupPicture::build(&SessionAnalysis::default(), None);
        assert!(!empty.has_anything());
        assert!(empty.rake_mm().is_nan());
        assert_eq!((empty.traction_control, empty.anti_lock), (-1, -1));

        let a = SessionAnalysis {
            setup_brake_bias: 0.62,
            setup_wing_rear: 7.0,
            setup_ride_height_fl: 5.0,
            setup_ride_height_rl: 7.0,
            setup_ride_height_rr: 8.0,
            setup_tyre_pressure_fl: 170.0,
            setup_traction_control: 3,
            ..SessionAnalysis::default()
        };
        let p = CarSetupPicture::build(&a, None);
        assert_eq!(p.brake_bias, 0.62 * 100.0);
        assert!(p.wing_front.is_nan());
        assert_eq!((p.wing_rear, p.setup_ride_front_mm, p.setup_ride_rear_mm), (7.0, 50.0, 75.0));
        assert_eq!(p.rake_mm(), 25.0);
        assert_eq!(p.wheels[0].setup_pressure_bar, 1.7);
        assert!(p.wheels[1].setup_pressure_bar.is_nan());
        assert!(p.has_top_view() && p.has_side_view());
        assert_eq!(min_of(0.0, 12.5), 12.5);
        assert!(min_of(0.0, -1.0).is_nan());
    }
}
