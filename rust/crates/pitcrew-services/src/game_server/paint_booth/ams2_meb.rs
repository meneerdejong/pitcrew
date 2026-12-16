//! Port of `Ams2Meb.cs`: reads AMS2's .meb meshes (format notes of Nenkai/PCarsTools) and writes a glTF (.glb) of
//! them. The C# is itself a 1-to-1 port of PaintBooth's app/server/meb.js; the outcome has to be equal byte for byte.

use std::fmt::Write as _;

use super::util::{self, bc_f32, bc_i32, bc_u16, bc_u32, byte_at, f32_bytes, latin1, other};
use super::{PbError, PbResult};
use crate::phrases::dotnet;

/// `MebGroup`: a triangle group of a mesh: the material path and the indexes (3 per triangle).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MebGroup {
    pub material: String,
    pub faces: Vec<u16>,
}

/// `Meb`: what was read of one .meb file.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Meb {
    pub name: String,
    pub n_verts: i32,
    pub positions: Vec<f32>,
    pub normals: Option<Vec<f32>>,
    /// Set number and its uv pairs, in the order of the file.
    pub uv_sets: Vec<(i32, Vec<f32>)>,
    pub groups: Vec<MebGroup>,
}

impl Meb {
    pub fn uv_set(&self, sidx: i32) -> Option<&[f32]> {
        self.uv_sets.iter().find(|(s, _)| *s == sidx).map(|(_, uv)| uv.as_slice())
    }
}

/// `UvCandidate`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct UvCandidate {
    pub sidx: i32,
    pub frac: f64,
    pub area: f64,
}

// ---- name hash: the key that hides the X coordinate of the positions ----
fn mix32(mut a: u32, mut b: u32, mut c: u32) -> (u32, u32, u32) {
    a = a.wrapping_sub(b).wrapping_sub(c);
    a ^= c >> 13;
    b = b.wrapping_sub(c).wrapping_sub(a);
    b ^= a << 8;
    c = c.wrapping_sub(a).wrapping_sub(b);
    c ^= b >> 13;
    a = a.wrapping_sub(b).wrapping_sub(c);
    a ^= c >> 12;
    b = b.wrapping_sub(c).wrapping_sub(a);
    b ^= a << 16;
    c = c.wrapping_sub(a).wrapping_sub(b);
    c ^= b >> 5;
    a = a.wrapping_sub(b).wrapping_sub(c);
    a ^= c >> 3;
    b = b.wrapping_sub(c).wrapping_sub(a);
    b ^= a << 10;
    c = c.wrapping_sub(a).wrapping_sub(b);
    c ^= b >> 15;
    (a, b, c)
}

/// `Hash32NoCase(str)`.
pub fn hash32_no_case(text: &str) -> u32 {
    let k: Vec<u32> = text
        .chars()
        .flat_map(|c| {
            let mut units = [0u16; 2];
            dotnet::to_upper_invariant(c).encode_utf16(&mut units).to_vec()
        })
        .map(u32::from)
        .collect();
    let length = k.len();
    let (mut len, mut p) = (length, 0usize);
    let (mut a, mut b, mut c) = (0x9e37_79b9u32, 0x9e37_79b9u32, 0u32);
    let sum = |v: [u32; 4]| v[3].wrapping_add(v[2] << 8).wrapping_add(v[1] << 16).wrapping_add(v[0] << 24);
    while len >= 12 {
        a = a.wrapping_add(sum([k[p], k[p + 1], k[p + 2], k[p + 3]]));
        b = b.wrapping_add(sum([k[p + 4], k[p + 5], k[p + 6], k[p + 7]]));
        c = c.wrapping_add(sum([k[p + 8], k[p + 9], k[p + 10], k[p + 11]]));
        (a, b, c) = mix32(a, b, c);
        p += 12;
        len -= 12;
    }
    c = c.wrapping_add(length as u32);
    let r = &k[p..];
    if len >= 11 {
        c = c.wrapping_add(r[10] << 24);
    }
    if len >= 10 {
        c = c.wrapping_add(r[9] << 16);
    }
    if len >= 9 {
        c = c.wrapping_add(r[8] << 8);
    }
    if len >= 8 {
        b = b.wrapping_add(r[7] << 24);
    }
    if len >= 7 {
        b = b.wrapping_add(r[6] << 16);
    }
    if len >= 6 {
        b = b.wrapping_add(r[5] << 8);
    }
    if len >= 5 {
        b = b.wrapping_add(r[4]);
    }
    if len >= 4 {
        a = a.wrapping_add(r[3] << 24);
    }
    if len >= 3 {
        a = a.wrapping_add(r[2] << 16);
    }
    if len >= 2 {
        a = a.wrapping_add(r[1] << 8);
    }
    if len >= 1 {
        a = a.wrapping_add(r[0]);
    }
    mix32(a, b, c).2
}

/// `BaseXorValue`: the same expression as in the game (and in meb.js): a fixed xor value out of some maths functions.
pub fn base_xor() -> u32 {
    let value = (1.49f64.log10() * 1000.0).floor() as i32
        | (((0.418f64.tan() * 500.0).floor() as i32) << 8)
        | (((1.3561f64.cos() * 1000.0).floor() as i32) << 16)
        | ((((0.74f64.sin() * 100.0).floor() as i32) + ((0.45f64.sin() * 100.0).floor() as i32)) << 24);
    value as u32
}

const FMT_UNKNOWN: i32 = 0;
const FMT_TYPELESS4: i32 = 1;
const FMT_FLOAT4: i32 = 2;
const FMT_SINT4: i32 = 4;
const FMT_D32S8: i32 = 20;
const SEM_POSITION: i32 = 0;
const SEM_NORMAL: i32 = 2;
const SEM_TEXCOORD: i32 = 3;

struct Stream {
    fmt: i32,
    sem: i32,
    sidx: i32,
    off: i32,
}

/// `Array.IndexOf(buf, (byte)0, from)`: -1 when there is none.
fn index_of_zero(buf: &[u8], from: i32) -> PbResult<i32> {
    if from < 0 || from as usize > buf.len() {
        return Err(other("Index was out of range. Must be non-negative and less than or equal to the size of the collection. (Parameter 'startIndex')"));
    }
    Ok(buf[from as usize..].iter().position(|b| *b == 0).map_or(-1, |i| from + i as i32))
}

/// `Encoding.Latin1.GetString(buf, pos, end - pos)`.
fn text(buf: &[u8], pos: i32, end: i32) -> PbResult<String> {
    if end < pos {
        return Err(other("Non-negative number required. (Parameter 'count')"));
    }
    Ok(latin1(&buf[pos as usize..end as usize]))
}

fn align4(pos: i32) -> i32 {
    pos.wrapping_add(3) & !3
}

/// `Parse(buf, fileName)`. `file_name` is the name of the .meb itself (for instance "xyz_body_loda.meb"): it is
/// part of the key.
pub fn parse(buf: &[u8], file_name: &str) -> PbResult<Meb> {
    let i32_at = |at: i64| bc_i32(buf, at).map_err(other);
    let f32_at = |at: i64| bc_f32(buf, at).map_err(other);
    let key = hash32_no_case(util::file_name(file_name));
    let ver = bc_u32(buf, 0).map_err(other)?;
    let minor = ((ver >> 22) & 63) as i32;
    let mut pos = 4i32;
    let has_bones = byte_at(buf, i64::from(pos)).map_err(other)? != 0;
    pos += match minor {
        2 => 1,
        4 | 5 => 4,
        6 => 8,
        m if m >= 7 => 8,
        _ => 0,
    };
    let mut end = index_of_zero(buf, pos)?;
    let name = text(buf, pos, end)?;
    pos = end + 1;
    if minor >= 4 {
        pos = align4(pos);
    }
    let (n, nstreams, nidx) = (i32_at(i64::from(pos))?, i32_at(i64::from(pos) + 4)?, i32_at(i64::from(pos) + 8)?);
    let invalid = || PbError::error(&format!("{file_name}: invalid model section length"));
    let advance = |at:i32, bytes:i64| -> PbResult<i32> {
        let end=i64::from(at)+bytes;
        if bytes < 0 || end < 0 || end > buf.len() as i64 || end > i64::from(i32::MAX) {
            return Err(invalid());
        }
        Ok(end as i32)
    };
    if n < 0 || nstreams < 0 || nidx < 0 { return Err(invalid()); }
    pos=advance(pos,52)?;
    if has_bones && minor >= 2 {
        let nb = i32_at(i64::from(pos))?;
        pos=advance(pos,8)?;
        if nb < 0 || i64::from(nb) * 49 > (buf.len()-pos as usize) as i64 { return Err(invalid()); }
        for _ in 0..nb {
            end=index_of_zero(buf,pos)?;
            if end < 0 { return Err(invalid()); }
            pos=advance(end,1)?;
        }
        pos=advance(align4(pos),48*i64::from(nb))?;
    }
    let mut streams:Vec<Stream>=Vec::new();
    for _ in 0..nstreams {
        let (fmt,sem,sidx)=(i32_at(i64::from(pos))?,i32_at(i64::from(pos)+4)?,i32_at(i64::from(pos)+8)?);
        pos=advance(pos,12)?;
        let stride=match fmt {
            FMT_D32S8 | FMT_FLOAT4 => 12,
            FMT_SINT4 | FMT_UNKNOWN => 4,
            FMT_TYPELESS4 => 8,
            _ => return Err(PbError::error(&format!("{file_name}: unknown vertex stream format {fmt}"))),
        };
        streams.push(Stream{fmt,sem,sidx,off:pos});
        pos=advance(pos,i64::from(n)*stride)?;
    }
    let Some(pst) = streams.first().filter(|s| s.sem == SEM_POSITION) else {
        return Err(PbError::error(&format!("{file_name}: first stream is not POSITION")));
    };
    // An array the file cannot fill is not asked of the memory: the read that would fail in the C# fails here first
    let fits = |off: i32, bytes_per_vertex: i64| -> PbResult<()> {
        let (off, total, len) = (i64::from(off), bytes_per_vertex * i64::from(n), buf.len() as i64);
        if total > 0 && (off < 0 || off + total > len) {
            // The floats are read four bytes on from each other: this is the first that falls outside
            let room = len - 4 - off;
            let first_outside = if off >= 0 && room >= 0 { off + (room / 4 + 1) * 4 } else { off };
            util::bc_at(buf.len(), first_outside, 4).map_err(other)?;
        }
        Ok(())
    };
    let count = n as usize;
    fits(pst.off, 12)?;
    let mut positions = vec![0f32; 3 * count];
    let base = base_xor();
    for i in 0..count {
        let at = i64::from(pst.off) + 12 * i as i64;
        let x = if pst.fmt == FMT_D32S8 {
            let raw = bc_u32(buf, at).map_err(other)?;
            let cx = (key ^ base) ^ i as u32;
            f32::from_bits(raw ^ cx.rotate_left((i % 32) as u32))
        } else {
            f32_at(at)?
        };
        positions[3 * i] = x;
        positions[3 * i + 1] = f32_at(at + 4)?;
        positions[3 * i + 2] = f32_at(at + 8)?;
    }
    let mut normals = None;
    if let Some(nst) = streams.iter().find(|s| s.sem == SEM_NORMAL && s.fmt == FMT_FLOAT4) {
        fits(nst.off, 12)?;
        let mut values = vec![0f32; 3 * count];
        for (i, value) in values.iter_mut().enumerate() {
            *value = f32_at(i64::from(nst.off) + 4 * i as i64)?;
        }
        normals = Some(values);
    }
    let mut uv_sets: Vec<(i32, Vec<f32>)> = Vec::new();
    for s in &streams {
        if s.sem == SEM_TEXCOORD && s.fmt == FMT_TYPELESS4 {
            fits(s.off, 8)?;
            let mut values = vec![0f32; 2 * count];
            for (i, value) in values.iter_mut().enumerate() {
                *value = f32_at(i64::from(s.off) + 4 * i as i64)?;
            }
            match uv_sets.iter_mut().find(|(sidx, _)| *sidx == s.sidx) {
                Some(slot) => slot.1 = values,
                None => uv_sets.push((s.sidx, values)),
            }
        }
    }
    // Triangle groups: material path, (a), number of triangles, 3 * u16 indexes, then ~44 bytes of per-group data
    let mut groups = Vec::new();
    let lower: Vec<u8> = buf.iter().map(|b| if b.is_ascii_uppercase() { b + 32 } else { *b }).collect();
    let needle = b"vehicles\\";
    let mut p = pos;
    for _ in 0..nidx.max(0) {
        end = index_of_zero(buf, p)?;
        if end < 0 {
            break;
        }
        let material = text(buf, p, end)?;
        let mut q = end + 1;
        if minor >= 4 {
            q = align4(q);
        }
        let tris = i32_at(i64::from(q) + 4)?;
        q = q.wrapping_add(8);
        if tris < 0 || i64::from(q) + 6 * i64::from(tris) > buf.len() as i64 {
            break;
        }
        let mut faces = vec![0u16; 3 * tris as usize];
        for (i, face) in faces.iter_mut().enumerate() {
            *face = bc_u16(buf, i64::from(q) + 2 * i as i64).map_err(other)?;
        }
        groups.push(MebGroup { material, faces });
        let from = q + 6 * tris;
        let next = if from as usize <= lower.len() { lower[from as usize..].windows(needle.len()).position(|w| w == needle) } else { None };
        match next {
            Some(next) => p = from + next as i32,
            None => break,
        }
    }
    Ok(Meb { name, n_verts: n, positions, normals, uv_sets, groups })
}

fn is_paint(material: &str) -> bool {
    util::contains_ignore_case(material, "PAINT")
}

/// `Math.Round(value, 3, MidpointRounding.AwayFromZero)`.
fn round3(value: f64) -> f64 {
    (value * 1000.0).round() / 1000.0
}

/// `RankLiveryUVs(meb)`: every UV set that can be the livery layout (stays within 0..1 on the paint triangles and
/// covers real area), best guess first. Cars have several (livery, tiling detail, light ...); the player can switch
/// in the app.
pub fn rank_livery_uvs(meb: &Meb) -> PbResult<Vec<UvCandidate>> {
    let mut list = Vec::new();
    for (sidx, uv) in &meb.uv_sets {
        let (mut count, mut inside) = (0i64, 0i64);
        let (mut min_u, mut max_u, mut min_v, mut max_v) = (9e9f64, -9e9f64, 9e9f64, -9e9f64);
        for group in &meb.groups {
            if !is_paint(&group.material) {
                continue;
            }
            for idx in &group.faces {
                let at = 2 * usize::from(*idx);
                let (Some(u), Some(v)) = (uv.get(at), uv.get(at + 1)) else { return Err(other(util::MSG_INDEX)) };
                let (u, v) = (f64::from(*u), f64::from(*v));
                count += 1;
                if (-0.001..=1.001).contains(&u) && (-0.001..=1.001).contains(&v) {
                    inside += 1;
                }
                if u < min_u {
                    min_u = u;
                }
                if u > max_u {
                    max_u = u;
                }
                if v < min_v {
                    min_v = v;
                }
                if v > max_v {
                    max_v = v;
                }
            }
        }
        if count == 0 {
            continue;
        }
        let frac = inside as f64 / count as f64;
        let area = f64::max(0.0, max_u - min_u) * f64::max(0.0, max_v - min_v);
        if frac >= 0.9 && area >= 0.15 {
            list.push(UvCandidate { sidx: *sidx, frac: round3(frac), area: round3(area) });
        }
    }
    // Stable, like Array.sort in JS
    list.sort_by(|a, b| b.area.partial_cmp(&a.area).unwrap_or(std::cmp::Ordering::Equal));
    if let Some(two) = list.iter().position(|c| c.sidx == 2 && c.frac >= 0.98 && c.area >= 0.25).filter(|two| *two > 0) {
        let candidate = list.remove(two);
        list.insert(0, candidate);
    }
    Ok(list)
}

// ---- glb ----
fn material_for(name: &str) -> ([f64; 4], bool) {
    let n: String = name.chars().map(dotnet::to_upper_invariant).collect();
    if n.contains("CARBON") {
        ([0.08, 0.08, 0.09, 1.0], false)
    } else if n.contains("PLASTIC") {
        ([0.15, 0.15, 0.16, 1.0], false)
    } else if n.contains("PAINT") {
        ([0.85, 0.85, 0.87, 1.0], false)
    } else if n.contains("WINDOW") || n.contains("GLASS") {
        ([0.25, 0.35, 0.45, 0.35], true)
    } else if n.contains("LIGHT") {
        ([0.9, 0.9, 0.7, 1.0], false)
    } else {
        ([0.4, 0.4, 0.42, 1.0], false)
    }
}

/// `JsNumber(d)`: a number exactly as JSON.stringify writes it (decimal down to 1e-6 and below 1e21, outside that
/// with e-notation).
pub fn js_number(d: f64) -> String {
    if d == 0.0 {
        return "0".to_owned(); // also -0
    }
    if d.is_nan() {
        return "NaN".to_owned();
    }
    if d.is_infinite() {
        return if d > 0.0 { "Infinity".to_owned() } else { "-Infinity".to_owned() };
    }
    let scientific = format!("{:e}", d.abs());
    let (mantissa, exponent) = scientific.split_once('e').unwrap_or((&scientific, "0"));
    let digits: String = mantissa.chars().filter(char::is_ascii_digit).collect();
    let n = exponent.parse::<i32>().unwrap_or(0) + 1; // where the point lies, counted from the first digit
    let count = digits.len() as i32;
    let body = if n > 21 || n <= -6 {
        let exp10 = n - 1;
        let fraction = if count > 1 { format!(".{}", &digits[1..]) } else { String::new() };
        format!("{}{}e{}{}", &digits[..1], fraction, if exp10 >= 0 { "+" } else { "-" }, exp10.abs())
    } else if n <= 0 {
        format!("0.{}{}", "0".repeat((-n) as usize), digits)
    } else if n >= count {
        format!("{}{}", digits, "0".repeat((n - count) as usize))
    } else {
        format!("{}.{}", &digits[..n as usize], &digits[n as usize..])
    };
    if d < 0.0 {
        format!("-{body}")
    } else {
        body
    }
}

fn numbers(values: impl Iterator<Item = f64>) -> String {
    values.map(js_number).collect::<Vec<_>>().join(",")
}

/// `Json(s)`: a JSON string as JSON.stringify writes it (ASCII-safe only here: names are ASCII).
fn json_string(s: &str) -> String {
    let mut out = String::from("\"");
    for ch in s.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                let _ = write!(out, "\\u{:04x}", c as u32);
            }
            c => out.push(c),
        }
    }
    out.push('"');
    out
}

struct GlbWriter {
    chunks: Vec<u8>,
    views: Vec<String>,
    accessors: Vec<String>,
}

impl GlbWriter {
    fn add_view(&mut self, data: &[u8], target: i32) -> usize {
        let pad = (4 - self.chunks.len() % 4) % 4;
        self.chunks.extend(std::iter::repeat_n(0u8, pad));
        let target = if target > 0 { format!(",\"target\":{target}") } else { String::new() };
        self.views.push(format!("{{\"buffer\":0,\"byteOffset\":{},\"byteLength\":{}{}}}", self.chunks.len(), data.len(), target));
        self.chunks.extend_from_slice(data);
        self.views.len() - 1
    }

    fn add_accessor(&mut self, view: usize, component_type: i32, count: usize, kind: &str, min_max: Option<(&[f32; 3], &[f32; 3])>) -> usize {
        let extra = match min_max {
            Some((min, max)) => format!(
                ",\"min\":[{}],\"max\":[{}]",
                numbers(min.iter().map(|v| f64::from(*v))),
                numbers(max.iter().map(|v| f64::from(*v)))
            ),
            None => String::new(),
        };
        self.accessors.push(format!("{{\"bufferView\":{view},\"componentType\":{component_type},\"count\":{count},\"type\":\"{kind}\"{extra}}}"));
        self.accessors.len() - 1
    }
}

/// `BuildGlb(parts, uvSetsIn)`. parts: name and mesh; `uv_sets_in`: which UV sets go in (at most 4). The game's
/// space is left-handed: X is mirrored and the winding turned round.
pub fn build_glb(parts: &[(String, Meb)], uv_sets_in: &[i32]) -> PbResult<Vec<u8>> {
    let uv_sets: Vec<i32> = uv_sets_in.iter().take(4).copied().collect();
    let mut w = GlbWriter { chunks: Vec::new(), views: Vec::new(), accessors: Vec::new() };
    let (mut meshes, mut nodes, mut materials): (Vec<String>, Vec<String>, Vec<String>) = (Vec::new(), Vec::new(), Vec::new());
    let mut mat_index: Vec<String> = Vec::new();
    let out_of_range = || other(util::MSG_INDEX);

    for (name, meb) in parts {
        if meb.n_verts < 0 {
            return Err(other("Arithmetic operation resulted in an overflow."));
        }
        let n = meb.n_verts as usize;
        let sources: Vec<Option<&[f32]>> = uv_sets.iter().map(|k| meb.uv_set(*k)).collect();
        if meb.positions.len() < 3 * n || meb.normals.as_ref().is_some_and(|v| v.len() < 3 * n) || sources.iter().flatten().any(|s| s.len() < 2 * n) {
            return Err(out_of_range());
        }
        let (mut pos, mut nrm) = (vec![0f32; 3 * n], vec![0f32; 3 * n]);
        let mut uv_arrays: Vec<Vec<f32>> = uv_sets.iter().map(|_| vec![0f32; 2 * n]).collect();
        let (mut min, mut max) = ([f32::INFINITY; 3], [f32::NEG_INFINITY; 3]);
        for i in 0..n {
            pos[3 * i] = -meb.positions[3 * i];
            pos[3 * i + 1] = meb.positions[3 * i + 1];
            pos[3 * i + 2] = meb.positions[3 * i + 2];
            for k in 0..3 {
                min[k] = util::min_f32(min[k], pos[3 * i + k]);
                max[k] = util::max_f32(max[k], pos[3 * i + k]);
            }
            match &meb.normals {
                Some(normals) => {
                    nrm[3 * i] = -normals[3 * i];
                    nrm[3 * i + 1] = normals[3 * i + 1];
                    nrm[3 * i + 2] = normals[3 * i + 2];
                }
                None => nrm[3 * i + 1] = 1.0,
            }
            for (k, source) in sources.iter().enumerate() {
                if let Some(source) = source {
                    uv_arrays[k][2 * i] = source[2 * i];
                    uv_arrays[k][2 * i + 1] = source[2 * i + 1];
                }
            }
        }
        let pv = w.add_view(&f32_bytes(&pos), 34962);
        let nv = w.add_view(&f32_bytes(&nrm), 34962);
        let mut uv_accessors = Vec::with_capacity(uv_arrays.len());
        for array in &uv_arrays {
            let view = w.add_view(&f32_bytes(array), 34962);
            uv_accessors.push(w.add_accessor(view, 5126, n, "VEC2", None));
        }
        let pa = w.add_accessor(pv, 5126, n, "VEC3", Some((&min, &max)));
        let na = w.add_accessor(nv, 5126, n, "VEC3", None);
        let mut primitives = Vec::new();
        for group in &meb.groups {
            let mname = group.material.replace('\\', "/");
            let mname = mname[mname.rfind('/').map_or(0, |i| i + 1)..].to_owned();
            let material = match mat_index.iter().position(|m| *m == mname) {
                Some(index) => index,
                None => {
                    let (color, alpha) = material_for(&mname);
                    materials.push(format!(
                        "{{\"name\":{},\"pbrMetallicRoughness\":{{\"baseColorFactor\":[{}],\"metallicFactor\":0.2,\"roughnessFactor\":0.5}},\"doubleSided\":true{}}}",
                        json_string(&mname),
                        numbers(color.iter().copied()),
                        if alpha { ",\"alphaMode\":\"BLEND\"" } else { "" }
                    ));
                    mat_index.push(mname);
                    materials.len() - 1
                }
            };
            if group.faces.len() % 3 != 0 {
                return Err(out_of_range());
            }
            let mut faces = vec![0u16; group.faces.len()];
            for t in (0..group.faces.len()).step_by(3) {
                faces[t] = group.faces[t];
                faces[t + 1] = group.faces[t + 2];
                faces[t + 2] = group.faces[t + 1];
            }
            let face_bytes: Vec<u8> = faces.iter().flat_map(|f| f.to_le_bytes()).collect();
            let iv = w.add_view(&face_bytes, 34963);
            let ia = w.add_accessor(iv, 5123, faces.len(), "SCALAR", None);
            let mut attributes = format!("\"POSITION\":{pa},\"NORMAL\":{na}");
            for (k, accessor) in uv_accessors.iter().enumerate() {
                let _ = write!(attributes, ",\"TEXCOORD_{k}\":{accessor}");
            }
            primitives.push(format!("{{\"attributes\":{{{attributes}}},\"indices\":{ia},\"material\":{material}}}"));
        }
        meshes.push(format!("{{\"name\":{},\"primitives\":[{}]}}", json_string(name), primitives.join(",")));
        nodes.push(format!("{{\"name\":{},\"mesh\":{}}}", json_string(name), meshes.len() - 1));
    }
    let pad_end = (4 - w.chunks.len() % 4) % 4;
    w.chunks.extend(std::iter::repeat_n(0u8, pad_end));
    let bin = w.chunks;
    let node_numbers: Vec<String> = (0..nodes.len()).map(|i| i.to_string()).collect();
    let json = format!(
        "{{\"asset\":{{\"version\":\"2.0\",\"generator\":\"livery-paint car library\"}},\"scene\":0,\"scenes\":[{{\"nodes\":[{}]}}],\"nodes\":[{}],\"meshes\":[{}],\"materials\":[{}],\"accessors\":[{}],\"bufferViews\":[{}],\"buffers\":[{{\"byteLength\":{}}}]}}",
        node_numbers.join(","),
        nodes.join(","),
        meshes.join(","),
        materials.join(","),
        w.accessors.join(","),
        w.views.join(","),
        bin.len()
    );
    let mut json_bytes = json.into_bytes();
    while json_bytes.len() % 4 != 0 {
        json_bytes.push(0x20);
    }
    Ok(glb_container(&json_bytes, &bin))
}

/// The .glb file of a (padded) JSON chunk and a binary chunk.
pub fn glb_container(json: &[u8], bin: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(28 + json.len() + bin.len());
    let u32le = |out: &mut Vec<u8>, v: u32| out.extend_from_slice(&v.to_le_bytes());
    u32le(&mut out, 0x4654_6C67);
    u32le(&mut out, 2);
    u32le(&mut out, (12 + 8 + json.len() + 8 + bin.len()) as u32);
    u32le(&mut out, json.len() as u32);
    u32le(&mut out, 0x4E4F_534A);
    out.extend_from_slice(json);
    u32le(&mut out, bin.len() as u32);
    u32le(&mut out, 0x004E_4942);
    out.extend_from_slice(bin);
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numbers_as_json_stringify_writes_them() {
        assert_eq!(js_number(0.0), "0");
        assert_eq!(js_number(-0.0), "0");
        assert_eq!(js_number(1.0), "1");
        assert_eq!(js_number(-1.5), "-1.5");
        assert_eq!(js_number(f64::from(0.1f32)), "0.10000000149011612");
        assert_eq!(js_number(1e21), "1e+21");
        assert_eq!(js_number(1e20), "100000000000000000000");
        assert_eq!(js_number(0.000001), "0.000001");
        assert_eq!(js_number(0.0000001), "1e-7");
        assert_eq!(js_number(1.5e-7), "1.5e-7");
        assert_eq!(js_number(123456.789), "123456.789");
        assert_eq!(js_number(f64::INFINITY), "Infinity");
        assert_eq!(js_number(f64::NEG_INFINITY), "-Infinity");
        assert_eq!(json_string("a\"b\\c\u{1}"), "\"a\\\"b\\\\c\\u0001\"");
        assert_eq!(base_xor(), 0x6ED5_DEAD);
    }
}
