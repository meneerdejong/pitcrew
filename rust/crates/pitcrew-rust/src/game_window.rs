//! Capture only the active game process selected by the telemetry reader.
fn program(name: &str) -> String {
    let s = name
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or("")
        .trim()
        .to_ascii_lowercase();
    s.strip_suffix(".exe").unwrap_or(&s).into()
}
pub(crate) fn game_process(game: &str, name: &str) -> bool {
    let allowed: &[&str] = match game.to_ascii_lowercase().as_str() {
        "ams2" | "automobilista 2" => &["ams2avx", "ams2"],
        "ac" | "assetto corsa" => &["acs", "acs_x86"],
        "acc" | "assetto corsa competizione" => &["ac2-win64-shipping"],
        "rr" | "raceroom" | "raceroom racing experience" => &["rrre", "rrre64"],
        "lmu" | "le mans ultimate" => &["le mans ultimate"],
        "bng" | "beamng.drive" => &["beamng.drive.x64", "beamng.drive"],
        "dr2" | "dirt rally 2.0" => &["dirtrally2"],
        "rbr" | "richard burns rally" => &["richardburnsrally_sse", "richardburnsrally"],
        "ace" | "assetto corsa evo" => &["assettocorsaevo"],
        "acr" | "assetto corsa rally" => &["acr"],
        _ => &[],
    };
    allowed.contains(&program(name).as_str())
}

use image::{codecs::jpeg::JpegEncoder, imageops::FilterType, RgbImage};
use pitcrew_services::{engine::stand_ins::Screenshots, storage::dotnet::new_guid_n};
use std::{
    fs,
    path::{Path, PathBuf},
    sync::Mutex,
    time::{Duration, Instant},
};

const OPT_IN: &str = "gemini-game-window";
pub fn opted_in(profile: &Path) -> bool {
    fs::read_to_string(profile.join(OPT_IN)).is_ok_and(|v| v.trim() == "true")
}
pub fn set_opt_in(profile: &Path, on: bool) -> std::io::Result<()> {
    crate::resources::save_setting(profile, OPT_IN, if on { "true" } else { "false" })
}

pub(crate) struct Screens {
    profile: PathBuf,
    last: Mutex<Option<Instant>>,
}
impl Screens {
    pub fn new(profile: &Path) -> Self {
        Self {
            profile: profile.to_owned(),
            last: Mutex::new(None),
        }
    }
    fn save(&self, image: RgbImage) -> Option<String> {
        let id = new_guid_n();
        let image = if image.width() > 1280 {
            let height =
                (u64::from(image.height()) * 1280 / u64::from(image.width())).max(1) as u32;
            image::imageops::resize(&image, 1280, height, FilterType::Triangle)
        } else {
            image
        };
        let folder = self.profile.join("Screenshots");
        fs::create_dir_all(&folder).ok()?;
        let mut file = tempfile::NamedTempFile::new_in(&folder).ok()?;
        JpegEncoder::new_with_quality(file.as_file_mut(), 70)
            .encode_image(&image)
            .ok()?;
        file.persist_noclobber(folder.join(format!("{id}.jpg")))
            .ok()?;
        Some(id)
    }
}
impl Screenshots for Screens {
    fn window_title_for(&self, game: &str) -> String {
        game.to_owned()
    }
    fn capture_and_save_game_window(&self, game: &str) -> Option<String> {
        if !opted_in(&self.profile) {
            return None;
        }
        let mut last = self.last.try_lock().ok()?;
        if last.is_some_and(|t| t.elapsed() < Duration::from_millis(500)) {
            return None;
        }
        let image = crate::garage::capture_game_window(game).ok()??;
        *last = Some(Instant::now());
        self.save(image)
    }
    fn load_screenshot_bytes(&self, id: &str) -> Option<Vec<u8>> {
        if !opted_in(&self.profile) || id.len() != 32 || !id.bytes().all(|b| b.is_ascii_hexdigit())
        {
            return None;
        }
        fs::read(self.profile.join("Screenshots").join(format!("{id}.jpg"))).ok()
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn saves_only_its_own_ids_and_reduces_the_image_for_live_advice() {
        let folder = tempfile::tempdir().unwrap();
        let shots = Screens::new(folder.path());
        let id = shots.save(RgbImage::new(1920, 1080)).unwrap();
        assert!(!opted_in(folder.path()));
        assert!(shots.load_screenshot_bytes(&id).is_none());
        assert!(shots
            .capture_and_save_game_window("unrelated program")
            .is_none());
        set_opt_in(folder.path(), true).unwrap();
        let bytes = shots.load_screenshot_bytes(&id).unwrap();
        let image = image::load_from_memory(&bytes).unwrap();
        assert_eq!((image.width(), image.height()), (1280, 720));
        assert!(shots.load_screenshot_bytes("../outside").is_none());
        assert!(!game_process("AMS2", "AMS2-mod-manager.exe"));
        set_opt_in(folder.path(), false).unwrap();
        assert!(shots.load_screenshot_bytes(&id).is_none());
    }
}
