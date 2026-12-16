//! Port of `Setup/Screen/SetupScreenMemory.cs`.
//!
//! What the setup screen of each car showed, kept between sessions
//! (`%LOCALAPPDATA%\PitCrew\carlo_setup_screens.json`): per game and car, per setting and axle, the value the screen
//! gave and whether it said Fixed. The setup screen has tabs and the driver opens a few of them, so every reading
//! adds to what was known; a setting is never forgotten because a later picture showed another tab.
//!
//! Times are kept as the file holds them (`DateTime` in JSON: "2026-11-22T14:03:12.1234567+01:00"); the caller gives
//! "now" in that form (`championship::dotnet::utc_now_iso`).

use super::setup_screen_reader::SetupScreenReading;
use crate::championship::json;
use crate::setup::setup_capabilities::{self, SetupCapabilitySource, SetupCapabilityState};
use crate::setup::setup_catalog;
use crate::setup::setup_model::{Axle, CarSetupProfile, SetupLimit, SetupParam, Slot};
use crate::setup::text::CiMap;
use crate::strategy::race_plan::NO_DATE_TIME;
use serde::{Deserialize, Serialize};
use std::path::{Path, PathBuf};
use std::sync::Mutex;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Seen {
    pub value: String,
    pub fixed: bool,
    pub when: String,
}

impl Default for Seen {
    fn default() -> Self {
        Self { value: String::new(), fixed: false, when: NO_DATE_TIME.to_owned() }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct CarEntry {
    /// "AntiRollBar:Front" to what was seen.
    pub settings: CiMap<Seen>,
    pub readings: i32,
    pub last_seen: String,
}

impl Default for CarEntry {
    fn default() -> Self {
        Self { settings: CiMap::new(), readings: 0, last_seen: NO_DATE_TIME.to_owned() }
    }
}

#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct FileModel {
    /// 3 since 22 November 2026. Version 1 was read by the first reader, which ran AMS2's panels together; version 2
    /// by one that did not know RaceRoom's arrows and took every RaceRoom value for adjustable (the BMW's fixed gear
    /// ratios).
    version: i32,
    cars: CiMap<CarEntry>,
}

const CURRENT_VERSION: i32 = 3;

#[derive(Debug)]
pub struct SetupScreenMemory {
    path: PathBuf,
    model: Mutex<FileModel>,
}

impl SetupScreenMemory {
    /// Settings seen before this many are known count as the car's own list, not a class guess.
    pub const VERIFIED_AT: usize = 8;

    pub fn new(path: &Path) -> Self {
        Self { path: path.to_path_buf(), model: Mutex::new(load(path)) }
    }

    fn model(&self) -> std::sync::MutexGuard<'_, FileModel> {
        self.model.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    /// What is known of this car; `car_class` empty: the car without its class. With a class and `allow_legacy`,
    /// what was kept before cars were told apart by class counts too.
    pub fn for_car(&self, game: &str, car: &str, car_class: &str, allow_legacy: bool) -> Option<CarEntry> {
        let model = self.model();
        model
            .cars
            .get(&key(game, car, car_class))
            .or_else(|| if allow_legacy { model.cars.get(&key(game, car, "")) } else { None })
            .cloned()
    }

    /// Adds a reading of the setup screen; true when it taught something new (then it is saved). Whether the picture
    /// was the setup screen at all is the caller's to decide ([`SetupScreenReading::is_setup_screen`], or a short tab
    /// just after one that was).
    pub fn merge(&self, game: &str, car: &str, reading: &SetupScreenReading, now: &str, car_class: &str) -> bool {
        if reading.items.is_empty() || car.trim().is_empty() {
            return false;
        }
        let mut changed = false;
        let mut model = self.model();
        let entry = model.cars.get_or_insert_with(&key(game, car, car_class), CarEntry::default);
        for item in &reading.items {
            let k = format!("{}:{}", item.param, item.axle);
            if !entry.settings.contains_key(&k) {
                changed = true;
            }
            let seen = entry.settings.get_or_insert_with(&k, Seen::default);
            // Seen with a value once, it can be adjusted: a later picture that shows it empty (another panel, a moment
            // the screen was still drawing) does not take that back.
            if item.fixed && !seen.fixed && !seen.value.is_empty() {
                continue;
            }
            if seen.value != item.value || seen.fixed != item.fixed {
                changed = true;
            }
            seen.value = item.value.clone();
            seen.fixed = item.fixed;
            seen.when = now.to_owned();
        }
        entry.readings += 1;
        entry.last_seen = now.to_owned();
        if changed {
            save(&self.path, &model);
        }
        changed
    }

    /// Lays what the screen showed over a profile from the class table: what the screen showed adjustable is added
    /// with its value, what it showed Fixed is blocked on that axle (and dropped when it is fixed everywhere it was
    /// seen). Settings on tabs never opened keep what the class table said. `None` when nothing is known of this car
    /// (the profile then stands as it is).
    pub fn apply(
        &self,
        profile: &CarSetupProfile,
        game: &str,
        car: &str,
        car_class: &str,
        allow_legacy: bool,
    ) -> Option<CarSetupProfile> {
        let entry = self.for_car(game, car, car_class, allow_legacy).filter(|entry| !entry.settings.is_empty())?;

        let parsed: Vec<(Slot, &Seen)> = entry.settings.iter().filter_map(|(k, seen)| Some((parse_key(k)?, seen))).collect();
        let mut params: Vec<SetupParam> = Vec::new();
        for ((p, _), _) in &parsed {
            if !params.contains(p) {
                params.push(*p);
            }
        }
        let mut current = profile.current.clone();
        let mut limits = profile.limits.clone();
        for param in &params {
            for (slot, seen) in parsed.iter().filter(|(slot, _)| slot.0 == *param) {
                if seen.fixed {
                    limits.insert(*slot, SetupLimit::Fixed);
                } else if !seen.value.is_empty() {
                    current.insert(*slot, seen.value.clone());
                }
            }
        }

        let label = game_key(game);
        let verified = params.len() >= Self::VERIFIED_AT;
        let mut result = CarSetupProfile {
            game: profile.game.clone(),
            car: profile.car.clone(),
            car_class: profile.car_class.clone(),
            adjustable: profile.adjustable.clone(),
            current,
            steps: profile.steps.clone(),
            compounds: profile.compounds.clone(),
            limits,
            verified: verified || profile.verified,
            source: format!("{label}-setupscherm"),
            source_key: "ui.carlo.src.setup_screen".to_owned(),
            source_args: vec![label.to_owned()],
            game_brakes: profile.game_brakes,
            capabilities: profile.capabilities.clone(),
            limits_changed: false,
        };
        let settings: Vec<(Slot, SetupCapabilityState)> = parsed
            .iter()
            .map(|(slot, seen)| (*slot, if seen.fixed { SetupCapabilityState::Fixed } else { SetupCapabilityState::Adjustable }))
            .collect();
        setup_capabilities::apply(&mut result, SetupCapabilitySource::Game, &settings);
        Some(result)
    }
}

fn load(path: &Path) -> FileModel {
    let read = || {
        if !path.is_file() {
            return None;
        }
        let text = crate::install::read_text(path).ok()?;
        json::from_str::<Option<FileModel>>(&text).ok().flatten().filter(|model| model.version == CURRENT_VERSION)
    };
    read().unwrap_or(FileModel { version: CURRENT_VERSION, cars: CiMap::new() })
}

fn save(path: &Path, model: &FileModel) {
    // Not saved (the disk says no): what was seen holds for this session.
    if let Some(folder) = path.parent().filter(|folder| !folder.as_os_str().is_empty()) {
        if std::fs::create_dir_all(folder).is_err() {
            return;
        }
    }
    let mut temp = path.as_os_str().to_owned();
    temp.push(".tmp");
    let temp = PathBuf::from(temp);
    if std::fs::write(&temp, json::to_string_indented(model)).is_ok() {
        let _ = std::fs::rename(&temp, path);
    }
}

fn key(game: &str, car: &str, car_class: &str) -> String {
    if car_class.is_empty() {
        format!("{}|{}", game_key(game), car.trim())
    } else {
        format!("{}|{}|{}", game_key(game), car.trim(), car_class.trim())
    }
}

fn game_key(game: &str) -> &str {
    if setup_catalog::is_ams2(game) {
        "AMS2"
    } else if setup_catalog::is_race_room(game) {
        "RaceRoom"
    } else {
        game
    }
}

fn parse_key(key: &str) -> Option<Slot> {
    let mut parts = key.split(':');
    let (p, a) = (parts.next()?, parts.next()?);
    if parts.next().is_some() {
        return None;
    }
    Some((SetupParam::parse(p, false)?, Axle::parse(a, false)?))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;
    use crate::setup::screen::setup_screen_reader::tests::{reading, screen};
    use crate::setup::screen::setup_screen_reader::{read, SetupScreenItem, SetupScreenStyle};
    use crate::setup::setup_capabilities::SetupCapabilityCar;
    use crate::setup::setup_capability_seed;
    use crate::setup::setup_model::Adjust;
    use crate::setup::text::tests::assert_lines;
    use Axle::{Both, Front, Rear};
    use SetupParam::*;

    const NOW: &str = "2026-11-22T14:03:12Z";

    fn tabs() -> (SetupScreenReading, SetupScreenReading) {
        let tab1 = SetupScreenReading {
            items: vec![
                SetupScreenItem::new(Springs, Front, "spring rate", "120 N/mm", false),
                SetupScreenItem::new(AntiRollBar, Front, "anti roll bar", "5", false),
                SetupScreenItem::new(AntiRollBar, Rear, "anti roll bar", "Fixed", true),
                SetupScreenItem::new(Camber, Front, "camber", "-3.2", false),
            ],
        };
        let tab2 = SetupScreenReading {
            items: vec![
                SetupScreenItem::new(BrakeBias, Both, "brake bias", "56.0 %", false),
                SetupScreenItem::new(TractionControl, Both, "traction control", "N/A", true),
                SetupScreenItem::new(RearWing, Rear, "rear wing", "4", false),
                SetupScreenItem::new(TyrePressure, Front, "tyre pressure", "27.5 psi", false),
            ],
        };
        (tab1, tab2)
    }

    // tools/setup-screen-test, check 4: two tabs make one car; Carlo's profile gets what the screen showed.
    #[test]
    fn two_tabs_make_one_car() {
        let dir = TestDir::new("setup-screen-memory");
        let path = dir.path().join("sub").join("carlo_setup_screens.json");
        let mem = SetupScreenMemory::new(&path);
        let (tab1, tab2) = tabs();
        assert!(mem.merge("Automobilista 2", "Formula Vee", &tab1, NOW, ""), "first tab is new");
        assert!(mem.merge("Automobilista 2", "Formula Vee", &tab2, "2026-11-22T15:00:00", ""), "second tab adds");
        assert!(!mem.merge("Automobilista 2", "Formula Vee", &tab2, NOW, ""), "the same tab again teaches nothing");
        assert!(!mem.merge("Automobilista 2", " ", &tab2, NOW, "") && !mem.merge("AMS2", "x", &SetupScreenReading::default(), NOW, ""));
        let text = std::fs::read_to_string(&path).unwrap();
        assert_lines(&text.lines().map(str::to_owned).collect::<Vec<_>>(), "screen memory file");

        let again = SetupScreenMemory::new(&path); // read back from the file
        let class_guess = setup_catalog::for_class("Automobilista 2", "Formula Vee", "F-Vee");
        let p = again.apply(&class_guess, "Automobilista 2", "Formula Vee", "", true).expect("applies");
        assert!(p.has(Springs) && p.has(RearWing) && p.has(AntiRollBar), "what the screen showed is adjustable");
        assert!(!p.has(TractionControl), "TC shown N/A is not");
        assert!(p.blocked(AntiRollBar, Rear, Adjust::Up) && !p.blocked(AntiRollBar, Front, Adjust::Up), "rear bar fixed, front free");
        assert_eq!(p.current_value(BrakeBias, Both), Some("56.0 %"));
        assert!(p.source == "AMS2-setupscherm" && p.source_key == "ui.carlo.src.setup_screen" && p.source_args == ["AMS2"]);
        assert!(!p.verified, "seven settings seen, not yet the car's own list");
        assert!(again.apply(&class_guess, "Automobilista 2", "Other car", "", true).is_none(), "another car knows nothing");
        assert_eq!(again.for_car("Automobilista 2", "Formula Vee", "", true).unwrap().readings, 2);

        // Seen with a value once, a later empty showing does not take that back.
        let greyed = SetupScreenReading { items: vec![SetupScreenItem::new(Camber, Front, "camber", "", true)] };
        assert!(!again.merge("Automobilista 2", "Formula Vee", &greyed, NOW, ""));
        assert!(!again.for_car("Automobilista 2", "Formula Vee", "", true).unwrap().settings.get("Camber:Front").unwrap().fixed);
    }

    // tools/setup-screen-test/SetupCapabilityChecks.cs: RaceRoom's cars are told apart by their class.
    #[test]
    fn race_room_evidence_belongs_to_the_exact_class() {
        let dir = TestDir::new("setup-screen-memory-class");
        let path = dir.path().join("screens.json");
        let bmw = SetupCapabilityCar::from("RaceRoom Racing Experience", "BMW M4 GT3 DTM", "DTM 2024").unwrap();
        let memory = SetupScreenMemory::new(&path);
        let reading = SetupScreenReading { items: vec![SetupScreenItem::new(BrakeBias, Both, "brake bias", "99.50/0.50 %", false)] };
        let profile = CarSetupProfile { game: bmw.game.clone(), car: bmw.car.clone(), car_class: bmw.car_class.clone(), ..Default::default() };
        memory.merge(&bmw.game, &bmw.car, &reading, NOW, "");
        assert!(
            memory.apply(&profile, &bmw.game, &bmw.car, &bmw.car_class, false).is_none(),
            "RaceRoom ignores old screen evidence when it cannot identify the class"
        );
        assert!(memory.apply(&profile, &bmw.game, &bmw.car, &bmw.car_class, true).is_some());

        memory.merge(&bmw.game, &bmw.car, &reading, NOW, &bmw.car_class);
        let reloaded = SetupScreenMemory::new(&path);
        let result = reloaded.apply(&profile, &bmw.game, &bmw.car, &bmw.car_class, false).expect("the exact class");
        assert_eq!(result.current_value(BrakeBias, Both), Some("99.50/0.50 %"));
        assert!(reloaded.apply(&profile, &bmw.game, &bmw.car, "DTM 2023", false).is_none());
    }

    // tools/setup-screen-test, check 6: the four Ginetta tabs make one car for Carlo.
    #[test]
    fn the_four_tabs_of_the_ginetta() {
        let dir = TestDir::new("setup-screen-memory-ginetta");
        let mem = SetupScreenMemory::new(&dir.path().join("screens.json"));
        for tab in ["ams2-ginetta-quick", "ams2-ginetta-tyres", "ams2-ginetta-suspension", "ams2-ginetta-drivetrain"] {
            mem.merge("Automobilista 2", "Ginetta G58 Gen2", &reading(tab), NOW, "");
        }
        let class_guess = setup_catalog::for_class("Automobilista 2", "Ginetta G58 Gen2", "P3");
        let car = mem.apply(&class_guess, "Automobilista 2", "Ginetta G58 Gen2", "", true).unwrap();
        assert!(
            car.verified && !car.has(Caster) && car.has(Radiator) && car.has(BrakeDucts) && car.has(DiffPreload) && car.has(FastRebound),
            "Carlo's list from the four tabs"
        );
        assert_eq!(car.current_value(TyrePressure, Front), Some("1.70 bar"));
    }

    // tools/setup-screen-test, check 7: the garage observations in the seed and what the reader takes off the same
    // screens must not disagree: per setting and axle, adjustable or fixed, wherever both say something.
    #[test]
    fn the_screens_and_the_seed_agree() {
        let agree = |car: SetupCapabilityCar, style: SetupScreenStyle, fixtures: &[&str]| {
            let blank = || CarSetupProfile { game: car.game.clone(), car: car.car.clone(), car_class: car.car_class.clone(), ..Default::default() };
            let mut seed = blank();
            setup_capabilities::apply(&mut seed, SetupCapabilitySource::Research, setup_capability_seed::for_car(&car));
            let mut on_screen = blank();
            for fixture in fixtures {
                let items = read(&screen(fixture), style).items;
                let mut settings: Vec<(Slot, SetupCapabilityState)> = Vec::new();
                for i in &items {
                    if !settings.iter().any(|(slot, _)| *slot == (i.param, i.axle)) {
                        let any_free = items.iter().any(|o| (o.param, o.axle) == (i.param, i.axle) && !o.fixed);
                        settings.push(((i.param, i.axle), if any_free { SetupCapabilityState::Adjustable } else { SetupCapabilityState::Fixed }));
                    }
                }
                setup_capabilities::apply(&mut on_screen, SetupCapabilitySource::Game, &settings);
            }
            let mut overlap = 0;
            for (slot, shown) in on_screen.capabilities.iter() {
                if let Some(seeded) = seed.capabilities.get(slot) {
                    overlap += 1;
                    assert!(
                        seeded.state == SetupCapabilityState::Unknown || seeded.state == shown.state,
                        "{}: {}/{}: screen {}, seed {}",
                        car.car, slot.0, slot.1, shown.state, seeded.state
                    );
                }
            }
            assert!(overlap >= 5, "{}: screen and seed agree on {overlap} settings", car.car);
        };
        agree(
            SetupCapabilityCar::from("Automobilista 2", "Ginetta G58 Gen2", "P1Gen2").unwrap(),
            SetupScreenStyle::Panels,
            &["ams2-ginetta-quick", "ams2-ginetta-tyres", "ams2-ginetta-suspension", "ams2-ginetta-drivetrain"],
        );
        agree(
            SetupCapabilityCar::from("Automobilista 2", "Formula Ultimate Hybrid Gen3", "F-Ultimate_Gen2").unwrap(),
            SetupScreenStyle::Panels,
            &["ams2-fultimate-suspension", "ams2-fultimate-drivetrain"],
        );
        agree(
            SetupCapabilityCar::from("RaceRoom Racing Experience", "BMW M4 GT3 DTM", "DTM 2024").unwrap(),
            SetupScreenStyle::Arrows,
            &["r3e-bmw-front", "r3e-bmw-rear", "r3e-bmw-electronics", "r3e-bmw-driveline"],
        );
    }

    #[test]
    fn a_file_of_an_older_reader_or_no_file_starts_empty() {
        let dir = TestDir::new("setup-screen-memory-old");
        let old = dir.file("old.json", br#"{"version":2,"cars":{"AMS2|x":{"settings":{"Camber:Front":{"value":"1","fixed":false}},"readings":1}}}"#);
        assert!(SetupScreenMemory::new(&old).for_car("AMS2", "x", "", true).is_none());
        let broken = dir.file("broken.json", b"not json");
        assert!(SetupScreenMemory::new(&broken).for_car("AMS2", "x", "", true).is_none());
        let now = dir.file(
            "now.json",
            br#"{"version":3,"cars":{"AMS2|x":{"settings":{"Camber:Front":{"value":"1","fixed":false},"camber:rear":{"value":"2"},"24:Both":{"fixed":true},"Nothing:Front":{}},"readings":1}}}"#,
        );
        let mem = SetupScreenMemory::new(&now);
        let entry = mem.for_car("Automobilista 2", " x ", "", true).unwrap();
        assert_eq!((entry.settings.len(), entry.readings, entry.last_seen.as_str()), (4, 1, NO_DATE_TIME));
        let p = mem.apply(&CarSetupProfile::default(), "AMS2", "x", "GT3", true).unwrap();
        // Names are read exactly ("camber:rear" is none), a number of a setting counts (24 is Abs).
        assert_eq!(p.current.len(), 1);
        assert!(p.has(Camber) && p.blocked(Abs, Front, Adjust::Up));
    }
}
