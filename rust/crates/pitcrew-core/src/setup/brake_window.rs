//! Port of `Setup/BrakeWindow.cs`: the temperatures a car's brakes and tyres work in.

use super::setup_catalog;
use crate::coaching::car_limits::{CarLimit, LimitConfidence, WorkingSpread};
use crate::strategy::{maxf, minf};

/// The temperatures a car's brakes work in, by brake material. Carlo's warnings on the radio and his setup advice in
/// the pits both use it.
///
/// They did not until 2 October 2026: on the radio he warned from a fixed 700 degrees (a steel brake's fade point),
/// in the pits he looked for peaks over 900 before saying "open the brake ducts". The Porsche 963 at Imola (carbon
/// brakes) averaged about 500 degrees a lap with peaks of 830-960: on the radio "dangerously hot, they are fading",
/// in the pits "the brakes are in the window, no changes". In normal driving AMS2's cars peak (median per lap) at
/// 650-780 with steel brakes (GT3, GTE, GT4) and at 770-910 with carbon ones (LMDh, a V10 formula car), so the old
/// 700 went off in nearly every session.
///
/// Limits are for the peak of a braking zone (on the radio held for about 1.5 s): above `hot` they fade and wear,
/// above `danger` they can fail; a lap whose peak stays under `cold` never brings them up to temperature.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct BrakeWindow {
    pub carbon: bool,
    pub cold: f32,
    pub hot: f32,
    pub danger: f32,
}

impl BrakeWindow {
    pub const STEEL: BrakeWindow = BrakeWindow { carbon: false, cold: 300.0, hot: 850.0, danger: 950.0 };
    pub const CARBON_CARBON: BrakeWindow = BrakeWindow { carbon: true, cold: 400.0, hot: 1000.0, danger: 1100.0 };

    /// The rear brakes do less of the work and run cooler: hot a little sooner.
    pub fn rear_hot(&self) -> f32 {
        self.hot - 50.0
    }

    /// Back under this after a warning: the brakes have recovered.
    pub fn recovered(&self) -> f32 {
        self.hot - 200.0
    }

    /// The window by brake material of this class of car (the C# `BrakeWindow.For`).
    pub fn for_class(game: &str, car_class: &str) -> BrakeWindow {
        if setup_catalog::has_carbon_brakes(game, car_class) {
            Self::CARBON_CARBON
        } else {
            Self::STEEL
        }
    }

    /// The window the game gives for this car (RaceRoom: cold, optimal and hot, where its HUD turns the brake blue,
    /// green and red; `TelemetryData::brake_temp_window`), instead of the guess by material: from cold they work,
    /// past hot they fade, and as far again past hot as hot is past optimal they can fail. `None` when the numbers
    /// make no window (a hot under 200 or over 1500 degrees is none a brake has).
    pub fn from_game(carbon: bool, window: Option<&[f32]>) -> Option<BrakeWindow> {
        let w = window.filter(|w| w.len() == 3)?;
        if !(w[0] > 0.0 && w[1] > w[0] && w[2] > w[1] + 10.0 && w[2] >= 200.0 && w[2] <= 1500.0) {
            return None;
        }
        Some(BrakeWindow { carbon, cold: w[0], hot: w[2], danger: w[2] + (w[2] - w[1]) / 2.0 })
    }
}

/// What [`TyreWindow::from_limit`] reads of a car's measured limit (the C# `Coaching.CarLimit` and its working
/// range), on its own: [`TyreWindow::from_measured_range`] takes it, and a [`CarLimit`] converts into it.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct MeasuredTyreRange {
    /// The limit's confidence is medium or better.
    pub confident: bool,
    /// How many working laps the range rests on.
    pub laps: i32,
    /// Low, typical and high tyre temperature of the front and the rear axle; `None` when not measured.
    pub temp_front: Option<(f32, f32, f32)>,
    pub temp_rear: Option<(f32, f32, f32)>,
    /// Under this front temperature the grip is clearly gone (NaN: no cold edge found in the laps).
    pub cold_below: f32,
}

impl From<&CarLimit> for MeasuredTyreRange {
    /// A limit without a working range has no laps and no temperatures.
    fn from(limit: &CarLimit) -> Self {
        let spread = |s: Option<WorkingSpread>| s.map(|s| (s.low, s.typical, s.high));
        MeasuredTyreRange {
            confident: limit.confidence >= LimitConfidence::Medium,
            laps: limit.working.map_or(0, |w| w.laps),
            temp_front: limit.working.and_then(|w| spread(w.temp_front)),
            temp_rear: limit.working.and_then(|w| spread(w.temp_rear)),
            cold_below: limit.working.map_or(f32::NAN, |w| w.cold_below),
        }
    }
}

/// Where Carlo calls the tyres cold, an axle hot and a tyre overheating (centre of the tread, °C). His own numbers
/// fit a racing slick in general; a game that gives the window of its tyre (RaceRoom: cold, optimal and hot,
/// `TelemetryData::tyre_temp_window`) gets limits halfway between them, as its HUD colours it: cold below halfway
/// from cold to optimal, hot from halfway from optimal to hot, overheating as far past hot as hot is past optimal.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct TyreWindow {
    pub cold: f32,
    pub axle_hot: f32,
    pub overheating: f32,
}

impl TyreWindow {
    pub const DEFAULT: TyreWindow = TyreWindow { cold: 70.0, axle_hot: 102.0, overheating: 125.0 };

    /// Working laps a car needs before its measured range replaces the general window.
    pub const MEASURED_MIN_LAPS: i32 = 30;
    /// Cold is never called closer than this (°C) under the temperature the car usually works at.
    pub const COLD_UNDER_TYPICAL: f32 = 8.0;

    /// An axle that cooled to this after a warning has recovered.
    pub fn axle_cool(&self) -> f32 {
        self.axle_hot - 4.0
    }

    /// The overheating warning may come again once the hottest tyre is back under this.
    pub fn recovered(&self) -> f32 {
        self.axle_hot + 3.0
    }

    /// `None` when the numbers make no window (optimal outside 40..160 degrees).
    pub fn from_game(window: Option<&[f32]>) -> Option<TyreWindow> {
        let w = window.filter(|w| w.len() == 3)?;
        if !(w[0] > 0.0 && w[1] > w[0] && w[2] > w[1] + 2.0 && w[1] >= 40.0 && w[1] <= 160.0) {
            return None;
        }
        let cold = w[1] - (w[1] - w[0]) / 2.0;
        let hot = w[2] - (w[2] - w[1]) / 2.0;
        Some(TyreWindow { cold, axle_hot: hot, overheating: w[2] + (w[2] - w[1]) / 2.0 })
    }

    /// This car's window from its measured limit (`coaching::CarLimits`), when that is solid enough: enough laps with
    /// tyre temperatures and at least medium confidence. `None`: the general window.
    pub fn from_limit(limit: Option<&CarLimit>) -> Option<TyreWindow> {
        Self::from_measured_range(limit.map(MeasuredTyreRange::from).as_ref())
    }

    /// [`Self::from_limit`] on the few numbers it reads.
    pub fn from_measured_range(limit: Option<&MeasuredTyreRange>) -> Option<TyreWindow> {
        let limit = limit?;
        let (front, rear) = (limit.temp_front?, limit.temp_rear?);
        if !limit.confident || limit.laps < Self::MEASURED_MIN_LAPS {
            return None;
        }
        Self::from_measured(front.0, front.1, front.2, rear.0, rear.1, rear.2, limit.cold_below)
    }

    /// The window from where this car really runs (the archive's working range of the car: the tyre temperature in
    /// the corners on the laps with the tyres working, both axles, a tenth of the laps below `front_low` and
    /// `rear_low`, half below the typical ones, a tenth above the high ones). One "cold under 70" does not fit a road
    /// tyre that works at 45 (a Caterham, a Formula Vee, a kart: called cold for three laps while they were at
    /// temperature) or a Formula 1 tyre that works at 100 (called an axle hot in normal running).
    ///
    /// Cold: below `cold_below` when the laps show where the grip goes (NaN: not found), else 5 under the coolest
    /// axle's low end; never closer than [`Self::COLD_UNDER_TYPICAL`] under the cooler axle's typical temperature.
    /// Hot is only moved up, for a car that runs hotter than the general window allows (10 over the hottest axle's
    /// high end, overheating 25 over it): the laps show where a car works, not where its tyres give up, so a
    /// cooler-running car keeps the general hot limits.
    /// `None` when the numbers are no tyre temperatures in °C (outside 15..160).
    pub fn from_measured(
        front_low: f32,
        front_typical: f32,
        front_high: f32,
        rear_low: f32,
        rear_typical: f32,
        rear_high: f32,
        cold_below: f32,
    ) -> Option<TyreWindow> {
        let low = minf(front_low, rear_low);
        let typical = minf(front_typical, rear_typical);
        let high = maxf(front_high, rear_high);
        if !(low >= 15.0 && typical >= low && high >= typical && high <= 160.0) {
            return None;
        }
        let mut cold = if !cold_below.is_nan() && cold_below > 15.0 { cold_below } else { low - 5.0 };
        cold = minf(cold, typical - Self::COLD_UNDER_TYPICAL);
        let axle_hot = maxf(Self::DEFAULT.axle_hot, high + 10.0);
        let overheating = maxf(Self::DEFAULT.overheating, high + 25.0);
        Some(TyreWindow { cold, axle_hot, overheating })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn near(a: f32, b: f32, tolerance: f32) -> bool {
        (a - b).abs() <= tolerance
    }

    // tools/loc-test, "RaceRoom 28 October: windows"
    #[test]
    fn the_games_windows_are_halfway_between_its_cold_optimal_and_hot() {
        let tw = TyreWindow::from_game(Some(&[60.0, 85.0, 110.0])).unwrap();
        assert_eq!((tw.cold, tw.axle_hot, tw.overheating), (72.5, 97.5, 122.5));
        assert!(TyreWindow::from_game(Some(&[85.0, 60.0, 110.0])).is_none());
        assert!(TyreWindow::from_game(Some(&[0.0, 0.0, 0.0])).is_none());
        assert!(TyreWindow::from_game(None).is_none());
        assert!(TyreWindow::from_game(Some(&[60.0, 85.0])).is_none());
        let d = TyreWindow::DEFAULT;
        assert_eq!((d.cold, d.axle_hot, d.overheating, d.axle_cool(), d.recovered()), (70.0, 102.0, 125.0, 98.0, 105.0));

        let bw = BrakeWindow::from_game(false, Some(&[250.0, 550.0, 850.0])).unwrap();
        assert_eq!((bw.cold, bw.hot, bw.danger, bw.carbon), (250.0, 850.0, 1000.0, false));
        assert!(BrakeWindow::from_game(false, Some(&[50.0, 80.0, 120.0])).is_none(), "a hot of 120 degrees is no brake");
        assert!(BrakeWindow::from_game(true, Some(&[300.0, 600.0, 1600.0])).is_none());
        assert!(BrakeWindow::from_game(true, None).is_none());
    }

    #[test]
    fn brakes_by_material() {
        assert_eq!(BrakeWindow::STEEL.rear_hot(), 800.0);
        assert_eq!(BrakeWindow::STEEL.recovered(), 650.0);
        assert_eq!(BrakeWindow::CARBON_CARBON.rear_hot(), 950.0);
        assert_eq!(BrakeWindow::for_class("AMS2", "F-Ultimate_Gen2"), BrakeWindow::CARBON_CARBON);
        assert_eq!(BrakeWindow::for_class("Le Mans Ultimate", "Hypercar"), BrakeWindow::CARBON_CARBON);
        assert_eq!(BrakeWindow::for_class("Le Mans Ultimate", "LMGT3"), BrakeWindow::STEEL);
        assert_eq!(BrakeWindow::for_class("Some game", "LMP2"), BrakeWindow::STEEL);
    }

    // tools/limit-test, "Carlo's tyre window from where the car runs"
    #[test]
    fn the_tyre_window_follows_where_the_car_runs() {
        let slick = TyreWindow::from_measured(64.6, 78.6, 85.6, 62.7, 79.9, 87.6, 60.0).unwrap();
        assert!(near(slick.cold, 60.0, 0.1));
        assert_eq!((slick.axle_hot, slick.overheating), (TyreWindow::DEFAULT.axle_hot, TyreWindow::DEFAULT.overheating));
        let road = TyreWindow::from_measured(38.5, 44.9, 55.1, 42.8, 50.8, 62.4, 35.0).unwrap();
        assert!(near(road.cold, 35.0, 0.1), "a road tyre that works at 45: cold only under 35, not under 70");
        let formula = TyreWindow::from_measured(86.9, 98.2, 110.6, 89.4, 100.4, 112.7, f32::NAN).unwrap();
        assert!(near(formula.cold, 81.9, 0.2) && near(formula.axle_hot, 122.7, 0.2) && near(formula.overheating, 137.7, 0.2));
        let narrow = TyreWindow::from_measured(72.0, 77.0, 84.0, 74.0, 80.0, 85.0, 80.0).unwrap();
        assert!(near(narrow.cold, 69.0, 0.1), "a cold edge above the working temperature is not believed");
        assert!(TyreWindow::from_measured(330.0, 345.0, 360.0, 330.0, 345.0, 360.0, f32::NAN).is_none(), "kelvin");
    }

    #[test]
    fn a_measured_limit_needs_laps_temperatures_and_confidence() {
        let solid = MeasuredTyreRange {
            confident: true,
            laps: 30,
            temp_front: Some((64.6, 78.6, 85.6)),
            temp_rear: Some((62.7, 79.9, 87.6)),
            cold_below: 60.0,
        };
        assert_eq!(
            TyreWindow::from_measured_range(Some(&solid)),
            TyreWindow::from_measured(64.6, 78.6, 85.6, 62.7, 79.9, 87.6, 60.0)
        );
        assert!(TyreWindow::from_measured_range(None).is_none());
        assert!(TyreWindow::from_measured_range(Some(&MeasuredTyreRange { confident: false, ..solid })).is_none());
        assert!(TyreWindow::from_measured_range(Some(&MeasuredTyreRange { laps: 29, ..solid })).is_none());
        assert!(TyreWindow::from_measured_range(Some(&MeasuredTyreRange { temp_rear: None, ..solid })).is_none());
    }

    #[test]
    fn a_car_limit_gives_its_window_as_the_csharp_from_limit_does() {
        use crate::coaching::car_limits::CarWorkingRange;
        let spread = |low, typical, high| Some(WorkingSpread { low, typical, high });
        let working = CarWorkingRange {
            laps: 30,
            temp_front: spread(64.6, 78.6, 85.6),
            temp_rear: spread(62.7, 79.9, 87.6),
            pressure_front: None,
            pressure_rear: None,
            cold_below: 60.0,
            cold_costs: 3.6,
        };
        let mut solid = CarLimit::default();
        solid.confidence = LimitConfidence::Medium;
        solid.working = Some(working);
        assert_eq!(TyreWindow::from_limit(Some(&solid)), TyreWindow::from_measured(64.6, 78.6, 85.6, 62.7, 79.9, 87.6, 60.0));
        assert!(TyreWindow::from_limit(None).is_none());
        let with = |change: &dyn Fn(&mut CarLimit)| {
            let mut limit = solid.clone();
            change(&mut limit);
            TyreWindow::from_limit(Some(&limit))
        };
        assert!(with(&|l| l.confidence = LimitConfidence::High).is_some());
        assert!(with(&|l| l.confidence = LimitConfidence::Low).is_none());
        assert!(with(&|l| l.working = None).is_none());
        assert!(with(&|l| l.working = Some(CarWorkingRange { laps: 29, ..working })).is_none());
        assert!(with(&|l| l.working = Some(CarWorkingRange { temp_front: None, ..working })).is_none(), "one axle is not enough");
    }
}
