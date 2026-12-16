use std::{fs, path::{Path, PathBuf}};
use serde_json::{json, Value};
use super::{
    ac_kn5::Kn5File, ac_library::AcLibrary, ams2_library::Ams2Library,
    ams2_meb, host::PaintBoothHost, CarEntry,
};

fn reference() -> Value {
    serde_json::from_str(include_str!("testdata/reference.json")).unwrap()
}

fn digest(bytes: &[u8]) -> String {
    let digest = ring::digest::digest(&ring::digest::SHA256, bytes);
    digest.as_ref().iter().map(|b| format!("{b:02x}")).collect()
}

fn catalog(cars: Vec<CarEntry>) -> Value {
    Value::Array(cars.into_iter().map(|car| json!({
        "Name": car.name, "Id": car.id, "Folder": car.folder, "Available": car.available
    })).collect())
}

struct Temp(PathBuf);

impl Temp {
    fn new() -> Self {
        use ring::rand::{SecureRandom, SystemRandom};
        let mut bytes = [0;16];
        SystemRandom::new().fill(&mut bytes).unwrap();
        let name: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
        let path = std::env::temp_dir().join(format!("pitcrew-paint-{name}"));
        fs::create_dir(&path).unwrap();
        Self(path)
    }

    fn path(&self) -> &str { self.0.to_str().unwrap() }

    fn library_host(&self) -> PaintBoothHost {
        PaintBoothHost::isolated(self.0.join("cache").to_str().unwrap())
    }
}

impl Drop for Temp {
    fn drop(&mut self) { let _ = fs::remove_dir_all(&self.0); }
}

#[test]
fn ac_library_matches_csharp_model_metadata_and_glb_bytes() {
    let temp = Temp::new();
    let car = temp.0.join("content/cars/Demo");
    fs::create_dir_all(car.join("skins/01")).unwrap();
    fs::create_dir(car.join("ui")).unwrap();
    fs::write(car.join("ui/ui_car.json"),r#"{"name":"Demo Racer"}"#).unwrap();
    fs::write(car.join("body.kn5"),include_bytes!("testdata/triangle.kn5")).unwrap();
    let ac = AcLibrary::new(temp.library_host());
    let expected = reference();
    assert_eq!(catalog(ac.list_cars(temp.path()).unwrap()), expected["acCars"]);
    ac.set_ac_dir(temp.path()).unwrap();
    assert_eq!(ac.find_ac_dir().as_deref(), Some(temp.path()));
    let (path, mut info) = ac.build_car(temp.path(), "demo", None).unwrap();
    let (second_path, second_info) = ac.build_car(temp.path(), "demo", None).unwrap();
    assert_eq!(second_path, path);
    assert_eq!(second_info, info);
    info.remove("sig");
    assert_eq!(serde_json::from_str::<Value>(&info.to_json_string()).unwrap(), expected["acInfo"]);
    assert_eq!(digest(&fs::read(&path).unwrap()), expected["acGlb"]);
    let tex = ac.default_texture(temp.path(), "demo", "body.dds", None).unwrap().unwrap();
    assert_eq!(&tex[..4], b"DDS ");
    fs::write(car.join("skins/01/body.dds"), b"custom").unwrap();
    assert_eq!(ac.default_texture(temp.path(), "demo", "body.dds", None).unwrap().as_deref(), Some(&b"custom"[..]));
    assert_eq!(ac.default_texture(temp.path(), "demo", "../body.dds", None).unwrap_err().code, "BAD_REQUEST");
    let (skin, preview) = ac.preview_of(temp.path(), "demo").unwrap().unwrap();
    assert_eq!(skin,"01");
    assert_eq!(Path::new(&preview), car.join("skins/01/preview.jpg"));
}

#[test]
fn ams2_library_matches_csharp_aliases_and_override_slots() {
    let temp = Temp::new();
    let models = temp.0.join("Pakfiles/Vehicles");
    let overrides = temp.0.join("Vehicles/Textures/CustomLiveries/Overrides/BMW_M1_PROCAR");
    fs::create_dir_all(&models).unwrap();
    fs::write(models.join("Bmw_M1.bff"), []).unwrap();
    fs::create_dir_all(&overrides).unwrap();
    let expected = reference();
    fs::write(overrides.join("BMW_M1_PROCAR.xml"), expected["xml"].as_str().unwrap()).unwrap();
    let library = Ams2Library::new(temp.library_host());
    library.set_ams2_dir(temp.path()).unwrap();
    assert_eq!(library.find_ams2_dir().as_deref(), Some(temp.path()));
    assert_eq!(catalog(library.list_cars(temp.path()).unwrap()), expected["amsCars"]);
    let slots: Vec<Value> = library.get_overrides(temp.path(), "bmw_m1_procar").unwrap()
        .iter().map(|slot| serde_json::from_str(&slot.to_json_string()).unwrap()).collect();
    assert_eq!(Value::Array(slots), expected["overrides"]);
    assert!(library.get_overrides(temp.path(), "unknown").unwrap().is_empty());
}

#[test]
fn ams2_mesh_matches_csharp_uv_selection_and_glb_bytes() {
    let mesh = ams2_meb::parse(include_bytes!("testdata/triangle.meb"),"triangle.meb").unwrap();
    let ranks = ams2_meb::rank_livery_uvs(&mesh).unwrap();
    let expected = reference();
    let rank = &expected["ranks"][0];
    assert_eq!(ranks.len(), 1);
    assert_eq!(i64::from(ranks[0].sidx), rank["Sidx"].as_i64().unwrap());
    assert_eq!(ranks[0].frac, rank["Frac"].as_f64().unwrap());
    assert_eq!(ranks[0].area, rank["Area"].as_f64().unwrap());
    let glb = ams2_meb::build_glb(&[("body".into(),mesh)], &[2]).unwrap();
    assert_eq!(digest(&glb), expected["amsGlb"]);
}

#[test]
fn incomplete_models_return_an_error() {
    let kn5 = include_bytes!("testdata/triangle.kn5");
    assert_eq!(Kn5File::from_bytes(kn5[..14].to_vec(), "car.kn5").unwrap_err().code, "BAD_KN5");
    let mut old = kn5.to_vec();
    old[6..10].copy_from_slice(&5i32.to_le_bytes());
    assert_eq!(Kn5File::from_bytes(old, "car.kn5").unwrap_err().code, "KN5_VERSION");
    for length in [0,4,34,81] {
        assert!(ams2_meb::parse(&include_bytes!("testdata/triangle.meb")[..length], "body.meb").is_err());
    }
}
