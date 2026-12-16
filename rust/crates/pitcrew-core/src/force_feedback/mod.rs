//! Force feedback settings (port of PitCrew.Core/ForceFeedback).
//!
//! The logic only: how a player's profile shapes the game's force ([`FfbShaper`], [`FfbProfile`]), what a crash does
//! to it ([`FfbCrashDetector`], [`FfbCrashFade`]), which device a game steers with ([`game_binding`], the C#
//! `FfbGameBinding`), and the vJoy driver's blue screen and the guard against it ([`VJoyDriverCrash`],
//! [`VJoyGuardScripts`]). Nothing here touches a wheel or a driver.

mod crash;
pub mod game_binding;
mod profile;
mod shaper;
mod vjoy_driver;

pub use crash::{FfbCrashDetector, FfbCrashFade};
pub use profile::{FfbBuiltInPresets, FfbPreset, FfbProfile, FfbSettings};
pub use shaper::FfbShaper;
pub use vjoy_driver::{Finding, SystemEvent, VJoyDriverCrash, VJoyGuardScripts};
