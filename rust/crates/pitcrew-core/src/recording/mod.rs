//! What is recorded, and what counts as a lap the player drove (port of `PitCrew.Core/Recording`).

mod lap_numbering;
mod lap_tracker;
mod live_frame_filter;

pub use lap_numbering::LapNumbering;
pub use lap_tracker::{LapTracker, NotDriven};
pub use live_frame_filter::LiveFrameFilter;
