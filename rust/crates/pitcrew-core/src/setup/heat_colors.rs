//! Port of `Setup/HeatColors.cs`.
//!
//! The colours of the tyre and brake temperatures on the HUD, the telemetry panels and Carlo's picture of the car,
//! against the window of this car: blue cold, green working, yellow to orange getting hot, red too hot. The same
//! windows Carlo talks from ([`TyreWindow`], [`BrakeWindow`]: the game's own window when it gives one, else where the
//! car really runs, else a slick and the brake material in general).
//!
//! Until 22 November 2026 every car had the same fixed colours (a tyre green only from 80 degrees, a brake orange
//! from 400): AMS2's Dallara F309 works at 55-67 degrees with brakes at 300-450, which the game shows green; PitCrew
//! showed the tyres blue and the brakes deep orange.

use super::brake_window::{BrakeWindow, TyreWindow};
use std::sync::RwLock;

/// A colour: red, green, blue.
pub type Rgb = (u8, u8, u8);

/// The windows of the car being driven; the coaching engine sets them when it learns them.
static WINDOWS: RwLock<(TyreWindow, BrakeWindow)> = RwLock::new((TyreWindow::DEFAULT, BrakeWindow::STEEL));

fn windows() -> (TyreWindow, BrakeWindow) {
    *WINDOWS.read().unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// The tyre window of the car being driven.
pub fn tyres() -> TyreWindow {
    windows().0
}

pub fn set_tyres(window: TyreWindow) {
    WINDOWS.write().unwrap_or_else(|poisoned| poisoned.into_inner()).0 = window;
}

/// The brake window of the car being driven.
pub fn brakes() -> BrakeWindow {
    windows().1
}

pub fn set_brakes(window: BrakeWindow) {
    WINDOWS.write().unwrap_or_else(|poisoned| poisoned.into_inner()).1 = window;
}

const OFF: Rgb = (0x33, 0x33, 0x33);
const BLUE: Rgb = (60, 120, 240);
const GREEN: Rgb = (80, 200, 80);
const YELLOW: Rgb = (230, 200, 40);
const ORANGE: Rgb = (255, 140, 26);
const RED: Rgb = (230, 57, 70);

/// A tyre (°C) of the car being driven: blue well under cold, green from cold to the axle-hot limit, orange at
/// overheating, red past it.
pub fn tyre(temp: f64) -> Rgb {
    tyre_in(temp, &tyres())
}

pub fn tyre_in(temp: f64, w: &TyreWindow) -> Rgb {
    if !(temp > 0.0) {
        return OFF;
    }
    let (cold, hot, over) = (f64::from(w.cold), f64::from(w.axle_hot), f64::from(w.overheating));
    let blend = 4f64.max((hot - cold) / 6.0); // blue turns green over a few degrees under cold
    if temp < cold - blend {
        return BLUE;
    }
    if temp < cold {
        return lerp(BLUE, GREEN, (temp - (cold - blend)) / blend);
    }
    if temp < hot {
        return GREEN;
    }
    if temp < over {
        return lerp(YELLOW, ORANGE, (temp - hot) / 1f64.max(over - hot));
    }
    RED
}

/// A brake disc (°C) of the car being driven: blue cold, green from cold to hot (where it starts to fade), orange to
/// danger, red past it.
pub fn brake(temp: f64, rear: bool) -> Rgb {
    brake_in(temp, &brakes(), rear)
}

pub fn brake_in(temp: f64, w: &BrakeWindow, rear: bool) -> Rgb {
    if !(temp > 0.0) {
        return OFF;
    }
    let cold = f64::from(w.cold);
    let hot = f64::from(if rear { w.rear_hot() } else { w.hot });
    let danger = f64::from(if rear { w.danger - 50.0 } else { w.danger });
    const BLEND: f64 = 120.0; // a brake warms by this much in one braking zone
    if temp < cold - BLEND {
        return BLUE;
    }
    if temp < cold {
        return lerp(BLUE, GREEN, (temp - (cold - BLEND)) / BLEND);
    }
    if temp < hot {
        return GREEN;
    }
    if temp < danger {
        return lerp(YELLOW, ORANGE, (temp - hot) / 1f64.max(danger - hot));
    }
    RED
}

fn lerp(a: Rgb, b: Rgb, t: f64) -> Rgb {
    let t = t.clamp(0.0, 1.0);
    let channel = |a: u8, b: u8| (f64::from(a) + f64::from(i32::from(b) - i32::from(a)) * t) as u8;
    (channel(a.0, b.0), channel(a.1, b.1), channel(a.2, b.2))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::setup::text::tests::assert_lines;

    fn hex(c: Rgb) -> String {
        format!("{:02x}{:02x}{:02x}", c.0, c.1, c.2)
    }

    #[test]
    fn colours_are_the_csharp_colours() {
        let road = TyreWindow::from_measured(38.5, 44.9, 55.1, 42.8, 50.8, 62.4, 35.0).unwrap();
        let formula = TyreWindow::from_measured(86.9, 98.2, 110.6, 89.4, 100.4, 112.7, f32::NAN).unwrap();
        let mut ours = Vec::new();
        for (name, window) in [("slick", TyreWindow::DEFAULT), ("road", road), ("formula", formula)] {
            let colours: Vec<String> = (-1..=30).map(|i| hex(tyre_in(f64::from(i) * 5.0 + 0.5, &window))).collect();
            ours.push(format!("tyre {name}: {}", colours.join(" ")));
        }
        let game = BrakeWindow::from_game(false, Some(&[250.0, 550.0, 850.0])).unwrap();
        for (name, window) in [("steel", BrakeWindow::STEEL), ("carbon", BrakeWindow::CARBON_CARBON), ("game", game)] {
            for rear in [false, true] {
                let colours: Vec<String> = (-1..=48).map(|i| hex(brake_in(f64::from(i) * 25.0 + 0.5, &window, rear))).collect();
                ours.push(format!("brake {name} rear {rear}: {}", colours.join(" ")));
            }
        }
        assert_lines(&ours, "heat colours");
    }

    #[test]
    fn cold_working_hot_and_no_reading() {
        let w = TyreWindow::DEFAULT;
        assert_eq!(tyre_in(0.0, &w), OFF);
        assert_eq!(tyre_in(f64::NAN, &w), OFF);
        assert_eq!(tyre_in(40.0, &w), BLUE);
        assert_eq!(tyre_in(85.0, &w), GREEN);
        assert_eq!(tyre_in(102.0, &w), YELLOW);
        assert_eq!(tyre_in(130.0, &w), RED);
        let b = BrakeWindow::STEEL;
        assert_eq!(brake_in(-5.0, &b, false), OFF);
        assert_eq!(brake_in(100.0, &b, false), BLUE);
        assert_eq!(brake_in(500.0, &b, false), GREEN);
        assert_eq!(brake_in(820.0, &b, false), GREEN);
        assert_ne!(brake_in(820.0, &b, true), GREEN, "the rear brakes are hot a little sooner");
        assert_eq!(brake_in(1000.0, &b, false), RED);
    }

    #[test]
    fn the_car_being_driven_sets_the_colours() {
        // The only test that touches the shared windows.
        assert_eq!((tyres(), brakes()), (TyreWindow::DEFAULT, BrakeWindow::STEEL));
        assert_eq!(tyre(60.0), BLUE);
        let road = TyreWindow::from_measured(38.5, 44.9, 55.1, 42.8, 50.8, 62.4, 35.0).unwrap();
        set_tyres(road);
        set_brakes(BrakeWindow::CARBON_CARBON);
        assert_eq!(tyre(60.0), GREEN);
        assert_eq!(brake(900.0, false), GREEN);
        set_tyres(TyreWindow::DEFAULT);
        set_brakes(BrakeWindow::STEEL);
        assert_ne!(brake(900.0, false), GREEN);
    }
}
