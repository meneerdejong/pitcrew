use flate2::{write::GzEncoder, Compression};
use std::fs::{self, File};
use std::io;
use std::path::Path;

fn compress(source: &Path, out: &Path) -> io::Result<()> {
    println!("cargo:rerun-if-changed={}", source.display());
    let mut output = GzEncoder::new(File::create(out)?, Compression::best());
    io::copy(&mut File::open(source)?, &mut output)?;
    output.finish()?;
    Ok(())
}

// The source application stores PNG frames in its Windows icon. Use the largest
// frame for both native windows without shipping or maintaining a second icon.
fn window_icon(out: &Path) -> io::Result<()> {
    let path = Path::new("../../../PitCrew.App/pitcrew.ico");
    println!("cargo:rerun-if-changed={}", path.display());
    let icon = fs::read(path)?;
    let bad = || io::Error::new(io::ErrorKind::InvalidData, "invalid PitCrew icon");
    let header = icon.get(..6).ok_or_else(bad)?;
    let count = u16::from_le_bytes([header[4], header[5]]) as usize;
    let entries = icon.get(6..6 + 16 * count).ok_or_else(bad)?;
    let entry = entries.chunks_exact(16).max_by_key(|e| if e[0] == 0 { 256 } else { u16::from(e[0]) }).ok_or_else(bad)?;
    let length = u32::from_le_bytes(entry[8..12].try_into().unwrap()) as usize;
    let offset = u32::from_le_bytes(entry[12..16].try_into().unwrap()) as usize;
    let png = icon.get(offset..offset.checked_add(length).ok_or_else(bad)?).ok_or_else(bad)?;
    fs::write(out.join("pitcrew-icon.png"), png)
}

// Reuse the bundled editor's pre-language-switch transaction. It cancels the
// delayed autosave, serializes the live GPU layers, awaits the IndexedDB commit
// and keeps the text inputs. Hook the callback argument, never a minified name.
// The browser path passes the callback through unchanged.
fn paint_entry(source: &Path, out: &Path) -> io::Result<()> {
    println!("cargo:rerun-if-changed={}", source.display());
    let mut script = fs::read_to_string(source)?;
    let changed = || io::Error::other("Check the PaintBooth draft callback in the updated editor");
    let draft = script.find(r#"sessionStorage.setItem("paintbooth-language-draft""#).ok_or_else(changed)?;
    let call = script[..draft].rfind("(async()=>{").ok_or_else(changed)? + 1;
    let end = draft + script[draft..].find("});try{").ok_or_else(changed)? + 1;
    if end - call > 1024 || !script[call..draft].contains("autosave2:") || !script[call..draft].contains(".serialize()") {
        return Err(changed());
    }
    script.insert(end, ')');
    script.insert_str(call, "(window.__pitcrewBindDraft ?? (save => save))(");
    fs::write(out.join("paint-entry.js"), script)
}

// Keep curated downloads in step with the shared C# service. Fail at
// build time if its record layout changes, before emitting any download URLs.
fn voice_catalogue(out: &Path) -> io::Result<()> {
    let path = Path::new("../../../PitCrew.Services/VoiceManagerService.cs");
    println!("cargo:rerun-if-changed={}", path.display());
    let source = fs::read_to_string(path)?;
    let bad = || io::Error::other("Check VoiceManagerService.CuratedVoices");
    let list = source.split_once(" CuratedVoices = new()").ok_or_else(bad)?.1
        .split_once("};").ok_or_else(bad)?.0;
    let mut records = String::new();
    for line in list.lines().map(str::trim).filter(|s| s.starts_with("new(")) {
        let parts: Vec<_> = line.strip_prefix("new(").and_then(|v| v.rsplit_once(')')).ok_or_else(bad)?.0
            .split(',').map(|s| s.trim().trim_matches('"')).collect();
        let [id, name, _, family, locale, model, quality, bytes, _] = parts.as_slice() else { return Err(bad()) };
        if *id != format!("{locale}-{model}-{quality}") || !locale.starts_with(&format!("{family}_"))
            || !id.bytes().all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-')) {
            return Err(bad());
        }
        let bytes = bytes.replace('_', "").parse::<u64>().map_err(|_| bad())?;
        let url = format!("{family}/{locale}/{model}/{quality}/{id}.onnx");
        records.push_str(&format!("Entry {{ tag: \"{id}.onnx\", name: {name:?}, family: {family:?}, url: {url:?}, bytes: {bytes} }},\n"));
    }
    if records.is_empty() { return Err(bad()); }
    fs::write(out.join("piper.rs"), format!("&[{records}]"))
}

fn main() -> io::Result<()> {
    // sherpa-onnx ships its shared libraries beside the executable.
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("linux") {
        println!("cargo:rustc-link-arg=-Wl,-rpath,$ORIGIN");
    }
    let out = std::env::var_os("OUT_DIR").expect("cargo provides OUT_DIR");
    let out = Path::new(&out);
    voice_catalogue(out)?;
    let os=std::env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    if matches!(os.as_str(),"windows"|"linux"){
        println!("cargo:rerun-if-changed=mixer/duck.h");let source=format!("mixer/{os}.cpp");
        println!("cargo:rerun-if-changed={source}");
        cc::Build::new().cpp(true).std("c++17").file(source).compile("pitcrew_game_mixer");
        println!("cargo:rustc-link-lib={}",if os=="windows"{"ole32"}else{"dl"});
    }
    if os=="windows" {
        println!("cargo:rerun-if-changed=mixer/wheel_windows.cpp");
        cc::Build::new().cpp(true).std("c++17").file("mixer/wheel_windows.cpp").compile("pitcrew_wheel_slot");
        println!("cargo:rustc-link-lib=winmm");println!("cargo:rustc-link-lib=advapi32");
    }
    let web=Path::new("../../../tools/PaintBoothHelper/web");
    let index=web.join("index.html");
    println!("cargo:rerun-if-changed={}",index.display());
    let html=fs::read_to_string(index)?;
    for (variable,extension) in [("PITCREW_PAINT_JS",".js"),("PITCREW_PAINT_CSS",".css")] {
        let asset=html.split('"').filter_map(|s|s.strip_prefix("/assets/").or_else(||s.strip_prefix("./assets/")))
             .find(|s|s.ends_with(extension) && !s.contains('/')).ok_or_else(||io::Error::other("Missing bundled PaintBooth entry"))?;
        println!("cargo:rustc-env={variable}={asset}");
        if extension == ".js" {
            paint_entry(&web.join("assets").join(asset), out)?;
        }
    }
    runtime_assets(out)?;
    window_icon(out)?;
    let services = Path::new("../../../PitCrew.Services");
    let strings = services.join("Localization/Strings");
    println!("cargo:rerun-if-changed={}", strings.display());
    for entry in fs::read_dir(strings)? {
        let path = entry?.path();
        if path.extension().is_some_and(|ext| ext == "json") {
            compress(
                &path,
                &out.join(path.with_extension("gz").file_name().unwrap()),
            )?;
        }
    }
    compress(
        &services.join("Resources/coaching_responses.json"),
        &out.join("responses.gz"),
    )
}

fn proton_bridge(profile: &Path) -> io::Result<()> {
    let source = Path::new("../../../tools/proton-shm-bridge");
    for name in ["bridge.c", "build.sh", "runtime.sha256", "verify_inputs.py",
                 "pitcrew-proton-bridge", "bin/pitcrew-proton-bridge.exe"] {
        println!("cargo:rerun-if-changed={}", source.join(name).display());
    }
    let python = if cfg!(windows) { "python" } else { "python3" };
    let status = std::process::Command::new(python)
        .arg(source.join("verify_inputs.py"))
        .arg(source)
        .status()?;
    if !status.success() {
        return Err(io::Error::other("The Proton bridge does not match its checked-in build record"));
    }
    let bridge = profile.join("bridge");
    fs::create_dir_all(&bridge)?;
    fs::copy(source.join("pitcrew-proton-bridge"), bridge.join("pitcrew-proton-bridge"))?;
    fs::copy(source.join("bin/pitcrew-proton-bridge.exe"), bridge.join("pitcrew-proton-bridge.exe"))?;
    Ok(())
}

fn runtime_assets(out: &Path) -> io::Result<()> {
    let os = std::env::var("CARGO_CFG_TARGET_OS").unwrap_or_default();
    if std::env::var("CARGO_CFG_TARGET_ARCH").as_deref() != Ok("x86_64")
        || (os != "linux" && os != "windows")
    {
        return Ok(());
    }
    let sdk = Path::new("../../../tools/linux-vr");
    let profile = out
        .ancestors()
        .find(|p| p.file_name().is_some_and(|s| s == "build"))
        .and_then(Path::parent)
        .ok_or_else(|| io::Error::other("Cargo profile directory is missing"))?;
    for (source,file) in [("../../../LICENSE","LICENSE.txt"),("../../../THIRD-PARTY-NOTICES.md","THIRD-PARTY-NOTICES.md")]{
        println!("cargo:rerun-if-changed={source}");
        fs::copy(source,profile.join(file))?;
    }
    let package = profile.join("vr");
    fs::create_dir_all(&package)?;
    println!("cargo:rustc-env=PITCREW_VR_BUILD_DIR={}", package.display());
    let copy = |source: &Path, name: &str| -> io::Result<()> {
        println!("cargo:rerun-if-changed={}", source.display());
        fs::copy(source, package.join(name))?;
        Ok(())
    };
    copy(&sdk.join("vendor/OpenVR-LICENSE.txt"), "OpenVR-LICENSE.txt")?;
    if os == "linux" {
        proton_bridge(profile)?;
        for name in ["pitcrew-vr-host", "libopenvr_api.so"] {
            copy(&sdk.join("bin/linux-x64").join(name), name)?;
        }
    } else {
        for source in [
            "vr/windows.cpp",
            "vr/openvr_api.lib",
            "../../../tools/linux-vr/vendor/openvr.h",
        ] {
            println!("cargo:rerun-if-changed={source}");
        }
        let compiler = cc::Build::new()
            .cpp(true)
            .cargo_metadata(false)
            .get_compiler();
        let executable = out.join("pitcrew-vr-host.exe");
        let mut command = compiler.to_command();
        if compiler.is_like_msvc() {
            command
                .args([
                    "/nologo",
                    "/EHsc",
                    "/std:c++17",
                    "/I../../../tools/linux-vr/vendor",
                ])
                .arg(format!("/Fo{}", out.join("vrhost.obj").display()))
                .arg(format!("/Fe{}", executable.display()))
                .args([
                    "vr/windows.cpp",
                    "/link",
                    "vr/openvr_api.lib",
                    "d3d11.lib",
                    "dxgi.lib",
                    "/INCREMENTAL:NO",
                ])
                .arg(format!("/PDB:{}", out.join("vrhost.pdb").display()));
        } else {
            command
                .args([
                    "-std=c++17",
                    "-I../../../tools/linux-vr/vendor",
                    "vr/windows.cpp",
                    "vr/openvr_api.lib",
                    "-ld3d11",
                    "-ldxgi",
                    "-o",
                ])
                .arg(&executable);
        }
        if !command.status()?.success() {
            return Err(io::Error::other(
                "Could not compile the Windows SteamVR helper",
            ));
        }
        fs::copy(executable, package.join("pitcrew-vr-host.exe"))?;
        copy(Path::new("vr/openvr_api.dll"), "openvr_api.dll")?;
    }
    Ok(())
}
