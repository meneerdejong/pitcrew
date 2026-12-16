//! Port of `Setup/SetupOverrides.cs`.
//!
//! The player's own additions to what a car can adjust, per car (or class): `{ "cars": { "<car or class>": { "add":
//! ["RearWing"], "remove": ["Abs"], "compounds": ["Soft","Medium","Wet"], "limits": { "Camber:Rear": "AtMax" } } } }`.
//! Names are the [`SetupParam`], [`Axle`] and [`SetupLimit`] names.
//!
//! Since 23 October 2026 the driver fills it by talking to Carlo in the car's setup screen ("Carlo, rear camber is at
//! the maximum", "no traction control on this car"): AC EVO shares no setup at all, and Carlo kept asking for
//! negative camber that was already on its last step. Before that the file could only be written by hand.

use super::setup_capabilities::{self, SetupCapabilitySource, SetupCapabilityState};
use super::setup_model::{Axle, CarSetupProfile, SetupLimit, SetupParam, Slot};
use super::setup_options;
use super::text::{CiMap, OrderedMap};
use crate::championship::dotnet::eq_ignore_case;
use crate::championship::json;
use crate::strategy::{tyre_compounds, CompoundKind};
use serde::de::{IgnoredAny, MapAccess, Visitor};
use serde::{Deserialize, Deserializer, Serialize};
use std::path::Path;
use std::sync::Mutex;

/// What the player added for one car or class, as the file holds it.
#[derive(Debug, Clone, PartialEq, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CarEntry {
    pub add: Vec<String>,
    pub remove: Vec<String>,
    pub compounds: Vec<String>,
    pub limits: CiMap<String>,

    /// The ticks on Carlo's tab (`setup_options`): "AntiRollBar:Rear" to "adjustable" or "fixed".
    pub options: CiMap<String>,

    /// The lowest and highest step typed on Carlo's tab, as the garage shows them ("-3.5", "1.50 bar").
    pub lows: CiMap<String>,
    pub highs: CiMap<String>,
}

#[derive(Debug, Clone, PartialEq, Default, Serialize)]
#[serde(rename_all = "camelCase")]
struct FileModel {
    cars: CiMap<CarEntry>,
}

/// A list of names; `null` for the list is an empty one and a `null` in it is left out.
fn names<'de, A: MapAccess<'de>>(access: &mut A) -> Result<Vec<String>, A::Error> {
    Ok(access.next_value::<Option<Vec<Option<String>>>>()?.unwrap_or_default().into_iter().flatten().collect())
}

// The C# reads the property names without regard to case (PropertyNameCaseInsensitive).
impl<'de> Deserialize<'de> for CarEntry {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct EntryVisitor;

        impl<'de> Visitor<'de> for EntryVisitor {
            type Value = CarEntry;

            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("a car's additions")
            }

            fn visit_map<A: MapAccess<'de>>(self, mut access: A) -> Result<CarEntry, A::Error> {
                let mut entry = CarEntry::default();
                while let Some(key) = access.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "add" => entry.add = names(&mut access)?,
                        "remove" => entry.remove = names(&mut access)?,
                        "compounds" => entry.compounds = names(&mut access)?,
                        "limits" => entry.limits = access.next_value()?,
                        "options" => entry.options = access.next_value()?,
                        "lows" => entry.lows = access.next_value()?,
                        "highs" => entry.highs = access.next_value()?,
                        _ => {
                            access.next_value::<IgnoredAny>()?;
                        }
                    }
                }
                Ok(entry)
            }
        }

        deserializer.deserialize_map(EntryVisitor)
    }
}

impl<'de> Deserialize<'de> for FileModel {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct FileVisitor;

        impl<'de> Visitor<'de> for FileVisitor {
            type Value = FileModel;

            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("the setup additions")
            }

            fn visit_map<A: MapAccess<'de>>(self, mut access: A) -> Result<FileModel, A::Error> {
                let mut file = FileModel::default();
                while let Some(key) = access.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("cars") {
                        // Case-insensitive car names also after reading
                        file.cars = access.next_value()?;
                    } else {
                        access.next_value::<IgnoredAny>()?;
                    }
                }
                Ok(file)
            }
        }

        deserializer.deserialize_map(FileVisitor)
    }
}

static FILE_LOCK: Mutex<()> = Mutex::new(());

/// Lay what the player added for this car or its class over the profile.
pub fn apply(profile: &mut CarSetupProfile, path: &Path) {
    let file = load(path);
    for (name, entry) in file.cars.iter() {
        let matches = eq_ignore_case(name, &profile.car) || eq_ignore_case(name, &profile.car_class);
        if !matches {
            continue;
        }
        for p in &entry.add {
            if let Some(sp) = SetupParam::parse(p, true) {
                profile.adjustable.insert(sp);
                clear_evidence(profile, sp);
            }
        }
        for p in &entry.remove {
            if let Some(sp) = SetupParam::parse(p, true) {
                profile.adjustable.remove(&sp);
                clear_evidence(profile, sp);
            }
        }
        for c in &entry.compounds {
            let k = tyre_compounds::classify(c);
            if k != CompoundKind::Unknown {
                profile.compounds.insert(k);
            }
        }
        for (key, value) in entry.limits.iter() {
            if let (Some(at), Some(limit)) = (parse_key(key), SetupLimit::parse(value, true)) {
                profile.limits.insert(at, limit);
            }
        }
    }
}

/// The driver's ticks from Carlo's tab, last and over everything else (the game's own screen included): what the
/// driver sees in the garage is the car. Called after all other evidence is laid on (CoachingEngine.CarProfile).
pub fn apply_options(profile: &mut CarSetupProfile, path: &Path) {
    let file = load(path);
    let Some(entry) = file.cars.get(&profile.car).filter(|entry| !entry.options.is_empty()) else { return };
    let mut settings: OrderedMap<Slot, SetupCapabilityState> = OrderedMap::new();
    for (key, value) in entry.options.iter() {
        if let Some(at) = parse_key(key) {
            settings.insert(
                at,
                if eq_ignore_case(value, "fixed") { SetupCapabilityState::Fixed } else { SetupCapabilityState::Adjustable },
            );
        }
    }
    let settings: Vec<(Slot, SetupCapabilityState)> = settings.iter().map(|(slot, state)| (*slot, *state)).collect();
    setup_capabilities::apply(profile, SetupCapabilitySource::Own, &settings);
    // The typed range against what the game says the setting is on now: on an end, Carlo keeps to that side.
    let mut keys: Vec<&str> = Vec::new();
    for key in entry.lows.keys().chain(entry.highs.keys()) {
        if !keys.iter().any(|k| eq_ignore_case(k, key)) {
            keys.push(key);
        }
    }
    for key in keys {
        let Some(at) = parse_key(key) else { continue };
        let current = setup_options::current_of(profile, at.0, at.1).map(str::to_owned);
        let low = entry.lows.get(key).map_or("", String::as_str);
        let high = entry.highs.get(key).map_or("", String::as_str);
        if let Some(limit) = setup_options::limit_at(current.as_deref(), low, high) {
            profile.limits.insert(at, limit);
        }
    }
    // A tick back on is the driver's word too: a "fixed" said to Carlo earlier for that axle no longer holds.
    for ((param, axle), state) in &settings {
        if *state == SetupCapabilityState::Adjustable {
            let axles: &[Axle] =
                if *axle == Axle::Both { &[Axle::Both, Axle::Front, Axle::Rear] } else { &[*axle, Axle::Both] };
            for a in axles {
                if profile.limits.get(&(*param, *a)) == Some(&SetupLimit::Fixed) {
                    profile.limits.remove(&(*param, *a));
                }
            }
        }
    }
}

/// The lowest and highest steps saved for this car (`setup_options::read`).
pub fn ranges(path: &Path, car: &str) -> (CiMap<String>, CiMap<String>) {
    match load(path).cars.remove(car) {
        Some(entry) => (entry.lows, entry.highs),
        None => (CiMap::new(), CiMap::new()),
    }
}

/// One line of Carlo's tab changed: the tick (has it or not) and the lowest and highest step typed in. Whether the
/// setting is on an end is worked out against the game's current value each time the car is read
/// ([`apply_options`]).
pub fn set_option(path: &Path, car: &str, param: SetupParam, axle: Axle, available: bool, low: &str, high: &str) {
    change(path, car, |entry| {
        let key = key(param, axle);
        entry.options.insert(&key, if available { "adjustable" } else { "fixed" }.to_owned());
        if available {
            entry.remove.retain(|x| !eq_ignore_case(x, param.name()));
            if entry.limits.get(&key).is_some_and(|was| eq_ignore_case(was, SetupLimit::Fixed.name())) {
                entry.limits.remove(&key);
            }
        }
        let low = low.trim();
        let high = high.trim();
        if low.is_empty() {
            entry.lows.remove(&key);
        } else {
            entry.lows.insert(&key, low.chars().take(40).collect());
        }
        if high.is_empty() {
            entry.highs.remove(&key);
        } else {
            entry.highs.insert(&key, high.chars().take(40).collect());
        }
    });
}

pub fn clear_evidence(profile: &mut CarSetupProfile, parameter: SetupParam) {
    for axle in Axle::ALL {
        profile.capabilities.remove(&(parameter, *axle));
    }
}

/// What the driver just told Carlo about these settings of this car: on a limit, not adjustable (a whole setting:
/// out of the car's list; one axle: a limit there), or adjustable after all (into the list, its limits gone).
pub fn remember(path: &Path, car: &str, limit: Option<SetupLimit>, adjustable: bool, settings: &[Slot]) {
    change(path, car, |entry| {
        for (p, a) in settings {
            let name = p.name();
            if adjustable {
                entry.remove.retain(|x| !eq_ignore_case(x, name));
                if !entry.add.iter().any(|x| eq_ignore_case(x, name)) {
                    entry.add.push(name.to_owned());
                }
                let gone: Vec<String> = entry
                    .limits
                    .keys()
                    .filter(|k| parse_key(k).is_some_and(|at| at.0 == *p))
                    .map(str::to_owned)
                    .collect();
                for key in gone {
                    entry.limits.remove(&key);
                }
            } else if limit == Some(SetupLimit::Fixed) && *a == Axle::Both {
                entry.add.retain(|x| !eq_ignore_case(x, name));
                if !entry.remove.iter().any(|x| eq_ignore_case(x, name)) {
                    entry.remove.push(name.to_owned());
                }
            } else if let Some(l) = limit {
                entry.limits.insert(&key(*p, *a), l.name().to_owned());
            }
        }
    });
}

/// The car's limits as they are now (one let go because Carlo advised the other way).
pub fn save_limits(path: &Path, car: &str, limits: &OrderedMap<Slot, SetupLimit>) {
    change(path, car, |entry| {
        entry.limits.clear();
        for ((p, a), l) in limits.iter() {
            entry.limits.insert(&key(*p, *a), l.name().to_owned());
        }
    });
}

fn change(path: &Path, car: &str, change: impl FnOnce(&mut CarEntry)) {
    if car.trim().is_empty() {
        return;
    }
    let _guard = FILE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let mut file = load(path);
    change(file.cars.get_or_insert_with(car, CarEntry::default));
    // Not saved (the folder cannot be made, the file cannot be written): what was said holds for this session only.
    if let Some(folder) = path.parent().filter(|folder| !folder.as_os_str().is_empty()) {
        if std::fs::create_dir_all(folder).is_err() {
            return;
        }
    }
    let _ = std::fs::write(path, json::to_string_indented(&file));
}

fn load(path: &Path) -> FileModel {
    // Not there, not readable or not the JSON it should be: nothing added.
    if !path.is_file() {
        return FileModel::default();
    }
    let Ok(text) = crate::install::read_text(path) else { return FileModel::default() };
    json::from_str::<Option<FileModel>>(&text).ok().flatten().unwrap_or_default()
}

/// A setting on an axle as the file names it: "Camber:Rear".
pub fn key(p: SetupParam, a: Axle) -> String {
    format!("{p}:{a}")
}

fn parse_key(key: &str) -> Option<Slot> {
    let mut parts = key.split(':');
    let (p, a) = (parts.next()?, parts.next()?);
    if parts.next().is_some() {
        return None;
    }
    Some((SetupParam::parse(p, true)?, Axle::parse(a, true)?))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::install::test_dir::TestDir;
    use crate::setup::setup_model::Adjust;
    use crate::setup::text::tests::assert_lines;

    #[test]
    fn keys_name_a_setting_on_an_axle() {
        assert_eq!(key(SetupParam::Camber, Axle::Rear), "Camber:Rear");
        assert_eq!(parse_key("camber:REAR"), Some((SetupParam::Camber, Axle::Rear)));
        assert_eq!(parse_key("Camber"), None);
        assert_eq!(parse_key("Camber:Rear:x"), None);
        assert_eq!(parse_key("Wheels:Rear"), None);
    }

    // tools/talkback-sim: what the driver said about rear camber and TC is kept per car and read back.
    #[test]
    fn what_the_driver_said_is_kept_per_car() {
        let dir = TestDir::new("setup-overrides-said");
        let path = dir.path().join("sub").join("carlo_setup_overrides.json");
        remember(&path, "", Some(SetupLimit::AtMax), false, &[(SetupParam::Camber, Axle::Rear)]);
        assert!(!path.exists(), "no car, nothing saved");
        remember(&path, "Test GT3", Some(SetupLimit::AtMax), false, &[(SetupParam::Camber, Axle::Rear)]);
        remember(&path, "Test GT3", Some(SetupLimit::Fixed), false, &[(SetupParam::TractionControl, Axle::Both)]);
        let saved = std::fs::read_to_string(&path).unwrap();
        assert!(saved.contains("\"Test GT3\"") && saved.contains("\"Camber:Rear\": \"AtMax\"") && saved.contains("\"TractionControl\""));

        let mut next = CarSetupProfile { car: "test gt3".into(), car_class: "GT3".into(), ..Default::default() };
        next.adjustable.extend([SetupParam::Camber, SetupParam::TractionControl]);
        apply(&mut next, &path);
        assert!(
            next.blocked(SetupParam::Camber, Axle::Rear, Adjust::Up)
                && !next.blocked(SetupParam::Camber, Axle::Rear, Adjust::Down)
                && !next.blocked(SetupParam::Camber, Axle::Front, Adjust::Up)
                && !next.has(SetupParam::TractionControl),
            "the next session: no more negative rear camber (less is fine, the front is free), no TC"
        );
        next.advised(SetupParam::Camber, Axle::Rear, Adjust::Down);
        assert!(next.limits_changed);
        save_limits(&path, "Test GT3", &next.limits);
        assert!(!std::fs::read_to_string(&path).unwrap().contains("AtMax"));

        // "TC is adjustable" takes it back.
        remember(&path, "Test GT3", None, true, &[(SetupParam::TractionControl, Axle::Both)]);
        let file = load(&path);
        let entry = file.cars.get("TEST GT3").unwrap();
        assert_eq!((entry.add.as_slice(), entry.remove.len()), (["TractionControl".to_owned()].as_slice(), 0));
    }

    /// The same calls as the C# made (testdata/GoldenGenerator.cs): the file must be the same text.
    #[test]
    fn the_file_is_written_as_the_csharp_writes_it() {
        let dir = TestDir::new("setup-overrides-golden");
        let path = dir.path().join("carlo_setup_overrides.json");
        let car = "Ginetta G58 Gen2";
        remember(&path, car, Some(SetupLimit::AtMax), false, &[(SetupParam::Camber, Axle::Rear), (SetupParam::Camber, Axle::Front)]);
        remember(&path, car, Some(SetupLimit::Fixed), false, &[(SetupParam::TractionControl, Axle::Both)]);
        remember(&path, car, Some(SetupLimit::Fixed), false, &[(SetupParam::Toe, Axle::Rear)]);
        remember(&path, car, None, true, &[(SetupParam::RearWing, Axle::Both)]);
        set_option(&path, car, SetupParam::AntiRollBar, Axle::Rear, false, "", "");
        set_option(&path, car, SetupParam::TyrePressure, Axle::Front, true, " 1.40 bar ", "2.20 bar");
        set_option(&path, car, SetupParam::Toe, Axle::Rear, true, "-0.5", "");
        set_option(&path, "F\u{e9}rrari <488> & 'co'", SetupParam::Abs, Axle::Both, true, "1", &"9".repeat(45));
        remember(&path, "GT3", None, true, &[(SetupParam::Abs, Axle::Both)]);
        let text = std::fs::read_to_string(&path).unwrap();
        let ours: Vec<String> = text.lines().map(str::to_owned).collect();
        assert_lines(&ours, "overrides file");

        // And read back: the class's additions and the car's own, laid over a profile.
        let mut profile = CarSetupProfile { car: car.into(), car_class: "gt3".into(), ..Default::default() };
        profile.adjustable.extend([SetupParam::Camber, SetupParam::TractionControl, SetupParam::Toe]);
        apply(&mut profile, &path);
        apply_options(&mut profile, &path);
        let limits: Vec<String> = profile.limits.iter().map(|((p, a), l)| format!("{p}:{a}={l}")).collect();
        let capabilities: Vec<String> =
            profile.capabilities.iter().map(|((p, a), e)| format!("{p}:{a}={}/{}", e.state, e.source)).collect();
        let ours = vec![
            crate::setup::setup_catalog::tests::names(&profile.adjustable),
            limits.join(" "),
            capabilities.join(" "),
        ];
        assert_lines(&ours, "overrides applied");
    }

    #[test]
    fn a_file_by_hand_is_read_whatever_the_case_of_its_names() {
        let dir = TestDir::new("setup-overrides-hand");
        let path = dir.file(
            "o.json",
            br#"{ "Cars": { "gt3": { "Add": ["rearwing", null, "NoSuchThing"], "REMOVE": ["abs"], "compounds": ["Soft", "Slick Medium", "Rain", "?"],
                "limits": { "camber:rear": "atmax", "bad": "AtMin", "Toe:Front": "sideways" }, "other": 5 } }, "version": 2 }"#,
        );
        let mut profile = CarSetupProfile { car: "Some car".into(), car_class: "GT3".into(), ..Default::default() };
        profile.adjustable.insert(SetupParam::Abs);
        apply(&mut profile, &path);
        assert!(profile.has(SetupParam::RearWing) && !profile.has(SetupParam::Abs));
        assert_eq!(
            profile.compounds.iter().copied().collect::<Vec<_>>(),
            [CompoundKind::Soft, CompoundKind::Medium, CompoundKind::Wet]
        );
        assert_eq!(profile.limits.len(), 1);
        assert_eq!(profile.limits.get(&(SetupParam::Camber, Axle::Rear)), Some(&SetupLimit::AtMax));

        // Not JSON, or not there: nothing added, and nothing breaks.
        let broken = dir.file("broken.json", b"{ \"cars\": [1, 2");
        let mut untouched = CarSetupProfile { car: "x".into(), ..Default::default() };
        apply(&mut untouched, &broken);
        apply_options(&mut untouched, &dir.path().join("missing.json"));
        assert_eq!(untouched, CarSetupProfile { car: "x".into(), ..Default::default() });
        assert!(ranges(&broken, "x").0.is_empty());
    }
}
