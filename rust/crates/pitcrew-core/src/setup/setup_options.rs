//! Port of `Setup/SetupOptions.cs`.
//!
//! The setup options at the bottom of Carlo's tab (22 November 2026, the owner after laps in AMS2): per game the
//! settings its garage has, under the names it uses (AMS2 says bump stop where LMU says packers), each with a tick
//! the driver takes off when this car does not have it, and the lowest and highest step typed in (a slider first,
//! the same evening; the owner wanted the real limits). The tick is the driver's own word on the setting
//! (`SetupCapabilitySource::Own`, which nothing overrules); a setting whose current value is on its lowest or
//! highest step is Carlo's "on its minimum/maximum" (`SetupLimit`), so he never asks for a step that is not there.
//! Kept per car in carlo_setup_overrides.json (`setup_overrides`).

use super::setup_capabilities::{self, SetupCapabilityState};
use super::setup_catalog;
use super::setup_model::{Axle, CarSetupProfile, SetupLimit, SetupParam};
use super::setup_overrides;
use super::text::parse_double;
use regex::Regex;
use std::path::Path;
use std::sync::LazyLock;
use Axle::{Both, Front, Rear};
use SetupParam::*;

/// One line of the car's setup options on Carlo's tab: a setting, the axle, the name this game gives it, and where
/// the game's garage has it: the page (a tab above the lines) and the part of that page (`section`, a small heading;
/// empty: none). Keys of the localisation (ui.setup.page.*, ui.setup.section.*).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetupOptionRow {
    pub param: SetupParam,
    pub axle: Axle,
    pub label_key: String,
    pub page: String,
    pub section: String,
}

/// What the line shows: whether this car has the setting (the tick), the lowest and highest step the driver typed
/// (as the garage shows them: "-3.5", "1.50 bar", "5"), and where it stands now when PitCrew knows (the game's setup
/// screen or setup file).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetupOptionState {
    pub row: SetupOptionRow,
    pub available: bool,
    pub low: String,
    pub high: String,
    pub current: Option<String>,
}

/// The text key of a setting's own name: "ui.setup.param.anti_roll_bar".
pub fn default_label(p: SetupParam) -> String {
    let mut label = String::from("ui.setup.param.");
    for (i, c) in p.name().chars().enumerate() {
        if c.is_ascii_uppercase() && i > 0 {
            label.push('_');
        }
        label.push(c.to_ascii_lowercase());
    }
    label
}

const FR: &[Axle] = &[Front, Rear];
const B: &[Axle] = &[Both];

type Item = (SetupParam, &'static [Axle], Option<&'static str>);

/// The settings of one part of a page of the garage, in the order the garage lists them.
fn on(page: &str, section: &str, items: &[Item]) -> Vec<SetupOptionRow> {
    let mut rows = Vec::new();
    for (p, axles, label) in items {
        for a in *axles {
            rows.push(SetupOptionRow {
                param: *p,
                axle: *a,
                label_key: label.map_or_else(|| default_label(*p), str::to_owned),
                page: format!("ui.setup.page.{page}"),
                section: if section.is_empty() { String::new() } else { format!("ui.setup.section.{section}") },
            });
        }
    }
    rows
}

/// A setting a game has on its front page for the front axle and on its rear page for the rear one.
fn per_axle(items: &[SetupParam]) -> Vec<SetupOptionRow> {
    let mut rows = Vec::new();
    for (axle, page) in [(Front, "front"), (Rear, "rear")] {
        for p in items {
            rows.push(SetupOptionRow {
                param: *p,
                axle,
                label_key: default_label(*p),
                page: format!("ui.setup.page.{page}"),
                section: String::new(),
            });
        }
    }
    rows
}

// The garage of AMS2: three pages (22 November 2026, from the owner's screens of the Ginetta G58 and F-Ultimate).
// Tyres / Brakes / Chassis; Suspension (front and rear side by side, with the third spring); Drivetrain
// (differentials, engine, electronics, gear ratios). The quick setup page repeats some of these and is not a page of
// its own here.
static AMS2: LazyLock<Vec<SetupOptionRow>> = LazyLock::new(|| {
    [
        on("tyres_brakes_chassis", "tyres", &[(TyrePressure, FR, None)]),
        on("tyres_brakes_chassis", "brakes", &[(BrakePressure, B, None), (BrakeBias, B, None), (BrakeDucts, FR, None)]),
        on(
            "tyres_brakes_chassis",
            "chassis",
            &[(FrontWing, B, Some("ui.setup.param.front_downforce")), (RearWing, B, Some("ui.setup.param.rear_downforce"))],
        ),
        on(
            "suspension",
            "",
            &[
                (SteeringLock, B, None),
                (Caster, B, None),
                (Camber, FR, None),
                (Toe, FR, None),
                (RideHeight, FR, None),
                (Springs, FR, None),
                (AntiRollBar, FR, None),
                (Packers, FR, Some("ui.setup.param.bump_stop")),
            ],
        ),
        on(
            "suspension",
            "dampers",
            &[(SlowBump, FR, None), (SlowRebound, FR, None), (FastBump, FR, None), (FastRebound, FR, None)],
        ),
        on(
            "suspension",
            "third_spring",
            &[
                (ThirdSpring, FR, None),
                (ThirdBumpStop, FR, None),
                (ThirdSlowBump, FR, None),
                (ThirdSlowRebound, FR, None),
                (ThirdFastBump, FR, None),
                (ThirdFastRebound, FR, None),
            ],
        ),
        on(
            "drivetrain",
            "differential",
            &[(DiffPower, B, None), (DiffCoast, B, None), (DiffPreload, B, None), (DiffClutches, B, None)],
        ),
        on(
            "drivetrain",
            "engine",
            &[
                (EngineMap, B, Some("ui.setup.param.fuel_map")),
                (BoostPressure, B, None),
                (Radiator, B, None),
                (EngineBraking, B, None),
            ],
        ),
        on("drivetrain", "electronics", &[(TractionControl, B, None), (Abs, B, None)]),
        on("drivetrain", "gears", &[(FinalDrive, B, None), (GearRatios, B, None)]),
    ]
    .concat()
});

// RaceRoom's garage: GENERAL, FRONT, REAR, ELECTRONICS, DRIVELINE (22 November 2026, the owner's screens of the KTM
// X-Bow GT2 and the BMW M4 GT3 DTM).
static RACE_ROOM: LazyLock<Vec<SetupOptionRow>> = LazyLock::new(|| {
    [
        on("general", "", &[(BrakeBias, B, None), (BrakePressure, B, None)]),
        per_axle(&[
            TyrePressure, Camber, Toe, Springs, AntiRollBar, RideHeight, SlowBump, SlowRebound, FastBump, FastRebound,
        ]),
        on("front", "", &[(FrontWing, B, Some("ui.setup.param.front_downforce"))]),
        on("rear", "", &[(RearWing, B, Some("ui.setup.param.wing_angle"))]),
        on("electronics", "", &[(TractionControl, B, None), (Abs, FR, None)]),
        on(
            "driveline",
            "",
            &[
                (EngineBraking, B, None),
                (EngineMap, B, None),
                (DiffPreload, B, None),
                (FinalDrive, B, None),
                (GearRatios, B, None),
            ],
        ),
    ]
    .concat()
});

/// Every other game: the settings Carlo advises on, on pages by what they do.
static COMMON: LazyLock<Vec<SetupOptionRow>> = LazyLock::new(|| {
    [
        on("tyres_alignment", "", &[(TyrePressure, FR, None), (Camber, FR, None), (Toe, FR, None), (Caster, B, None)]),
        on("suspension", "", &[(Springs, FR, None), (AntiRollBar, FR, None), (RideHeight, FR, None), (Packers, FR, None)]),
        on(
            "suspension",
            "dampers",
            &[(SlowBump, FR, None), (SlowRebound, FR, None), (FastBump, FR, None), (FastRebound, FR, None)],
        ),
        on(
            "aero_brakes",
            "",
            &[
                (FrontWing, B, None),
                (RearWing, B, None),
                (BrakeBias, B, None),
                (BrakePressure, B, None),
                (BrakeDucts, FR, None),
                (Radiator, B, None),
            ],
        ),
        on(
            "drivetrain",
            "",
            &[
                (DiffPower, B, None),
                (DiffCoast, B, None),
                (DiffPreload, B, None),
                (FinalDrive, B, None),
                (GearRatios, B, None),
                (TractionControl, B, None),
                (Abs, B, None),
                (EngineBraking, B, None),
                (EngineMap, B, None),
            ],
        ),
    ]
    .concat()
});

/// The pages of the lines, in order.
pub fn pages(rows: &[SetupOptionRow]) -> Vec<&str> {
    let mut pages: Vec<&str> = Vec::new();
    for row in rows {
        if !pages.contains(&row.page.as_str()) {
            pages.push(&row.page);
        }
    }
    pages
}

/// The lines of this game's garage.
pub fn for_game(game: &str) -> &'static [SetupOptionRow] {
    if setup_catalog::is_ams2(game) {
        &AMS2
    } else if setup_catalog::is_race_room(game) {
        &RACE_ROOM
    } else {
        &COMMON
    }
}

/// The lines for this car as Carlo sees it now, with what the driver set before.
pub fn read(car: &CarSetupProfile, game: &str, overrides_path: &Path) -> Vec<SetupOptionState> {
    let (lows, highs) = setup_overrides::ranges(overrides_path, &car.car);
    for_game(game)
        .iter()
        .map(|row| {
            let key = setup_overrides::key(row.param, row.axle);
            SetupOptionState {
                row: row.clone(),
                available: available(car, row),
                low: lows.get(&key).cloned().unwrap_or_default(),
                high: highs.get(&key).cloned().unwrap_or_default(),
                current: current(car, row).map(str::to_owned),
            }
        })
        .collect()
}

/// What the game says the setting is on now (the setup screen, the setup file), for one axle or the car.
pub fn current<'a>(car: &'a CarSetupProfile, row: &SetupOptionRow) -> Option<&'a str> {
    current_of(car, row.param, row.axle)
}

pub(crate) fn current_of(car: &CarSetupProfile, param: SetupParam, axle: Axle) -> Option<&str> {
    car.current
        .get(&(param, axle))
        .or_else(|| if axle == Both { car.current.get(&(param, Front)) } else { None })
        .or_else(|| car.current.get(&(param, Both)))
        .map(String::as_str)
}

/// The first number in a value as the garage writes it ("-2.6 deg", "1.70 bar", "55.0 / 45.0", "8"), or `None`.
pub fn number(text: Option<&str>) -> Option<f64> {
    static NUMBER: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"-?\d+(\.\d+)?").expect("number pattern"));
    let text = text.filter(|t| !t.trim().is_empty())?;
    let text = text.replace(',', ".");
    parse_double(NUMBER.find(&text)?.as_str())
}

/// The setting on its lowest or highest step: the current value equal to the low or the high the driver typed (to a
/// thousandth), else none. Unknown when either is missing.
pub fn limit_at(current: Option<&str>, low: &str, high: &str) -> Option<SetupLimit> {
    let now = number(current)?;
    if number(Some(low)).is_some_and(|lo| (now - lo).abs() < 0.0005) {
        return Some(SetupLimit::AtMin);
    }
    if number(Some(high)).is_some_and(|hi| (now - hi).abs() < 0.0005) {
        return Some(SetupLimit::AtMax);
    }
    None
}

fn limit(car: &CarSetupProfile, row: &SetupOptionRow) -> Option<SetupLimit> {
    car.limits.get(&(row.param, row.axle)).or_else(|| car.limits.get(&(row.param, Both))).copied()
}

/// The car has it: in its list, and not fixed on this axle by any evidence or by the driver.
pub fn available(car: &CarSetupProfile, row: &SetupOptionRow) -> bool {
    if !car.has(row.param) {
        return false;
    }
    if limit(car, row) == Some(SetupLimit::Fixed) {
        return false;
    }
    let one = [row.axle];
    let axles: &[Axle] = if row.axle == Both { setup_capabilities::axles(row.param) } else { &one };
    axles.iter().any(|a| setup_capabilities::evidence(car, row.param, *a).state != SetupCapabilityState::Fixed)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;
    use crate::setup::setup_capabilities::SetupCapabilitySource;
    use crate::setup::setup_model::Adjust;
    use crate::setup::text::tests::assert_lines;

    #[test]
    fn the_lines_of_each_garage_are_the_csharp_lines() {
        let mut ours = Vec::new();
        for game in ["Automobilista 2", "RaceRoom Racing Experience", "Le Mans Ultimate"] {
            let rows = for_game(game);
            ours.push(format!("{game}: {} rows, pages {}", rows.len(), pages(rows).join(" ")));
            for r in rows {
                ours.push(format!("  {}/{} {} | {} | {}", r.param, r.axle, r.label_key, r.page, r.section));
            }
        }
        assert_lines(&ours, "options rows");
        assert_eq!(default_label(TractionControlCut), "ui.setup.param.traction_control_cut");
        assert_eq!(default_label(Abs), "ui.setup.param.abs");
    }

    // tools/setup-screen-test, check 8: ticks and ranges, saved per car, last word over the game's screen.
    #[test]
    fn ticks_and_ranges_are_the_drivers_last_word() {
        let dir = TestDir::new("setup-options");
        let path = dir.path().join("carlo_setup_overrides.json");
        let ams2 = for_game("Automobilista 2");
        assert!(ams2.iter().any(|r| r.param == Packers && r.axle == Front && r.label_key == "ui.setup.param.bump_stop"));
        assert!(for_game("Le Mans Ultimate").iter().any(|r| r.param == Packers && r.label_key == "ui.setup.param.packers"));
        assert!(!for_game("RaceRoom Racing Experience").iter().any(|r| r.param == Packers));

        let profile = || {
            let mut p = setup_catalog::for_class("Automobilista 2", "Ginetta G58 Gen2", "P1Gen2");
            // the game's screen says the rear bar can be adjusted
            setup_capabilities::apply(&mut p, SetupCapabilitySource::Game, &[((AntiRollBar, Rear), SetupCapabilityState::Adjustable)]);
            setup_overrides::apply(&mut p, &path);
            setup_overrides::apply_options(&mut p, &path);
            p
        };
        let row = ams2.iter().find(|r| r.param == AntiRollBar && r.axle == Rear).unwrap();
        let line = |p: &CarSetupProfile| read(p, "Automobilista 2", &path).into_iter().find(|s| s.row == *row).unwrap();
        let fresh = line(&profile());
        assert!(fresh.available && fresh.low.is_empty() && fresh.high.is_empty(), "a fresh car: ticked, no range yet");

        setup_overrides::set_option(&path, "Ginetta G58 Gen2", row.param, row.axle, false, "", "");
        let p1 = profile();
        assert!(
            !available(&p1, row)
                && p1.blocked(AntiRollBar, Rear, Adjust::Down)
                && !p1.blocked(AntiRollBar, Front, Adjust::Down),
            "untick: Carlo leaves the rear bar alone though the game's screen showed it, the front one stays free"
        );

        // the game's screen says the rear bar is on 1, the driver types 1 to 11
        let with_current = |now: &str| {
            let mut p = setup_catalog::for_class("Automobilista 2", "Ginetta G58 Gen2", "P1Gen2");
            p.current.insert((AntiRollBar, Rear), now.to_owned());
            setup_overrides::apply(&mut p, &path);
            setup_overrides::apply_options(&mut p, &path);
            p
        };
        setup_overrides::set_option(&path, "Ginetta G58 Gen2", row.param, row.axle, true, "1", "11");
        let p2 = with_current("1");
        assert!(
            available(&p2, row) && p2.blocked(AntiRollBar, Rear, Adjust::Down) && !p2.blocked(AntiRollBar, Rear, Adjust::Up),
            "tick again, range 1-11 and the game says 1: on its lowest step, softer is blocked, stiffer is not"
        );
        let back = line(&p2);
        assert_eq!((back.low.as_str(), back.high.as_str(), back.current.as_deref()), ("1", "11", Some("1")));
        assert!(with_current("11").blocked(AntiRollBar, Rear, Adjust::Up), "on 11 of 1-11: stiffer is blocked");
        assert!(!with_current("6").blocked(AntiRollBar, Rear, Adjust::Down), "on 6 of 1-11: no limit");
    }

    #[test]
    fn values_as_the_garage_writes_them() {
        assert_eq!(limit_at(Some("1.40 bar"), "1.40", "2.20 bar"), Some(SetupLimit::AtMin));
        assert_eq!(limit_at(Some("-3.5 deg"), "-3.5", "0"), Some(SetupLimit::AtMin));
        assert_eq!(limit_at(Some("55.0 / 45.0"), "45", "60"), None);
        assert_eq!(limit_at(None, "1", "2"), None);
        assert_eq!(limit_at(Some("11"), "1", "11"), Some(SetupLimit::AtMax));
        assert_eq!(limit_at(Some("5"), "", ""), None);
        assert_eq!(number(Some("-2.6 deg")), Some(-2.6));
        assert_eq!(number(Some("1,70 bar")), Some(1.7));
        assert_eq!(number(Some("55.0 / 45.0")), Some(55.0));
        assert_eq!(number(Some("P2")), Some(2.0));
        assert_eq!(number(Some("soft")), None);
        assert_eq!(number(Some("  ")), None);
        assert_eq!(number(None), None);
    }

    #[test]
    fn the_current_value_and_the_tick() {
        let mut car = CarSetupProfile::default();
        car.adjustable.extend([Camber, BrakeBias, Toe]);
        car.current.insert((Camber, Front), "-3.0".into());
        car.current.insert((BrakeBias, Both), "56".into());
        assert_eq!(current_of(&car, Camber, Both), Some("-3.0"), "for the car: the front's");
        assert_eq!(current_of(&car, Camber, Rear), None);
        assert_eq!(current_of(&car, BrakeBias, Rear), Some("56"));
        let row = |param, axle| SetupOptionRow { param, axle, label_key: String::new(), page: String::new(), section: String::new() };
        assert!(available(&car, &row(Camber, Rear)) && !available(&car, &row(Springs, Rear)));
        car.limits.insert((Toe, Both), SetupLimit::Fixed);
        assert!(!available(&car, &row(Toe, Front)), "said fixed for the car: not on an axle either");
        setup_capabilities::apply(
            &mut car,
            SetupCapabilitySource::Game,
            &[((Camber, Front), SetupCapabilityState::Adjustable), ((Camber, Rear), SetupCapabilityState::Fixed)],
        );
        assert!(available(&car, &row(Camber, Both)) && available(&car, &row(Camber, Front)) && !available(&car, &row(Camber, Rear)));
    }
}
