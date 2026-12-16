//! Profile preferences for the computer's audio endpoints. Sound device IDs belong to the
//! active OS audio backend; an absent selection uses the current default.
use serde::{Deserialize, Serialize};
use std::sync::{
    atomic::{AtomicU32, Ordering},
    LazyLock, RwLock,
};
#[derive(Clone, Debug, PartialEq, Eq, Default, Serialize, Deserialize)]
pub struct Endpoint {
    pub id: String,
    pub name: String,
}
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct Settings {
    pub input: Option<Endpoint>,
    pub output: Option<Endpoint>,
    pub tts_output: Option<Endpoint>,
    /// Percent, in the same order as the local and cloud voice selectors.
    pub speed: [i32; 3],
    pub pitch: [i32; 3],
    pub tts_volume: f32,
    pub input_volume: f32,
    pub output_volume: f32,
}
impl Default for Settings {
    fn default() -> Self {
        Self {
            input: None,
            output: None,
            tts_output: None,
            speed: [100, 110, 120],
            pitch: [100; 3],
            tts_volume: 0.8,
            input_volume: 1.,
            output_volume: 1.,
        }
    }
}
/// Overrides are scoped to an active VR connection and never written to a profile.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Headset {
    pub microphone: Option<Endpoint>,
    pub speaker: Option<Endpoint>,
}
#[derive(Default)]
struct Routes {
    preferences: Settings,
    headset: Headset,
}
impl Routes {
    fn selected(&self, kind: Level) -> Option<Endpoint> {
        let prefs = &self.preferences;
        match kind {
            Level::Coach => self.headset.speaker.as_ref().or(prefs.tts_output.as_ref()),
            Level::Chat => self.headset.speaker.as_ref().or(prefs.output.as_ref()),
            Level::Mic => self.headset.microphone.as_ref().or(prefs.input.as_ref()),
        }
        .cloned()
    }
}
static DEVICES: LazyLock<RwLock<Routes>> = LazyLock::new(Default::default);
pub fn set_headset(headset: Headset) {
    DEVICES
        .write()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .headset = headset;
}
static TTS: AtomicU32 = AtomicU32::new(0.8f32.to_bits());
static INPUT: AtomicU32 = AtomicU32::new(1f32.to_bits());
static OUTPUT: AtomicU32 = AtomicU32::new(1f32.to_bits());
#[derive(Clone, Copy)]
pub enum Level {
    Coach,
    Mic,
    Chat,
}
pub fn gain(kind: Level) -> f32 {
    f32::from_bits(
        match kind {
            Level::Coach => &TTS,
            Level::Mic => &INPUT,
            Level::Chat => &OUTPUT,
        }
        .load(Ordering::Relaxed),
    )
}
pub(super) fn selected(kind: Level) -> Option<Endpoint> {
    DEVICES
        .read()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .selected(kind)
}
pub fn voice(coach: &str) -> (f32, f32) {
    DEVICES
        .read()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .preferences
        .voice(coach)
}
impl Settings {
    fn voice(&self, coach: &str) -> (f32, f32) {
        let i = super::synthesis::coach(coach).0;
        let ratio = |n: i32| n.clamp(50, 150) as f32 / 100.;
        (ratio(self.speed[i]), ratio(self.pitch[i]))
    }
    pub fn apply(&self) {
        let sanitize = |v: f32| if v.is_finite() { v.clamp(0., 2.) } else { 1. };
        TTS.store(sanitize(self.tts_volume).to_bits(), Ordering::Relaxed);
        INPUT.store(sanitize(self.input_volume).to_bits(), Ordering::Relaxed);
        OUTPUT.store(sanitize(self.output_volume).to_bits(), Ordering::Relaxed);
        DEVICES
            .write()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .preferences = self.clone();
    }
}
pub fn devices() -> Result<(Vec<Endpoint>, Vec<Endpoint>), String> {
    let mut context = super::device::host::Context::open()
        .map_err(|_| crate::phrases::L::get("ui.sound.stalled"))?;
    context
        .endpoints()
        .map(|(i, o)| {
            (
                i.into_iter().map(|p| p.0).collect(),
                o.into_iter().map(|p| p.0).collect(),
            )
        })
        .map_err(|_| crate::phrases::L::get("ui.sound.stalled"))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn voices_default_to_the_original_pace_and_clamp_saved_percentages() {
        let mut settings: Settings = serde_json::from_str(r#"{"tts_volume":1.0}"#).unwrap();
        assert_eq!(settings.voice("Jack"), (1., 1.));
        assert_eq!(settings.voice("Carlo"), (1.1, 1.));
        assert_eq!(settings.voice("Fred"), (1.2, 1.));
        settings.pitch[2] = 132;
        settings.speed[0] = 0;
        settings.pitch[0] = 350;
        assert_eq!(settings.voice("Jack"), (0.5, 1.5));
        assert_eq!(settings.voice("Fred"), (1.2, 1.32));
        assert_eq!(settings.voice("Carlo"), (1.1, 1.));
    }
    #[test]
    fn chat_and_coach_change_independently_and_recover_after_vr() {
        let endpoint = |id: &str| {
            Some(Endpoint {
                id: id.into(),
                name: id.into(),
            })
        };
        let mut routes = Routes::default();
        routes.preferences.input = endpoint("mic");
        routes.preferences.output = endpoint("chat");
        routes.preferences.tts_output = endpoint("coaches");
        assert_eq!(routes.selected(Level::Chat), endpoint("chat"));
        assert_eq!(routes.selected(Level::Coach), endpoint("coaches"));
        routes.headset.speaker = endpoint("vr");
        assert_eq!(routes.selected(Level::Chat), endpoint("vr"));
        assert_eq!(routes.selected(Level::Coach), endpoint("vr"));
        assert_eq!(routes.selected(Level::Mic), endpoint("mic"));
        routes.headset.microphone = endpoint("vr mic");
        assert_eq!(routes.selected(Level::Mic), endpoint("vr mic"));
        routes.preferences.output = None;
        routes.headset = Headset::default();
        assert_eq!(routes.selected(Level::Chat), None);
        assert_eq!(routes.selected(Level::Coach), endpoint("coaches"));
        assert_eq!(routes.selected(Level::Mic), endpoint("mic"));
    }
}
