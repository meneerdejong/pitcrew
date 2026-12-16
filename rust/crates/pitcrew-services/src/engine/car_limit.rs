//! Port of `CoachingEngine.CarLimit.cs`: the car itself, what it holds in this game, measured over every PitCrew
//! driver who drove it (`CarLimits`, made by the night from the archive). With a session:
//!
//!  - Jack gets the car's limit, to hold the driver's stint against it;
//!  - Carlo's tyre window comes from where this car really runs instead of one window for every car, unless the game
//!    gives the tyre's own window (RaceRoom), which replaces it on the first frame.
//!
//! The log says what was found ("Awareness" lines). Not on a rally stage, a drift run or in the destruction mode.
//!
//! `ReferenceLapStore.DefaultFolder` is the engine's `reference_folder`.

use std::sync::Arc;

use pitcrew_core::coaching::{CarLimit, CarLimits, CarWorkingRange, LimitConfidence, LimitUse, TalkBackFacts};
use pitcrew_core::models::TelemetryData;
use pitcrew_core::setup::TyreWindow;

use super::core::fixed32;
use super::CoachingEngine;

impl CoachingEngine {
    /// The measured limit of this session's car, or `None` when the car has none (yet).
    pub fn car_limit(&self) -> Option<&Arc<CarLimit>> {
        self.car_limit.as_ref()
    }

    /// From `on_session_start`, after the windows were reset and the corner coach started.
    pub(super) fn adopt_car_limit(&mut self, t: &TelemetryData, game_name: &str) {
        // The night's newer set, where there is one.
        let file = self.reference_folder.as_ref().map(|folder| folder.join("car-limits.json"));
        CarLimits::use_file(file.as_deref());
        self.adopt_car_power(t, game_name); // the engine and where to shift (CoachingEngine.ShiftPoints)
        self.car_limit = if self.rally_mode || self.drift_mode || self.destruction_mode {
            None
        } else {
            CarLimits::find(game_name, &t.car_name, &t.car_class)
        };
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.car_limit = self.car_limit.clone();
        }
        let Some(limit) = self.car_limit.clone() else {
            self.awareness_log(format!(
                "Car limit: none for {game_name} / {} ({}); {} cars known, set of {}",
                t.car_name,
                t.car_class,
                CarLimits::count(),
                CarLimits::generated()
            ));
            return;
        };
        let downforce = match limit.has_downforce() {
            Some(true) => "yes",
            Some(false) => "no",
            None => "unknown",
        };
        let gain = limit.aero_gain();
        let aero = if gain.is_nan() { String::new() } else { format!(" (+{}% cornering at 200 km/h)", fixed32(gain * 100.0, "F0")) };
        self.awareness_log(format!("Car limit: {limit}; downforce {downforce}{aero}"));

        if let (Some(window), Some(w)) = (TyreWindow::from_limit(Some(&limit)), limit.working) {
            self.tyre_window = window;
            self.tyre_window_is_default = false;
            if let (Some(front), Some(rear)) = (w.temp_front, w.temp_rear) {
                self.awareness_log(format!(
                    "Carlo tyre window from {} measured laps of this car (front {}-{}, rear {}-{}): cold under {}, axle hot from {}, overheating over {}",
                    w.laps,
                    fixed32(front.low, "F0"),
                    fixed32(front.high, "F0"),
                    fixed32(rear.low, "F0"),
                    fixed32(rear.high, "F0"),
                    fixed32(window.cold, "F0"),
                    fixed32(window.axle_hot, "F0"),
                    fixed32(window.overheating, "F0")
                ));
            }
        }
    }

    /// The car's measured working range is solid enough to speak of: its own record, or its class's, and enough laps.
    fn spoken_working_range(&self) -> Option<CarWorkingRange> {
        self.car_limit
            .as_ref()
            .filter(|limit| limit.confidence >= LimitConfidence::Medium)
            .and_then(|limit| limit.working)
            .filter(|w| w.laps >= TyreWindow::MEASURED_MIN_LAPS)
    }

    /// For Carlo's answers: where he calls this car's tyres cold and hot, and where the car is measured to work
    /// (temperatures, pressures). `spoken_temps` are the temperatures his answer reads out (the middle of the tread
    /// where the game gives it): the measured range is of `tyre_temp`, which is the same number in every game but
    /// Assetto Corsa and AC EVO, so there the range is left out rather than held against another temperature.
    pub(super) fn fill_car_facts(&self, f: &mut TalkBackFacts, t: &TelemetryData, spoken_temps: &[f32; 4]) {
        let same_temps = ((spoken_temps[0] + spoken_temps[1]) - (t.tyre_temp[0] + t.tyre_temp[1])).abs() / 2.0 < 2.0;
        if same_temps && !self.tyre_window_is_default {
            f.tyres_cold = self.tyre_window.cold;
            f.tyres_hot = self.tyre_window.axle_hot + 8.0; // his general pair is 102 for an axle and 110 here
        }
        self.fill_shift_facts(f); // "when do I shift?"
        // "What can this car do?" on this track: the lap its limits allow here
        if let Some(car_lap) = self.corner_coach.as_ref().and_then(|c| c.car_lap()) {
            f.car_track_lap = car_lap.lap_time;
            f.car_track_quick = car_lap.quick_lap_time;
        }
        // "What can this car do?": its own record, or its class's when that is solid, in g
        if let Some(limit) = self.car_limit.as_deref().filter(|limit| LimitUse::usable(Some(limit))) {
            const G: f32 = 9.81;
            f.car_grip_slow = limit.lat_at(100.0) / G;
            if limit.lat_measured_to() >= 185.0 {
                f.car_grip_fast = limit.lat_at(200.0) / G;
            }
            f.car_downforce = limit.has_downforce();
            if limit.brake.len() >= 3 {
                f.car_brake_slow = limit.brake_at(100.0) / G;
                if limit.brake.last().is_some_and(|last| last.0 >= 185.0) {
                    f.car_brake_fast = limit.brake_at(200.0) / G;
                }
            }
        }
        let Some(w) = self.spoken_working_range() else {
            return;
        };
        if let (true, Some(front), Some(rear)) = (same_temps, w.temp_front, w.temp_rear) {
            f.tyre_work_low = front.low.min(rear.low);
            f.tyre_work_high = front.high.max(rear.high);
        }
        if let (Some(pf), Some(pr)) = (w.pressure_front, w.pressure_rear) {
            f.pressure_work_front_low = pf.low;
            f.pressure_work_front_high = pf.high;
            f.pressure_work_rear_low = pr.low;
            f.pressure_work_rear_high = pr.high;
        }
    }
}
