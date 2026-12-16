//! Carlo's drawing from a model already installed by the player. Keep only the
//! two shaded views. PaintBooth owns model conversion and its local cache.
use super::{game_ams2, game_bng, game_files, AcLibrary, CarEntry, Game, PaintBoothHost};
use eframe::egui::{Color32, ColorImage};
use serde_json::Value;
use std::{collections::HashSet, path::Path};
use unicode_normalization::{char::is_combining_mark, UnicodeNormalization};

const PIXELS_PER_M: f32 = 160.;
const MAX_TRIANGLES: usize = 1_500_000;
const MAX_GLB: usize = 192 << 20;
type Point = [f32; 3];
type Triangle = [Point; 3];

pub(crate) struct CarModel {
    pub model_name: String,
    pub source_name: String,
    pub same_game: bool,
    /// Front at the top. (0,0) represents min X, min Z.
    pub top: ColorImage,
    /// Right side, front to the right. (0,0) represents max Z, max Y.
    pub side: ColorImage,
    pub min: Point,
    pub max: Point,
    pub front_axle_z: f32,
    pub rear_axle_z: f32,
    pub wheel_radius: f32,
    pub ground_y: f32,
    pub half_track: f32,
}

fn source(game: &str) -> Option<Game> {
    let name = game.trim().to_ascii_lowercase();
    if name.contains("automobilista") || name == "ams2" {
        Some(Game::Ams2)
    } else if name.contains("beamng") {
        Some(Game::BeamNg)
    } else if matches!(name.as_str(), "assetto corsa" | "ac") {
        Some(Game::Assetto)
    } else {
        None
    }
}

fn tokens(name: &str) -> HashSet<String> {
    let plain = name
        .nfd()
        .filter(|c| !is_combining_mark(*c))
        .collect::<String>()
        .to_ascii_lowercase();
    plain
        .split(|c: char| !c.is_ascii_alphanumeric())
        .filter_map(|word| match word {
            "" | "ks" | "the" | "car" | "evo2" | "rss" | "vrc" | "low" | "high" | "downforce" | "v1" | "v2" | "v3"
            | "v4" => None,
            "vw" => Some("volkswagen".into()),
            "merc" => Some("mercedes".into()),
            _ => Some(word.to_owned()),
        })
        .collect()
}

// The same ranking as CarModelFinder. A folder id is authoritative only in
// its own sim. Otherwise count the distinctive words of the make and model.
fn score(car: &CarEntry, own: bool, id: &str, wanted: &HashSet<String>) -> f32 {
    if own && car.id.eq_ignore_ascii_case(id) {
        return 2.;
    }
    let names = tokens(&format!("{} {}", car.name, car.id));
    let common = wanted.intersection(&names).count();
    if common == 0 {
        return 0.;
    }
    let divisor = wanted.len().max(names.len().min(wanted.len() + 2));
    common as f32 / divisor as f32 + if own { 0.05 } else { 0. }
}

fn model_bytes(profile: &Path, game: Game, root: &str, entry: &CarEntry) -> Option<Vec<u8>> {
    let file = match game {
        Game::Assetto => {
            let library = AcLibrary::new(PaintBoothHost::new(profile.to_str()?.into()));
            library.build_car(root, &entry.id, None).ok()?.0.into()
        }
        Game::Ams2 => game_ams2::model(profile, Path::new(root), entry).ok()?.0,
        Game::BeamNg => {
            return game_bng::model(Path::new(root), entry, None)
                .ok()
                .map(|(bytes, _)| bytes)
        }
        Game::Lmu => return None,
    };
    game_files::read_bounded(&file, MAX_GLB).ok()
}

/// Call on a worker thread. The session name is used for matching only.
/// Files are opened by the existing local readers with ids from their own catalogues.
pub(crate) fn car_model(profile: &Path, game: &str, car: &str) -> Option<CarModel> {
    if car.trim().is_empty() {
        return None;
    }
    let profile = profile.join("PaintBooth");
    let own = source(game);
    let name = car.trim().to_ascii_lowercase();
    let id = name
        .rsplit_once('-')
        .filter(|(_, suffix)| matches!(suffix.trim(), "low downforce" | "medium downforce" | "high downforce"))
        .map_or(name.as_str(), |(id, _)| id.trim_end());
    let wanted = tokens(car);
    let mut ranked = Vec::new();
    for sim in [Game::Ams2, Game::Assetto, Game::BeamNg] {
        let host = PaintBoothHost::new(profile.to_str()?.into());
        let Ok((root, entries)) = sim.catalog(host, None) else {
            continue;
        };
        for entry in entries.into_iter().filter(|e| e.available) {
            let s = score(&entry, Some(sim) == own, id, &wanted);
            if s >= 0.60 {
                ranked.push((s, sim, root.clone(), entry));
            }
        }
    }
    ranked.sort_by(|a, b| b.0.total_cmp(&a.0));
    ranked.into_iter().take(3).find_map(|(_, sim, root, entry)| {
        let bytes = model_bytes(&profile, sim, &root, &entry)?;
        let mesh = Mesh::decode(&bytes)?;
        let name = match sim {
            Game::Ams2 => "Automobilista 2",
            Game::Assetto => "Assetto Corsa",
            Game::BeamNg => "BeamNG.drive",
            Game::Lmu => return None,
        };
        mesh.draw(entry.name, name, Some(sim) == own)
    })
}

fn number(v: &Value) -> Option<usize> {
    usize::try_from(v.as_u64()?).ok()
}

/// A strided view into the binary buffer of a local PaintBooth GLB. External
/// URIs are never followed. Validate the entire view before reading any element.
struct Accessor<'a> {
    data: &'a [u8],
    stride: usize,
    count: usize,
    size: usize,
}
impl<'a> Accessor<'a> {
    fn read(doc: &Value, bin: &'a [u8], index: &Value, position: bool) -> Option<Self> {
        let a = doc["accessors"].get(number(index)?)?;
        let view = doc["bufferViews"].get(number(&a["bufferView"])?)?;
        if number(&view["buffer"])? != 0 || a.get("sparse").is_some() {
            return None;
        }
        let size = match (a["type"].as_str()?, number(&a["componentType"])?, position) {
            ("VEC3", 5126, true) => 12,
            ("SCALAR", 5121, false) => 1,
            ("SCALAR", 5123, false) => 2,
            ("SCALAR", 5125, false) => 4,
            _ => return None,
        };
        let count = number(&a["count"])?;
        let stride = number(&view["byteStride"]).unwrap_or(size);
        if count == 0 || stride < size {
            return None;
        }
        let offset = number(&view["byteOffset"]).unwrap_or(0);
        let data = bin
            .get(offset..)?
            .get(..number(&view["byteLength"])?)?
            .get(number(&a["byteOffset"]).unwrap_or(0)..)?;
        if (count - 1).checked_mul(stride)?.checked_add(size)? > data.len() {
            return None;
        }
        Some(Self {
            data,
            stride,
            count,
            size,
        })
    }
    fn index(&self, i: usize) -> usize {
        let b = &self.data[i * self.stride..];
        match self.size {
            1 => usize::from(b[0]),
            2 => usize::from(u16::from_le_bytes([b[0], b[1]])),
            _ => u32::from_le_bytes([b[0], b[1], b[2], b[3]]) as usize,
        }
    }
    fn point(&self, i: usize) -> Option<Point> {
        if i >= self.count {
            return None;
        }
        let b = &self.data[i * self.stride..];
        let f = |i: usize| f32::from_le_bytes([b[i], b[i + 1], b[i + 2], b[i + 3]]);
        Some([f(0), f(4), f(8)])
    }
}

// Column-major transforms for the mesh nodes, as in GlbMesh.Load.
type Matrix = [f32; 16];
const IDENTITY: Matrix = [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1.];
fn transform(m: &Matrix, [x, y, z]: Point) -> Point {
    std::array::from_fn(|i| m[i] * x + m[i + 4] * y + m[i + 8] * z + m[i + 12])
}
fn local_matrix(n: &Value) -> Option<Matrix> {
    if let Some(mat) = n.get("matrix") {
        return serde_json::from_value(mat.clone()).ok();
    }
    let xyz = |field: &str, default: Point| {
        n.get(field)
            .map_or(Some(default), |v| serde_json::from_value(v.clone()).ok())
    };
    let [a, b, c] = xyz("scale", [1.; 3])?;
    let [u, v, t] = xyz("translation", [0.; 3])?;
    let [x, y, z, w]: [f32; 4] = n
        .get("rotation")
        .map_or(Some([0., 0., 0., 1.]), |r| serde_json::from_value(r.clone()).ok())?;
    Some([
        (1. - 2. * (y * y + z * z)) * a,
        2. * (x * y + z * w) * a,
        2. * (x * z - y * w) * a,
        0.,
        2. * (x * y - z * w) * b,
        (1. - 2. * (x * x + z * z)) * b,
        2. * (y * z + x * w) * b,
        0.,
        2. * (x * z + y * w) * c,
        2. * (y * z - x * w) * c,
        (1. - 2. * (x * x + y * y)) * c,
        0.,
        u,
        v,
        t,
        1.,
    ])
}

fn instances(doc: &Value) -> Option<Vec<(usize, Matrix)>> {
    let Some(nodes) = doc["nodes"].as_array() else {
        return Some((0..doc["meshes"].as_array()?.len()).map(|i| (i, IDENTITY)).collect());
    };
    let children: HashSet<_> = nodes
        .iter()
        .flat_map(|n| n["children"].as_array().into_iter().flatten().filter_map(number))
        .collect();
    let mut todo: Vec<_> = (0..nodes.len())
        .rev()
        .filter(|i| !children.contains(i))
        .map(|i| (i, IDENTITY, 0))
        .collect();
    let mut seen = HashSet::new();
    let mut result = Vec::new();
    while let Some((i, parent, depth)) = todo.pop() {
        if depth > 32 || !seen.insert(i) {
            return None;
        }
        let node = nodes.get(i)?;
        let local = local_matrix(node)?;
        let matrix: Matrix =
            std::array::from_fn(|i| (0..4).map(|k| parent[i % 4 + 4 * k] * local[4 * (i / 4) + k]).sum());
        if let Some(value) = node.get("mesh") {
            result.push((number(value)?, matrix));
        }
        for child in node["children"].as_array().into_iter().flatten().rev() {
            todo.push((number(child)?, matrix, depth + 1));
        }
    }
    Some(result)
}

struct Mesh {
    min: Point,
    max: Point,
    triangles: Vec<Triangle>,
}
impl Mesh {
    fn decode(bytes: &[u8]) -> Option<Self> {
        let word = |i: usize| Some(u32::from_le_bytes(bytes.get(i..i + 4)?.try_into().ok()?) as usize);
        if bytes.len() > MAX_GLB
            || word(0)? != 0x4654_6c67
            || word(4)? != 2
            || word(8)? != bytes.len()
            || word(16)? != 0x4e4f_534a
        {
            return None;
        }
        let json_len = word(12)?;
        if json_len > 16 << 20 {
            return None;
        }
        let end = 20 + json_len;
        let doc: Value = serde_json::from_slice(bytes.get(20..end)?).ok()?;
        if word(end + 4)? != 0x004e_4942 {
            return None;
        }
        let bin = bytes.get(end + 8..)?.get(..word(end)?)?;
        let mut mesh = Self {
            min: [f32::INFINITY; 3],
            max: [f32::NEG_INFINITY; 3],
            triangles: Vec::new(),
        };
        let mut budget = MAX_TRIANGLES;
        'nodes: for (id, matrix) in instances(&doc)? {
            let transform_needed = matrix != IDENTITY;
            for primitive in doc["meshes"].get(id)?["primitives"].as_array()? {
                if number(&primitive["mode"]).unwrap_or(4) != 4 {
                    continue;
                }
                let pos = Accessor::read(&doc, bin, &primitive["attributes"]["POSITION"], true)?;
                let indices = match primitive.get("indices") {
                    Some(index) => Some(Accessor::read(&doc, bin, index, false)?),
                    None => None,
                };
                let count = indices.as_ref().map_or(pos.count, |i| i.count) / 3;
                for face in 0..count {
                    if budget == 0 {
                        break 'nodes;
                    }
                    budget -= 1;
                    let mut tri = [[0.; 3]; 3];
                    for (k, v) in tri.iter_mut().enumerate() {
                        let n = face * 3 + k;
                        let p = pos.point(indices.as_ref().map_or(n, |idx| idx.index(n)))?;
                        *v = if transform_needed { transform(&matrix, p) } else { p };
                        for axis in 0..3 {
                            if !v[axis].is_finite() {
                                return None;
                            }
                            mesh.min[axis] = mesh.min[axis].min(v[axis]);
                            mesh.max[axis] = mesh.max[axis].max(v[axis]);
                        }
                    }
                    mesh.triangles.push(tri);
                }
            }
        }
        if mesh.triangles.len() < 50 || (0..3).any(|axis| !(0.02..=20.).contains(&(mesh.max[axis] - mesh.min[axis]))) {
            return None;
        }
        Some(mesh)
    }

    fn draw(&self, model_name: String, source_name: &str, same_game: bool) -> Option<CarModel> {
        let top = self.raster(false)?.image;
        let side = self.raster(true)?;
        let (front_axle_z, rear_axle_z, wheel_radius) = self.wheels(&side);
        Some(CarModel {
            model_name,
            source_name: source_name.to_owned(),
            same_game,
            top,
            side: side.image,
            min: self.min,
            max: self.max,
            front_axle_z,
            rear_axle_z,
            wheel_radius,
            ground_y: self.min[1] - 0.03,
            half_track: ((self.max[0] - self.min[0]) * 0.5 - 0.16).max(0.5),
        })
    }

    fn raster(&self, side: bool) -> Option<Canvas> {
        let size = |axis: usize| ((self.max[axis] - self.min[axis]) * PIXELS_PER_M).ceil() as usize + 2;
        let [w, h] = if side { [size(2), size(1)] } else { [size(0), size(2)] };
        if w * h > 4_000_000 {
            return None;
        }
        let mut depth = vec![f32::NEG_INFINITY; w * h];
        let mut image = ColorImage::new([w, h], Color32::TRANSPARENT);
        let light = if side { [0.75, 0.55, -0.35] } else { [-0.35, 0.8, -0.5] };
        let light = unit(light)?;
        let project = |[x, y, z]: Point| {
            if side {
                [(self.max[2] - z) * PIXELS_PER_M, (self.max[1] - y) * PIXELS_PER_M, x]
            } else {
                [(x - self.min[0]) * PIXELS_PER_M, (z - self.min[2]) * PIXELS_PER_M, y]
            }
        };
        // Bound work for malformed geometry with many huge overlapping faces.
        let mut remaining = 160_000_000usize;
        for &[a, b, c] in &self.triangles {
            let [x, y, z] = [b[0] - a[0], b[1] - a[1], b[2] - a[2]];
            let [i, j, k] = [c[0] - a[0], c[1] - a[1], c[2] - a[2]];
            let Some(normal) = unit([y * k - z * j, z * i - x * k, x * j - y * i]) else {
                continue;
            };
            let sign = if normal[if side { 0 } else { 1 }] < 0. { -1. } else { 1. };
            let diffuse = sign * (normal[0] * light[0] + normal[1] * light[1] + normal[2] * light[2]);
            let [au, av, ad] = project(a);
            let [bu, bv, bd] = project(b);
            let [cu, cv, cd] = project(c);
            let u0 = au.min(bu).min(cu).floor() as usize;
            let u1 = (au.max(bu).max(cu).ceil() as usize).min(w - 1);
            let v0 = av.min(bv).min(cv).floor() as usize;
            let v1 = (av.max(bv).max(cv).ceil() as usize).min(h - 1);
            remaining = remaining.checked_sub((u1 + 1 - u0) * (v1 + 1 - v0))?;
            let area = (bu - au) * (cv - av) - (bv - av) * (cu - au);
            let edge_on = area.abs() < 1e-9;
            let shade = if edge_on { 0.3 } else { 0.22 + 0.78 * diffuse.max(0.) };
            let color = Color32::from_rgb(
                (16. + 62. * shade * shade + 14. * shade) as u8,
                (20. + 70. * shade * shade + 16. * shade) as u8,
                (34. + 96. * shade * shade + 24. * shade) as u8,
            );
            for v in v0..=v1 {
                let py = v as f32 + 0.5;
                for u in u0..=u1 {
                    let px = u as f32 + 0.5;
                    let z = if edge_on {
                        // Thin wings and splitters remain visible from the side.
                        ad.max(bd).max(cd)
                    } else {
                        let x = ((bu - px) * (cv - py) - (bv - py) * (cu - px)) / area;
                        let y = ((cu - px) * (av - py) - (cv - py) * (au - px)) / area;
                        let z = 1. - x - y;
                        if x < -0.01 || y < -0.01 || z < -0.01 {
                            continue;
                        }
                        x * ad + y * bd + z * cd
                    };
                    let pos = v * w + u;
                    if z > depth[pos] {
                        depth[pos] = z;
                        image.pixels[pos] = color;
                    }
                }
            }
        }
        let covered = |i: usize| depth[i].is_finite();
        if !depth.iter().any(|d| d.is_finite()) {
            return None;
        }
        for v in 0..h {
            for u in 0..w {
                let i = v * w + u;
                if covered(i)
                    && (u == 0
                        || v == 0
                        || u == w - 1
                        || v == h - 1
                        || !covered(i - 1)
                        || !covered(i + 1)
                        || !covered(i - w)
                        || !covered(i + w))
                {
                    image.pixels[i] = Color32::from_rgb(0x46, 0x52, 0x6E);
                }
            }
        }
        Some(Canvas { image, depth })
    }

    // Only the outside of the body counts. Inner arch liners would otherwise
    // fill the opening and move the wheel centres into the sill.
    fn wheels(&self, side: &Canvas) -> (f32, f32, f32) {
        let [w, h] = side.image.size;
        let outer = self.max[0] - 0.22;
        let bottom: Vec<_> = (0..w)
            .map(|u| (0..h).rev().find(|&v| side.depth[v * w + u] >= outer))
            .collect();
        let lowest = bottom.iter().flatten().copied().max().unwrap_or(h - 1);
        let threshold = lowest.saturating_sub((0.1 * PIXELS_PER_M) as usize);
        let margin = w / 8;
        let arch = |from: usize, to: usize| -> Option<(f32, f32)> {
            let (peak, top) = (from..=to)
                .filter_map(|u| Some((u, bottom[u]?)))
                .min_by_key(|(_, y)| *y)?;
            if top >= threshold {
                return None;
            }
            let above = |i: usize| bottom[i].is_some_and(|v| v < threshold);
            let (mut l, mut r) = (peak, peak);
            while l > 0 && above(l - 1) {
                l -= 1;
            }
            while r + 1 < w && above(r + 1) {
                r += 1;
            }
            let span = (r + 1 - l) as f32 / PIXELS_PER_M;
            if span < 0.4 {
                return None;
            }
            let center = if span > 1. || l < margin || r >= w - margin {
                peak as f32
            } else {
                (l + r) as f32 * 0.5
            };
            Some((
                self.max[2] - center / PIXELS_PER_M,
                self.max[1] - top as f32 / PIXELS_PER_M,
            ))
        };
        let rear = arch(margin, w * 2 / 5);
        let front = arch(w * 3 / 5, w - 1 - margin);
        let inset = (self.max[2] - self.min[2]) / 6.;
        let radius = match (front, rear) {
            (None, None) => 0.33,
            (Some((_, a)), Some((_, b))) => ((a + b) * 0.5 - self.min[1]) * 0.5,
            (Some((_, top)), _) | (_, Some((_, top))) => (top - self.min[1]) * 0.5,
        };
        (
            front.map_or(self.min[2] + inset, |a| a.0),
            rear.map_or(self.max[2] - inset, |a| a.0),
            radius.clamp(0.27, 0.40),
        )
    }
}
struct Canvas {
    image: ColorImage,
    depth: Vec<f32>,
}
fn unit([x, y, z]: Point) -> Option<Point> {
    let length = (x * x + y * y + z * z).sqrt();
    (length.is_finite() && length >= 1e-12).then(|| [x / length, y / length, z / length])
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_services::game_server::paint_booth::ams2_meb::{self, Meb, MebGroup};
    #[test]
    fn exact_game_id_and_matching_models_outrank_unrelated_cars() {
        let mut entry = CarEntry {
            id: "ks_ferrari_488_gt3".into(),
            name: "Férrari 488 GT3".into(),
            available: true,
            folder: String::new(),
        };
        assert_eq!(score(&entry, true, &entry.id, &tokens("Ferrari")), 2.);
        assert!(score(&entry, false, "", &tokens("Ferrari 488 GT3 - Low Downforce")) >= 0.6);
        assert!(score(&entry, true, "", &tokens("Ferrari F40")) < 0.6);
        entry.name = "Volkswagen Golf".into();
        entry.id = "golf".into();
        assert_eq!(score(&entry, false, "", &tokens("VW Golf")), 1.);
        assert!(source("Assetto Corsa Competizione").is_none());
        assert!(source("Automobilista 2") == Some(Game::Ams2));
        assert!(source("AC") == Some(Game::Assetto));
    }

    fn body() -> Vec<u8> {
        // Synthetic sloped roof and a side, subdivided along the car's length.
        let mut positions = vec![];
        let mut faces = vec![];
        for i in 0..=16u16 {
            let z = -2. + f32::from(i) * 0.25;
            positions.extend([1., 1., z, -1., 1., z, -1., 0., z]);
            if i < 16 {
                let p = i * 3;
                faces.extend([
                    p,
                    p + 1,
                    p + 3,
                    p + 1,
                    p + 4,
                    p + 3,
                    p + 1,
                    p + 2,
                    p + 4,
                    p + 2,
                    p + 5,
                    p + 4,
                ]);
            }
        }
        let mesh = Meb {
            n_verts: 51,
            positions,
            groups: vec![MebGroup {
                material: "test".into(),
                faces,
            }],
            ..Default::default()
        };
        ams2_meb::build_glb(&[("synthetic".into(), mesh)], &[]).unwrap()
    }
    #[test]
    fn paintbooth_mesh_draws_transparent_metric_views_and_estimates_open_wheel_positions() {
        let bytes = body();
        let mesh = Mesh::decode(&bytes).unwrap();
        let model = mesh.draw("test".into(), "AMS2", true).unwrap();
        assert_eq!(model.top.size, [322, 642]);
        assert_eq!(model.side.size, [642, 162]);
        assert_eq!(model.min, [-1., 0., -2.]);
        assert_eq!(model.max, [1., 1., 2.]);
        assert_eq!(model.top[(321, 641)], Color32::TRANSPARENT);
        assert!(model.top[(150, 300)].a() == 255 && model.side[(320, 80)].a() == 255);
        assert!((model.front_axle_z + 4. / 3.).abs() < 0.001 && (model.rear_axle_z - 4. / 3.).abs() < 0.001);
        assert_eq!(model.wheel_radius, 0.33);
        assert_eq!(model.ground_y, -0.03);
        assert!((model.half_track - 0.84).abs() < 0.0001);
        assert_eq!(
            (&model.model_name[..], &model.source_name[..], model.same_game),
            ("test", "AMS2", true)
        );
        assert!(Mesh::decode(&bytes[..bytes.len() - 1]).is_none());
    }
    #[test]
    fn wheel_arch_locations_ignore_recessed_inner_panels() {
        let mesh = Mesh::decode(&body()).unwrap();
        let mut side = mesh.raster(true).unwrap();
        let [w, h] = side.image.size;
        for x in (100..=196).chain(448..=544) {
            for y in 56..h {
                side.depth[y * w + x] = 0.5;
            }
        }
        let (front, rear, radius) = mesh.wheels(&side);
        assert!((front - (2. - 496. / 160.)).abs() < 0.001);
        assert!((rear - (2. - 148. / 160.)).abs() < 0.001);
        assert!((radius - 0.328125).abs() < 0.001);
    }
}
