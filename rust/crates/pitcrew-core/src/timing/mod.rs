//! Lap timing (port of `PitCrew.Core/Timing`).

mod delta;
mod lap_time_text;

pub use delta::{DeltaMode, DeltaTimer, LapTrace};
pub use lap_time_text::format_lap_time;
