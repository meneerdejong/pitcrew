//! Port of `AcKn5.cs`: reads Assetto Corsa's .kn5 model (an open, unencrypted format; only data.acd is encrypted
//! and that is not needed). Supported: version 6 (Kunos and most mods). Older version-5 files are refused with a
//! clear message. Some mods carry extra (protection) data after the model; that is ignored.

use super::util::{self, bc_f32, bc_i32, bc_u16, byte_at, eq_ignore_case};
use super::{PbError, PbResult};

/// `Kn5Texture`: a texture inside the model file.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Kn5Texture {
    pub name: String,
    pub offset: usize,
    pub size: usize,
}

/// `Kn5Material`.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Kn5Material {
    pub name: String,
    pub shader: String,
    /// Sampler and texture name, in the order of the file (the C# dictionary ignores the case of the sampler).
    pub textures: Vec<(String, String)>,
}

impl Kn5Material {
    /// `Textures.TryGetValue(sampler, ...)`.
    pub fn texture(&self, sampler: &str) -> Option<&str> {
        self.textures.iter().find(|(s, _)| eq_ignore_case(s, sampler)).map(|(_, t)| t.as_str())
    }

    fn set_texture(&mut self, sampler: String, texture: String) {
        match self.textures.iter_mut().find(|(s, _)| eq_ignore_case(s, &sampler)) {
            Some(slot) => slot.1 = texture,
            None => self.textures.push((sampler, texture)),
        }
    }
}

/// `Kn5Mesh`: also what the other game readers hand to the .glb writer.
#[derive(Debug, Clone, PartialEq)]
pub struct Kn5Mesh {
    pub path: String,
    pub material: i32,
    pub visible: bool,
    /// xyz, already in car space (all parent transforms applied).
    pub position: Vec<f32>,
    pub normal: Vec<f32>,
    /// uv as stored (v is usually in -1..0).
    pub uv: Vec<f32>,
    /// An optional second layout (BeamNG models carry two).
    pub uv2: Option<Vec<f32>>,
    /// Triangle corner indices.
    pub index: Vec<i32>,
}

impl Default for Kn5Mesh {
    fn default() -> Self {
        Self { path: String::new(), material: 0, visible: true, position: Vec::new(), normal: Vec::new(), uv: Vec::new(), uv2: None, index: Vec::new() }
    }
}

/// `Kn5File`.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct Kn5File {
    pub version: i32,
    pub data: Vec<u8>,
    pub textures: Vec<Kn5Texture>,
    pub materials: Vec<Kn5Material>,
    pub meshes: Vec<Kn5Mesh>,
    p: i32,
}

/// What stops the reading: the reader's own refusal, or an exception of .NET the C# turns into BAD_KN5.
enum Stop {
    Booth(PbError),
    /// InvalidDataException, ArgumentException, IndexOutOfRangeException or OverflowException, with its text.
    Bad(String),
}

impl From<&'static str> for Stop {
    fn from(message: &'static str) -> Self {
        Stop::Bad(message.to_owned())
    }
}

type Step<T> = Result<T, Stop>;

/// A model tree deeper than this is refused (the C# walks it by recursion and would run out of stack long after).
const MAX_DEPTH: usize = 64;

impl Kn5File {
    /// `Kn5File.Load(path)`.
    pub fn load(path: &str) -> PbResult<Kn5File> {
        Self::from_bytes(util::read_all_bytes(path)?, util::file_name(path))
    }

    /// The model of a file's bytes; `file_name` is for the messages.
    pub fn from_bytes(data: Vec<u8>, file_name: &str) -> PbResult<Kn5File> {
        let mut file = Kn5File { data, ..Kn5File::default() };
        match file.parse(file_name) {
            Ok(()) => Ok(file),
            Err(Stop::Booth(error)) => Err(error),
            Err(Stop::Bad(message)) => Err(PbError::booth(&format!("{file_name}: could not read the model ({message})."), "BAD_KN5")),
        }
    }

    /// `TextureBytes(name)`.
    pub fn texture_bytes(&self, name: &str) -> Option<Vec<u8>> {
        let texture = self.textures.iter().find(|t| eq_ignore_case(&t.name, name))?;
        Some(self.data[texture.offset..texture.offset + texture.size].to_vec())
    }

    fn skip(&mut self, bytes: i32) {
        self.p = self.p.wrapping_add(bytes);
    }

    fn i32(&mut self) -> Step<i32> {
        let value = bc_i32(&self.data, i64::from(self.p))?;
        self.skip(4);
        Ok(value)
    }

    fn f32(&mut self) -> Step<f32> {
        let value = bc_f32(&self.data, i64::from(self.p))?;
        self.skip(4);
        Ok(value)
    }

    fn str(&mut self) -> Step<String> {
        let n = self.i32()?;
        if !(0..=4096).contains(&n) || i64::from(self.p) + i64::from(n) > self.data.len() as i64 {
            return Err("bad string".into());
        }
        // The length was read at p - 4, so p is inside the data
        let start = self.p as usize;
        let text = String::from_utf8_lossy(&self.data[start..start + n as usize]).into_owned();
        self.skip(n);
        Ok(text)
    }

    fn parse(&mut self, file_name: &str) -> Step<()> {
        if self.data.len() < 16 || &self.data[..6] != b"sc6969" {
            return Err(Stop::Booth(PbError::booth(&format!("{file_name} is not a KN5 model."), "BAD_KN5")));
        }
        self.p = 6;
        self.version = self.i32()?;
        if self.version < 6 {
            return Err(Stop::Booth(PbError::booth(
                &format!("{file_name}: this car uses an older model format (KN5 version {}), which PaintBooth cannot read yet.", self.version),
                "KN5_VERSION",
            )));
        }
        if self.version > 5 {
            self.i32()?;
        }
        let textures = self.i32()?;
        for _ in 0..textures.max(0) {
            self.i32()?;
            let name = self.str()?;
            let size = self.i32()?;
            if size < 0 || i64::from(self.p) + i64::from(size) > self.data.len() as i64 {
                return Err("bad texture size".into());
            }
            self.textures.push(Kn5Texture { name, offset: self.p as usize, size: size as usize });
            self.skip(size);
        }
        let materials = self.i32()?;
        for _ in 0..materials.max(0) {
            let mut material = Kn5Material { name: self.str()?, shader: self.str()?, textures: Vec::new() };
            self.skip(2);
            if self.version > 4 {
                self.i32()?;
            }
            let properties = self.i32()?;
            for _ in 0..properties.max(0) {
                self.str()?;
                self.f32()?;
                self.skip(36);
            }
            let texture_count = self.i32()?;
            for _ in 0..texture_count.max(0) {
                let sampler = self.str()?;
                self.i32()?;
                let texture = self.str()?;
                material.set_texture(sampler, texture);
            }
            self.materials.push(material);
        }
        self.node("", &IDENTITY, 0)
    }

    fn node(&mut self, parent_path: &str, parent_world: &[f32; 16], depth: usize) -> Step<()> {
        if depth > MAX_DEPTH {
            return Err(Stop::Bad("the model tree is too deep".to_owned()));
        }
        let kind = self.i32()?;
        let name = self.str()?;
        let children = self.i32()?;
        self.skip(1); // active
        let path = format!("{parent_path}/{name}");
        let mut world = *parent_world;
        match kind {
            1 => {
                let mut m = [0f32; 16];
                for value in &mut m {
                    *value = self.f32()?;
                }
                world = mul(&m, parent_world);
            }
            2 => {
                self.skip(1); // cast shadow
                let visible = byte_at(&self.data, i64::from(self.p))? != 0;
                self.skip(1);
                self.skip(1); // transparent
                let vc = self.i32()?;
                if vc < 0 || i64::from(self.p) + i64::from(vc) * 44 > self.data.len() as i64 {
                    return Err("bad vertex count".into());
                }
                let vc = vc as usize;
                let (mut pos, mut nrm, mut uv) = (vec![0f32; vc * 3], vec![0f32; vc * 3], vec![0f32; vc * 2]);
                for v in 0..vc {
                    let (x, y, z) = (self.f32()?, self.f32()?, self.f32()?);
                    let (nx, ny, nz) = (self.f32()?, self.f32()?, self.f32()?);
                    let (u, w) = (self.f32()?, self.f32()?);
                    self.skip(12); // tangent
                    pos[3 * v] = x * world[0] + y * world[4] + z * world[8] + world[12];
                    pos[3 * v + 1] = x * world[1] + y * world[5] + z * world[9] + world[13];
                    pos[3 * v + 2] = x * world[2] + y * world[6] + z * world[10] + world[14];
                    nrm[3 * v] = nx * world[0] + ny * world[4] + nz * world[8];
                    nrm[3 * v + 1] = nx * world[1] + ny * world[5] + nz * world[9];
                    nrm[3 * v + 2] = nx * world[2] + ny * world[6] + nz * world[10];
                    uv[2 * v] = u;
                    uv[2 * v + 1] = w;
                }
                let ic = self.i32()?;
                if ic < 0 || i64::from(self.p) + i64::from(ic) * 2 > self.data.len() as i64 {
                    return Err("bad index count".into());
                }
                let mut index = vec![0i32; ic as usize];
                for (k, slot) in index.iter_mut().enumerate() {
                    *slot = i32::from(bc_u16(&self.data, i64::from(self.p) + 2 * k as i64)?);
                }
                self.skip(ic.wrapping_mul(2));
                let material = self.i32()?;
                self.skip(4 + 4 + 4 + 12 + 4 + 1); // layer, lod in/out, bounding sphere, renderable
                self.meshes.push(Kn5Mesh { path: path.clone(), material, visible, position: pos, normal: nrm, uv, uv2: None, index });
            }
            3 => {
                // Skinned meshes (drivers, some animated parts): read past them; they are always at the end of the tree
                self.skip(3);
                let bones = self.i32()?;
                for _ in 0..bones.max(0) {
                    self.str()?;
                    self.skip(64);
                }
                let vc = self.i32()?;
                self.skip(vc.wrapping_mul(76));
                let ic = self.i32()?;
                self.skip(ic.wrapping_mul(2));
                self.i32()?;
                self.skip(12);
            }
            other => return Err(Stop::Bad(format!("unknown node type {other}"))),
        }
        for _ in 0..children.max(0) {
            self.node(&path, &world, depth + 1)?;
        }
        Ok(())
    }
}

// 4x4 matrices as stored: row-major, row vectors (v' = v * M)
const IDENTITY: [f32; 16] = [1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0];

fn mul(a: &[f32; 16], b: &[f32; 16]) -> [f32; 16] {
    let mut r = [0f32; 16];
    for i in 0..4 {
        for j in 0..4 {
            let mut s = 0f32;
            for k in 0..4 {
                s += a[i * 4 + k] * b[k * 4 + j];
            }
            r[i * 4 + j] = s;
        }
    }
    r
}
