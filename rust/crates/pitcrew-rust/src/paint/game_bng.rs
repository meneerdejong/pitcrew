use super::game_files::{self as fsx, err, Changes, Result};
use pitcrew_services::game_server::paint_booth::{
    ac_library::{AcGlb, GlbPart},
    json::Json,
    CarEntry,
};
use serde_json::{json, Value};
use std::{
    fs,
    io::{Cursor, Read, Write},
    path::{Path, PathBuf},
};
use zip::{write::SimpleFileOptions, ZipArchive, ZipWriter};
mod dae;

struct Variant {
    mat: String,
    skin: String,
    settings: Value,
    stage: usize,
    key: String,
    path: String,
    uv: usize,
    palette: bool,
}
type Archive = ZipArchive<fs::File>;
fn member(zip: &mut Archive, name: &str, limit: usize) -> Result<Vec<u8>> {
    let f = zip.by_name(name).map_err(err)?;
    if f.size() > limit as u64 {
        return Err("Vehicle archive member too large".into());
    }
    let mut b = vec![];
    f.take(limit as u64 + 1).read_to_end(&mut b).map_err(err)?;
    if b.len() > limit {
        return Err("Vehicle archive member too large".into());
    }
    Ok(b)
}
fn json_member(zip: &mut Archive, name: &str) -> Result<Value> {
    let bytes = member(zip, name, 20 << 20)?;
    let source = std::str::from_utf8(&bytes)
        .map_err(err)?
        .trim_start_matches('\u{feff}');
    serde_json::from_str(source).or_else(|_| {
        let text = Json::parse_lenient(source).map_err(err)?.to_json_string();
        serde_json::from_str(&text).map_err(err)
    })
}
fn skins(zip: &mut Archive) -> Vec<Variant> {
    let names: Vec<_> = zip
        .file_names()
        .filter(|n| n.to_lowercase().ends_with(".materials.json"))
        .map(str::to_owned)
        .collect();
    let mut result = vec![];
    for file in names {
        let Ok(value) = json_member(zip, &file) else {
            continue;
        };
        for (id, m) in value.as_object().into_iter().flatten() {
            let Some((mat, skin)) = id.split_once(".skin.") else {
                continue;
            };
            if skin.eq_ignore_ascii_case("dynamicTextures") {
                continue;
            }
            let mut selected = None;
            for (stage, s) in m["Stages"].as_array().into_iter().flatten().enumerate() {
                for key in ["baseColorMap", "colorMap", "diffuseMap"] {
                    let Some(path) = s[key].as_str() else {
                        continue;
                    };
                    let low = path.to_lowercase();
                    if !["skin", "_design", "_livery"]
                        .iter()
                        .any(|k| low.contains(k))
                        || low.contains("palette")
                    {
                        continue;
                    }
                    let uv = [
                        format!("{key}UseUV"),
                        "diffuseMapUseUV".into(),
                        "baseColorMapUseUV".into(),
                        "colorMapUseUV".into(),
                    ]
                    .iter()
                    .find_map(|k| s[k].as_u64())
                    .unwrap_or(0) as usize;
                    selected = Some(Variant {
                        mat: mat.into(),
                        skin: skin.into(),
                        settings: m.clone(),
                        stage,
                        key: key.into(),
                        path: path.into(),
                        uv,
                        palette: s.get("colorPaletteMap").is_some(),
                    });
                }
            }
            if let Some(v) = selected {
                result.push(v);
            }
        }
    }
    result.sort_by_key(|v| (v.palette, v.stage != 1, v.skin.to_lowercase()));
    result
}
fn archive(root: &Path, car: &CarEntry) -> Result<Archive> {
    if !fsx::leaf(&car.folder) {
        return Err("Invalid BeamNG vehicle".into());
    }
    let path = fsx::child(
        root,
        &PathBuf::from("content/vehicles").join(format!("{}.zip", car.folder)),
    )?;
    ZipArchive::new(fs::File::open(path).map_err(err)?).map_err(err)
}
pub fn cars(root: &Path) -> Result<Vec<CarEntry>> {
    let mut result = vec![];
    for file in fs::read_dir(root.join("content/vehicles"))
        .map_err(err)?
        .flatten()
    {
        if !file.file_type().is_ok_and(|t| t.is_file()) {
            continue;
        }
        let p = file.path();
        if p.extension().is_none_or(|x| !x.eq_ignore_ascii_case("zip")) {
            continue;
        }
        let folder = p
            .file_stem()
            .unwrap_or_default()
            .to_string_lossy()
            .to_string();
        let id = folder.to_lowercase();
        if !fsx::leaf(&folder) || id == "common" {
            continue;
        }
        let mut car = CarEntry {
            id: id.clone(),
            name: folder.clone(),
            folder,
            available: true,
        };
        let Ok(mut zip) = archive(root, &car) else {
            continue;
        };
        if !zip.file_names().any(|n| n.to_lowercase().ends_with(".dae"))
            || skins(&mut zip).is_empty()
        {
            continue;
        }
        if let Ok(j) = json_member(&mut zip, &format!("vehicles/{id}/info.json")) {
            let brand = j["Brand"]
                .as_str()
                .filter(|s| !s.contains('.'))
                .unwrap_or("");
            let n = j["Name"]
                .as_str()
                .filter(|s| !s.is_empty() && !s.contains("vehiclesData") && !s.ends_with(".Name"))
                .unwrap_or(&id);
            car.name = if brand.is_empty() || n.to_lowercase().starts_with(&brand.to_lowercase()) {
                n.into()
            } else {
                format!("{brand} {n}")
            };
        }
        result.push(car);
    }
    result.sort_by_key(|c| c.name.to_lowercase());
    Ok(result)
}
pub fn install(user: &Path, root: &Path, car: &CarEntry, data: &Value) -> Result<Changes> {
    let id = &car.id;
    let skin = data["skin"]
        .as_str()
        .filter(|s| fsx::slug(s, 40, true))
        .ok_or("Invalid BeamNG skin name")?;
    let (_, bytes) = fsx::files(data, 1, &["dds"])?.pop().unwrap();
    let mut src = archive(root, car)?;
    let variants = skins(&mut src);
    let wanted = data["material"].as_str().unwrap_or("");
    let template = variants
        .iter()
        .find(|v| v.mat.eq_ignore_ascii_case(wanted))
        .or_else(|| variants.first())
        .ok_or("No paint material in this vehicle")?;
    let key = format!("{id}_skin_{skin}");
    let prefix = format!("vehicles/{id}");
    let jbeam = format!("{prefix}/{key}.jbeam");
    let materials = format!("{prefix}/paintbooth_{skin}/skin.materials.json");
    let texture = format!("{prefix}/paintbooth_{skin}/{key}.color.dds");
    let rel = PathBuf::from("mods").join(format!("paintbooth_{id}_{skin}.zip"));
    let path = fsx::child(user, &rel)?;
    if path.exists() {
        let mut z = ZipArchive::new(fs::File::open(path).map_err(err)?)
            .map_err(|_| "Existing mod belongs to another author")?;
        let current = json_member(&mut z, &jbeam)?;
        if z.len() != 3
            || ![&jbeam, &materials, &texture]
                .iter()
                .all(|n| z.file_names().any(|f| f == n.as_str()))
            || current[&key]["information"]["authors"] != "PaintBooth"
            || current[&key]["slotType"] != "paint_design"
            || current[&key]["skinName"] != skin
            || current[&key]["globalSkin"] != skin
        {
            return Err("Existing mod belongs to another author".into());
        }
    }
    let skin_mat = format!("{}.skin.{skin}", template.mat);
    let mut mat = template.settings.clone();
    mat["name"] = json!(skin_mat);
    mat["mapTo"] = json!(skin_mat);
    let stage = mat["Stages"][template.stage]
        .as_object_mut()
        .ok_or("Missing material stage")?;
    stage.insert(template.key.clone(), json!(texture));
    if let Some(uv) = data["uvSet"].as_u64().filter(|v| *v <= 1) {
        let key = if stage.contains_key("diffuseMapUseUV") {
            "diffuseMapUseUV".into()
        } else {
            format!("{}UseUV", template.key)
        };
        stage.insert(key, json!(uv));
    }
    for k in ["colorPaletteMap", "colorPaletteMapUseUV", "instanceDiffuse"] {
        stage.remove(k);
    }
    let display = data["skinName"]
        .as_str()
        .filter(|n| !n.is_empty())
        .unwrap_or(skin);
    let j = json!({key:{"information":{"authors":"PaintBooth","name":display,"value":0},"slotType":"paint_design","skinName":skin,"globalSkin":skin}});
    let mut out = ZipWriter::new(Cursor::new(vec![]));
    for (n, b) in [
        (jbeam, serde_json::to_vec_pretty(&j).map_err(err)?),
        (
            materials,
            serde_json::to_vec_pretty(&json!({skin_mat:mat})).map_err(err)?,
        ),
        (texture, bytes),
    ] {
        out.start_file(
            n,
            SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated),
        )
        .map_err(err)?;
        out.write_all(&b).map_err(err)?;
    }
    Ok(vec![(rel, out.finish().map_err(err)?.into_inner())])
}
pub fn model(root: &Path, car: &CarEntry, material: Option<&str>) -> Result<(Vec<u8>, Value)> {
    let mut zip = archive(root, car)?;
    let variants = skins(&mut zip);
    if variants.is_empty() {
        return Err("Missing BeamNG skin material".into());
    }
    let daes: Vec<String> = zip
        .file_names()
        .filter(|s| s.to_lowercase().ends_with(".dae"))
        .map(str::to_owned)
        .collect();
    let file = daes
        .iter()
        .find(|s| {
            s.rsplit('/')
                .next()
                .is_some_and(|s| s.eq_ignore_ascii_case(&format!("{}.dae", car.id)))
        })
        .cloned()
        .or_else(|| {
            daes.into_iter()
                .max_by_key(|n| zip.by_name(n).ok().map_or(0, |f| f.size()))
        })
        .ok_or("No Collada geometry")?;
    let data = member(&mut zip, &file, 160 << 20)?;
    let (parts, chosen, candidates) = dae::parts(
        std::str::from_utf8(&data).map_err(err)?,
        &variants,
        material,
    )?;
    let v = variants
        .iter()
        .find(|v| v.mat.eq_ignore_ascii_case(&chosen))
        .ok_or("Missing texture template")?;
    let texture = v.path.trim_start_matches('/').replace('\\', "/");
    let dds = Path::new(&texture)
        .with_extension("dds")
        .to_string_lossy()
        .to_string();
    let filename = zip
        .file_names()
        .find(|n| n.eq_ignore_ascii_case(&texture) || n.eq_ignore_ascii_case(&dds))
        .map(str::to_owned);
    let mut dim = (4096u32, 2048u32, "?".to_string());
    if let Some(name) = filename {
        let mut b = [0; 128];
        if zip
            .by_name(&name)
            .is_ok_and(|mut f| f.read_exact(&mut b).is_ok())
            && b.starts_with(b"DDS ")
        {
            dim = (
                u32::from_le_bytes(b[16..20].try_into().unwrap()),
                u32::from_le_bytes(b[12..16].try_into().unwrap()),
                String::from_utf8_lossy(&b[84..88])
                    .trim_matches('\0')
                    .to_string(),
            );
        }
    }
    let names: Vec<_> = parts.iter().map(|p| &p.mesh.path).take(60).collect();
    let info = json!({"game":"beamng","id":car.id,"name":car.name,"folder":car.folder,"texW":dim.0,"texH":dim.1,"texture":{"name":chosen,"w":dim.0,"h":dim.1,"format":dim.2},"candidates":candidates,"skins":variants.iter().filter(|x|x.mat==v.mat).map(|x|&x.skin).collect::<Vec<_>>(),
        "uvSets":[{"sidx":v.uv,"frac":1,"area":1},{"sidx":1-v.uv.min(1),"frac":1,"area":1}],"baseLiveries":[],"liverySlots":[],"template":v.skin,"uvIndex":v.uv,"dae":file,"parts":names});
    Ok((AcGlb::build(&parts, false, false).map_err(err)?, info))
}
