use super::{err, json, GlbPart, Result, Value, Variant};
use pitcrew_services::game_server::paint_booth::ac_kn5::Kn5Mesh;
use roxmltree::{Document, Node};
use std::collections::HashMap;
type Matrix = [f32; 16];
const ID: Matrix = [
    1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1.,
];
fn matrix(parent: Matrix, local: Matrix) -> Matrix {
    std::array::from_fn(|i| {
        (0..4)
            .map(|k| parent[(i / 4) * 4 + k] * local[4 * k + i % 4])
            .sum()
    })
}
fn transform(v: [f32; 3], w: &Matrix, point: bool, z_up: bool) -> [f32; 3] {
    let o: [f32; 3] = std::array::from_fn(|i| {
        v[0] * w[i * 4]
            + v[1] * w[i * 4 + 1]
            + v[2] * w[i * 4 + 2]
            + if point { w[i * 4 + 3] } else { 0. }
    });
    if z_up {
        [-o[0], o[2], o[1]]
    } else {
        o
    }
}
fn sub<'a, 'b>(n: Node<'a, 'b>, tag: &str) -> Option<Node<'a, 'b>> {
    n.children().find(|c| c.has_tag_name(tag))
}
fn numbers<T: std::str::FromStr>(n: Node, limit: usize) -> Result<Vec<T>> {
    let mut out = vec![];
    for s in n.text().unwrap_or("").split_ascii_whitespace() {
        if out.len() >= limit {
            return Err("Collada element too large".into());
        }
        out.push(s.parse().map_err(|_| "Invalid Collada number")?);
    }
    Ok(out)
}
fn src<'a>(n: Node<'a, '_>, field: &str) -> &'a str {
    n.attribute(field).unwrap_or("").trim_start_matches('#')
}
fn num(n: Node, k: &str) -> usize {
    n.attribute(k).and_then(|v| v.parse().ok()).unwrap_or(0)
}
const SKIP: &[&str] = &[
    "strut",
    "spring",
    "arm_",
    "_arm",
    "lowerarm",
    "upperarm",
    "shock",
    "subframe",
    "swaybar",
    "halfshaft",
    "driveshaft",
    "hub_",
    "_hub",
    "tierod",
    "steeringbox",
    "_diff",
    "diff_",
    "transfercase",
    "fueltank",
    "heatshield",
    "radiator",
    "radsupport",
    "intercooler",
    "exhaust",
    "hinge",
    "engine",
    "gearbox",
    "interior",
    "seat",
    "wheel",
    "tire",
    "rim",
    "brake",
    "caliper",
    "disc",
    "axle",
    "suspension",
    "rollcage",
    "_lod",
    "dash",
    "steering",
    "pedal",
    "gauge",
];
struct Surface<'a, 'b> {
    g: Node<'a, 'b>,
    p: Node<'a, 'b>,
    name: String,
    material: String,
    world: Matrix,
}
pub(super) fn parts(
    xml: &str,
    variants: &[Variant],
    wanted: Option<&str>,
) -> Result<(Vec<GlbPart>, String, Vec<Value>)> {
    let doc = Document::parse(xml).map_err(err)?;
    let mut nodes = HashMap::new();
    for n in doc.descendants().filter(Node::is_element) {
        if let Some(id) = n.attribute("id") {
            nodes.insert(id, n);
        }
    }
    let z_up = doc
        .descendants()
        .find(|n| n.has_tag_name("up_axis"))
        .and_then(|n| n.text())
        == Some("Z_UP");
    let mut surfaces = vec![];
    let mut counts: HashMap<String, usize> = HashMap::new();
    for inst in doc
        .descendants()
        .filter(|n| n.has_tag_name("instance_geometry"))
    {
        let Some(g) = nodes.get(src(inst, "url")).and_then(|&n| sub(n, "mesh")) else {
            continue;
        };
        let name = inst
            .parent_element()
            .and_then(|n| n.attribute("name").or_else(|| n.attribute("id")))
            .unwrap_or("");
        let lc = name.to_lowercase();
        if SKIP.iter().any(|k| lc.contains(k)) {
            continue;
        }
        let mut world = ID;
        let chain: Vec<_> = inst
            .ancestors()
            .filter(|n| n.has_tag_name("node"))
            .collect();
        for n in chain.into_iter().rev() {
            if let Some(n) = sub(n, "matrix") {
                let v: Matrix = numbers(n, 16)?
                    .try_into()
                    .map_err(|_| "Invalid Collada matrix")?;
                world = matrix(world, v);
            }
        }
        for p in g.children().filter(|n| n.has_tag_name("triangles")) {
            let symbol = p.attribute("material").unwrap_or("");
            let target = inst
                .descendants()
                .find(|n| {
                    n.has_tag_name("instance_material") && n.attribute("symbol") == Some(symbol)
                })
                .map(|n| src(n, "target"))
                .unwrap_or(symbol);
            let material = nodes
                .get(target)
                .and_then(|n| n.attribute("name"))
                .unwrap_or(target)
                .to_owned();
            if variants
                .iter()
                .any(|v| v.mat.eq_ignore_ascii_case(&material))
            {
                *counts.entry(material.clone()).or_default() += num(p, "count").min(5_000_000);
            }
            if surfaces.len() >= 100_000 {
                return Err("Too many Collada surfaces".into());
            }
            surfaces.push(Surface {
                g,
                p,
                name: name.into(),
                material,
                world,
            });
        }
    }
    let mut candidates: Vec<_> = counts.into_iter().collect();
    candidates.sort_by(|a, b| b.1.cmp(&a.1).then(a.0.cmp(&b.0)));
    let chosen = wanted
        .and_then(|m| candidates.iter().find(|c| c.0.eq_ignore_ascii_case(m)))
        .or_else(|| candidates.first())
        .ok_or("No paintable Collada surface")?
        .0
        .clone();
    let uv = variants
        .iter()
        .find(|v| v.mat.eq_ignore_ascii_case(&chosen))
        .map_or(0, |v| v.uv);
    let mut parts = vec![];
    let mut total = 0usize;
    for s in surfaces {
        let paint = s.material.eq_ignore_ascii_case(&chosen);
        let glass = s.material.to_lowercase().contains("glass")
            && !s.material.to_lowercase().contains("invisible");
        if !paint && !glass {
            continue;
        }
        let mesh = flatten(&s, &nodes, uv, z_up, parts.len() as i32, 6_000_000 - total)?;
        total += mesh.index.len();
        if mesh.index.len() >= 3 {
            parts.push(GlbPart {
                mesh,
                material_name: format!("{}_{}", if paint { "PAINT" } else { "GLASS" }, s.material),
                is_livery: paint,
            });
        }
    }
    if !parts.iter().any(|p| p.is_livery) {
        return Err("No paintable Collada triangles".into());
    }
    Ok((
        parts,
        chosen,
        candidates
            .into_iter()
            .take(8)
            .map(|(name, tris)| json!({"name":name,"tris":tris}))
            .collect(),
    ))
}
struct Input {
    data: Vec<f32>,
    stride: usize,
    offset: usize,
}
impl Input {
    fn fetch<const N: usize>(&self, c: &[usize]) -> Result<[f32; N]> {
        let idx = c[self.offset]
            .checked_mul(self.stride)
            .ok_or("Collada index overflow")?;
        let end = idx.checked_add(N).ok_or("Collada index overflow")?;
        self.data
            .get(idx..end)
            .ok_or("Invalid Collada vertex")?
            .try_into()
            .map_err(err)
    }
}
fn flatten<'a, 'b>(
    s: &Surface<'a, 'b>,
    nodes: &HashMap<&str, Node<'a, 'b>>,
    uv: usize,
    z_up: bool,
    id: i32,
    limit: usize,
) -> Result<Kn5Mesh> {
    let mut attrs = HashMap::new();
    let mut width = 0;
    for n in s.p.children().filter(|n| n.has_tag_name("input")) {
        let offset = num(n, "offset");
        if offset >= 16 {
            return Err("Invalid Collada index layout".into());
        }
        width = width.max(offset + 1);
        let mut semantic = src(n, "semantic");
        let mut sid = src(n, "source");
        if semantic == "VERTEX" {
            let Some(v) = nodes.get(sid).and_then(|v| {
                v.children().find(|c| {
                    c.has_tag_name("input") && c.attribute("semantic") == Some("POSITION")
                })
            }) else {
                continue;
            };
            semantic = "POSITION";
            sid = src(v, "source");
        }
        let Some(source) =
            s.g.children()
                .find(|c| c.has_tag_name("source") && c.attribute("id") == Some(sid))
        else {
            continue;
        };
        let Some(fa) = sub(source, "float_array") else {
            continue;
        };
        let stride = source
            .descendants()
            .find(|c| c.has_tag_name("accessor"))
            .map_or(1, |c| num(c, "stride").max(1));
        attrs.insert(
            (semantic, num(n, "set")),
            Input {
                data: numbers(fa, 20_000_000)?,
                stride,
                offset,
            },
        );
    }
    let Some(pos) = attrs.get(&("POSITION", 0)) else {
        return Ok(Default::default());
    };
    if width == 0 {
        return Ok(Default::default());
    }
    let Some(p) = sub(s.p, "p") else {
        return Ok(Default::default());
    };
    let ix: Vec<usize> = numbers(p, limit.saturating_mul(width))?;
    if ix.len() % (width * 3) != 0 {
        return Err("Incomplete Collada triangles".into());
    }
    let primary = attrs
        .get(&("TEXCOORD", uv))
        .or_else(|| attrs.get(&("TEXCOORD", 0)));
    let alt = attrs.get(&("TEXCOORD", 1 - uv.min(1)));
    let normal = attrs.get(&("NORMAL", 0));
    let mut mesh = Kn5Mesh {
        path: s.name.clone(),
        material: id,
        uv2: alt.map(|_| vec![]),
        ..Default::default()
    };
    let mut seen: HashMap<[usize; 4], i32> = HashMap::new();
    for corner in ix.chunks_exact(width) {
        let key = [
            corner[pos.offset],
            normal.map_or(usize::MAX, |v| corner[v.offset]),
            primary.map_or(usize::MAX, |v| corner[v.offset]),
            alt.map_or(usize::MAX, |v| corner[v.offset]),
        ];
        if let Some(idx) = seen.get(&key) {
            mesh.index.push(*idx);
            continue;
        }
        let idx = seen.len() as i32;
        seen.insert(key, idx);
        mesh.index.push(idx);
        mesh.position
            .extend(transform(pos.fetch(corner)?, &s.world, true, z_up));
        let n = normal
            .map(|v| v.fetch(corner))
            .transpose()?
            .unwrap_or([0., 0., 1.]);
        mesh.normal.extend(transform(n, &s.world, false, z_up));
        let [u, v] = primary
            .map(|v| v.fetch(corner))
            .transpose()?
            .unwrap_or([0., 0.]);
        mesh.uv.extend([u, 1. - v]);
        if let (Some(a), Some(out)) = (alt, mesh.uv2.as_mut()) {
            let [u, v] = a.fetch(corner)?;
            out.extend([u, 1. - v]);
        }
    }
    Ok(mesh)
}
