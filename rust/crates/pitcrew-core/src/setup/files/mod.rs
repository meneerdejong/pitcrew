//! The setup files of the games (port of PitCrew.Core/Setup/Files): reading them value by value, changing values
//! without touching the rest of the file, and saving them next to the game's own.

pub(crate) mod json_setup_codec;
pub(crate) mod proto_setup_codec;
pub mod setup_file;
pub mod setup_files;
pub(crate) mod text_setup_codecs;

pub use setup_file::{SetupFile, SetupFormat, SetupFormatError, SetupValue, SetupValueKind};
pub use setup_files::{GameSetupSupport, SetupFileError};

#[cfg(test)]
mod tests {
    use super::setup_files::{self, format_for, parse_bytes};
    use super::*;
    use crate::install::test_dir::TestDir;
    use crate::setup::text::tests::assert_lines;
    use crate::setup::{Axle, SetupParam};

    fn latin1(text: &str) -> Vec<u8> {
        text.chars().map(|c| c as u8).collect()
    }

    fn text_of(file: &SetupFile) -> String {
        file.to_bytes().unwrap().iter().map(|b| *b as char).collect()
    }

    const AC: &str = "[CAMBER_LF]\r\nVALUE=-27\r\n\r\n[ARB_FRONT]\r\nVALUE=45000\r\n\r\n[CAR]\r\nMODEL=mclaren_720s_gt3_evo\r\n\r\n[WING_1]\r\nVALUE=3\r\n";
    const ACC: &str = "{\n\t\"carName\": \"bmw_m4_gt3\",\n\t\"basicSetup\":\n\t{\n\t\t\"tyres\":\n\t\t{\n\t\t\t\"tyreCompound\": 0,\n\t\t\t\"tyrePressure\": [ 73, 74, 68, 68 ]\n\t\t},\n\t\t\"alignment\": { \"staticCamber\": [ -3.5722627639770508, -3.5 ] }\n\t},\n\t\"advancedSetup\": { \"aeroBalance\": { \"brakeDuct\": [ 3, 2 ] }, \"pitStrategy\": [ { \"tyres\": { \"tyrePressure\": [ 50, 50, 52, 52 ] } } ] }\n}";
    const LMU: &str = "VehicleClassSetting=\"992S_PC\"\r\n//VEH=C:\\X.VEH\r\n//Note: settings commented out if using the default\r\n[SUSPENSION]\r\n//FrontAntiSwaySetting=6//60 N/mm\r\nRearAntiSwaySetting=2//20 N/mm\r\n[FRONTLEFT]\r\nCamberSetting=30//-2.5 deg\r\n[GENERAL]\r\nNotes=\"\"\r\n";
    const RBR: &str = "((\"CarSetup\"\n  Car\n  (\"Car\"\n   MaxSteeringLock\t\t1.25\n   FrontRollBarStiffness\t6000\n   )\n  Drive\n  (\":-D\"\n   CenterSpeedMapVelocity_00\t0.00\t\tCenterSpeedMapFactor_00\t0.0\n   GearId0\t1\n   )\n  SpringDamperLF\n  (\":-D\"\n   SpringStiffness\t45000\n   )\n))\n";
    const BEAMNG: &str = "{\n  \"format\":2,\n  \"model\":\"pickup\",\n  \"parts\":{\"pickup_ABS\":\"\"},\n  \"vars\":{\"$camber_F\":-0.5,\"$tirepressure_F\":30}\n}";
    /// Bytes of the MX-5 Cup at Imola, the first 40 bytes of the real file.
    const ACE: [u8; 46] = [
        0x0a, 0x2c, 0x0a, 0x08, 0x00, 0xd0, 0x04, 0x47, 0x00, 0x80, 0x09, 0x46, 0x15, 0x9a, 0x99, 0x69, 0x41, 0x1a, 0x0a,
        0x0d, 0x00, 0x00, 0x8c, 0x42, 0x15, 0x00, 0x00, 0xc8, 0x42, 0x22, 0x0f, 0x0d, 0x33, 0x33, 0xb3, 0x3e, 0x15, 0xcd,
        0xcc, 0x0c, 0x3f, 0x1d, 0x00, 0x00, 0x20, 0x42,
    ];

    // The samples of tools/setup-files: one of every format, as the games write them.

    #[test]
    fn assetto_corsa() {
        let mut f = parse_bytes(&latin1(AC), SetupFormat::AcIni).unwrap();
        assert_eq!(f.to_bytes().unwrap(), latin1(AC), "unchanged file comes back the same");
        assert_eq!(f.car, "mclaren_720s_gt3_evo", "car from [CAR] MODEL");
        let camber = f.find("CAMBER_LF").unwrap();
        assert_eq!((camber.param, camber.axle, camber.number()), (Some(SetupParam::Camber), Axle::Front, Some(-27.0)));
        let wing = f.find("WING_1").unwrap();
        assert_eq!((wing.param, wing.axle), (Some(SetupParam::FrontWing), Axle::Front), "WING_1 is the front wing");
        f.set("CAMBER_LF", "-30").unwrap();
        let g = parse_bytes(&f.to_bytes().unwrap(), SetupFormat::AcIni).unwrap();
        assert_eq!((g.get("CAMBER_LF"), g.get("ARB_FRONT")), (Some("-30"), Some("45000")));
        assert_eq!(text_of(&f), AC.replace("VALUE=-27", "VALUE=-30"), "only that value changed");
        assert!(f.set("CAMBER_LF", "-2.5").is_err(), "a click cannot be 2.5");
        assert!(f.set("NO_SUCH", "1").is_err(), "unknown key refused");
        assert_eq!(f.set("NO_SUCH", "1").unwrap_err().0, "Assetto Corsa: no value 'NO_SUCH' in this setup.");
        assert!(f.has_changes());
        f.set("camber_lf", "-27").unwrap();
        assert!(!f.has_changes(), "back on what the file holds: no change");
    }

    #[test]
    fn assetto_corsa_competizione() {
        let mut f = parse_bytes(ACC.as_bytes(), SetupFormat::AccJson).unwrap();
        assert_eq!(f.to_bytes().unwrap(), ACC.as_bytes());
        assert_eq!(f.car, "bmw_m4_gt3", "car from carName");
        let pressure = f.find("basicSetup.tyres.tyrePressure[2]").unwrap();
        assert_eq!((pressure.param, pressure.axle, pressure.number()), (Some(SetupParam::TyrePressure), Axle::Rear, Some(68.0)));
        let duct = f.find("advancedSetup.aeroBalance.brakeDuct[1]").unwrap();
        assert_eq!((duct.param, duct.axle), (Some(SetupParam::BrakeDucts), Axle::Rear));
        assert_eq!(f.find("advancedSetup.pitStrategy[0].tyres.tyrePressure[0]").unwrap().param, None, "pit-stop tyres are not the setup");
        f.set("basicSetup.tyres.tyrePressure[0]", "70").unwrap();
        f.set("carName", "bmw \"m4\"").unwrap();
        let g = parse_bytes(&f.to_bytes().unwrap(), SetupFormat::AccJson).unwrap();
        assert_eq!((g.get("basicSetup.tyres.tyrePressure[0]"), g.get("basicSetup.tyres.tyrePressure[1]")), (Some("70"), Some("74")));
        assert_eq!(g.get("carName"), Some("bmw \"m4\""), "text is escaped");
        assert_eq!(g.get("basicSetup.alignment.staticCamber[0]"), Some("-3.5722627639770508"), "other numbers keep their spelling");
    }

    #[test]
    fn le_mans_ultimate() {
        let mut f = parse_bytes(&latin1(LMU), SetupFormat::LmuSvm).unwrap();
        assert_eq!(f.to_bytes().unwrap(), latin1(LMU));
        assert!(f.find("VEH").is_none() && f.find("Note: settings commented out if using the default").is_none());
        let arb = f.find("SUSPENSION/FrontAntiSwaySetting").unwrap();
        assert!(arb.is_default && arb.raw == "6" && arb.shown.as_deref() == Some("60 N/mm"));
        assert_eq!((arb.param, arb.axle), (Some(SetupParam::AntiRollBar), Axle::Front));
        let camber = f.find("FRONTLEFT/CamberSetting").unwrap();
        assert_eq!((camber.param, camber.axle), (Some(SetupParam::Camber), Axle::Front));
        f.set("SUSPENSION/FrontAntiSwaySetting", "7").unwrap();
        let text = text_of(&f);
        assert!(text.contains("\r\nFrontAntiSwaySetting=7\r\n"), "written default is un-commented, stale shown text dropped");
        assert!(text.contains("RearAntiSwaySetting=2//20 N/mm"), "other lines untouched");
        let g = parse_bytes(&f.to_bytes().unwrap(), SetupFormat::LmuSvm).unwrap();
        let changed = g.find("SUSPENSION/FrontAntiSwaySetting").unwrap();
        assert!(!changed.is_default && changed.raw == "7");
        let mut h = parse_bytes(&latin1(LMU), SetupFormat::LmuSvm).unwrap();
        h.set("SUSPENSION/FrontAntiSwaySetting", "6").unwrap();
        assert!(text_of(&h).contains("\r\nFrontAntiSwaySetting=6\r\n"), "setting the default explicitly un-comments it");
        assert_eq!(f.car, "992S_PC", "the car from VehicleClassSetting, without its quotes");
    }

    #[test]
    fn richard_burns_rally() {
        let mut f = parse_bytes(&latin1(RBR), SetupFormat::RbrLsp).unwrap();
        assert_eq!(f.to_bytes().unwrap(), latin1(RBR));
        let bar = f.find("Car/FrontRollBarStiffness").unwrap();
        assert_eq!((bar.number(), bar.param, bar.axle), (Some(6000.0), Some(SetupParam::AntiRollBar), Axle::Front));
        assert_eq!(f.find("Drive/CenterSpeedMapFactor_00").unwrap().raw, "0.0", "two pairs on one line");
        let spring = f.find("SpringDamperLF/SpringStiffness").unwrap();
        assert_eq!((spring.param, spring.axle), (Some(SetupParam::Springs), Axle::Front));
        f.set("Car/FrontRollBarStiffness", "6500").unwrap();
        f.set("Car/MaxSteeringLock", "1.3").unwrap();
        let g = parse_bytes(&f.to_bytes().unwrap(), SetupFormat::RbrLsp).unwrap();
        assert_eq!(
            (g.get("Car/FrontRollBarStiffness"), g.get("Car/MaxSteeringLock"), g.get("Drive/GearId0")),
            (Some("6500"), Some("1.3"), Some("1"))
        );
        assert!(parse_bytes(&latin1("((\"CarSetup\" Car (\"Car\" A 1)"), SetupFormat::RbrLsp).is_err(), "unclosed bracket refused");
        let padded = parse_bytes(&latin1(&format!("{}        )\n\0\0\0", RBR.trim_end_matches('\n'))), SetupFormat::RbrLsp).unwrap();
        assert_eq!(padded.get("Car/FrontRollBarStiffness"), Some("6000"), "an extra ')' and NUL padding at the end are the game's own");
        assert!(parse_bytes(&latin1(") A 1"), SetupFormat::RbrLsp).is_err(), "a stray ')' before the setup is refused");
        assert!(f.set("Car/MaxSteeringLock", "1 3").is_err(), "no spaces in a value");
    }

    #[test]
    fn beamng() {
        let mut f = parse_bytes(BEAMNG.as_bytes(), SetupFormat::BeamNgPc).unwrap();
        assert_eq!(f.to_bytes().unwrap(), BEAMNG.as_bytes());
        assert_eq!(f.car, "pickup");
        assert_eq!(f.find("vars.$camber_F").unwrap().number(), Some(-0.5));
        f.set("vars.$tirepressure_F", "28").unwrap();
        assert_eq!(parse_bytes(&f.to_bytes().unwrap(), SetupFormat::BeamNgPc).unwrap().get("vars.$tirepressure_F"), Some("28"));
    }

    #[test]
    fn assetto_corsa_evo() {
        let mut f = parse_bytes(&ACE, SetupFormat::AcEvoProto).unwrap();
        assert_eq!(f.to_bytes().unwrap(), ACE);
        assert_eq!(f.find("1.1[0]").unwrap().number(), Some(34000.0));
        assert_eq!(f.find("1.1[1]").unwrap().number(), Some(8800.0), "packed floats");
        assert!((f.find("1.2").unwrap().number().unwrap() - 14.6).abs() < 1e-4, "float field");
        f.set("1.3.1", "75").unwrap();
        let g = parse_bytes(&f.to_bytes().unwrap(), SetupFormat::AcEvoProto).unwrap();
        assert_eq!((g.to_bytes().unwrap().len(), g.get("1.3.1"), g.get("1.3.2")), (ACE.len(), Some("75"), Some("100")));
    }

    #[test]
    fn what_is_not_a_setup_is_refused_not_misread() {
        // RaceRoom's encrypted .svm and AMS2's .vts
        assert!(parse_bytes(&[0xff, 0x89, 0x00, 0x43, 0x04], SetupFormat::LmuSvm).is_err(), "binary .svm refused");
        assert_eq!(
            parse_bytes(&[0xff, 0x89, 0x00, 0x43, 0x04], SetupFormat::LmuSvm).unwrap_err().0,
            "Le Mans Ultimate: this file is not text (encrypted or binary); it cannot be read."
        );
        assert_eq!(
            format_for(r"C:\Users\x\Documents\My Games\SimBin\RaceRoom Racing Experience\UserData\CarSetups\a\b\c.svm"),
            None,
            "RaceRoom .svm is not LMU"
        );
        assert_eq!(format_for(r"C:\x\vehiclesetups_1_6\ts.vts"), None, "AMS2 .vts not readable");
        assert_eq!(format_for(r"C:\LMU\UserData\player\Settings\Spa\race.SVM"), Some(SetupFormat::LmuSvm));
        assert_eq!(format_for("/home/x/Documents/Assetto Corsa/setups/car/track/a.b.ini"), Some(SetupFormat::AcIni));
        assert_eq!(format_for("setups.json/readme"), None);
        assert_eq!(format_for("x.carsetup"), Some(SetupFormat::AcEvoProto));
        assert_eq!(format_for("x.lsp"), Some(SetupFormat::RbrLsp));
        assert_eq!(format_for("x.pc"), Some(SetupFormat::BeamNgPc));
        assert_eq!(setup_files::game_name(SetupFormat::BeamNgPc), "BeamNG.drive");
        assert_eq!(setup_files::SUPPORT.iter().filter(|s| s.can_write).count(), 6);
    }

    // SaveAs and Overwrite, in a temporary folder of our own
    #[test]
    fn saving_never_replaces_a_file_and_overwriting_keeps_a_backup() {
        let dir = TestDir::new("setup-files-save");
        let file = dir.file("ks_mazda_mx5_nd/monza/race.ini", b"[ABS]\nVALUE=1\n[CAR]\nMODEL=ks_mazda_mx5_nd\n");
        let mut f = setup_files::load(&file).unwrap();
        assert_eq!((f.car.as_str(), f.track.as_str(), f.name.as_str()), ("ks_mazda_mx5_nd", "monza", "race"));
        assert_eq!(f.game(), "Assetto Corsa");
        f.set("ABS", "2").unwrap();
        let copy = setup_files::save_as(&f, "race PitCrew", None).unwrap();
        let read = |path: &std::path::Path| std::fs::read_to_string(path).unwrap();
        assert!(read(&copy).contains("VALUE=2") && read(&file).contains("VALUE=1"), "new file, original untouched");
        assert_eq!(copy, file.with_file_name("race PitCrew.ini"));
        assert!(setup_files::save_as(&f, "race PitCrew", None).is_err(), "never replaces a file");
        assert!(setup_files::save_as(&f, "..\\up", None).is_err(), "no paths in the name");
        assert!(setup_files::save_as(&f, "a/b", None).is_err() && setup_files::save_as(&f, " ", None).is_err());
        let elsewhere = setup_files::save_as(&f, "copy", Some(&dir.path().join("other").join("folder"))).unwrap();
        assert!(read(&elsewhere).contains("VALUE=2"));
        setup_files::overwrite(&f).unwrap();
        let backup = file.with_file_name("race.ini.pitcrew.bak");
        assert!(read(&file).contains("VALUE=2") && read(&backup).contains("VALUE=1"), "backup kept");
        assert!(setup_files::overwrite(&f).is_err(), "refuses when the file changed since it was read");
        assert!(!file.with_file_name("race.ini.pitcrew.tmp").exists());

        // LMU's working copy is never written; a setup made from it goes to the track's folder.
        let temp = dir.file("lmu/UserData/player/TempModFile.svm", &latin1(LMU));
        let mut working = setup_files::load(&temp).unwrap();
        assert_eq!((working.car.as_str(), working.track.as_str()), ("992S_PC", ""));
        working.set("SUSPENSION/RearAntiSwaySetting", "3").unwrap();
        assert!(setup_files::overwrite(&working).is_err());
        assert!(setup_files::save_as(&working, "mine", None).is_err(), "which track's folder?");
        working.track = "Spa".into();
        let saved = setup_files::save_as(&working, "mine", None).unwrap();
        assert_eq!(saved, temp.with_file_name("Settings").join("Spa").join("mine.svm"));
        assert_eq!(setup_files::load(&saved).unwrap().track, "Spa", "the track from the folder it is in");

        assert!(matches!(setup_files::load(&dir.path().join("x.vts")), Err(SetupFileError::Format(_))));
        assert!(matches!(setup_files::load(&dir.path().join("missing.ini")), Err(SetupFileError::Io(_))));
        let found = setup_files::files_with_extension(dir.path(), ".ini").unwrap();
        assert_eq!(found.len(), 3);
    }

    /// Every value of every sample, and the files after a round of changes, as the C# gives them.
    #[test]
    fn values_and_changed_files_are_the_csharp_ones() {
        let samples: [(&str, Vec<u8>, SetupFormat, &[(&str, &str)]); 8] = [
            ("ac", latin1(AC), SetupFormat::AcIni, &[("WING_1", "5"), ("CAR/MODEL", "other_car"), ("ARB_FRONT", "4.6e4")]),
            ("ac gt3", latin1(crate::setup::setup_file_reader::tests::AC_INI), SetupFormat::AcIni, &[("PRESSURE_LF", "27"), ("FUEL", "42")]),
            (
                "acc",
                ACC.as_bytes().to_vec(),
                SetupFormat::AccJson,
                &[
                    ("basicSetup.alignment.staticCamber[1]", "-3.25"),
                    ("basicSetup.tyres.tyreCompound", "1"),
                    ("carName", "caf\u{e9} <racer> & 'co'\t\\"),
                ],
            ),
            (
                "lmu",
                latin1(LMU),
                SetupFormat::LmuSvm,
                &[("GENERAL/Notes", "\"dry\""), ("FRONTLEFT/CamberSetting", "31"), ("SUSPENSION/FrontAntiSwaySetting", "6")],
            ),
            (
                "lmu gt3",
                latin1(crate::setup::setup_file_reader::tests::SVM),
                SetupFormat::LmuSvm,
                &[("REARLEFT/PressureSetting", "4"), ("CONTROLS/RearBrakeSetting", "12"), ("GENERAL/FuelSetting", "60")],
            ),
            ("rbr", latin1(RBR), SetupFormat::RbrLsp, &[("Drive/CenterSpeedMapVelocity_00", "12.50"), ("Drive/GearId0", "2")]),
            ("beamng", BEAMNG.as_bytes().to_vec(), SetupFormat::BeamNgPc, &[("vars.$camber_F", "-1.25"), ("parts.pickup_ABS", "pickup_ABS_race")]),
            ("ace", ACE.to_vec(), SetupFormat::AcEvoProto, &[("1.1[1]", "9000.5"), ("1.4.3", "38")]),
        ];
        let mut ours = Vec::new();
        for (name, data, format, changes) in samples {
            let mut f = parse_bytes(&data, format).unwrap();
            ours.push(format!("{name}: {} | car '{}' | {} values", f.game(), f.car, f.values().len()));
            for v in f.values() {
                let number = v.number().map_or("-".to_owned(), crate::setup::text::round_trip_f64);
                let param = v.param.map_or(String::new(), |p| format!(" -> {p} {}", v.axle));
                ours.push(format!("  {v} | {} {number}{param}", v.kind));
            }
            for (key, raw) in changes {
                f.set(key, raw).unwrap();
            }
            let hex: String = f.to_bytes().unwrap().iter().map(|b| format!("{b:02x}")).collect();
            ours.push(format!("  changed: {hex}"));
        }
        // Changing a number through its value: the shortest spelling that reads back the same.
        let mut f = parse_bytes(BEAMNG.as_bytes(), SetupFormat::BeamNgPc).unwrap();
        f.set_number("vars.$camber_F", -0.1 - 0.2).unwrap();
        f.set_number("vars.$tirepressure_F", 1e17).unwrap();
        ours.push(format!("  numbers: {} {}", f.get("vars.$camber_F").unwrap(), f.get("vars.$tirepressure_F").unwrap()));
        assert_lines(&ours, "setup files");
    }

    #[test]
    fn changes_are_checked_when_they_are_made() {
        let mut acc = parse_bytes(ACC.as_bytes(), SetupFormat::AccJson).unwrap();
        assert_eq!(acc.set("basicSetup.tyres.tyreCompound", "soft").unwrap_err().0, "basicSetup.tyres.tyreCompound: 'soft' is not a number.");
        assert_eq!(
            acc.set("basicSetup.tyres.tyreCompound", "1.5").unwrap_err().0,
            "basicSetup.tyres.tyreCompound: '1.5' must be a whole number (it is a step or a click)."
        );
        assert!(acc.set("basicSetup.tyres.tyreCompound", "Infinity").is_err());
        acc.set("basicSetup.alignment.staticCamber[1]", "-3").unwrap();
        acc.set("basicSetup.tyres.tyreCompound", "2.0").unwrap();
        let mut beam = parse_bytes(br#"{"on": true, "name": "x"}"#, SetupFormat::BeamNgPc).unwrap();
        assert_eq!(beam.set("on", "yes").unwrap_err().0, "on: 'yes' must be true or false.");
        beam.set("on", "false").unwrap();
        beam.set("name", "any \"text\" // at all\n").unwrap();
        assert_eq!(String::from_utf8(beam.to_bytes().unwrap()).unwrap(), r#"{"on": false, "name": "any \u0022text\u0022 // at all\n"}"#);
        let mut lmu = parse_bytes(&latin1(LMU), SetupFormat::LmuSvm).unwrap();
        assert_eq!(lmu.set("GENERAL/Notes", "a//b").unwrap_err().0, "GENERAL/Notes: 'a//b' has characters this file cannot hold.");
        assert!(lmu.set("GENERAL/Notes", "caf\u{e9}").is_err());
        let mut ace = parse_bytes(&[0x08, 0x05, 0x15, 0, 0, 0x80, 0x3f], SetupFormat::AcEvoProto).unwrap();
        assert_eq!(ace.set("1", "-1").unwrap_err().0, "1: '-1' cannot be negative.");
        ace.set("1", "200").unwrap();
        assert_eq!(ace.to_bytes().unwrap_err().0, "1: 200 does not fit in the 1 bytes the file has for it.");
        ace.reset();
        ace.set("1", "7").unwrap();
        ace.set("2", "2.5").unwrap();
        assert_eq!(ace.to_bytes().unwrap(), [0x08, 0x07, 0x15, 0, 0, 0x20, 0x40]);
        assert_eq!(ace.changes().len(), 2);
        assert_eq!(ace.of(SetupParam::Camber).count(), 0);
    }
}
