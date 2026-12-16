//! Discover AC liveries, read textures and convert KN5 meshes into a cached glTF model.

use std::cmp::Reverse;
use std::collections::HashMap;
use std::fs;
use std::sync::{Arc, LazyLock, Mutex, PoisonError};

use regex::Regex;

use super::ac_kn5::{Kn5File, Kn5Mesh};
use super::ams2_meb::glb_container;
use super::host::PaintBoothHost;
use super::json::{Json, JsonObject};
use super::util::{
    self, ascii, bc_i32, cmp_culture, cmp_ordinal_ignore_case, combine, combine_all, eq_ignore_case, f32_bytes, file_name, other, starts_with_ignore_case,
};
use super::{CarEntry, PbError, PbResult};
use crate::phrases::dotnet;

/// 27-09-2026: a rotation instead of a mirror image (see [`AcGlb`]); the old .glb files in the cache were mirrored.
const CACHE_VERSION: i32 = 5;

fn rx(pattern: &str) -> Regex {
    Regex::new(pattern).expect("a valid pattern")
}

static SKIP_MESH: LazyLock<Regex> = LazyLock::new(|| {
    rx(r"(?i)wheel|tyre|tire|_rim|rim_|disc|caliper|brake|interior|cockpit|driver|helmet|seat|steer|dash|shadow|collider|_dmg|blur|suspension|mirror_int|\bint_")
});
/// Textures that are never the livery.
static NOT_LIVERY: LazyLock<Regex> = LazyLock::new(|| {
    rx(r"(?i)plate|banner|tyre|tire|wheel|rim|light|glass|interior|^int_|seat|dash|leather|cuciture|logo|crew|driver|mirror|caliper|brake|cockpit|steer|belt|sponsor|decal|_map|_nm|_ao|blur|numb|helmet|suit|number")
});
static SKIN_NAME: LazyLock<Regex> = LazyLock::new(|| rx("(?i)skin"));
static BODY_NAME: LazyLock<Regex> = LazyLock::new(|| rx("(?i)body|paint|livery|exterior|^ext_|carpaint"));
static GLASS_NAME: LazyLock<Regex> = LazyLock::new(|| rx("(?i)glass|window|windscreen|windshield"));
static NOT_MAIN_KN5: LazyLock<Regex> = LazyLock::new(|| rx("(?i)collider|shadow|_cockpit"));
static UI_NAME: LazyLock<Regex> = LazyLock::new(|| rx(r#""name"\s*:\s*"([^"]+)""#));
static UI_SKIN_NAME: LazyLock<Regex> = LazyLock::new(|| rx(r#""skinname"\s*:\s*"([^"]*)""#));
// A `$` of .NET also matches before a last line feed
static CAR_ID: LazyLock<Regex> = LazyLock::new(|| rx(r"^[a-z0-9_.-]+\n?\z"));
static TEXTURE_NAME: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)^[^\\/:*?"<>|\x00-\x1f]{1,120}\.dds\n?\z"#));
static NOT_KEY: LazyLock<Regex> = LazyLock::new(|| rx("[^a-z0-9]+"));
static PAINT: LazyLock<Regex> = LazyLock::new(|| rx("(?i)paint"));
static CARBON: LazyLock<Regex> = LazyLock::new(|| rx("(?i)carbon"));
static WINDOW: LazyLock<Regex> = LazyLock::new(|| rx("(?i)window"));

struct Candidate {
    name: String,
    skins: i32,
    tris: i32,
    hint: i32,
    width: i32,
}

/// `AcLibrary`.
pub struct AcLibrary {
    host: PaintBoothHost,
    locks: Mutex<HashMap<String, Arc<Mutex<()>>>>,
}

impl AcLibrary {
    pub fn new(host: PaintBoothHost) -> Self {
        Self { host, locks: Mutex::new(HashMap::new()) }
    }

    fn dir_file(&self) -> String {
        combine(&self.host.root, "ac.dir.txt")
    }

    fn cache_dir(&self) -> String {
        combine(&self.host.root, "ac")
    }

    // ---- the install ----
    fn is_ac(dir: &str) -> bool {
        !dir.is_empty() && util::dir_exists(&combine_all(&[dir, "content", "cars"]))
    }

    /// `FindAcDir()`.
    pub fn find_ac_dir(&self) -> Option<String> {
        let mut candidates = Vec::new();
        if let Some(env) = self.host.env_var("AC_DIR") {
            candidates.push(env);
        }
        if let Ok(text) = util::read_all_text(&self.dir_file()) {
            candidates.push(text.trim().to_owned()); // not set otherwise
        }
        for library in (self.host.steam_libraries)() {
            candidates.push(combine_all(&[&library, "steamapps", "common", "assettocorsa"]));
        }
        candidates.into_iter().find(|c| Self::is_ac(c))
    }

    /// `SetAcDir(dir)`.
    pub fn set_ac_dir(&self, dir: &str) -> PbResult<String> {
        if !Self::is_ac(dir) {
            return Err(PbError::error("That folder does not look like an Assetto Corsa install (no content\\cars)."));
        }
        util::create_directory(&self.host.root)?;
        util::write_all_text(&self.dir_file(), dir)?;
        Ok(dir.to_owned())
    }

    // ---- the cars ----
    fn main_kn5(car_dir: &str) -> PbResult<Option<String>> {
        let mut best: Option<String> = None;
        let mut size = -1i64;
        for file in util::get_files(car_dir, Some(".kn5"))? {
            if NOT_MAIN_KN5.is_match(file_name(&file)) {
                continue;
            }
            let length = fs::metadata(&file)?.len() as i64;
            if length > size {
                best = Some(file);
                size = length;
            }
        }
        Ok(best)
    }

    fn car_name(car_dir: &str, id: &str) -> String {
        // No ui file: the folder's name
        if let Ok(text) = util::read_all_text(&combine_all(&[car_dir, "ui", "ui_car.json"])) {
            if let Some(name) = UI_NAME.captures(&text).map(|m| m[1].trim().to_owned()).filter(|n| !n.is_empty()) {
                return name;
            }
        }
        id.to_owned()
    }

    /// `ListCars(dir)`.
    pub fn list_cars(&self, dir: &str) -> PbResult<Vec<CarEntry>> {
        let mut list = Vec::new();
        for d in util::get_directories(&combine_all(&[dir, "content", "cars"]))? {
            let id = file_name(&d);
            if id.is_empty() || id.starts_with('.') {
                continue;
            }
            let kn5 = Self::main_kn5(&d)?;
            list.push(CarEntry {
                id: dotnet::to_lower_invariant(id),
                name: Self::car_name(&d, id),
                folder: id.to_owned(),
                available: kn5.is_some() && util::dir_exists(&combine(&d, "skins")),
            });
        }
        list.sort_by(|a, b| cmp_culture(&a.name, &b.name, true));
        Ok(list)
    }

    fn car_dir(dir: &str, id: &str) -> PbResult<String> {
        let unknown = || PbError::booth(&format!("Unknown car \"{id}\""), "UNKNOWN_CAR");
        if !CAR_ID.is_match(id) {
            return Err(unknown());
        }
        util::get_directories(&combine_all(&[dir, "content", "cars"]))?.into_iter().find(|d| eq_ignore_case(file_name(d), id)).ok_or_else(unknown)
    }

    fn skin_folders(car_dir: &str) -> PbResult<Vec<String>> {
        let skins = combine(car_dir, "skins");
        if !util::dir_exists(&skins) {
            return Ok(Vec::new());
        }
        let mut folders = util::get_directories(&skins)?;
        folders.sort_by(|a, b| cmp_ordinal_ignore_case(a, b));
        Ok(folders)
    }

    // ---- choosing the livery texture ----

    /// The width of a default texture from the head of the .dds file (skin, the "texture" folder or the model),
    /// without reading all of it.
    fn texture_width(kn5: &Kn5File, car_dir: &str, skin_dirs: &[String], name: &str) -> PbResult<i32> {
        let places = skin_dirs.iter().map(|s| combine(s, name)).chain([combine_all(&[car_dir, "texture", name])]);
        for place in places {
            if !util::file_exists(&place) {
                continue;
            }
            match util::read_prefix(&place, 128) {
                Ok(header) if header.len() == 128 => return Ok(dds_info(&header).0),
                Ok(_) => {}
                Err(e) if e.kind() == std::io::ErrorKind::PermissionDenied => return Err(e.into()),
                Err(_) => return Ok(0), // unreadable: unknown
            }
        }
        if let Some(texture) = kn5.textures.iter().find(|t| eq_ignore_case(&t.name, name)).filter(|t| t.size >= 128) {
            return Ok(dds_info(&kn5.data[texture.offset..texture.offset + 128]).0);
        }
        Ok(0)
    }

    /// Which texture is the livery? A skin replaces textures by name, so the texture that is in most of the car's
    /// skin folders (and is used by a material as txDiffuse) is the livery; the name (skin, body, carpaint) and the
    /// number of triangles decide when that is not enough. The player can choose another in the app.
    fn candidates(kn5: &Kn5File, car_dir: &str) -> PbResult<Vec<Candidate>> {
        let skins = Self::skin_folders(car_dir)?;
        let mut counts: Vec<(String, i32)> = Vec::new();
        for skin in &skins {
            for file in util::get_files(skin, Some(".dds"))? {
                bump(&mut counts, file_name(&file), 1);
            }
        }
        let mut tris: Vec<(String, i32)> = Vec::new();
        for mesh in &kn5.meshes {
            let Some(material) = usize::try_from(mesh.material).ok().and_then(|m| kn5.materials.get(m)) else { continue };
            let Some(texture) = material.texture("txDiffuse").filter(|t| !t.is_empty()) else { continue };
            if GLASS_NAME.is_match(&material.name) {
                continue;
            }
            bump(&mut tris, texture, (mesh.index.len() / 3) as i32);
        }
        let half = 1.max(skins.len() / 2) as i32;
        let mut candidates = Vec::new();
        for (name, tris) in tris {
            if NOT_LIVERY.is_match(&name) || !util::ends_with_ignore_case(&name, ".dds") {
                continue;
            }
            candidates.push(Candidate {
                skins: lookup(&counts, &name),
                tris,
                hint: if SKIN_NAME.is_match(&name) {
                    2
                } else if BODY_NAME.is_match(&name) {
                    1
                } else {
                    0
                },
                width: Self::texture_width(kn5, car_dir, &skins, &name)?,
                name,
            });
        }
        candidates.sort_by_key(|c| (Reverse(c.width >= 512), Reverse(c.skins >= half), Reverse(c.hint), Reverse(c.skins), Reverse(c.tris)));
        Ok(candidates)
    }

    /// `DefaultTexture(dir, id, name, kn5)`: the default texture: the first skin, else the "texture" folder, else
    /// the model itself.
    pub fn default_texture(&self, dir: &str, id: &str, name: &str, kn5: Option<&Kn5File>) -> PbResult<Option<Vec<u8>>> {
        if !TEXTURE_NAME.is_match(name) || name.contains("..") {
            return Err(PbError::booth("Invalid texture name.", "BAD_REQUEST"));
        }
        let car_dir = Self::car_dir(dir, id)?;
        for skin in Self::skin_folders(&car_dir)? {
            let path = combine(&skin, name);
            if util::file_exists(&path) {
                return Ok(Some(util::read_all_bytes(&path)?));
            }
        }
        let texture = combine_all(&[&car_dir, "texture", name]);
        if util::file_exists(&texture) {
            return Ok(Some(util::read_all_bytes(&texture)?));
        }
        match kn5 {
            Some(kn5) => Ok(kn5.texture_bytes(name)),
            None => match Self::main_kn5(&car_dir)? {
                Some(main) => Ok(Kn5File::load(&main)?.texture_bytes(name)),
                None => Ok(None),
            },
        }
    }

    // ---- building a car ----

    /// `BuildCarAsync(dir, id, tex)`: the car's .glb and its info, from the cache while the model file is the same.
    pub fn build_car(&self, dir: &str, id: &str, tex: Option<&str>) -> PbResult<(String, JsonObject)> {
        let car_dir = Self::car_dir(dir, id)?;
        let main = Self::main_kn5(&car_dir)?.ok_or_else(|| PbError::booth(&format!("{id}: no model (.kn5) found in the car folder."), "NO_KN5"))?;
        let (length, ticks) = util::length_and_ticks(&main)?;
        let sig = format!("{CACHE_VERSION}:{length}:{ticks}");
        let tex_key = match tex {
            None => "auto".to_owned(),
            Some(tex) => NOT_KEY.replace_all(&dotnet::to_lower_invariant(tex), "_").into_owned(),
        };
        let glb_path = combine(&self.cache_dir(), &format!("{}__{}.glb", dotnet::to_lower_invariant(id), tex_key));
        let info_path = util::change_extension(&glb_path, ".json");

        let gate = Arc::clone(self.locks.lock().unwrap_or_else(PoisonError::into_inner).entry(glb_path.clone()).or_default());
        let _held = gate.lock().unwrap_or_else(PoisonError::into_inner);
        if util::file_exists(&glb_path) && util::file_exists(&info_path) {
            // A broken cache: build again
            if let Some(cached) = cached_info(&info_path, &sig) {
                return Ok((glb_path, cached));
            }
        }
        self.build(dir, id, &car_dir, &main, tex, &sig, &glb_path, &info_path)
    }

    #[allow(clippy::too_many_arguments)]
    fn build(&self, dir: &str, id: &str, car_dir: &str, main: &str, tex: Option<&str>, sig: &str, glb_path: &str, info_path: &str) -> PbResult<(String, JsonObject)> {
        let kn5 = Kn5File::load(main)?;
        let candidates = Self::candidates(&kn5, car_dir)?;
        let chosen = match tex {
            Some(tex) => Some(candidates.iter().find(|c| eq_ignore_case(&c.name, tex)).map_or(tex, |c| c.name.as_str()).to_owned()),
            None => candidates.first().map(|c| c.name.clone()),
        };
        let Some(chosen) = chosen else {
            return Err(PbError::booth(&format!("{id}: could not find a livery texture in this car."), "NO_LIVERY_TEXTURE"));
        };

        let (mut tw, mut th, format) = match self.default_texture(dir, id, &chosen, Some(&kn5))? {
            Some(bytes) => dds_info(&bytes),
            None => (2048, 2048, "?".to_owned()),
        };
        if tw == 0 {
            tw = 2048;
            th = 2048;
        }

        let mut parts = Vec::new();
        let mut paint_tris = 0usize;
        for mesh in &kn5.meshes {
            let Some(material) = usize::try_from(mesh.material).ok().and_then(|m| kn5.materials.get(m)) else { continue };
            if !mesh.visible || mesh.index.len() < 3 {
                continue;
            }
            let is_livery = material.texture("txDiffuse").is_some_and(|t| eq_ignore_case(t, &chosen)) && !GLASS_NAME.is_match(&material.name);
            let is_glass = GLASS_NAME.is_match(&material.name) || GLASS_NAME.is_match(&mesh.path);
            if !is_livery && (SKIP_MESH.is_match(&mesh.path) || starts_with_ignore_case(&material.name, "INT_")) {
                continue;
            }
            let role = if is_livery {
                "PAINT_"
            } else if is_glass {
                "GLASS_"
            } else {
                "PART_"
            };
            parts.push(GlbPart { mesh: mesh.clone(), material_name: format!("{role}{}", sanitize(&material.name)), is_livery });
            if is_livery {
                paint_tris += mesh.index.len() / 3;
            }
        }
        if paint_tris == 0 {
            return Err(PbError::booth(&format!("{id}: no surface uses the livery texture {chosen}."), "NO_LIVERY_TEXTURE"));
        }

        let glb = AcGlb::build(&parts, true, true)?;
        util::create_directory(&self.cache_dir())?;
        util::write_all_bytes(glb_path, &glb)?;

        let skins: Vec<Json> = Self::skin_folders(car_dir)?
            .iter()
            .map(|s| Json::Obj(JsonObject::new().with("id", file_name(s)).with("name", skin_title(s))))
            .collect();
        let info = JsonObject::new()
            .with("game", "ac")
            .with("id", id)
            .with("name", Self::car_name(car_dir, id))
            .with("folder", file_name(car_dir))
            .with("sig", sig)
            .with("texW", tw)
            .with("texH", th)
            .with("uvSets", Vec::<Json>::new())
            .with("texture", JsonObject::new().with("name", &chosen).with("w", tw).with("h", th).with("format", format))
            .with(
                "candidates",
                candidates
                    .iter()
                    .take(8)
                    .map(|c| Json::Obj(JsonObject::new().with("name", &c.name).with("skins", c.skins).with("tris", c.tris).with("w", c.width)))
                    .collect::<Vec<_>>(),
            )
            .with("skins", skins)
            .with("baseLiveries", Vec::<Json>::new())
            .with("liverySlots", Vec::<Json>::new())
            // The C#'s Distinct() compares the JSON nodes, not their text, and so takes nothing away
            .with("parts", parts.iter().take(60).map(|p| Json::from(last_segment(&p.mesh.path))).collect::<Vec<_>>())
            .with("kn5", file_name(main));
        util::write_all_text(info_path, &info.to_json_string())?;
        Ok((glb_path.to_owned(), info))
    }

    /// `PreviewOf(dir, id)`: the car's default livery as a picture to start the painting from: the first skin.
    pub fn preview_of(&self, dir: &str, id: &str) -> PbResult<Option<(String, String)>> {
        let skins = Self::skin_folders(&Self::car_dir(dir, id)?)?;
        Ok(skins.first().map(|s| (file_name(s).to_owned(), combine(s, "preview.jpg"))))
    }
}

fn bump(counts: &mut Vec<(String, i32)>, key: &str, by: i32) {
    match counts.iter_mut().find(|(k, _)| eq_ignore_case(k, key)) {
        Some(slot) => slot.1 += by,
        None => counts.push((key.to_owned(), by)),
    }
}

fn lookup(counts: &[(String, i32)], key: &str) -> i32 {
    counts.iter().find(|(k, _)| eq_ignore_case(k, key)).map_or(0, |(_, n)| *n)
}

fn last_segment(path: &str) -> &str {
    path.rsplit('/').next().unwrap_or(path)
}

/// The cached info of a built car, when it is whole and was built from the same model file.
pub(crate) fn cached_info(info_path: &str, sig: &str) -> Option<JsonObject> {
    let text = util::read_all_text(info_path).ok()?;
    match Json::parse(&text).ok()? {
        Json::Obj(cached) if cached.get("sig").and_then(Json::as_str) == Some(sig) => Some(cached),
        _ => None,
    }
}

/// `DdsInfo(d)`: width, height and format of a .dds from its head.
fn dds_info(d: &[u8]) -> (i32, i32, String) {
    if d.len() < 128 || &d[..3] != b"DDS" {
        return (0, 0, "?".to_owned());
    }
    let h = bc_i32(d, 12).unwrap_or(0);
    let w = bc_i32(d, 16).unwrap_or(0);
    let fourcc = ascii(&d[84..88]).trim_matches('\0').to_owned();
    (w, h, if fourcc.is_empty() { "raw".to_owned() } else { fourcc })
}

/// `Sanitize(name)`: a material name that cannot be taken for one of the roles.
pub(crate) fn sanitize(name: &str) -> String {
    let name = PAINT.replace_all(name, "pnt");
    let name = CARBON.replace_all(&name, "crb");
    WINDOW.replace_all(&name, "wnd").into_owned()
}

fn skin_title(skin_dir: &str) -> String {
    // No ui_skin.json: the folder's name
    if let Ok(text) = util::read_all_text(&combine(skin_dir, "ui_skin.json")) {
        if let Some(name) = UI_SKIN_NAME.captures(&text).map(|m| m[1].to_owned()).filter(|n| !n.is_empty()) {
            return name;
        }
    }
    file_name(skin_dir).to_owned()
}

/// `GlbPart`.
#[derive(Debug, Clone, PartialEq)]
pub struct GlbPart {
    pub mesh: Kn5Mesh,
    pub material_name: String,
    pub is_livery: bool,
}

/// Writes the car as .glb. Assetto Corsa is left-handed; glTF is right-handed. Turning one axis round (as before
/// only Z, to get the nose on -z) is a MIRROR IMAGE: it gives the right shape (a car is symmetrical) but mirrors
/// text and other asymmetrical decals in the game, even though it looked right in the 3D view here (found
/// 27-09-2026, on a reversed text decal on an Assetto Corsa car). The right conversion is a turn of 180 degrees
/// round the up axis (X and Z turned round together): that gives the same nose direction and the same shape, but
/// mirrors nothing, for a rotation does not change the handedness of the space.
pub struct AcGlb;

impl AcGlb {
    /// `AcGlb.Build(parts, flipZ, shiftV)`. `flip_z`: Assetto Corsa: 180 degrees round the up axis (X and Z), so
    /// that the nose comes on -z; other sources deliver points that are turned already. `shift_v`: AC: v lies in
    /// -1..0; a whole mesh with v <= 0 moves up a whole number.
    pub fn build(parts: &[GlbPart], flip_z: bool, shift_v: bool) -> PbResult<Vec<u8>> {
        let mut bin: Vec<u8> = Vec::new();
        let (mut views, mut accessors, mut meshes, mut nodes, mut materials): (Vec<Json>, Vec<Json>, Vec<Json>, Vec<Json>, Vec<Json>) =
            (Vec::new(), Vec::new(), Vec::new(), Vec::new(), Vec::new());
        let mut mat_index: Vec<String> = Vec::new();
        let out_of_range = || other(util::MSG_INDEX);

        fn add_view(bin: &mut Vec<u8>, views: &mut Vec<Json>, buf: &[u8], target: i32) -> usize {
            let pad = (4 - bin.len() % 4) % 4;
            bin.extend(std::iter::repeat_n(0u8, pad));
            views.push(Json::Obj(JsonObject::new().with("buffer", 0).with("byteOffset", bin.len()).with("byteLength", buf.len()).with("target", target)));
            bin.extend_from_slice(buf);
            views.len() - 1
        }
        fn add_accessor(accessors: &mut Vec<Json>, view: usize, component: i32, count: usize, kind: &str, min_max: Option<(&[f32; 3], &[f32; 3])>) -> usize {
            let mut accessor = JsonObject::new().with("bufferView", view).with("componentType", component).with("count", count).with("type", kind);
            if let Some((min, max)) = min_max {
                accessor.set("min", min.iter().map(|v| Json::from(*v)).collect::<Vec<_>>());
                accessor.set("max", max.iter().map(|v| Json::from(*v)).collect::<Vec<_>>());
            }
            accessors.push(Json::Obj(accessor));
            accessors.len() - 1
        }

        let any_second = parts.iter().any(|p| p.mesh.uv2.is_some());
        for part in parts {
            let m = &part.mesh;
            let n = m.position.len() / 3;
            if m.normal.len() < 3 * n || m.uv.len() < 2 * n {
                return Err(out_of_range());
            }
            let (mut pos, mut nrm, mut uv) = (vec![0f32; n * 3], vec![0f32; n * 3], vec![0f32; n * 2]);
            let (mut min, mut max) = ([f32::MAX; 3], [f32::MIN; 3]);
            // v usually lies in -1..0 in AC: a whole mesh with v <= 0 moves up a whole number
            let mut max_v = f32::MIN;
            for i in &m.index {
                if *i < 0 {
                    return Err(out_of_range());
                }
                let i = *i as usize;
                if i < n && m.uv[2 * i + 1] > max_v {
                    max_v = m.uv[2 * i + 1];
                }
            }
            let v_shift = if shift_v && max_v <= 0.001 { 1f32 } else { 0f32 };
            let rs = if flip_z { -1f32 } else { 1f32 }; // a rotation (X and Z round), no mirror image: see the text above AcGlb
            for i in 0..n {
                pos[3 * i] = rs * m.position[3 * i];
                pos[3 * i + 1] = m.position[3 * i + 1];
                pos[3 * i + 2] = rs * m.position[3 * i + 2];
                nrm[3 * i] = rs * m.normal[3 * i];
                nrm[3 * i + 1] = m.normal[3 * i + 1];
                nrm[3 * i + 2] = rs * m.normal[3 * i + 2];
                uv[2 * i] = m.uv[2 * i];
                uv[2 * i + 1] = m.uv[2 * i + 1] + v_shift;
                for k in 0..3 {
                    min[k] = util::min_f32(min[k], pos[3 * i + k]);
                    max[k] = util::max_f32(max[k], pos[3 * i + k]);
                }
            }
            let pv = add_view(&mut bin, &mut views, &f32_bytes(&pos), 34962);
            let nv = add_view(&mut bin, &mut views, &f32_bytes(&nrm), 34962);
            let uvv = add_view(&mut bin, &mut views, &f32_bytes(&uv), 34962);
            let pa = add_accessor(&mut accessors, pv, 5126, n, "VEC3", Some((&min, &max)));
            let na = add_accessor(&mut accessors, nv, 5126, n, "VEC3", None);
            let ua = add_accessor(&mut accessors, uvv, 5126, n, "VEC2", None);
            let mut ua2 = None;
            if any_second {
                let second = m.uv2.as_deref().unwrap_or(&m.uv);
                let view = add_view(&mut bin, &mut views, &f32_bytes(second), 34962);
                ua2 = Some(add_accessor(&mut accessors, view, 5126, n, "VEC2", None));
            }
            let mut idx = m.index.clone();
            if flip_z {
                // AC is left-handed: the winding always has to turn round, apart from the rotation above
                let mut t = 0;
                while t + 2 < idx.len() {
                    idx.swap(t + 1, t + 2);
                    t += 3;
                }
            }
            let wide = n > 65535;
            let index_bytes: Vec<u8> =
                if wide { idx.iter().flat_map(|i| i.to_le_bytes()).collect() } else { idx.iter().flat_map(|i| (*i as u16).to_le_bytes()).collect() };
            let iv = add_view(&mut bin, &mut views, &index_bytes, 34963);
            let ia = add_accessor(&mut accessors, iv, if wide { 5125 } else { 5123 }, idx.len(), "SCALAR", None);

            let mi = match mat_index.iter().position(|name| *name == part.material_name) {
                Some(mi) => mi,
                None => {
                    let glass = part.material_name.starts_with("GLASS_");
                    let color: [f32; 4] = if part.is_livery {
                        [0.85, 0.85, 0.87, 1.0]
                    } else if glass {
                        [0.25, 0.35, 0.45, 0.35]
                    } else {
                        [0.4, 0.4, 0.42, 1.0]
                    };
                    let mut material = JsonObject::new()
                        .with("name", &part.material_name)
                        .with(
                            "pbrMetallicRoughness",
                            JsonObject::new()
                                .with("baseColorFactor", color.iter().map(|c| Json::from(*c)).collect::<Vec<_>>())
                                .with("metallicFactor", 0.2f64)
                                .with("roughnessFactor", 0.5f64),
                        )
                        .with("doubleSided", true);
                    if glass {
                        material.set("alphaMode", "BLEND");
                    }
                    materials.push(Json::Obj(material));
                    mat_index.push(part.material_name.clone());
                    materials.len() - 1
                }
            };
            let mut attributes = JsonObject::new().with("POSITION", pa).with("NORMAL", na).with("TEXCOORD_0", ua);
            if let Some(ua2) = ua2 {
                attributes.set("TEXCOORD_1", ua2);
            }
            let primitive = JsonObject::new().with("attributes", attributes).with("indices", ia).with("material", mi);
            let node_name = last_segment(&m.path);
            meshes.push(Json::Obj(JsonObject::new().with("name", node_name).with("primitives", vec![Json::Obj(primitive)])));
            nodes.push(Json::Obj(JsonObject::new().with("name", node_name).with("mesh", meshes.len() - 1)));
        }
        let pad = (4 - bin.len() % 4) % 4;
        bin.extend(std::iter::repeat_n(0u8, pad));
        let scene_nodes: Vec<Json> = (0..nodes.len()).map(Json::from).collect();
        let gltf = JsonObject::new()
            .with("asset", JsonObject::new().with("version", "2.0").with("generator", "PaintBooth Assetto Corsa car library"))
            .with("scene", 0)
            .with("scenes", vec![Json::Obj(JsonObject::new().with("nodes", scene_nodes))])
            .with("nodes", nodes)
            .with("meshes", meshes)
            .with("materials", materials)
            .with("accessors", accessors)
            .with("bufferViews", views)
            .with("buffers", vec![Json::Obj(JsonObject::new().with("byteLength", bin.len()))]);
        let mut json = gltf.to_json_string().into_bytes();
        let json_pad = (4 - json.len() % 4) % 4;
        json.extend(std::iter::repeat_n(0x20u8, json_pad));
        Ok(glb_container(&json, &bin))
    }
}
