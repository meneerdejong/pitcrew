use super::*;
use crate::championship::{
    capture::tests::{fixture, race},
    RaceCapture,
};
use pitcrew_core::{championship::xml_service, models::RaceState};
use serde_json::Value;

#[test]
fn installed_car_and_proton_grid_round_trip_uses_current_field_and_real_skins() {
    let dir = tempfile::tempdir().unwrap();
    let game = dir.path().join("steamapps/common/assettocorsa");
    fs::create_dir_all(game.join("content/cars/my-car/skins/Red")).unwrap();
    fs::create_dir_all(game.join("content/cars/my-car/skins/Blue")).unwrap();
    fs::create_dir_all(game.join("content/cars/unpainted")).unwrap();
    let cm=dir.path().join("steamapps/compatdata/244210/pfx/drive_c/users/steamuser/AppData/Local/AcTools Content Manager");
    fs::create_dir_all(&cm).unwrap();
    let dest = preset_directory(Some(&[dir.path().to_owned()]));
    assert_eq!(dest, cm.join("Presets/Race Grids/PitCrew"));
    let profile = dir.path().join("Users/1");
    let season = fixture(&profile);
    let mut grid = GameGrid::default();
    grid.load(&profile);
    grid.scan(Some(game.clone()));
    assert_eq!(grid.cars.len(), 1);
    assert_eq!(grid.selected, "my-car");
    grid.save("assetto-corsa-ai.json", &grid.selected).unwrap();
    let mut restarted = GameGrid::default();
    restarted.load(&profile);
    assert_eq!(restarted.selected, "my-car");
    restarted.load(&dir.path().join("Users/2"));
    assert!(restarted.selected.is_empty());
    let (field, lang) = field(Some(&season), 20, 1, "nl");
    assert_eq!(lang, "en");
    assert_eq!(field.len(), season.state.drivers.len());
    let path = dest.join("PitCrew-en-my-car.cmpreset");
    export_ac(&game, "my-car", &field, &path).unwrap();
    let preset: Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
    assert_eq!(preset["ModeId"], "custom");
    assert_eq!(preset["SkinIds"], serde_json::json!(["Blue", "Red"]));
    assert!(preset["Names"].as_array().unwrap().iter().all(|n| season
        .state
        .drivers
        .iter()
        .any(|d| n == d.name())));
    fs::remove_dir_all(game.join("content/cars/my-car/skins")).unwrap();
    assert!(export_ac(&game, "my-car", &field, &path).is_err());
    assert_eq!(
        preset,
        serde_json::from_slice::<Value>(&fs::read(path).unwrap()).unwrap()
    );
    assert_eq!(super::field(None, 6, 3, "nl").0.len(), 6);
}

#[test]
fn ams2_export_honours_the_selected_directory_and_only_updates_after_a_classified_round() {
    let dir = tempfile::tempdir().unwrap();
    let profile = dir.path().join("Users/42");
    let dest = dir.path().join("chosen").join("CustomAIDrivers");
    let root = profile.join("Championship");
    let s = fixture(&profile);
    let mut grid = GameGrid::default();
    grid.load(&profile);
    assert!(grid.export_ams2(&s, &dest, true).is_err());
    assert!(!dest.exists());
    fs::create_dir_all(&dest).unwrap();
    let path = dest.join("GT3_Gen2.xml");
    fs::write(&path, "my roster").unwrap();
    grid.export_ams2(&s, &dest, false).unwrap();
    assert_eq!(xml_service::import(&path).unwrap().len(), 2);
    assert_eq!(
        fs::read_to_string(dest.join("GT3_Gen2.xml.pitcrew.bak")).unwrap(),
        "my roster"
    );
    let mut restored = GameGrid::default();
    restored.load(&profile);
    assert!(restored.refresh_export(&root, false).unwrap().is_none());
    let mut capture = RaceCapture::for_profile(profile.clone());
    capture
        .frame("AMS2", 42, &race(&s, "Hockenheim_GP", RaceState::Finished))
        .unwrap();
    capture.stop().unwrap();
    assert!(restored.refresh_export(&root, true).unwrap().is_none());
    assert!(restored.retry_export.is_some());
    assert!(restored.refresh_export(&root, false).unwrap().is_some());
    assert!(restored.refresh_export(&root, false).unwrap().is_none());
    assert_eq!(
        fs::read_to_string(dest.join("GT3_Gen2.xml.pitcrew.bak")).unwrap(),
        "my roster"
    );
}
