//! Port of `ForceFeedback/FfbProfile.cs`.

use serde::{Deserialize, Serialize};
use std::collections::HashMap;

/// How a player wants the game's force shaped, the part that can be shared. All values are shares of the wheel's
/// force the player allowed themself, never newton metres: a preset made on a 5 Nm wheel must not become a blow on a
/// 25 Nm one. The ceiling itself stays in [`FfbSettings::max_force`], which a preset can not touch.
///
/// As JSON it has the C# property names ("Strength", "SoftClip", ...); a field that is missing is the neutral value.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct FfbProfile {
    /// Share of the player's own maximum.
    pub strength: f64,
    /// Under 1 lifts small forces, over 1 lowers them.
    pub curve: f64,
    /// 0 cuts off at full scale, 1 rounds off from 40%.
    pub soft_clip: f64,
    /// Lifts the smallest forces past the wheel's own friction.
    pub min_force: f64,
    pub smoothing_ms: f64,
    pub damping: f64,
    pub friction: f64,
}

impl Default for FfbProfile {
    fn default() -> Self {
        Self::NEUTRAL
    }
}

impl FfbProfile {
    /// The C# `new FfbProfile()`: the game's force as it is.
    pub const NEUTRAL: FfbProfile =
        FfbProfile { strength: 1.0, curve: 1.0, soft_clip: 0.0, min_force: 0.0, smoothing_ms: 0.0, damping: 0.0, friction: 0.0 };

    /// The same profile within its limits. Everything that comes from outside passes here, files and shared presets
    /// alike; what is not a number becomes the neutral value.
    pub fn limited(&self) -> FfbProfile {
        FfbProfile {
            strength: fit(self.strength, 0.0, 1.0, 1.0),
            curve: fit(self.curve, 0.2, 3.0, 1.0),
            soft_clip: fit(self.soft_clip, 0.0, 1.0, 0.0),
            min_force: fit(self.min_force, 0.0, 1.0, 0.0),
            smoothing_ms: fit(self.smoothing_ms, 0.0, 100.0, 0.0),
            damping: fit(self.damping, 0.0, 1.0, 0.0),
            friction: fit(self.friction, 0.0, 1.0, 0.0),
        }
    }
}

fn fit(value: f64, low: f64, high: f64, neutral: f64) -> f64 {
    if value.is_finite() {
        value.clamp(low, high)
    } else {
        neutral
    }
}

/// A named profile. `game` is a key of the game ("" for all), `wheel` what it was made on, for information only.
#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct FfbPreset {
    pub name: String,
    pub description: String,
    pub game: String,
    pub wheel: String,
    pub profile: FfbProfile,
}

impl FfbPreset {
    pub const MAX_NAME: usize = 60;
    pub const MAX_DESCRIPTION: usize = 300;
    pub const MAX_GAME: usize = 32;
    pub const MAX_WHEEL: usize = 60;

    pub fn new(name: &str, description: &str, game: &str, wheel: &str, profile: FfbProfile) -> Self {
        Self { name: name.to_owned(), description: description.to_owned(), game: game.to_owned(), wheel: wheel.to_owned(), profile }
    }

    /// A copy with text cut to size and values within their limits.
    pub fn limited(&self) -> FfbPreset {
        FfbPreset {
            name: cut(&self.name, Self::MAX_NAME),
            description: cut(&self.description, Self::MAX_DESCRIPTION),
            game: cut(&self.game, Self::MAX_GAME),
            wheel: cut(&self.wheel, Self::MAX_WHEEL),
            profile: self.profile.limited(),
        }
    }
}

/// The text without control characters, trimmed, and at most `length` long. The length counts as the C# does, in
/// UTF-16 units; a character that would straddle the limit (an emoji) is left out whole.
fn cut(text: &str, length: usize) -> String {
    let clean: String = text.chars().filter(|c| !c.is_control()).collect();
    let mut units = 0;
    clean
        .trim()
        .chars()
        .take_while(|c| {
            units += c.len_utf16();
            units <= length
        })
        .collect()
}

/// The presets every player has. Their names and texts are localisation keys (ffb.preset.*).
pub struct FfbBuiltInPresets;

impl FfbBuiltInPresets {
    pub const ALL: [(&'static str, FfbProfile); 5] = [
        ("neutral", FfbProfile::NEUTRAL),
        ("light", FfbProfile { strength: 0.6, soft_clip: 0.3, smoothing_ms: 4.0, ..FfbProfile::NEUTRAL }),
        ("detail", FfbProfile { strength: 0.8, curve: 0.8, min_force: 0.03, soft_clip: 0.4, ..FfbProfile::NEUTRAL }),
        ("no_clipping", FfbProfile { strength: 0.75, soft_clip: 0.8, ..FfbProfile::NEUTRAL }),
        ("heavy", FfbProfile { curve: 1.2, damping: 0.05, friction: 0.02, ..FfbProfile::NEUTRAL }),
    ];

    pub fn find(key: &str) -> Option<FfbProfile> {
        Self::ALL.iter().find(|(name, _)| *name == key).map(|(_, profile)| *profile)
    }
}

/// This player's force feedback, kept on this computer. Nothing in here is ever shared.
#[derive(Debug, Clone, PartialEq)]
pub struct FfbSettings {
    pub enabled: bool,
    pub max_force: f64,
    /// The share of the force that stays during a crash; 0 takes it away.
    pub crash_force: f64,
    pub stop_key: String,
    pub stop_device: String,
    pub stop_button: i32,
    /// The stop that was seen working with a game in front. Another stop has to be tested anew.
    pub tested_stop: String,
    /// The profile in use, per game ("" for every game without its own).
    pub profiles: HashMap<String, FfbProfile>,
    pub presets: Vec<FfbPreset>,
    /// The blue screen of the vJoy driver the player was last told about (`VJoyDriverCrash`): each one is told once.
    /// Seconds since the Unix epoch (UTC); 0 when none was.
    pub vjoy_crash_seen: f64,
}

impl Default for FfbSettings {
    fn default() -> Self {
        Self {
            enabled: false,
            max_force: 0.2,
            crash_force: 0.0,
            stop_key: String::new(),
            stop_device: String::new(),
            stop_button: 0,
            tested_stop: String::new(),
            profiles: HashMap::new(),
            presets: Vec::new(),
            vjoy_crash_seen: 0.0,
        }
    }
}

impl FfbSettings {
    /// The whole wheel: the owner's decision of 6 November 2026, "full control" for the player.
    pub const CEILING: f64 = 1.0;

    /// The stop the player chose, as one text: a key, or a button of a device; "" when none.
    pub fn stop_id(&self) -> String {
        if !self.stop_key.is_empty() {
            format!("key:{}", self.stop_key)
        } else if !self.stop_device.is_empty() && self.stop_button > 0 {
            format!("device:{}:{}", self.stop_device, self.stop_button)
        } else {
            String::new()
        }
    }

    pub fn stop_ready(&self) -> bool {
        let id = self.stop_id();
        !id.is_empty() && id == self.tested_stop
    }

    pub fn limited_max_force(&self) -> f64 {
        if self.max_force.is_finite() {
            self.max_force.clamp(0.0, Self::CEILING)
        } else {
            0.0
        }
    }

    pub fn limited_crash_force(&self) -> f64 {
        if self.crash_force.is_finite() {
            self.crash_force.clamp(0.0, 1.0)
        } else {
            0.0
        }
    }

    /// The profile for `game`: its own, else the one for every game (""), else the neutral one; within its limits.
    pub fn profile_for(&self, game: &str) -> FfbProfile {
        self.profiles.get(game).or_else(|| self.profiles.get("")).copied().unwrap_or_default().limited()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_profile_is_fitted_into_its_limits() {
        assert_eq!(FfbProfile::default(), FfbProfile::NEUTRAL);
        assert_eq!(FfbProfile::NEUTRAL.limited(), FfbProfile::NEUTRAL);
        let wild = FfbProfile { strength: 5.0, curve: 0.0, soft_clip: -1.0, min_force: 2.0, smoothing_ms: 1000.0, damping: -0.5, friction: 7.0 };
        assert_eq!(
            wild.limited(),
            FfbProfile { strength: 1.0, curve: 0.2, soft_clip: 0.0, min_force: 1.0, smoothing_ms: 100.0, damping: 0.0, friction: 1.0 }
        );
        assert_eq!(FfbProfile { curve: 9.0, ..FfbProfile::NEUTRAL }.limited().curve, 3.0);
        // What is not a number becomes the neutral value, not a limit.
        let broken = FfbProfile {
            strength: f64::NAN,
            curve: f64::INFINITY,
            soft_clip: f64::NEG_INFINITY,
            min_force: f64::NAN,
            smoothing_ms: f64::INFINITY,
            damping: f64::NAN,
            friction: f64::NAN,
        };
        assert_eq!(broken.limited(), FfbProfile::NEUTRAL);
    }

    #[test]
    fn a_preset_is_cut_to_size() {
        let preset = FfbPreset::new(
            &format!("  My\u{0007} preset\r\n{}", "x".repeat(100)),
            &"d".repeat(301),
            &"g".repeat(33),
            "\tSimagic Alpha\u{009f} ",
            FfbProfile { strength: 3.0, ..FfbProfile::NEUTRAL },
        )
        .limited();
        assert_eq!(preset.name.len(), FfbPreset::MAX_NAME);
        assert!(preset.name.starts_with("My presetxxx"));
        assert_eq!((preset.description.len(), preset.game.len()), (300, 32));
        assert_eq!(preset.wheel, "Simagic Alpha");
        assert_eq!(preset.profile.strength, 1.0);
        // The length is counted in UTF-16 units, as the C# counts it: an emoji is two.
        assert_eq!(cut("ab\u{1F3CE}cd", 4), "ab\u{1F3CE}");
        assert_eq!(cut("ab\u{1F3CE}cd", 3), "ab");
        assert_eq!(cut("", 5), "");
    }

    #[test]
    fn the_built_in_presets_are_the_five_of_the_app() {
        let keys: Vec<&str> = FfbBuiltInPresets::ALL.iter().map(|(key, _)| *key).collect();
        assert_eq!(keys, ["neutral", "light", "detail", "no_clipping", "heavy"]);
        assert_eq!(FfbBuiltInPresets::find("neutral"), Some(FfbProfile::NEUTRAL));
        assert_eq!(
            FfbBuiltInPresets::find("detail"),
            Some(FfbProfile { strength: 0.8, curve: 0.8, soft_clip: 0.4, min_force: 0.03, smoothing_ms: 0.0, damping: 0.0, friction: 0.0 })
        );
        assert_eq!(
            FfbBuiltInPresets::find("heavy"),
            Some(FfbProfile { strength: 1.0, curve: 1.2, soft_clip: 0.0, min_force: 0.0, smoothing_ms: 0.0, damping: 0.05, friction: 0.02 })
        );
        assert_eq!(FfbBuiltInPresets::find("light").unwrap().smoothing_ms, 4.0);
        assert_eq!(FfbBuiltInPresets::find("no_clipping").unwrap().soft_clip, 0.8);
        assert_eq!(FfbBuiltInPresets::find("Neutral"), None);
        // Every one of them is within the limits already.
        assert!(FfbBuiltInPresets::ALL.iter().all(|(_, profile)| profile.limited() == *profile));
    }

    #[test]
    fn settings_start_safe_and_know_their_stop() {
        let mut settings = FfbSettings::default();
        assert!(!settings.enabled);
        assert_eq!((settings.max_force, settings.crash_force), (0.2, 0.0));
        assert_eq!(settings.stop_id(), "");
        assert!(!settings.stop_ready());

        // A device needs a button; a key goes before a device.
        settings.stop_device = "SIMAGIC Alpha".to_owned();
        assert_eq!(settings.stop_id(), "");
        settings.stop_button = 3;
        assert_eq!(settings.stop_id(), "device:SIMAGIC Alpha:3");
        settings.tested_stop = "device:SIMAGIC Alpha:3".to_owned();
        assert!(settings.stop_ready());
        settings.stop_key = "F12".to_owned();
        assert_eq!(settings.stop_id(), "key:F12");
        // Another stop than the tested one has to be tested anew.
        assert!(!settings.stop_ready());

        settings.max_force = 1.5;
        settings.crash_force = -0.1;
        assert_eq!((settings.limited_max_force(), settings.limited_crash_force()), (1.0, 0.0));
        settings.max_force = f64::NAN;
        settings.crash_force = f64::INFINITY;
        assert_eq!((settings.limited_max_force(), settings.limited_crash_force()), (0.0, 0.0));
    }

    #[test]
    fn the_profile_of_a_game_falls_back_to_the_one_for_all() {
        let mut settings = FfbSettings::default();
        assert_eq!(settings.profile_for("lmu"), FfbProfile::NEUTRAL);
        settings.profiles.insert(String::new(), FfbProfile { strength: 0.5, ..FfbProfile::NEUTRAL });
        settings.profiles.insert("lmu".to_owned(), FfbProfile { strength: 9.0, damping: 0.1, ..FfbProfile::NEUTRAL });
        assert_eq!(settings.profile_for("ams2").strength, 0.5);
        // The game's own, within its limits.
        assert_eq!(settings.profile_for("lmu"), FfbProfile { strength: 1.0, damping: 0.1, ..FfbProfile::NEUTRAL });
    }

    #[test]
    fn profiles_and_presets_are_json_with_the_csharp_names() {
        let profile = FfbProfile { strength: 0.75, soft_clip: 0.8, ..FfbProfile::NEUTRAL };
        assert_eq!(
            serde_json::to_string(&profile).unwrap(),
            r#"{"Strength":0.75,"Curve":1.0,"SoftClip":0.8,"MinForce":0.0,"SmoothingMs":0.0,"Damping":0.0,"Friction":0.0}"#
        );
        // What the C# app wrote; a missing value is the neutral one.
        let read: FfbProfile = serde_json::from_str(r#"{"Strength":0.6,"SoftClip":0.3,"SmoothingMs":4}"#).unwrap();
        assert_eq!(Some(read), FfbBuiltInPresets::find("light"));
        let preset: FfbPreset =
            serde_json::from_str(r#"{"Name":"Monza","Description":"","Game":"lmu","Wheel":"Alpha","Profile":{"Curve":0.9}}"#).unwrap();
        assert_eq!(preset, FfbPreset::new("Monza", "", "lmu", "Alpha", FfbProfile { curve: 0.9, ..FfbProfile::NEUTRAL }));
        assert_eq!(serde_json::from_str::<FfbPreset>("{}").unwrap(), FfbPreset::default());
    }
}
