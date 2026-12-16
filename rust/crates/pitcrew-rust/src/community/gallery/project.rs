//! The bundled editor disposes of the old layers before decompressing the
//! incoming ones. Check the complete paint stream in the gallery worker first.
use base64::{engine::general_purpose::STANDARD, Engine};
use serde::Deserialize;
use std::{io::Read, path::Path};

#[derive(Deserialize)]
struct Project<'a> {
    v: u8,
    #[serde(borrow)]
    paint: Paint<'a>,
}
#[derive(Deserialize)]
struct Paint<'a> {
    v: u8,
    w: u32,
    h: u32,
    mask: &'a str,
    #[serde(borrow)]
    layers: Vec<Layer<'a>>,
}
#[derive(Deserialize)]
struct Layer<'a> {
    id: u32,
    data: &'a str,
}

pub(super) fn validate(path: &Path) -> Option<()> {
    // Received from copy_bounded; borrow the base64 rather than duplicating it.
    let bytes = std::fs::read(path).ok()?;
    let project: Project = serde_json::from_slice(&bytes).ok()?;
    let p = project.paint;
    if project.v != 1
        || p.v != 2
        || !(1..=8192).contains(&p.w)
        || !(1..=8192).contains(&p.h)
        || !(1..=128).contains(&p.layers.len())
    {
        return None;
    }
    let pixels = 4 * u64::from(p.w) * u64::from(p.h);
    if pixels * (1 + p.layers.len() as u64) > 1024 * 1024 * 1024 {
        return None;
    }
    let mut ids = std::collections::HashSet::new();
    if p.layers.iter().any(|layer| !ids.insert(layer.id)) {
        return None;
    }
    for data in std::iter::once(p.mask).chain(p.layers.iter().map(|layer| layer.data)) {
        let compressed = STANDARD.decode(data).ok()?;
        let mut reader = flate2::bufread::GzDecoder::new(compressed.as_slice());
        let count =
            std::io::copy(&mut reader.by_ref().take(pixels + 1), &mut std::io::sink()).ok()?;
        if count != pixels || !reader.into_inner().is_empty() {
            return None;
        }
    }
    Some(())
}
