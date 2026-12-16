//! Builds native/audio_shim.c: the miniaudio calls whose structs must be laid out by the C compiler, not by
//! miniaudio-sys's pre-generated bindings (see the comment at the top of that file).
fn main() {
    println!("cargo:rerun-if-changed=native/audio_shim.c");
    println!("cargo:rerun-if-changed=native/miniaudio.h");
    cc::Build::new()
        .file("native/audio_shim.c")
        .include("native")
        .warnings(false)
        .compile("pitcrew_audio_shim");
}
