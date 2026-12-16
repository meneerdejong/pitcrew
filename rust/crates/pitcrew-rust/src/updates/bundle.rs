use super::protocol::rejected;
use std::{
    collections::BTreeSet,
    fs::File,
    io::{Read, Seek, SeekFrom},
    sync::atomic::{AtomicBool, Ordering},
};
pub fn target() -> &'static str {
    if cfg!(all(target_os = "windows", target_arch = "x86_64")) {
        "windows-x64"
    } else if cfg!(all(target_os = "linux", target_arch = "x86_64")) {
        "linux-x64"
    } else {
        "unsupported"
    }
}
pub fn identity() -> &'static str {
    #[cfg(all(target_os = "windows", target_arch = "x86_64"))]
    {
        concat!(
            "PITCREW-RUST-NATIVE/1/windows-x64/",
            env!("CARGO_PKG_VERSION"),
            "/END"
        )
    }
    #[cfg(all(target_os = "linux", target_arch = "x86_64"))]
    {
        concat!(
            "PITCREW-RUST-NATIVE/1/linux-x64/",
            env!("CARGO_PKG_VERSION"),
            "/END"
        )
    }
    #[cfg(not(all(
        any(target_os = "windows", target_os = "linux"),
        target_arch = "x86_64"
    )))]
    {
        "PITCREW-RUST-NATIVE/1/unsupported"
    }
}
fn native(data: &[u8], target: &str) -> bool {
    if target == "linux-x64" {
        return data.starts_with(b"\x7fELF\x02\x01\x01") && data.get(18..20) == Some(&[62, 0]);
    }
    if target != "windows-x64" || !data.starts_with(b"MZ") {
        return false;
    }
    let Some(offset) = data
        .get(60..64)
        .and_then(|b| b.try_into().ok())
        .map(u32::from_le_bytes)
        .map(|p| p as usize)
    else {
        return false;
    };
    let Some(coff) = data.get(offset..) else {
        return false;
    };
    if !coff.starts_with(b"PE\0\0\x64\x86") || coff.get(24..26) != Some(&[11, 2]) {
        return false;
    }
    // PE32+ data directory 14 is the CLR runtime header. A managed application is never the Rust executable.
    let Some(count) = coff
        .get(132..136)
        .and_then(|b| b.try_into().ok())
        .map(u32::from_le_bytes)
    else {
        return false;
    };
    count < 15 || coff.get(248..256) == Some(&[0; 8])
}
fn valid_name(name: &str, target: &str) -> bool {
    name.trim_end_matches('/').split('/').all(|part| {
        if part.is_empty()
            || matches!(part, "." | "..")
            || part
                .chars()
                .any(|c| c.is_control() || matches!(c, '\\' | ':'))
        {
            return false;
        }
        if target != "windows-x64" {
            return true;
        }
        let stem = part.split('.').next().unwrap_or("").to_ascii_uppercase();
        !part.ends_with([' ', '.'])
            && !part.contains(['<', '>', '"', '|', '?', '*'])
            && !matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL" | "CLOCK$")
            && !(stem.len() == 4
                && (stem.starts_with("COM") || stem.starts_with("LPT"))
                && stem.as_bytes()[3].is_ascii_digit())
    })
}
pub fn verify(file: &File, version: &str, target: &str, cancel: &AtomicBool) -> Result<(), String> {
    let mut file = file.try_clone().map_err(|_| rejected())?;
    file.seek(SeekFrom::Start(0)).map_err(|_| rejected())?;
    let mut zip = zip::ZipArchive::new(file).map_err(|_| rejected())?;
    if zip.len() > 16384 {
        return Err(rejected());
    }
    let required = if target == "windows-x64" {
        vec![
            "pitcrew-rust.exe",
            "onnxruntime.dll",
            "sherpa-onnx-c-api.dll",
            "vr/pitcrew-vr-host.exe",
            "vr/openvr_api.dll",
            "vr/OpenVR-LICENSE.txt",
            "LICENSE.txt",
            "THIRD-PARTY-NOTICES.md",
        ]
    } else {
        vec![
            "pitcrew-rust",
            "libonnxruntime.so",
            "libsherpa-onnx-c-api.so",
            "bridge/pitcrew-proton-bridge",
            "bridge/pitcrew-proton-bridge.exe",
            "vr/pitcrew-vr-host",
            "vr/libopenvr_api.so",
            "vr/OpenVR-LICENSE.txt",
            "LICENSE.txt",
            "THIRD-PARTY-NOTICES.md",
        ]
    };
    let mut present = BTreeSet::new();
    let mut names = BTreeSet::new();
    let mut expanded = 0u64;
    let mut stamp = false;
    for i in 0..zip.len() {
        if cancel.load(Ordering::Acquire) {
            return Err(rejected());
        }
        let mut f = zip.by_index(i).map_err(|_| rejected())?;
        let name = f.name().to_owned();
        if f.enclosed_name().is_none()
            || !valid_name(&name, target)
            || !names.insert(name.to_ascii_lowercase())
            || f.unix_mode()
                .is_some_and(|m| !matches!(m & 0o170000, 0 | 0o040000 | 0o100000))
        {
            return Err(rejected());
        }
        if f.is_dir() {
            continue;
        }
        if !required.contains(&name.as_str())
            && !matches!(
                name.as_str(),
                "libonnxruntime_providers_shared.so"
                    | "libsherpa-onnx-cxx-api.so"
                    | "onnxruntime_providers_shared.dll"
                    | "sherpa-onnx-cxx-api.dll"
            )
            && !name.starts_with("Voices/")
        {
            return Err(rejected());
        }
        present.insert(name.clone());
        expanded = expanded
            .checked_add(f.size())
            .filter(|n| *n <= 4 * 1024 * 1024 * 1024u64)
            .ok_or_else(rejected)?;
        if name != required[0] {
            continue;
        }
        if f.size() > 512 * 1024 * 1024 {
            return Err(rejected());
        }
        let marker = format!("PITCREW-RUST-NATIVE/1/{target}/{version}/END");
        let marker = marker.as_bytes();
        let mut buffer = vec![0; 65536 + marker.len()];
        let mut carry = 0;
        let mut prefix = Vec::new();
        let declared = f.size();
        let mut actual = 0u64;
        loop {
            if cancel.load(Ordering::Acquire) {
                return Err(rejected());
            }
            let n = f.read(&mut buffer[carry..]).map_err(|_| rejected())?;
            if n == 0 {
                if actual != declared {
                    return Err(rejected());
                }
                break;
            }
            actual += n as u64;
            if actual > declared {
                return Err(rejected());
            }
            if prefix.len() < 8192 {
                let take = (8192 - prefix.len()).min(n);
                prefix.extend_from_slice(&buffer[carry..carry + take]);
            }
            let count = carry + n;
            if !stamp {
                stamp = contains(&buffer[..count], marker)
            }
            carry = count.min(marker.len() - 1);
            buffer.copy_within(count - carry..count, 0);
        }
        if !native(&prefix, target) {
            return Err(rejected());
        }
    }
    if !stamp || !required.iter().all(|n| present.contains(*n)) {
        return Err(rejected());
    }
    Ok(())
}
fn contains(bytes: &[u8], needle: &[u8]) -> bool {
    let mut matches = bytes.iter().enumerate().filter(|(_, b)| **b == needle[0]);
    matches.any(|(i, _)| bytes[i..].starts_with(needle))
}
