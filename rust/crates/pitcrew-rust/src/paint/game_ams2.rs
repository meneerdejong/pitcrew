use super::game_files::{self as fsx, err, Result};
use pitcrew_services::game_server::paint_booth::{
    ams2_library::Ams2Library, ams2_meb, json::Json, CarEntry,
};
use serde_json::{json, Value};
use std::path::{Path, PathBuf};
mod archive;
#[cfg(test)]
pub(super) use archive::tests::make_file as bff_fixture;
pub(super) use archive::{check_keys, select_keys};
fn parse(v: Json) -> Result<Value> {
    serde_json::from_str(&v.to_json_string()).map_err(err)
}
pub fn model(profile: &Path, root: &Path, car: &CarEntry) -> Result<(PathBuf, Value)> {
    let mut pak = archive::open(profile, root, car)?;
    let dir = profile.join("cars");
    let cached = dir.join(format!("{}.json", car.id));
    let glb = dir.join(format!("{}.glb", car.id));
    if glb.is_file() {
        if let Ok(v) = fsx::read_bounded(&cached, 8 << 20)
            .and_then(|b| serde_json::from_slice::<Value>(&b).map_err(err))
        {
            if v["sig"] == pak.sig {
                return Ok((glb, v));
            }
        }
    }
    let mut pool: Vec<_> = pak
        .names()
        .filter(|n| n.to_lowercase().ends_with(".meb"))
        .map(str::to_owned)
        .collect();
    let lod_a = |n: &str| {
        let n = n.to_lowercase();
        n.ends_with("loda.meb") || n.ends_with("lod_a.meb")
    };
    let has_lod_a = pool.iter().any(|n| lod_a(n));
    pool.retain(|n| {
        let n = n.rsplit('/').next().unwrap_or(n).to_lowercase();
        let other_lod = (b'b'..=b'z').any(|c| {
            n.ends_with(&format!("lod{}.meb", c as char))
                || n.ends_with(&format!("lod_{}.meb", c as char))
        });
        (!has_lod_a || lod_a(&n))
            && !other_lod
            && ![
                "caliper",
                "disc",
                "wheel",
                "tire",
                "tyre",
                "shadow",
                "lightglow",
                "wiper",
                "steering",
                "interior",
                "cockpit",
                "driver",
                "helmet",
                "seat",
                "_dmg",
                "_blur",
            ]
            .iter()
            .any(|p| n.contains(p))
    });
    let mut parts = vec![];
    let mut total = 0usize;
    let mut skipped = vec![];
    for name in pool {
        let leaf = name.rsplit('/').next().unwrap_or(&name);
        let b = match pak.get(&name, (160usize << 20).saturating_sub(total)) {
            Ok(b) => b,
            Err(e) => {
                skipped.push(format!("{leaf}: {e}"));
                continue;
            }
        };
        total += b.len();
        match ams2_meb::parse(&b, leaf) {
            Ok(meb) => parts.push((leaf[..leaf.len() - 4].to_owned(), meb)),
            Err(e) => skipped.push(format!("{leaf}: {e}")),
        }
    }
    let body = parts
        .iter()
        .max_by_key(|(_, m)| {
            m.groups
                .iter()
                .filter(|g| g.material.to_uppercase().contains("PAINT"))
                .map(|g| g.faces.len())
                .sum::<usize>()
        })
        .ok_or("Missing AMS2 mesh")?;
    let uv: Vec<_> = ams2_meb::rank_livery_uvs(&body.1)
        .map_err(err)?
        .into_iter()
        .take(4)
        .collect();
    if uv.is_empty() {
        return Err("No livery UV".into());
    }
    let sets: Vec<_> = uv.iter().map(|u| u.sidx).collect();
    let mut best = None;
    let rcfs: Vec<_> = pak
        .names()
        .filter(|n| n.to_lowercase().ends_with(".rcf"))
        .map(str::to_owned)
        .collect();
    for file in rcfs {
        if let Ok(buffer) = pak.get(&file, 4 << 20) {
            if let Ok(rcf) = Ams2Library::parse_rcf_text(
                &buffer.iter().map(|b| char::from(*b)).collect::<String>(),
            ) {
                if best.as_ref().is_none_or(
                    |b: &pitcrew_services::game_server::paint_booth::ams2_library::Rcf| {
                        b.slots.len() < rcf.slots.len() || b.base.is_empty() && !rcf.base.is_empty()
                    },
                ) {
                    best = Some(rcf);
                }
            }
        }
    }
    let mut info = json!({"id":car.id,"name":car.name,"folder":car.folder,"sig":pak.sig,"texW":4096,"texH":4096,"uvSet":sets[0],"uvSets":uv.iter().map(|u|json!({"sidx":u.sidx,"frac":u.frac,"area":u.area})).collect::<Vec<_>>(),
        "parts":parts.iter().map(|p|&p.0).collect::<Vec<_>>(),"skipped":skipped,"baseLiveries":[],"slots":{},"liverySlots":[]});
    if let Some(b) = best {
        info["baseLiveries"] = json!(b.base);
        info["slots"] = parse(b.slots.into())?;
        info["liverySlots"] = parse(b.livery_slots.into())?;
        info["overridesFile"] = json!(b.overrides_file);
    }
    if let Ok(Some((w, h))) = archive::texture_size(profile, root, car) {
        info["texW"] = w.into();
        info["texH"] = h.into();
    }
    fsx::atomic(&glb, &ams2_meb::build_glb(&parts, &sets).map_err(err)?)?;
    fsx::atomic(&cached, &serde_json::to_vec(&info).map_err(err)?)?;
    Ok((glb, info))
}
pub fn texture(
    profile: &Path,
    root: &Path,
    car: &CarEntry,
    info: &Value,
    part: &str,
) -> Result<Vec<u8>> {
    let name = if let Some(token) = part.strip_prefix("/tex/") {
        info["slots"][token]["texture"].as_str()
    } else {
        let slot = part
            .strip_prefix("/livery/")
            .and_then(|n| n.parse::<i32>().ok())
            .ok_or("Unknown slot")?;
        info["liverySlots"]
            .as_array()
            .into_iter()
            .flatten()
            .find(|r| r["id"] == slot)
            .and_then(|r| r["texture"].as_str())
    }
    .ok_or("Missing livery texture")?;
    archive::texture(profile, root, car, name, part.starts_with("/livery/"))
}
