use super::{
    game_files::{self as fsx, err, Changes, Result},
    Game,
};
use pitcrew_services::game_server::paint_booth::CarEntry;
use serde_json::{json, Value};
use std::{
    fs,
    path::{Path, PathBuf},
};

pub fn run(
    game: Game,
    profile: &Path,
    install: &Path,
    car: &CarEntry,
    user: Option<&Path>,
    info: &Value,
    data: &Value,
) -> Result<Value> {
    let anchor = if game == Game::BeamNg {
        user.ok_or("Choose the BeamNG.drive user folder")?
    } else {
        install
    };
    install_files(profile, anchor, |root| match game {
        Game::Assetto => ac(root, car, data),
        Game::Ams2 => ams2(root, car, info, data),
        Game::BeamNg => super::game_bng::install(root, install, car, data),
        Game::Lmu => lmu(root, fsx::files(data, 2, &["tga"])?),
    })
}
fn install_files(
    profile: &Path,
    anchor: &Path,
    prepare: impl FnOnce(&Path) -> Result<Changes>,
) -> Result<Value> {
    let mut names = vec![];
    let backup = fsx::apply(profile, anchor, |root| {
        let changes = prepare(root)?;
        names = changes
            .iter()
            .map(|(p, _)| p.display().to_string())
            .collect();
        Ok(changes)
    })?;
    let directory = names
        .first()
        .and_then(|p| Path::new(p).parent())
        .map(|p| anchor.join(p))
        .unwrap_or_else(|| anchor.into());
    Ok(
        json!({"ok":true,"folder":directory,"files":names,"backup":backup,"message":format!("{} · {}",directory.display(),names.join(", "))}),
    )
}
fn ac(root: &Path, car: &CarEntry, data: &Value) -> Result<Changes> {
    let name = data["skin"]
        .as_str()
        .filter(|n| fsx::slug(n, 60, false) && fsx::leaf(n))
        .ok_or("Invalid AC skin name")?;
    let files = fsx::files(data, 12, &["dds", "png", "jpg"])?;
    if !fsx::leaf(&car.folder) {
        return Err("Invalid car".into());
    }
    let car_dir = PathBuf::from("content/cars").join(&car.folder);
    if !fsx::child(root, &car_dir)?.is_dir() {
        return Err("The selected car is no longer installed".into());
    }
    let dir = car_dir.join("skins").join(name);
    let marker = dir.join(".paintbooth");
    if fsx::child(root, &dir)?.exists() && !fsx::child(root, &marker)?.is_file() {
        return Err(format!("An existing skin already uses {name}"));
    }
    let mut changes: Changes = files.into_iter().map(|(n, b)| (dir.join(n), b)).collect();
    changes.push((marker, b"made by PaintBooth".to_vec()));
    changes.push((dir.join("ui_skin.json"),serde_json::to_vec_pretty(&json!({"skinname":data["skinName"].as_str().unwrap_or(name),
        "drivername":data["driverName"].as_str().unwrap_or(""),"country":"","team":data["team"].as_str().unwrap_or(""),"number":data["number"].as_str().unwrap_or(""),"priority":1})).map_err(err)?));
    Ok(changes)
}
pub(super) fn lmu_pair(
    profile: &Path,
    game: &Path,
    files: Vec<(String, Vec<u8>)>,
) -> Result<Value> {
    install_files(profile, game, |root| lmu(root, files))
}
fn lmu(root: &Path, files: Vec<(String, Vec<u8>)>) -> Result<Changes> {
    let mut changes = vec![];
    for (n, b) in files {
        if n != "customskin.tga" && n != "customskin_region.tga" {
            return Err("Invalid LMU showroom texture name".into());
        }
        let p = PathBuf::from("UserData/Liveries").join(&n);
        let backup = p.with_file_name(format!("{n}.paintbooth-backup"));
        let path = fsx::child(root, &p)?;
        if path.is_file() && !fsx::child(root, &backup)?.exists() {
            changes.push((backup, fsx::read_bounded(&path, 384 << 20)?));
        }
        changes.push((p, b));
    }
    Ok(changes)
}

// The livery name is not unique. AMS2 compares paths case-insensitively,
// including when its Windows version runs on a case-sensitive Linux volume.
fn ams2_folder(
    dir: &Path,
    overrides: roxmltree::Node<'_, '_>,
    selected: Option<roxmltree::Node<'_, '_>>,
    slug: &str,
    slot: u64,
) -> Result<String> {
    use std::collections::HashSet;
    let mut reserved = HashSet::new();
    let mut own = HashSet::new();
    for row in overrides.children().filter(|n| n.is_element()) {
        let folders = if Some(row) == selected {
            &mut own
        } else {
            &mut reserved
        };
        for path in row.descendants().filter_map(|n| n.attribute("PATH")) {
            if let Some(name) = path.split(['\\', '/']).find(|s| !s.is_empty() && *s != ".") {
                folders.insert(name.to_ascii_lowercase());
            }
        }
    }
    // A folder without a matching XML reference may belong to another mod.
    if dir.is_dir() {
        for entry in fs::read_dir(dir).map_err(err)? {
            let name = entry
                .map_err(err)?
                .file_name()
                .to_string_lossy()
                .to_ascii_lowercase();
            if !own.contains(&name) {
                reserved.insert(name);
            }
        }
    }
    // Prefer updating our previous allocation even if another slot was removed.
    let mut free = None;
    for i in 0..=reserved.len() + own.len() {
        let folder = match i {
            0 => slug.to_owned(),
            1 => format!("{slug}_{slot}"),
            _ => format!("{slug}_{slot}_{i}"),
        };
        if !reserved.contains(&folder) {
            if own.is_empty() || own.contains(&folder) {
                return Ok(folder);
            }
            free.get_or_insert(folder);
        }
    }
    free.ok_or_else(|| "No available AMS2 livery folder".into())
}

fn ams2(root: &Path, car: &CarEntry, info: &Value, data: &Value) -> Result<Changes> {
    let slug = data["slug"]
        .as_str()
        .filter(|x| fsx::slug(x, 60, true) && fsx::leaf(x))
        .ok_or("Invalid AMS2 livery folder")?;
    let slot = data["liveryId"]
        .as_u64()
        .or_else(|| data["liveryId"].as_str()?.parse().ok())
        .filter(|n| *n <= 9999)
        .ok_or("Invalid AMS2 slot")?;
    let block = data["block"]
        .as_str()
        .filter(|b| b.len() < 64 * 1024)
        .ok_or("Missing livery XML")?;
    let supplied = roxmltree::Document::parse(block).map_err(err)?;
    let node = supplied.root_element();
    if node.tag_name().name() != "LIVERY_OVERRIDE"
        || node.attribute("LIVERY").and_then(|s| s.parse::<u64>().ok()) != Some(slot)
    {
        return Err("Invalid livery XML".into());
    }
    let files = fsx::files(data, 24, &["dds"])?;
    for tag in node.children().filter(|n| n.is_element()) {
        if !matches!(tag.tag_name().name(), "TEXTURE" | "PREVIEWIMAGE")
            || tag.children().any(|n| n.is_element())
        {
            return Err("Invalid livery XML element".into());
        }
        let attr = tag.attribute("PATH").unwrap_or("").replace('\\', "/");
        if !files.iter().any(|(n, _)| attr == format!("{slug}/{n}")) {
            return Err("Texture not supplied for this livery".into());
        }
    }
    if !fsx::leaf(&car.folder) {
        return Err("Invalid AMS2 model".into());
    }
    let dir = PathBuf::from("Vehicles/Textures/CustomLiveries/Overrides").join(&car.folder);
    let default = format!("{}.xml", car.folder);
    let name = info["overridesFile"]
        .as_str()
        .and_then(|p| p.rsplit(['\\', '/']).next())
        .filter(|s| fsx::leaf(s) && s.to_lowercase().ends_with(".xml"))
        .unwrap_or(&default);
    let rel = dir.join(name);
    let path = fsx::child(root, &rel)?;
    let mut backup = None;
    let mut text = if path.exists() {
        let old = fsx::read_bounded(&path, 8 << 20)?;
        let text = String::from_utf8(old.clone()).map_err(err)?;
        backup = Some((dir.join(format!("{name}.bak-liverypaint")), old));
        text
    } else {
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<USER_OVERRIDES>\n</USER_OVERRIDES>\n".into()
    };
    let existing = roxmltree::Document::parse(text.trim_start_matches('\u{feff}')).map_err(err)?;
    let root_node = existing.root_element();
    if !root_node.has_tag_name("USER_OVERRIDES") {
        return Err("Invalid AMS2 overrides XML".into());
    }
    let bom = text.len() - text.trim_start_matches('\u{feff}').len();
    let matched = root_node.children().find(|n| {
        n.has_tag_name("LIVERY_OVERRIDE")
            && n.attribute("LIVERY").and_then(|x| x.parse::<u64>().ok()) == Some(slot)
    });
    let folder = ams2_folder(&root.join(&dir), root_node, matched, slug, slot)?;
    let mut changes: Changes = files
        .into_iter()
        .map(|(n, b)| (dir.join(&folder).join(n), b))
        .collect();
    changes.extend(backup);
    // Rewrite only the validated PATH attributes, from the end so offsets stay valid.
    let mut block = block.to_owned();
    if folder != slug {
        for path in node
            .children()
            .rev()
            .filter_map(|n| n.attribute_node("PATH"))
        {
            let suffix = &path.value()[slug.len()..];
            block.replace_range(path.range_value(), &format!("{folder}{suffix}"));
        }
    }
    let range = matched.map(|n| n.range().start + bom..n.range().end + bom);
    if let Some(range) = range {
        text.replace_range(range, &block);
    } else if let Some(pos) = text.rfind("</USER_OVERRIDES>") {
        text.insert_str(pos, &format!("  {block}\n"));
    } else {
        return Err("Missing </USER_OVERRIDES>".into());
    }
    changes.push((rel, text.into_bytes()));
    Ok(changes)
}
pub fn lmu_cars(game: &Path) -> Result<Vec<CarEntry>> {
    let mut cars = vec![];
    for entry in fs::read_dir(game.join("Support/LiveryTemplates")).map_err(err)? {
        let file = entry.map_err(err)?;
        if !file.file_type().map_err(err)?.is_file() {
            continue;
        }
        let path = file.path();
        if path
            .extension()
            .is_none_or(|x| !x.eq_ignore_ascii_case("psd"))
        {
            continue;
        }
        let stem = path.file_stem().unwrap_or_default().to_string_lossy();
        let bare = stem
            .get(..9)
            .filter(|s| s.eq_ignore_ascii_case("Template_"))
            .map_or(stem.as_ref(), |_| &stem[9..]);
        let id = bare
            .split(|c: char| !c.is_ascii_alphanumeric())
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join("_")
            .to_ascii_lowercase();
        if id.is_empty() {
            continue;
        }
        let mut name = String::new();
        let mut prev = ' ';
        for c in bare.chars() {
            if c.is_uppercase() && prev.is_lowercase() {
                name.push(' ');
            }
            name.push(if c == '_' { ' ' } else { c });
            prev = c;
        }
        cars.push(CarEntry {
            id,
            name,
            folder: file.file_name().to_string_lossy().into(),
            available: true,
        });
    }
    cars.sort_by_key(|c| c.name.to_lowercase());
    Ok(cars)
}
