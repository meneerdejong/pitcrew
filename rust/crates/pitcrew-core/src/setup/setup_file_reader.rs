//! Port of `Setup/SetupFileReader.cs`.
//!
//! Reads the setup files LMU and AC write themselves, to know which knobs this car really has. The reading itself is
//! done by `files::setup_files` (the same reader that can also write setups); here a [`CarSetupProfile`] for Carlo
//! is made of it.
//!
//! LMU writes the setup of the car you sit in to `UserData\player\TempModFile.svm`. Every line is
//! `NameSetting=step//what the game shows`, and what is not adjustable is called "N/A", "Non-adjustable" or "Fixed"
//! there. The shown part ("P2", "46.0:54.0", "6.5 deg") is at once where the setting stands. A setting on its default
//! is commented out there ("//FrontAntiSwaySetting=6//60 N/mm"): that one is just as adjustable. Until 22 November
//! 2026 Carlo skipped those lines, so a fresh setup seemed to have almost nothing adjustable.
//!
//! AC writes per car `Documents\Assetto Corsa\setups\<car>\...\*.ini` with a block per setting the car has. What is
//! in there is adjustable.

use super::files::setup_files::{self, SetupFileError};
use super::files::{SetupFile, SetupFormat};
use super::setup_capabilities::{self, SetupCapabilitySource, SetupCapabilityState};
use super::setup_model::{Axle, CarSetupProfile, SetupParam, Slot};
use super::text::{parse_int, OrderedMap};
use crate::championship::dotnet::{eq_ignore_case, starts_with_ignore_case, to_lower_invariant};
use crate::install::steam_library;
use crate::strategy::{tyre_compounds, CompoundKind};
use std::time::{Duration, SystemTime};
use SetupParam::*;

/// The setup of the LMU car you are in now, or `None`.
pub fn read_lmu_current(car: &str, car_class: &str) -> Option<CarSetupProfile> {
    for dir in steam_library::game_folders(r"steamapps\common\Le Mans Ultimate") {
        let path = dir.join("UserData").join("player").join("TempModFile.svm");
        if !path.is_file() {
            continue;
        }
        // An old file belongs to an earlier session; then do not use it.
        let written = std::fs::metadata(&path).and_then(|m| m.modified()).ok()?;
        if SystemTime::now().duration_since(written).unwrap_or_default() > Duration::from_secs(12 * 3600) {
            return None;
        }
        return setup_files::load(&path).ok().map(|file| from_svm(&file, car, car_class));
    }
    None
}

/// The saved setup of an AC car (the one last used), or `None`.
pub fn read_ac(car_model: &str) -> Option<CarSetupProfile> {
    if car_model.trim().is_empty() {
        return None;
    }
    let root = setup_files::documents_folder().join("Assetto Corsa").join("setups").join(car_model);
    if !root.is_dir() {
        return None;
    }
    let mut files = setup_files::files_with_extension(&root, ".ini").ok()?;
    // The newest; of files written at the same moment the first one found.
    files.sort_by(|a, b| b.1.cmp(&a.1));
    let newest = files.first()?;
    let file: Result<SetupFile, SetupFileError> = setup_files::load(&newest.0);
    file.ok().map(|file| from_ac_ini(&file, car_model))
}

/// The lines as a file in Latin-1: a character that is none becomes a question mark.
fn latin1_bytes(lines: &[&str]) -> Vec<u8> {
    lines.join("\n").chars().map(|c| if (c as u32) < 256 { c as u8 } else { b'?' }).collect()
}

/// The profile from the lines of an svm file; `None` when the lines are no text file (the C# throws there).
pub fn parse_svm(lines: &[&str], car: &str, car_class: &str) -> Option<CarSetupProfile> {
    setup_files::parse(latin1_bytes(lines), SetupFormat::LmuSvm, None, "", "").ok().map(|file| from_svm(&file, car, car_class))
}

pub fn from_svm(file: &SetupFile, car: &str, car_class: &str) -> CarSetupProfile {
    let mut profile = CarSetupProfile {
        game: "Le Mans Ultimate".to_owned(),
        car: car.to_owned(),
        car_class: car_class.to_owned(),
        verified: true,
        source: "LMU-setupbestand".to_owned(),
        source_key: "ui.carlo.src.setup_file".to_owned(),
        source_args: vec!["LMU".to_owned()],
        ..Default::default()
    };
    let mut capabilities: OrderedMap<Slot, SetupCapabilityState> = OrderedMap::new();

    for v in file.values() {
        let name = &v.key[v.key.rfind('/').map_or(0, |at| at + 1)..];
        let shown = v.shown.as_deref().unwrap_or("");
        if eq_ignore_case(name, "CompoundSetting") {
            let kind = tyre_compounds::classify(shown);
            if kind != CompoundKind::Unknown {
                profile.compounds.insert(kind);
            }
            continue;
        }
        let Some(param) = v.param else { continue };

        let fixed_value = shown.is_empty()
            || eq_ignore_case(shown, "N/A")
            || starts_with_ignore_case(shown, "Non-adjustable")
            || eq_ignore_case(shown, "Fixed");
        let axle = v.axle;
        if fixed_value {
            if !shown.is_empty() {
                capabilities.try_add((param, axle), SetupCapabilityState::Fixed);
            }
            continue;
        }
        // On its default the line is commented. Step 6 proves there are at least seven steps; step 0 may be the only
        // one ("//FWSetting=0//Standard" on LMU's pace car), so that alone does not make it adjustable.
        let step = parse_int(v.raw.trim());
        if v.is_default && step.unwrap_or(0) == 0 {
            continue;
        }

        capabilities.insert((param, axle), SetupCapabilityState::Adjustable);
        profile.adjustable.insert(param);
        // "Available" only says that TC is there; the map line after it gives the setting.
        let informative = !eq_ignore_case(shown, "Available");
        if informative && profile.current.get(&(param, axle)).is_none_or(|had| eq_ignore_case(had, "Available")) {
            profile.current.insert((param, axle), shown.to_owned());
        }
        // The step before the "//" ("PressureSetting=0//131 kPa": the lowest); the highest of the wheels on an axle
        if let (true, Some(step)) = (informative, step) {
            let highest = step.max(profile.steps.get(&(param, axle)).copied().unwrap_or(0));
            profile.steps.insert((param, axle), highest);
        }
    }

    let capabilities: Vec<(Slot, SetupCapabilityState)> = capabilities.iter().map(|(slot, state)| (*slot, *state)).collect();
    setup_capabilities::apply(&mut profile, SetupCapabilitySource::Game, &capabilities);
    profile
}

/// The name in the svm file to our setting (and the axle, when the name says it).
pub(crate) fn svm_param(name: &str, axle: &mut Axle) -> Option<SetupParam> {
    let n = to_lower_invariant(name);
    let n = n.as_str();
    if n.starts_with("front") {
        *axle = Axle::Front;
    } else if n.starts_with("rear") && n != "rearbrakesetting" && n != "rearsplitsetting" {
        *axle = Axle::Rear;
    }

    match n {
        "fwsetting" => Some(FrontWing),
        "rwsetting" => Some(RearWing),
        "waterradiatorsetting" | "oilradiatorsetting" => Some(Radiator),
        "brakeductsetting" => {
            *axle = Axle::Front;
            Some(BrakeDucts)
        }
        "brakeductrearsetting" => {
            *axle = Axle::Rear;
            Some(BrakeDucts)
        }
        "frontantiswaysetting" | "rearantiswaysetting" => Some(AntiRollBar),
        "fronttoeinsetting" | "reartoeinsetting" => Some(Toe),
        "leftcastersetting" | "rightcastersetting" => Some(Caster),
        "rearbrakesetting" => Some(BrakeBias),
        "brakepressuresetting" => Some(BrakePressure),
        "tcsetting" | "tractioncontrolmapsetting" => Some(TractionControl),
        "abssetting" | "antilockbrakesystemmapsetting" => Some(Abs),
        "enginebrakingmapsetting" => Some(EngineBraking),
        // The regen and engine map are on "0" also in cars without a hybrid; only the mixture counts.
        "enginemixturesetting" => Some(EngineMap),
        "finaldrivesetting" => Some(FinalDrive),
        "diffpowersetting" => Some(DiffPower),
        "diffcoastsetting" => Some(DiffCoast),
        "diffpreloadsetting" => Some(DiffPreload),
        "cambersetting" => Some(Camber),
        "pressuresetting" => Some(TyrePressure),
        "packersetting" => Some(Packers),
        "springsetting" => Some(Springs),
        "rideheightsetting" => Some(RideHeight),
        "slowbumpsetting" => Some(SlowBump),
        "fastbumpsetting" => Some(FastBump),
        "slowreboundsetting" => Some(SlowRebound),
        "fastreboundsetting" => Some(FastRebound),
        _ if n.starts_with("gear") && n.ends_with("setting") && n.chars().nth(4).is_some_and(crate::setup::text::is_digit) => {
            Some(GearRatios)
        }
        _ => None,
    }
}

/// The profile from the lines of an AC setup file; `None` when the lines are no text file.
pub fn parse_ac_ini(lines: &[&str], car_model: &str) -> Option<CarSetupProfile> {
    setup_files::parse(latin1_bytes(lines), SetupFormat::AcIni, None, "", "").ok().map(|file| from_ac_ini(&file, car_model))
}

pub fn from_ac_ini(file: &SetupFile, car_model: &str) -> CarSetupProfile {
    let mut capabilities: OrderedMap<Slot, SetupCapabilityState> = OrderedMap::new();
    for v in file.values() {
        if let Some(p) = v.param {
            capabilities.insert((p, v.axle), SetupCapabilityState::Adjustable);
        }
    }

    let mut profile = CarSetupProfile {
        game: "Assetto Corsa".to_owned(),
        car: car_model.to_owned(),
        car_class: String::new(),
        verified: true,
        source: "AC-setupbestand".to_owned(),
        source_key: "ui.carlo.src.setup_file".to_owned(),
        source_args: vec!["AC".to_owned()],
        ..Default::default()
    };
    let capabilities: Vec<(Slot, SetupCapabilityState)> = capabilities.iter().map(|(slot, state)| (*slot, *state)).collect();
    setup_capabilities::apply(&mut profile, SetupCapabilitySource::Game, &capabilities);
    profile
}

pub(crate) fn ac_param(key: &str) -> Option<SetupParam> {
    let starts = |prefix: &str| key.starts_with(prefix);
    if starts("PRESSURE_") {
        return Some(TyrePressure);
    }
    if starts("CAMBER_") {
        return Some(Camber);
    }
    if starts("TOE_OUT_") {
        return Some(Toe);
    }
    if starts("SPRING_RATE_") {
        return Some(Springs);
    }
    if starts("ARB_") {
        return Some(AntiRollBar);
    }
    if starts("DAMP_FAST_BUMP") {
        return Some(FastBump);
    }
    if starts("DAMP_FAST_REBOUND") {
        return Some(FastRebound);
    }
    if starts("DAMP_BUMP") {
        return Some(SlowBump);
    }
    if starts("DAMP_REBOUND") {
        return Some(SlowRebound);
    }
    if starts("ROD_LENGTH") || starts("RIDE_HEIGHT") {
        return Some(RideHeight);
    }
    if starts("PACKER_RANGE") || starts("BUMPSTOP") {
        return Some(Packers);
    }
    if key == "WING_1" {
        return Some(FrontWing);
    }
    if starts("WING_") {
        return Some(RearWing);
    }
    match key {
        "FRONT_BIAS" => return Some(BrakeBias),
        "BRAKE_POWER_MULT" => return Some(BrakePressure),
        "DIFF_POWER" => return Some(DiffPower),
        "DIFF_COAST" => return Some(DiffCoast),
        "DIFF_PRELOAD" => return Some(DiffPreload),
        "FINAL_RATIO" => return Some(FinalDrive),
        _ => {}
    }
    if starts("INTERNAL_GEAR_") {
        return Some(GearRatios);
    }
    if key == "TRACTION_CONTROL" {
        return Some(TractionControl);
    }
    if key == "ABS" {
        return Some(Abs);
    }
    if starts("TURBO_") || key == "ENGINE_LIMITER" {
        return Some(EngineMap);
    }
    None
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::setup::setup_catalog::tests::names;
    use crate::setup::text::tests::assert_lines;

    pub(crate) fn dump(name: &str, p: &CarSetupProfile) -> Vec<String> {
        let slots = |items: Vec<String>| items.join(" ");
        vec![
            format!(
                "{name}: {} | {} | {} | verified {} | {} | {} [{}] | compounds {}",
                p.game, p.car, p.car_class, p.verified, p.source, p.source_key, p.source_args.join(";"), names(&p.compounds)
            ),
            format!("  adjustable {}", names(&p.adjustable)),
            format!("  current {}", slots(p.current.iter().map(|((s, a), v)| format!("{s}/{a}={v}")).collect())),
            format!("  steps {}", slots(p.steps.iter().map(|((s, a), v)| format!("{s}/{a}={v}")).collect())),
            format!(
                "  capabilities {}",
                slots(p.capabilities.iter().map(|((s, a), e)| format!("{s}/{a}={}/{}", e.state, e.source)).collect())
            ),
        ]
    }

    /// A setup as LMU writes it for a GT3 (shortened): defaults commented out, fixed settings, tyres per wheel.
    pub(crate) const SVM: &str = include_str!("testdata/lmu_gt3.svm");
    pub(crate) const AC_INI: &str = include_str!("testdata/ac_gt3.ini");

    #[test]
    fn carlo_reads_what_the_car_has_from_the_games_own_files() {
        let svm: Vec<&str> = SVM.lines().collect();
        let ini: Vec<&str> = AC_INI.lines().collect();
        let mut ours = dump("lmu", &parse_svm(&svm, "Porsche 911 GT3 R", "GT3").unwrap());
        ours.extend(dump("ac", &parse_ac_ini(&ini, "ks_porsche_911_gt3_r_2016").unwrap()));
        assert_lines(&ours, "setup file reader");
    }

    // tools/setup-files: what Carlo makes of a setup: a commented setting on step 6 is adjustable (it has at least
    // seven steps), one on step 0 may be the only step, a "Fixed" one is not.
    #[test]
    fn a_default_on_step_zero_and_a_fixed_setting_are_not_counted() {
        let src = "VehicleClassSetting=\"992S_PC\"\r\n//VEH=C:\\X.VEH\r\n//Note: settings commented out if using the default\r\n[SUSPENSION]\r\n//FrontAntiSwaySetting=6//60 N/mm\r\nRearAntiSwaySetting=2//20 N/mm\r\n[FRONTLEFT]\r\nCamberSetting=30//-2.5 deg\r\n[GENERAL]\r\nNotes=\"\"\r\n[FRONTWING]\r\n//FWSetting=0//Standard\r\nGear1Setting=0//Fixed\r\n";
        let lines: Vec<&str> = src.split("\r\n").collect();
        let carlo = parse_svm(&lines, "", "").unwrap();
        assert!(carlo.has(AntiRollBar) && carlo.current_value(AntiRollBar, Axle::Front) == Some("60 N/mm"));
        assert!(carlo.has(Camber) && !carlo.has(FrontWing) && !carlo.has(GearRatios));
        assert_eq!(carlo.steps.get(&(AntiRollBar, Axle::Front)), Some(&6));
        assert!(carlo.blocked(GearRatios, Axle::Both, crate::setup::Adjust::Up), "Fixed in the file: not to be advised");
        assert!(carlo.is_verified(Camber, Axle::Front));
        assert!(parse_svm(&["binary\u{1}"], "", "").is_none());
    }

    #[test]
    fn names_of_the_two_games_become_settings() {
        let svm = |name: &str, start: Axle| {
            let mut axle = start;
            (svm_param(name, &mut axle), axle)
        };
        assert_eq!(svm("FrontAntiSwaySetting", Axle::Both), (Some(AntiRollBar), Axle::Front));
        assert_eq!(svm("RearBrakeSetting", Axle::Both), (Some(BrakeBias), Axle::Both), "the brake bias is the car's");
        assert_eq!(svm("RearSplitSetting", Axle::Both), (None, Axle::Both));
        assert_eq!(svm("BrakeDuctSetting", Axle::Both), (Some(BrakeDucts), Axle::Front));
        assert_eq!(svm("BrakeDuctRearSetting", Axle::Front), (Some(BrakeDucts), Axle::Rear));
        assert_eq!(svm("CamberSetting", Axle::Rear), (Some(Camber), Axle::Rear), "the section's axle stays");
        assert_eq!(svm("Gear3Setting", Axle::Both), (Some(GearRatios), Axle::Both));
        assert_eq!(svm("GearSetting", Axle::Both), (None, Axle::Both));
        assert_eq!(svm("RearWheelTrackSetting", Axle::Both), (None, Axle::Rear), "the axle moves even for no setting");
        assert_eq!(svm("EngineMixtureSetting", Axle::Both).0, Some(EngineMap));
        assert_eq!(svm("RegenerationMapSetting", Axle::Both).0, None);

        for (key, param) in [
            ("PRESSURE_LF", Some(TyrePressure)),
            ("DAMP_FAST_BUMP_LF", Some(FastBump)),
            ("DAMP_BUMP_LF", Some(SlowBump)),
            ("DAMP_FAST_REBOUND_RR", Some(FastRebound)),
            ("DAMP_REBOUND_RR", Some(SlowRebound)),
            ("ROD_LENGTH_LF", Some(RideHeight)),
            ("BUMPSTOP_LF", Some(Packers)),
            ("WING_1", Some(FrontWing)),
            ("WING_2", Some(RearWing)),
            ("FRONT_BIAS", Some(BrakeBias)),
            ("INTERNAL_GEAR_3", Some(GearRatios)),
            ("TURBO_0", Some(EngineMap)),
            ("ENGINE_LIMITER", Some(EngineMap)),
            ("FUEL", None),
            ("TYRES", None),
            ("CAR", None),
        ] {
            assert_eq!(ac_param(key), param, "{key}");
        }
    }

    #[test]
    fn no_game_folder_no_profile() {
        assert!(read_ac("").is_none());
        assert!(read_ac("a car that has no setups folder on this computer 2f6c").is_none());
    }
}
