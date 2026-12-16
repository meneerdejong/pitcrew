//! Port of `TrackLimits/Ams2TrackGeometry.cs`.
//!
//! An `InvalidDataException` is an `Err` with its message. `Query` on a point that is not finite gives `None` (the
//! C# throws `ArgumentOutOfRangeException`). The message of a text that is not UTF-8 is .NET's for one bad byte.

use std::collections::{HashMap, HashSet};

use pitcrew_core::models::Vec3;

use crate::storage::dotnet::sha256;

#[derive(Debug, Clone)]
struct Waypoint {
    position: Vec3,
    perpendicular: Vec3,
    left: f64,
    right: f64,
    previous: i32,
    next: i32,
    branch: i32,
}

#[derive(Debug, Clone, Copy)]
struct Triangle {
    a: Vec3,
    b: Vec3,
    c: Vec3,
    flag: u32,
}

/// What the geometry says of a point.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Observation {
    pub ai_left_m: Option<f64>,
    pub ai_right_m: Option<f64>,
    pub lateral_m: Option<f64>,
    pub ai_distance_m: Option<f64>,
    pub flags: Option<Vec<u32>>,
    pub triangle_matches: Option<i32>,
    pub minimum_height_delta_m: Option<f64>,
    pub maximum_height_delta_m: Option<f64>,
    pub ai_3d_distance_m: Option<f64>,
    pub ai_xz_only_distance_m: Option<f64>,
    pub ai_height_delta_m: Option<f64>,
    pub ai_xz_only_height_delta_m: Option<f64>,
    pub ai_second_3d_distance_m: Option<f64>,
    pub ai_projection_segment_differs: Option<bool>,
}

/// Local AI corridor and reference-point cut mesh. Neither is a wheel/penalty rule.
#[derive(Debug)]
pub struct Ams2TrackGeometry {
    main: Option<Vec<Waypoint>>,
    triangles: Option<Vec<Triangle>>,
    bins: HashMap<(i32, i32), Vec<usize>>,
    overflow: Vec<usize>,
    source: String,
    anomalies: Vec<String>,
}

type Checked<T> = Result<T, String>;

fn require(condition: bool, reason: &str) -> Checked<()> {
    if condition {
        Ok(())
    } else {
        Err(reason.to_string())
    }
}

fn cell(value: f64) -> i32 {
    (value / 50.0).floor() as i32
}

fn finite(v: Vec3) -> bool {
    [v.x, v.y, v.z]
        .iter()
        .all(|c| c.is_finite() && c.abs() < 10_000_000.0)
}

fn d(x: f32) -> f64 {
    f64::from(x)
}

fn determinant(t: &Triangle) -> f64 {
    (d(t.b.x) - d(t.a.x)) * (d(t.c.z) - d(t.a.z)) - (d(t.b.z) - d(t.a.z)) * (d(t.c.x) - d(t.a.x))
}

/// `Math.Clamp(value, 0, 1)`.
fn clamp01(value: f64) -> f64 {
    if value < 0.0 {
        0.0
    } else if value > 1.0 {
        1.0
    } else {
        value
    }
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

impl Ams2TrackGeometry {
    pub fn source(&self) -> &str {
        &self.source
    }

    pub fn anomalies(&self) -> &[String] {
        &self.anomalies
    }

    pub fn has_ai_corridor(&self) -> bool {
        self.main.is_some()
    }

    pub fn has_cut_mesh(&self) -> bool {
        self.triangles.is_some()
    }

    fn build(
        main: Option<Vec<Waypoint>>,
        triangles: Option<Vec<Triangle>>,
        source: String,
        anomalies: Vec<String>,
    ) -> Checked<Self> {
        let mut bins: HashMap<(i32, i32), Vec<usize>> = HashMap::new();
        let mut overflow = Vec::new();
        if let Some(triangles) = &triangles {
            let mut bin_references: i64 = 0;
            for (i, t) in triangles.iter().enumerate() {
                if determinant(t) == 0.0 {
                    continue; // Vertical/degenerate XZ triangles remain valid stored records.
                }
                let x0 = cell(d(t.a.x.min(t.b.x.min(t.c.x))));
                let x1 = cell(d(t.a.x.max(t.b.x.max(t.c.x))));
                let z0 = cell(d(t.a.z.min(t.b.z.min(t.c.z))));
                let z1 = cell(d(t.a.z.max(t.b.z.max(t.c.z))));
                let cells = (i64::from(x1) - i64::from(x0) + 1) * (i64::from(z1) - i64::from(z0) + 1);
                if cells > 4096 {
                    overflow.push(i);
                    continue;
                }
                bin_references += cells;
                require(bin_references <= 8_000_000, "Spatial acceleration bounds exceeded.")?;
                for x in x0..=x1 {
                    for z in z0..=z1 {
                        bins.entry((x, z)).or_default().push(i);
                    }
                }
            }
        }
        Ok(Ams2TrackGeometry {
            main,
            triangles,
            bins,
            overflow,
            source,
            anomalies,
        })
    }

    pub fn parse(aiw: &[u8], gcl: &[u8], archive_identity: &str) -> Checked<Self> {
        let mut anomalies = Vec::new();
        let main = match parse_aiw(aiw) {
            Ok(main) => Some(main),
            Err(message) => {
                anomalies.push(format!("AIW: {message}"));
                None
            }
        };
        let triangles = match parse_gcl(gcl) {
            Ok(triangles) => Some(triangles),
            Err(message) => {
                anomalies.push(format!("GCL: {message}"));
                None
            }
        };
        if main.is_none() && triangles.is_none() {
            return Err(anomalies.join("; "));
        }
        let source = format!(
            "{archive_identity};aiw-sha256={};gcl-sha256={};query=AIW-XYZ-v1,GCL-XZ-allflags-v1",
            Self::hash(aiw),
            Self::hash(gcl)
        );
        Self::build(main, triangles, source, anomalies)
    }

    pub fn hash(bytes: &[u8]) -> String {
        hex(&sha256(bytes))
    }

    pub fn query(&self, point: Vec3) -> Option<Observation> {
        if !finite(point) {
            return None;
        }
        let (px, py, pz) = (d(point.x), d(point.y), d(point.z));
        let mut o = Observation::default();
        if let Some(main) = &self.main {
            let count = main.len();
            let (mut best, mut best_t, mut second) = (f64::INFINITY, 0.0, f64::INFINITY);
            let (mut best_xz, mut xz_t) = (f64::INFINITY, 0.0);
            let (mut best_index, mut xz_index) = (0, 0);
            for i in 0..count {
                let a = main[i].position;
                let b = main[(i + 1) % count].position;
                let (dx, dy, dz) = (d(b.x) - d(a.x), d(b.y) - d(a.y), d(b.z) - d(a.z));
                let norm_xz = dx * dx + dz * dz;
                let norm = norm_xz + dy * dy;
                let dot_xz = (px - d(a.x)) * dx + (pz - d(a.z)) * dz;
                let blend_xz = if norm_xz == 0.0 {
                    0.0
                } else {
                    clamp01(dot_xz / norm_xz)
                };
                let mut ex = px - (d(a.x) + blend_xz * dx);
                let mut ez = pz - (d(a.z) + blend_xz * dz);
                let error_xz = ex * ex + ez * ez;
                if error_xz < best_xz {
                    best_xz = error_xz;
                    xz_t = blend_xz;
                    xz_index = i;
                }
                let blend = if norm == 0.0 {
                    0.0
                } else {
                    clamp01((dot_xz + (py - d(a.y)) * dy) / norm)
                };
                ex = px - (d(a.x) + blend * dx);
                ez = pz - (d(a.z) + blend * dz);
                let ey = py - (d(a.y) + blend * dy);
                let error = ex * ex + ey * ey + ez * ez;
                if error < best {
                    second = best;
                    best = error;
                    best_t = blend;
                    best_index = i;
                } else if error < second {
                    second = error;
                }
            }
            let w = &main[best_index];
            let next = &main[(best_index + 1) % count];
            o.ai_left_m = Some(w.left + best_t * (next.left - w.left));
            o.ai_right_m = Some(w.right + best_t * (next.right - w.right));
            // (the perpendicular and the position are blended in single precision first, as the C# does)
            let perp_x = d(w.perpendicular.x) + best_t * d(next.perpendicular.x - w.perpendicular.x);
            let perp_z = d(w.perpendicular.z) + best_t * d(next.perpendicular.z - w.perpendicular.z);
            let perp_length = (perp_x * perp_x + perp_z * perp_z).sqrt();
            let chosen_x = d(w.position.x) + best_t * d(next.position.x - w.position.x);
            let chosen_z = d(w.position.z) + best_t * d(next.position.z - w.position.z);
            if perp_length > 0.0 {
                o.lateral_m =
                    Some(((px - chosen_x) * perp_x + (pz - chosen_z) * perp_z) / perp_length);
            }
            o.ai_distance_m = Some(
                ((px - chosen_x) * (px - chosen_x) + (pz - chosen_z) * (pz - chosen_z)).sqrt(),
            );
            o.ai_3d_distance_m = Some(best.sqrt());
            o.ai_xz_only_distance_m = Some(best_xz.sqrt());
            o.ai_height_delta_m =
                Some(py - (d(w.position.y) + best_t * d(next.position.y - w.position.y)));
            let (xa, xb) = (&main[xz_index], &main[(xz_index + 1) % count]);
            o.ai_xz_only_height_delta_m =
                Some(py - (d(xa.position.y) + xz_t * d(xb.position.y - xa.position.y)));
            o.ai_second_3d_distance_m = second.is_finite().then(|| second.sqrt());
            o.ai_projection_segment_differs = Some(best_index != xz_index);
        }
        let Some(triangles) = &self.triangles else {
            return Some(o);
        };
        let mut hit_flags: HashSet<u32> = HashSet::new();
        let mut matches = 0;
        let (mut min, mut max): (Option<f64>, Option<f64>) = (None, None);
        let candidates = self
            .bins
            .get(&(cell(px), cell(pz)))
            .map(Vec::as_slice)
            .unwrap_or_default();
        for &i in candidates.iter().chain(&self.overflow) {
            let t = &triangles[i];
            let determinant = determinant(t);
            let (ax, az) = (d(t.b.x) - d(t.a.x), d(t.b.z) - d(t.a.z));
            let (bx, bz) = (d(t.c.x) - d(t.a.x), d(t.c.z) - d(t.a.z));
            let (rx, rz) = (px - d(t.a.x), pz - d(t.a.z));
            let u = (rx * bz - rz * bx) / determinant;
            let v = (ax * rz - az * rx) / determinant;
            if u < 0.0 || v < 0.0 || 1.0 - u - v < 0.0 {
                continue;
            }
            matches += 1;
            hit_flags.insert(t.flag);
            let height = d(t.a.y) + u * d(t.b.y - t.a.y) + v * d(t.c.y - t.a.y);
            let delta = py - height;
            min = Some(min.map_or(delta, |m: f64| m.min(delta)));
            max = Some(max.map_or(delta, |m: f64| m.max(delta)));
        }
        let mut flags: Vec<u32> = hit_flags.into_iter().collect();
        flags.sort_unstable();
        o.flags = Some(flags);
        o.triangle_matches = Some(matches);
        o.minimum_height_delta_m = min;
        o.maximum_height_delta_m = max;
        Some(o)
    }
}

/// `StringReader.ReadLine`: a line ends at "\r\n", "\n" or "\r".
fn lines(text: &str) -> Vec<&str> {
    let mut lines = Vec::new();
    let bytes = text.as_bytes();
    let (mut start, mut i) = (0, 0);
    while i < bytes.len() {
        if bytes[i] == b'\n' || bytes[i] == b'\r' {
            lines.push(&text[start..i]);
            if bytes[i] == b'\r' && bytes.get(i + 1) == Some(&b'\n') {
                i += 1;
            }
            start = i + 1;
        }
        i += 1;
    }
    if start < bytes.len() {
        lines.push(&text[start..]);
    }
    lines
}

fn parse_aiw(bytes: &[u8]) -> Checked<Vec<Waypoint>> {
    require(
        !bytes.is_empty() && bytes.len() <= 64 * 1024 * 1024,
        "Unsupported input size.",
    )?;
    let text = std::str::from_utf8(bytes).map_err(|e| {
        let at = e.valid_up_to();
        format!(
            "Unable to translate bytes [{:02X}] at index {at} from specified code page to Unicode.",
            bytes[at]
        )
    })?;
    let text = text.trim_start_matches('\u{FEFF}');
    let mut points: Vec<Vec<(String, Vec<f64>)>> = Vec::new();
    let mut section = String::new();
    let mut declared: i32 = -1;
    for line in lines(text) {
        let line = line.split("//").next().unwrap_or_default().trim();
        if line.starts_with('[') {
            section = line.to_string();
            continue;
        }
        let Some(eq) = line.find('=') else { continue };
        let (key, value) = (line[..eq].trim(), line[eq + 1..].trim());
        if key == "number_waypoints" {
            declared = value
                .parse::<i32>()
                .map_err(|_| "Invalid declared count.".to_string())?;
            continue;
        }
        if section != "[Waypoint]" || !value.starts_with('(') {
            continue;
        }
        if key == "wp_pos" {
            points.push(Vec::new());
            require(points.len() <= 200_000, "Too many waypoints.")?;
        }
        // [Waypoint] also contains global fog/time tuples before the first wp_pos.
        let Some(current) = points.last_mut() else {
            continue;
        };
        require(
            !current.iter().any(|(k, _)| k == key),
            "Duplicate waypoint field.",
        )?;
        let end = value.find(')');
        require(end.is_some_and(|end| end > 0), "Malformed waypoint tuple.")?;
        let end = end.unwrap_or(1);
        let mut values = Vec::new();
        for x in value[1..end].split(',') {
            match x.trim().parse::<f64>() {
                Ok(n) if n.is_finite() => values.push(n),
                _ => return Err("Nonfinite/invalid AIW value.".to_string()),
            }
        }
        current.push((key.to_string(), values));
    }
    require(
        !points.is_empty() && declared as i64 == points.len() as i64,
        &format!(
            "Declared count {declared} differs from {} records.",
            points.len()
        ),
    )?;
    let mut parsed: Vec<Waypoint> = Vec::new();
    for p in &points {
        let get = |key: &str| -> &[f64] {
            p.iter()
                .find(|(k, _)| k == key)
                .map(|(_, v)| v.as_slice())
                .unwrap_or_default()
        };
        for (key, count) in [
            ("wp_pos", 3),
            ("wp_perp", 3),
            ("wp_width", 2),
            ("wp_dwidth", 2),
            ("wp_score", 2),
            ("wp_branchID", 1),
            ("WP_PTRS", 4),
        ] {
            require(
                p.iter().any(|(k, v)| k == key && v.len() == count),
                &format!("Missing/invalid {key}"),
            )?;
        }
        require(
            get("wp_width").iter().all(|x| *x >= 0.0) && get("wp_dwidth").iter().all(|x| *x >= 0.0),
            "Negative source corridor width retained as anomaly; no absolute/default width applied.",
        )?;
        require(
            get("WP_PTRS").iter().chain(get("wp_branchID")).all(|x| {
                *x == x.trunc() && *x >= f64::from(i32::MIN) && *x <= f64::from(i32::MAX)
            }),
            "Nonintegral source links.",
        )?;
        let vector = |key: &str| {
            let v = get(key);
            Vec3::new(v[0] as f32, v[1] as f32, v[2] as f32)
        };
        let (position, perpendicular) = (vector("wp_pos"), vector("wp_perp"));
        require(
            finite(position) && finite(perpendicular),
            "Invalid position/perpendicular.",
        )?;
        parsed.push(Waypoint {
            position,
            perpendicular,
            left: get("wp_width")[0],
            right: get("wp_width")[1],
            previous: get("WP_PTRS")[0] as i32,
            next: get("WP_PTRS")[1] as i32,
            branch: get("wp_branchID")[0] as i32,
        });
    }
    let start = parsed.iter().position(|p| p.branch == 0);
    require(start.is_some(), "Missing main branch.")?;
    let start = start.unwrap_or(0) as i32;
    let mut ordered = Vec::new();
    let mut seen: HashSet<i32> = HashSet::new();
    let mut cursor = start;
    while seen.insert(cursor) {
        require(
            cursor >= 0 && (cursor as usize) < parsed.len() && parsed[cursor as usize].branch == 0,
            "Main link leaves main branch.",
        )?;
        let w = &parsed[cursor as usize];
        ordered.push(w.clone());
        require(
            w.next >= 0
                && (w.next as usize) < parsed.len()
                && parsed[w.next as usize].previous == cursor,
            "Invalid reciprocal link.",
        )?;
        cursor = w.next;
    }
    require(
        cursor == start
            && seen.len() == parsed.iter().filter(|x| x.branch == 0).count()
            && seen.len() >= 2,
        "Main branch is not one closed cycle.",
    )?;
    Ok(ordered)
}

struct Gcl<'a> {
    bytes: &'a [u8],
    offset: usize,
    count: u32,
    referenced: Vec<bool>,
    cells: i32,
}

impl Gcl<'_> {
    fn u(&mut self) -> Checked<u32> {
        require(self.offset + 4 <= self.bytes.len(), "Truncated record.")?;
        let x = u32::from_le_bytes(
            self.bytes[self.offset..self.offset + 4]
                .try_into()
                .map_err(|_| "Truncated record.".to_string())?,
        );
        self.offset += 4;
        Ok(x)
    }

    fn f(&mut self) -> Checked<f32> {
        let x = f32::from_bits(self.u()?);
        require(x.is_finite(), "Nonfinite value.")?;
        Ok(x)
    }

    fn v(&mut self) -> Checked<Vec3> {
        let v = Vec3::new(self.f()?, self.f()?, self.f()?);
        require(finite(v), "Unsupported coordinate range.")?;
        Ok(v)
    }

    fn read_cell(&mut self, level: usize) -> Checked<()> {
        self.cells += 1;
        require(
            level <= 2 && self.cells <= 10_000_000,
            "Unsupported subdivision depth/count.",
        )?;
        let (refs, mx, mz) = (self.u()?, self.u()?, self.u()?);
        self.f()?;
        self.f()?;
        self.f()?;
        let scale = f64::from(self.f()?);
        // Math.Pow(10, 1 - level)
        let expected = [10.0, 1.0, 0.1][level];
        require(
            (scale - expected).abs() <= expected * 1e-6,
            "Wrong spatial level scale.",
        )?;
        require(
            refs <= self.count
                && self.offset as i64 + i64::from(refs) * 4 <= self.bytes.len() as i64,
            "Invalid spatial references.",
        )?;
        for _ in 0..refs {
            let id = self.u()?;
            require(id < self.count, "Invalid triangle reference.")?;
            self.referenced[id as usize] = true;
        }
        if mx == 10 && mz == 10 {
            require(level < 2 && refs == 0, "Invalid parent cell.")?;
            for _ in 0..100 {
                self.read_cell(level + 1)?;
            }
            Ok(())
        } else {
            require(mx == 0 && mz == 0, "Unknown subdivision marker.")
        }
    }
}

fn parse_gcl(bytes: &[u8]) -> Checked<Vec<Triangle>> {
    require(bytes.len() >= 32, "Truncated header.")?;
    let mut r = Gcl {
        bytes,
        offset: 0,
        count: 0,
        referenced: Vec::new(),
        cells: 0,
    };
    require(r.u()? == 0x1000_0001, "Unsupported magic.")?;
    let count = r.u()?;
    let size = r.f()?;
    r.v()?;
    let (nx, nz) = (r.u()?, r.u()?);
    require(
        size == 100.0 && nx > 0 && nz > 0 && u64::from(nx) * u64::from(nz) <= 1_000_000,
        "Unsupported grid header.",
    )?;
    require(
        count > 0 && count <= 2_000_000 && 32 + i64::from(count) * 40 <= bytes.len() as i64,
        "Invalid triangle count/table bounds.",
    )?;
    let mut triangles = Vec::with_capacity(count as usize);
    for _ in 0..count {
        triangles.push(Triangle {
            a: r.v()?,
            b: r.v()?,
            c: r.v()?,
            flag: r.u()?,
        });
    }
    r.count = count;
    r.referenced = vec![false; count as usize];
    for _ in 0..u64::from(nx) * u64::from(nz) {
        r.read_cell(0)?;
    }
    require(
        r.offset == bytes.len() && r.referenced.iter().all(|x| *x),
        "Unconsumed data or omitted triangle references.",
    )?;
    Ok(triangles)
}
