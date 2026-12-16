//! Fuel use per lap (port of `PitCrew.Core/FuelModel.cs`).

use std::collections::VecDeque;

/// Keeps track of the fuel use and derives the strategy numbers from it: litres per lap, laps until empty and time
/// until empty.
///
/// One place for that sum, because two things want it: Carlo, who does the strategy, and the HUD, which shows it
/// under the fuel gauge. Sharing the source keeps the coach from saying something else than the screen shows.
///
/// Everything in litres. The earlier way, in fractions of a tank, got out of hand as soon as the use measured almost
/// nothing ("2200 laps on 16 litres"). Litres in the tank divided by litres per lap cannot do that.
#[derive(Debug, Clone)]
pub struct FuelModel {
    per_lap: VecDeque<f32>,
    lap_seconds: VecDeque<f32>,

    last_laps_completed: i32,
    last_lap_fuel: f32,

    /// This lap does not count: the car drove through the pit lane or was refuelled. With the limiter on and standing
    /// in the box an in or out lap uses much less, and that pulled the average down.
    lap_dirty: bool,

    /// Every whole lap of the session, for the median.
    all_laps: Vec<f32>,
}

impl Default for FuelModel {
    fn default() -> Self {
        Self {
            per_lap: VecDeque::new(),
            lap_seconds: VecDeque::new(),
            last_laps_completed: -1,
            last_lap_fuel: -1.0,
            lap_dirty: false,
            all_laps: Vec::new(),
        }
    }
}

/// `Enumerable.Average` over floats: summed as a double, the result back to a float.
fn average(values: impl Iterator<Item = f32>) -> f32 {
    let (mut sum, mut count) = (0.0f64, 0usize);
    for v in values {
        sum += f64::from(v);
        count += 1;
    }
    (sum / count as f64) as f32
}

/// `Math.Max(float, float)`: a NaN on either side gives NaN.
fn max(a: f32, b: f32) -> f32 {
    if a != b {
        if !a.is_nan() {
            return if b < a { a } else { b };
        }
        return a;
    }
    if b.is_sign_negative() {
        a
    } else {
        b
    }
}

impl FuelModel {
    // A small average over the last laps: one slow lap in traffic must not overturn the estimate, but it has to move
    // along when the driving gets thriftier or thirstier.
    const WINDOW: usize = 5;

    // Below this it is no measurement but noise; above it no real lap (a refuel, or a jump in the data).
    const MIN_PER_LAP: f32 = 0.05;
    const MAX_PER_LAP: f32 = 20.0;
    const SPIKE_FACTOR: f32 = 1.5;

    pub fn new() -> Self {
        Self::default()
    }

    /// Average use in litres per lap, or 0 when not yet known.
    pub fn litres_per_lap(&self) -> f32 {
        if self.per_lap.is_empty() {
            0.0
        } else {
            self.window_mean()
        }
    }

    /// One lap far above the others in the window does not count: a tank that was changed in the garage reads as 18
    /// litres in one lap, and made the plan call for 7 l/lap for five laps at 1.9 (9 November 2026, over the archive).
    /// Two such laps are a real change and count, so a car that starts burning more is still followed.
    fn window_mean(&self) -> f32 {
        if self.per_lap.len() >= 3 {
            let mut sorted: Vec<f32> = self.per_lap.iter().copied().collect();
            sorted.sort_by(|a, b| a.total_cmp(b));
            let middle = sorted[self.per_lap.len() / 2];
            let limit = middle * Self::SPIKE_FACTOR;
            if self.per_lap.iter().filter(|&&x| x > limit).count() == 1 {
                return average(self.per_lap.iter().copied().filter(|&x| x <= limit));
            }
        }
        average(self.per_lap.iter().copied())
    }

    /// The use of an ordinary lap over the whole session (the median). For the plan of a next race: a few laps of
    /// saving fuel or in traffic at the end do not pull it down, as they do the average of the last laps.
    pub fn median_litres_per_lap(&self) -> f32 {
        if self.all_laps.len() < 3 {
            return self.litres_per_lap();
        }
        let mut sorted = self.all_laps.clone();
        sorted.sort_by(|a, b| a.total_cmp(b));
        sorted[sorted.len() / 2]
    }

    /// Average lap time in seconds, or 0 when not yet known.
    pub fn average_lap_seconds(&self) -> f32 {
        if self.lap_seconds.is_empty() {
            0.0
        } else {
            average(self.lap_seconds.iter().copied())
        }
    }

    /// Only reliable once at least one full lap was measured.
    pub fn has_estimate(&self) -> bool {
        !self.per_lap.is_empty() && self.litres_per_lap() > Self::MIN_PER_LAP
    }

    /// Laps the current tank still lasts, or -1 when unknown.
    pub fn laps_till_empty(&self, current_litres: f32) -> f32 {
        if self.has_estimate() {
            max(0.0, current_litres) / self.litres_per_lap()
        } else {
            -1.0
        }
    }

    /// Seconds the current tank still lasts, or -1 when unknown.
    pub fn seconds_till_empty(&self, current_litres: f32) -> f32 {
        let laps = self.laps_till_empty(current_litres);
        let lap = self.average_lap_seconds();
        if laps >= 0.0 && lap > 0.0 {
            laps * lap
        } else {
            -1.0
        }
    }

    /// Update per telemetry tick. Measures the use as soon as a lap is added: the difference in litres since the
    /// previous lap.
    pub fn update(&mut self, fuel_litres: f32, laps_completed: i32, last_lap_seconds: f32) {
        self.update_in_pit_lane(fuel_litres, laps_completed, last_lap_seconds, false);
    }

    /// As [`update`](Self::update), but knows whether the car is in the pit lane: a lap in which it was does not
    /// count for the average.
    pub fn update_in_pit_lane(&mut self, fuel_litres: f32, laps_completed: i32, last_lap_seconds: f32, in_pit_lane: bool) {
        // First time: only remember where we are. The first lap is usually not whole (out of the box, or joined
        // halfway).
        if self.last_laps_completed < 0 {
            self.last_laps_completed = laps_completed;
            self.last_lap_fuel = fuel_litres;
            self.lap_dirty = true;
            return;
        }

        if in_pit_lane {
            self.lap_dirty = true;
        }

        // Refuelled (or the tank jumped up): start measuring again, do not book it as negative use. The part up to
        // the line is no whole lap any more.
        if fuel_litres > self.last_lap_fuel + 1.0 {
            self.last_lap_fuel = fuel_litres;
            self.last_laps_completed = laps_completed;
            self.lap_dirty = true;
            return;
        }

        // The lap counter went back without a refuel (a restart, or AMS2 after the garage): measure again from here.
        // Otherwise no lap counted until the counter was above its old value again.
        if laps_completed < self.last_laps_completed {
            self.last_lap_fuel = fuel_litres;
            self.last_laps_completed = laps_completed;
            self.lap_dirty = true;
            return;
        }

        if laps_completed > self.last_laps_completed {
            let used = self.last_lap_fuel - fuel_litres;
            let whole_lap = !self.lap_dirty && laps_completed == self.last_laps_completed + 1;
            self.lap_dirty = in_pit_lane;
            if whole_lap && used > Self::MIN_PER_LAP && used < Self::MAX_PER_LAP {
                self.per_lap.push_back(used);
                while self.per_lap.len() > Self::WINDOW {
                    self.per_lap.pop_front();
                }
                self.all_laps.push(used);

                if last_lap_seconds > 0.0 {
                    self.lap_seconds.push_back(last_lap_seconds);
                    while self.lap_seconds.len() > Self::WINDOW {
                        self.lap_seconds.pop_front();
                    }
                }
            }

            self.last_lap_fuel = fuel_litres;
            self.last_laps_completed = laps_completed;
        }
    }

    /// Clean for a new session.
    pub fn reset(&mut self) {
        self.per_lap.clear();
        self.all_laps.clear();
        self.lap_seconds.clear();
        self.last_laps_completed = -1;
        self.last_lap_fuel = -1.0;
        self.lap_dirty = false;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The cases of `tools/carlo-sim --fuel-check`: fixed laps with a known answer.
    fn after_laps(laps: &[f32]) -> FuelModel {
        let mut model = FuelModel::new();
        let mut tank = 90.0f32;
        model.update(tank, 0, 0.0);
        model.update(tank, 1, 0.0); // the first lap is never whole
        for (i, lap) in laps.iter().enumerate() {
            tank -= lap;
            model.update(tank, i as i32 + 2, 90.0);
        }
        model
    }

    fn check(laps: &[f32], expected: f32) {
        let got = after_laps(laps).litres_per_lap();
        assert!((got - expected).abs() < 0.01, "{laps:?}: {got} (expected {expected})");
    }

    #[test]
    fn one_lap_far_too_high_does_not_count() {
        check(&[17.72, 2.12, 1.84], 1.98);
        check(&[2.05, 2.05, 2.02, 2.07, 18.35], 2.0475);
    }

    #[test]
    fn two_high_laps_are_a_real_change_and_two_laps_say_nothing_about_a_spike() {
        check(&[2.0, 2.0, 2.0, 4.0, 4.0], 2.8);
        check(&[17.72, 2.12], 9.92);
        check(&[2.0, 2.2, 2.1, 1.9, 2.3], 2.1);
    }

    #[test]
    fn nothing_is_known_before_a_whole_lap() {
        let mut model = FuelModel::new();
        assert_eq!((model.litres_per_lap(), model.average_lap_seconds()), (0.0, 0.0));
        assert!(!model.has_estimate());
        assert_eq!((model.laps_till_empty(40.0), model.seconds_till_empty(40.0)), (-1.0, -1.0));
        model.update(50.0, 3, 0.0);
        model.update(48.0, 4, 100.0); // the lap the model came in on is not whole
        assert!(!model.has_estimate());
        model.update(46.0, 5, 100.0);
        assert!(model.has_estimate());
        assert_eq!(model.litres_per_lap(), 2.0);
        assert_eq!(model.laps_till_empty(46.0), 23.0);
        assert_eq!(model.seconds_till_empty(46.0), 2300.0);
        assert_eq!(model.laps_till_empty(-3.0), 0.0);
    }

    #[test]
    fn the_window_holds_five_laps_and_the_median_all_of_them() {
        let model = after_laps(&[3.0, 3.0, 3.0, 2.0, 2.0, 2.0, 2.0, 2.0]);
        assert!((model.litres_per_lap() - 2.0).abs() < 1e-4);
        // Eight laps sorted: 2 2 2 2 2 3 3 3, the one at index 4.
        assert!((model.median_litres_per_lap() - 2.0).abs() < 1e-4);
        let short = after_laps(&[3.0, 2.0]);
        assert_eq!(short.median_litres_per_lap(), short.litres_per_lap());
    }

    #[test]
    fn a_pit_lane_lap_a_refuel_and_a_counter_going_back_do_not_count() {
        let mut model = FuelModel::new();
        model.update(60.0, 0, 0.0);
        model.update(60.0, 1, 0.0);
        model.update(58.0, 2, 90.0);
        assert_eq!(model.litres_per_lap(), 2.0);

        // Through the pit lane during lap 3: that lap is dirty, and so is the out lap that starts in the pit lane.
        model.update_in_pit_lane(57.0, 2, 90.0, true);
        model.update_in_pit_lane(56.5, 3, 140.0, true);
        model.update(55.5, 4, 120.0);
        assert_eq!(model.litres_per_lap(), 2.0);
        model.update(53.5, 5, 90.0);
        assert_eq!(model.litres_per_lap(), 2.0);
        assert_eq!(model.average_lap_seconds(), 90.0);

        // Refuelled: measuring starts again, the lap up to the line is not whole.
        model.update(80.0, 5, 90.0);
        model.update(79.0, 6, 90.0);
        assert_eq!(model.litres_per_lap(), 2.0);
        model.update(76.0, 7, 90.0);
        assert!((model.litres_per_lap() - 7.0 / 3.0).abs() < 1e-5);

        // The counter went back (a restart): from here again, the first lap after it does not count.
        model.update(76.0, 0, 0.0);
        model.update(74.0, 1, 90.0);
        assert!((model.litres_per_lap() - 7.0 / 3.0).abs() < 1e-5);
        // Two laps at once is no whole lap either.
        model.update(70.0, 3, 90.0);
        assert!((model.litres_per_lap() - 7.0 / 3.0).abs() < 1e-5);

        model.reset();
        assert!(!model.has_estimate());
        assert_eq!(model.median_litres_per_lap(), 0.0);
    }

    #[test]
    fn a_lap_without_a_lap_time_counts_for_the_fuel_only() {
        let mut model = FuelModel::new();
        model.update(60.0, 0, 0.0);
        model.update(60.0, 1, 0.0);
        model.update(58.0, 2, 0.0);
        assert!(model.has_estimate());
        assert_eq!(model.average_lap_seconds(), 0.0);
        assert_eq!(model.laps_till_empty(58.0), 29.0);
        assert_eq!(model.seconds_till_empty(58.0), -1.0);
    }
}
