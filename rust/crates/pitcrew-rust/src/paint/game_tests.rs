use super::{
    game_bng,
    game_editor::{Editor, Selection},
    game_files as fx, game_install, Game,
};
use base64::{engine::general_purpose::STANDARD, Engine};
use pitcrew_services::game_server::paint_booth::CarEntry;
use serde_json::{json, Value};
use std::{
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
};
fn car() -> CarEntry {
    CarEntry {
        id: "racer".into(),
        folder: "racer".into(),
        name: "Racer".into(),
        available: true,
    }
}
fn dds() -> Vec<u8> {
    let mut b = vec![0; 136];
    b[..4].copy_from_slice(b"DDS ");
    b[4] = 124;
    b[12] = 4;
    b[16] = 4;
    b[84..88].copy_from_slice(b"DXT1");
    b
}
fn tga(v: u8) -> Vec<u8> {
    let mut b = vec![0u8; 22];
    b[2] = 2;
    b[12] = 1;
    b[14] = 1;
    b[16] = 32;
    b[18] = v;
    b
}
fn f(n: &str, b: &[u8]) -> Value {
    json!({"name":n,"b64":STANDARD.encode(b)})
}
fn ac_fixture(root: &Path) -> PathBuf {
    let dir = root.join("ac/content/cars/racer");
    fs::create_dir_all(dir.join("skins")).unwrap();
    fs::write(
        dir.join("racer.kn5"),
        include_bytes!(
            "../../../pitcrew-services/src/game_server/paint_booth/testdata/triangle.kn5"
        ),
    )
    .unwrap();
    root.join("ac")
}
#[test]
fn ams2_slots_with_the_same_livery_name_keep_separate_textures_on_update_and_undo() {
    let temp = tempfile::tempdir().unwrap();
    let game = temp.path().join("game");
    let profile = temp.path().join("profile");
    let dir = game.join("Vehicles/Textures/CustomLiveries/Overrides/racer");
    fs::create_dir_all(&dir).unwrap();
    let xml = dir.join("racer.xml");
    let install = |slot: u32, color: u8| {
        let mut pixels = dds();
        pixels[128] = color;
        let block = format!(
            r#"<LIVERY_OVERRIDE LIVERY="{slot}" NAME="my_livery"><TEXTURE NAME="BODY" PATH="my_livery\body.dds"/><PREVIEWIMAGE PATH="my_livery/preview.dds"/></LIVERY_OVERRIDE>"#
        );
        let data = json!({
            "slug":"my_livery", "liveryId":slot, "block":block,
            "files":[f("body.dds",&pixels), f("preview.dds",&pixels)]
        });
        let result = game_install::run(
            Game::Ams2,
            &profile,
            &game,
            &car(),
            None,
            &Value::Null,
            &data,
        )
        .unwrap();
        PathBuf::from(result["folder"].as_str().unwrap())
    };
    let first = install(51, 1);
    assert_eq!(first, dir.join("my_livery"));
    let original = fs::read_to_string(&xml).unwrap()
        .replace("my_livery\\body.dds", "My_Livery/BODY.DDS")
        .replace("my_livery/preview.dds", "MY_LIVERY\\preview.dds")
        .replace("</USER_OVERRIDES>", r#"<LIVERY_OVERRIDE LIVERY="67"><PREVIEWIMAGE PATH="My_Livery_52\preview.dds"/></LIVERY_OVERRIDE></USER_OVERRIDES>"#);
    fs::write(&xml, &original).unwrap();
    let foreign = dir.join("my_livery_52_2");
    fs::create_dir(&foreign).unwrap();
    fs::write(foreign.join("body.dds"), b"unrelated mod").unwrap();
    let second = install(52, 2);
    assert_eq!(second, dir.join("my_livery_52_3"));
    assert_eq!(
        fs::read(foreign.join("body.dds")).unwrap(),
        b"unrelated mod"
    );
    let installed = fs::read_to_string(&xml).unwrap();
    let doc = roxmltree::Document::parse(&installed).unwrap();
    let selected = doc
        .descendants()
        .find(|n| n.attribute("LIVERY") == Some("52"))
        .unwrap();
    assert_eq!(selected.attribute("NAME"), Some("my_livery"));
    assert!(installed.starts_with(original.split_once("</USER_OVERRIDES>").unwrap().0));
    let paths = selected
        .children()
        .filter_map(|n| n.attribute("PATH"))
        .map(|s| dir.join(s.replace('\\', "/")))
        .collect::<Vec<_>>();
    assert_eq!(paths, [second.join("body.dds"), second.join("preview.dds")]);
    let check = |folder: &Path, color| {
        for name in ["body.dds", "preview.dds"] {
            assert_eq!(fs::read(folder.join(name)).unwrap()[128], color);
        }
    };
    check(&first, 1);
    check(&second, 2);
    assert_eq!(install(52, 3), second);
    check(&first, 1);
    check(&second, 3);
    fx::undo(&profile).unwrap();
    check(&first, 1);
    check(&second, 2);
    assert_eq!(fs::read_to_string(&xml).unwrap(), installed);
    fx::undo(&profile).unwrap();
    check(&first, 1);
    assert!(!second.exists());
    assert_eq!(fs::read_to_string(&xml).unwrap(), original);
}

#[test]
fn catalog_and_gallery_browsing_keep_the_original_editable_car() {
    let dir = tempfile::tempdir().unwrap();
    let mut page = super::PaintPage::for_profile(dir.path().join("profile"), false);
    page.catalog_folder = ac_fixture(dir.path()).to_string_lossy().into_owned();
    page.cars = vec![car(), CarEntry { id: "another".to_string(), ..car() }];
    page.selected = Some(0);
    page.editor = Some(Editor::start(page.selected_car().unwrap()).unwrap());
    assert!(page.selected_is_open());
    let original = page.url().unwrap().to_owned();
    page.selected = Some(1);
    assert!(!page.selected_is_open());
    assert_eq!(page.url(), Some(original.as_str()));
    page.showroom = Some(super::workspace::Showroom::default());
    page.showroom.as_mut().unwrap().url = Some("reference".into());
    assert_eq!(page.url(), Some("reference"));
    page.showroom = None;
    page.selected = Some(0);
    assert!(page.selected_is_open());
    assert_eq!(page.url(), Some(original.as_str()));
    page.game = Game::BeamNg;
    assert!(!page.selected_is_open());
    page.game = Game::Assetto;
    page.catalog_folder.push_str("-other-root");
    assert!(!page.selected_is_open());
}

fn api(
    port: u16,
    method: &str,
    route: &str,
    origin: &str,
    key: &str,
    body: &[u8],
) -> (String, Vec<u8>) {
    let mut s = std::net::TcpStream::connect(("127.0.0.1", port)).unwrap();
    let host = format!("127.0.0.1:{port}");
    let origin = if origin == "local" {
        format!("http://{host}")
    } else {
        origin.into()
    };
    write!(s,"{method} {route} HTTP/1.1\r\nHost: {host}\r\nOrigin: {origin}\r\nContent-Type: application/json\r\nX-PitCrew-Paint: {key}\r\nContent-Length: {}\r\n\r\n",body.len()).unwrap();
    s.write_all(body).unwrap();
    let mut b = vec![];
    s.read_to_end(&mut b).unwrap();
    let pos = b.windows(4).position(|w| w == b"\r\n\r\n").unwrap();
    (
        String::from_utf8_lossy(&b[..pos])
            .lines()
            .next()
            .unwrap()
            .into(),
        b[pos + 4..].to_vec(),
    )
}
#[test]
fn editor_serves_selected_ac_car_and_only_installs_a_same_profile_paint_request() {
    let temp = tempfile::tempdir().unwrap();
    let root = ac_fixture(temp.path());
    let profile = temp.path().join("Users/1/PaintBooth");
    let selection = || Selection {
        review: false,
        game: Game::Assetto,
        car: car(),
        folder: root.clone(),
        profile: profile.clone(),
        user: None,
    };
    let e = Editor::start(selection()).unwrap();
    let url = url::Url::parse(&e.url).unwrap();
    let port = url.port().unwrap();
    let key = url.fragment().unwrap().strip_prefix("editor=").unwrap();
    let get = |path| api(port, "GET", path, "local", "", &[]);
    let (_, bytes) = get("/api/ac/car/racer.glb");
    assert_eq!(&bytes[..4], b"glTF");
    assert!(get("/share.js").1.len() > 100);
    let response: Value = serde_json::from_slice(&get("/api/ac/car/racer/info").1).unwrap();
    assert_eq!(response["id"], "racer");
    let body = serde_json::to_vec(
        &json!({"skin":"owned","skinName":"My own","files":[f("paint.dds",&dds())]}),
    )
    .unwrap();
    let route = "/api/ac/car/racer/install";
    assert!(
        api(port, "POST", route, "http://foreign.invalid", key, &body)
            .0
            .contains("403")
    );
    assert!(api(port, "POST", route, "local", "", &body)
        .0
        .contains("403"));
    let target = root.join("content/cars/racer/skins/owned");
    assert!(!target.exists());
    assert!(api(port, "POST", route, "local", key, &body)
        .0
        .contains("200"));
    assert_eq!(fs::read(target.join("paint.dds")).unwrap(), dds());
    assert_eq!(
        serde_json::from_slice::<Value>(&fs::read(target.join("ui_skin.json")).unwrap()).unwrap()
            ["skinname"],
        "My own"
    );
    drop(e);
    let reopened = Editor::start(selection()).unwrap();
    assert!(reopened.url.contains(&format!(":{port}/")));
    assert!(api(port, "POST", route, "local", key, &body)
        .0
        .contains("403"));
    drop(reopened);
    fs::write(target.join("paint.dds"), "manual change").unwrap();
    assert!(fx::undo(&profile).is_err());
    fs::write(target.join("paint.dds"), dds()).unwrap();
    fx::undo(&profile).unwrap();
    assert!(!target.join("paint.dds").exists());
    // Undo of a fresh install must permit reinstall into its empty skin folder.
    assert!(game_install::run(
        Game::Assetto,
        &profile,
        &root,
        &car(),
        None,
        &Value::Null,
        &serde_json::from_slice(&body).unwrap()
    )
    .is_ok());
}
#[test]
fn lmu_templates_and_ams2_slot_replace_only_selected_files_and_roll_back_on_bad_input() {
    let t = tempfile::tempdir().unwrap();
    let g = t.path().join("game");
    let p = t.path().join("profile");
    let tpl = g.join("Support/LiveryTemplates");
    fs::create_dir_all(&tpl).unwrap();
    fs::write(tpl.join("Template_SilverArrow.psd"), b"8BPS").unwrap();
    let list = game_install::lmu_cars(&g).unwrap();
    assert_eq!(list[0].name, "Silver Arrow");
    let orig = g.join("UserData/Liveries/customskin.tga");
    fs::create_dir_all(orig.parent().unwrap()).unwrap();
    fs::write(&orig, tga(1)).unwrap();
    let body = json!({"files":[f("customskin.tga",&tga(2)),f("customskin_region.tga",&tga(3))]});
    game_install::run(Game::Lmu, &p, &g, &list[0], None, &Value::Null, &body).unwrap();
    assert_eq!(fs::read(&orig).unwrap(), tga(2));
    assert_eq!(
        fs::read(orig.with_extension("tga.paintbooth-backup")).unwrap(),
        tga(1)
    );
    fx::undo(&p).unwrap();
    assert_eq!(fs::read(&orig).unwrap(), tga(1));
    let dir = g.join("Vehicles/Textures/CustomLiveries/Overrides/racer");
    fs::create_dir_all(&dir).unwrap();
    let original="<USER_OVERRIDES><!-- previous slot --><LIVERY_OVERRIDE LIVERY=\"2\" NAME=\"original\"/><LIVERY_OVERRIDE LIVERY=\"3\" NAME=\"other\"/></USER_OVERRIDES>";
    let xml = dir.join("racer.xml");
    fs::write(&xml, original).unwrap();
    let mut b = json!({"slug":"new_skin","liveryId":2,"block":r#"<LIVERY_OVERRIDE LIVERY="2" NAME="new"><TEXTURE NAME="BODY" PATH="new_skin\paint.dds"/></LIVERY_OVERRIDE>"#,"files":[f("paint.dds",&dds())]});
    game_install::run(Game::Ams2, &p, &g, &car(), None, &Value::Null, &b).unwrap();
    let edited = fs::read_to_string(&xml).unwrap();
    assert!(
        edited.contains("previous slot")
            && edited.contains("other")
            && !edited.contains("original")
    );
    assert_eq!(
        fs::read_to_string(dir.join("racer.xml.bak-liverypaint")).unwrap(),
        original
    );
    b["block"] = json!(
        r#"<LIVERY_OVERRIDE LIVERY="2"><TEXTURE NAME="BODY" PATH="../foreign.dds"/></LIVERY_OVERRIDE>"#
    );
    assert!(game_install::run(Game::Ams2, &p, &g, &car(), None, &Value::Null, &b).is_err());
    assert_eq!(fs::read_to_string(&xml).unwrap(), edited);
    fx::undo(&p).unwrap();
    assert_eq!(fs::read_to_string(&xml).unwrap(), original);
}
fn bng_fixture(root: &Path) {
    use zip::write::SimpleFileOptions;
    let dir = root.join("content/vehicles");
    fs::create_dir_all(&dir).unwrap();
    let mut z = zip::ZipWriter::new(fs::File::create(dir.join("racer.zip")).unwrap());
    for (n, b) in [
        ("info.json", r#"{"Name":"Arrow","Brand":"Factory"}"#),
        (
            "skin.materials.json",
            r#"{"body.skin.stripes":{"Stages":[{"baseColorMap":"vehicles/racer/body_skin.dds","baseColorMapUseUV":0,"colorPaletteMap":"old"}]}}"#,
        ),
        ("racer.dae", include_str!("game_bng/fixture.dae")),
    ] {
        z.start_file(format!("vehicles/racer/{n}"), SimpleFileOptions::default())
            .unwrap();
        z.write_all(b.as_bytes()).unwrap();
    }
    z.finish().unwrap();
}
#[test]
fn beamng_uses_the_cars_body_uv_and_installs_a_recognisable_three_member_mod() {
    let t = tempfile::tempdir().unwrap();
    let root = t.path().join("game");
    let user = t.path().join("current");
    fs::create_dir(&user).unwrap();
    let profile = t.path().join("profile");
    bng_fixture(&root);
    let car = game_bng::cars(&root).unwrap().pop().unwrap();
    assert_eq!(car.name, "Factory Arrow");
    let (glb, info) = game_bng::model(&root, &car, None).unwrap();
    assert_eq!(&glb[..4], b"glTF");
    assert_eq!(info["texture"]["name"], "body");
    assert_eq!(info["template"], "stripes");
    let request = json!({"skin":"night","skinName":"Night","uvSet":1,"material":"body","files":[f("skin.dds",&dds())]});
    game_install::run(
        Game::BeamNg,
        &profile,
        &root,
        &car,
        Some(&user),
        &info,
        &request,
    )
    .unwrap();
    let path = user.join("mods/paintbooth_racer_night.zip");
    let original = fs::read(&path).unwrap();
    let mut z = zip::ZipArchive::new(std::io::Cursor::new(&original)).unwrap();
    assert_eq!(z.len(), 3);
    let mut material = String::new();
    z.by_name("vehicles/racer/paintbooth_night/skin.materials.json")
        .unwrap()
        .read_to_string(&mut material)
        .unwrap();
    assert!(
        material.contains("baseColorMapUseUV")
            && material.contains("racer_skin_night.color.dds")
            && !material.contains("colorPaletteMap")
    );
    drop(z);
    game_install::run(
        Game::BeamNg,
        &profile,
        &root,
        &car,
        Some(&user),
        &info,
        &request,
    )
    .unwrap();
    fx::undo(&profile).unwrap();
    assert_eq!(fs::read(&path).unwrap(), original);
    fs::write(&path, "a different mod").unwrap();
    assert!(game_install::run(
        Game::BeamNg,
        &profile,
        &root,
        &car,
        Some(&user),
        &info,
        &request
    )
    .is_err());
    assert_eq!(fs::read_to_string(path).unwrap(), "a different mod");
}
#[cfg(unix)]
#[test]
fn linked_destination_does_not_redirect_a_game_install() {
    let t = tempfile::tempdir().unwrap();
    let g = ac_fixture(t.path());
    let outside = t.path().join("outside");
    fs::create_dir(&outside).unwrap();
    std::os::unix::fs::symlink(&outside, g.join("content/cars/racer/skins/night")).unwrap();
    let data = json!({"skin":"night","files":[f("body.dds",&dds())]});
    assert!(game_install::run(
        Game::Assetto,
        &t.path().join("p"),
        &g,
        &car(),
        None,
        &Value::Null,
        &data
    )
    .is_err());
    assert_eq!(fs::read_dir(outside).unwrap().count(), 0);
}

/// Optional real WebGL smoke, using Chromium and Playwright installed on the test host.
/// Every game file, account folder and exported texture stays inside this temporary directory.
#[test]
#[ignore = "uses a local Chromium installation and Playwright"]
fn browser_installs_four_games_from_the_original_editor() {
    use std::process::Command;
    let temp = tempfile::tempdir().unwrap();
    let folder = temp.path().join("game");
    let user = temp.path().join("beam-user");
    fs::create_dir(&user).unwrap();
    let ac = ac_fixture(temp.path());
    bng_fixture(&folder);
    let templates = folder.join("Support/LiveryTemplates");
    fs::create_dir_all(&templates).unwrap();
    // A valid 32x32, three-channel, flat RGB PSD. The native template reader handles the same header as layered cars.
    let mut psd = b"8BPS\0\x01\0\0\0\0\0\0\0\x03".to_vec();
    psd.extend(32u32.to_be_bytes());
    psd.extend(32u32.to_be_bytes());
    psd.extend(8u16.to_be_bytes());
    psd.extend(3u16.to_be_bytes());
    psd.extend([0; 14]);
    psd.extend(vec![100; 3 * 32 * 32]);
    fs::write(templates.join("Template_Racer.psd"), psd).unwrap();
    let lmu = game_install::lmu_cars(&folder).unwrap().remove(0);
    let ams = folder.join("Pakfiles/Vehicles");
    fs::create_dir_all(&ams).unwrap();
    fs::create_dir_all(folder.join("Vehicles/Textures/CustomLiveries/Overrides/racer")).unwrap();
    let synthetic = b"fixture";
    let profile = temp.path().join("ams2-profile");
    fs::create_dir(&profile).unwrap();
    fs::write(
        profile.join("keys.json"),
        serde_json::to_vec(&json!({"keys":[synthetic]})).unwrap(),
    )
    .unwrap();
    let meb = include_bytes!(
        "../../../pitcrew-services/src/game_server/paint_booth/testdata/triangle.meb"
    );
    super::game_ams2::bff_fixture(&ams.join("racer.bff"),&[("body_loda.meb",meb.to_vec()),("racer.rcf",br#"<root><BASELIVERY NAME="Gloss"/><REPLACE NAME="BODY" TEXTURE="body.dds"/></root>"#.to_vec())],synthetic);
    super::game_ams2::bff_fixture(
        &ams.join("racer_livery.bff"),
        &[("body.dds", dds())],
        synthetic,
    );
    for (game, id, dir, entry) in [
        (Game::Assetto, "ac", &ac, car()),
        (Game::Ams2, "ams2", &folder, car()),
        (Game::BeamNg, "beamng", &folder, car()),
        (Game::Lmu, "lmu", &folder, lmu),
    ] {
        let profile = if game == Game::Ams2 {
            profile.clone()
        } else {
            temp.path().join(format!("{id}-profile"))
        };
        let editor = Editor::start(Selection {
            review: true,
            game,
            car: entry,
            folder: dir.clone(),
            profile: profile.clone(),
            user: Some(user.clone()),
        })
        .unwrap();
        let embedded = std::env::var("PITCREW_PAINT_EMBEDDED").as_deref() == Ok("1");
        let target = if embedded { editor.embedded_url() } else { &editor.url };
        let log = Command::new("node")
            .args(["-e", include_str!("game_browser_test.cjs")])
            .env("PITCREW_PAINT_FIXTURE_URL", target)
            .env("PITCREW_PAINT_GAME", id)
            .env("PITCREW_PAINT_PACKAGE", temp.path().join("export"))
            .output()
            .unwrap();
        assert!(
            log.status.success(),
            "{id}: {}",
            String::from_utf8_lossy(&log.stderr)
        );
        println!("{}", String::from_utf8_lossy(&log.stdout));
        if game == Game::Assetto {
            if embedded {
                let draft = editor.take_draft().expect("The desktop gets the reviewed draft");
                assert!(editor.take_draft().is_none());
                assert_eq!(draft.car_id, "racer");
                assert_eq!(draft.game, "ac");
                let mut package = zip::ZipArchive::new(fs::File::open(draft.file.path()).unwrap()).unwrap();
                assert_eq!(package.len(), 3);
                assert!(package.by_name("mesh.glb").is_err());
                let meta: Value = serde_json::from_reader(package.by_name("manifest.json").unwrap()).unwrap();
                assert_eq!(meta["title"], "Review only");
                assert_eq!(meta["is_public"], false);
            } else {
                assert!(editor.take_draft().is_none());
            }
            for (file, has_model) in [("export.zip", false), ("export-model.zip", true)] {
                let mut package = zip::ZipArchive::new(fs::File::open(temp.path().join(file)).unwrap()).unwrap();
                assert_eq!(package.len(), if has_model { 4 } else { 3 });
                let manifest: Value = serde_json::from_reader(package.by_name("manifest.json").unwrap()).unwrap();
                assert_eq!(manifest["title"], "Test skin");
                assert_eq!(manifest["game"], "ac");
                assert!(package.by_name("project.json").unwrap().size() > 0);
                assert!(package.by_name("thumb.png").unwrap().size() > 0);
                if has_model {
                    let mut header = [0; 4];
                    package.by_name("mesh.glb").unwrap().read_exact(&mut header).unwrap();
                    assert_eq!(&header, b"glTF");
                } else {
                    assert!(package.by_name("mesh.glb").is_err());
                }
            }
        }
        assert!(profile.join("Backups/last").is_file());
        drop(editor);
        fx::undo(&profile).unwrap();
        if game == Game::Lmu {
            assert!(!dir.join("UserData/Liveries/customskin.tga").exists());
            assert!(!dir.join("UserData/Liveries/customskin_region.tga").exists());
        }
    }
}

/// Check the shipped viewer, including the bundled editor's UV-template action.
#[test]
#[ignore = "uses a local Chromium installation and Playwright"]
fn browser_shows_the_reference_without_exporting_textures_or_uv_layout() {
    let dir = tempfile::tempdir().unwrap();
    let demo = super::Painter::demo("en", dir.path()).unwrap();
    let result = std::process::Command::new("node")
        .args(["-e", include_str!("reference_browser_test.cjs")])
        .env("PITCREW_PAINT_FIXTURE_URL", demo.url())
        .output()
        .unwrap();
    assert!(result.status.success(), "{}", String::from_utf8_lossy(&result.stderr));
}

/// Integration probe for an explicitly selected local game installation. All conversion
/// caches and editor settings go to a temporary directory, never to the install.
#[test]
#[ignore = "reads an installed game using PITCREW_PAINT_READ_GAME and PITCREW_PAINT_READ_ROOT"]
fn inspect_local_game_without_starting_or_changing_it() {
    use pitcrew_services::game_server::paint_booth::{
        ac_library::AcLibrary, ams2_library::Ams2Library, host::PaintBoothHost,
    };
    let game = std::env::var("PITCREW_PAINT_READ_GAME").unwrap();
    let root = PathBuf::from(std::env::var_os("PITCREW_PAINT_READ_ROOT").unwrap());
    assert!(root.is_absolute() && root.is_dir());
    let tmp = tempfile::tempdir().unwrap();
    let profile = tmp.path();
    let host = PaintBoothHost::new(profile.to_string_lossy().to_string());
    let root_s = root.to_str().unwrap();
    let target = std::env::var("PITCREW_PAINT_READ_CAR").unwrap_or_default();
    let names = match game.as_str() {
        "ac" => AcLibrary::new(host).list_cars(root_s).unwrap(),
        "ams2" => Ams2Library::new(host).list_cars(root_s).unwrap(),
        "beamng" => game_bng::cars(&root).unwrap(),
        "lmu" => game_install::lmu_cars(&root).unwrap(),
        _ => panic!("Unknown game"),
    };
    let selected = names
        .iter()
        .filter(|car| car.available)
        .find(|car| target.is_empty() || car.id == target)
        .expect("Selected car not in the local library");
    match game.as_str() {
        "lmu" => {
            let mut psd = fs::File::open(
                fx::child(
                    &root,
                    &Path::new("Support/LiveryTemplates").join(&selected.folder),
                )
                .unwrap(),
            )
            .unwrap();
            let mut header = [0; 26];
            psd.read_exact(&mut header).unwrap();
            assert_eq!(&header[..4], b"8BPS");
            assert!(
                u32::from_be_bytes(header[14..18].try_into().unwrap()) > 0
                    && u32::from_be_bytes(header[18..22].try_into().unwrap()) > 0
            );
        }
        "beamng" => {
            let (glb, info) = game_bng::model(&root, selected, None).unwrap();
            assert_eq!(&glb[..4], b"glTF");
            assert!(info["texture"]["name"].as_str().is_some());
        }
        "ams2" => {
            let keys = PathBuf::from(
                std::env::var_os("PITCREW_PAINT_READ_KEYS")
                    .expect("Set the path to the permitted local game-asset key file"),
            );
            super::game_ams2::select_keys(profile, &keys).unwrap();
            let (file, info) = super::game_ams2::model(profile, &root, selected).unwrap();
            assert!(file.starts_with(profile));
            assert!(fs::metadata(file).unwrap().len() > 1024);
            let slot = info["liverySlots"]
                .as_array()
                .and_then(|rows| rows.iter().find(|r| r["texture"].is_string()))
                .expect("No livery slots on selected car");
            let texture = super::game_ams2::texture(
                profile,
                &root,
                selected,
                &info,
                &format!("/livery/{}", slot["id"].as_i64().unwrap()),
            )
            .unwrap();
            assert!(texture.starts_with(b"DDS "));
        }
        "ac" => {
            let (file, info) =
                AcLibrary::new(PaintBoothHost::new(profile.to_string_lossy().to_string()))
                    .build_car(root_s, &selected.id, None)
                    .unwrap();
            assert!(Path::new(&file).starts_with(profile));
            assert!(fs::metadata(file).unwrap().len() > 1024);
            assert!(info.get("texture").is_some());
        }
        _ => unreachable!(),
    }
    println!(
        "{} library: {} vehicles, read {}",
        game,
        names.len(),
        selected.name
    );
}
