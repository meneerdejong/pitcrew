//! Track-limit research.
//!
//! | C# (`PitCrew.Services/TrackLimits`) | Rust |
//! |---|---|
//! | `Ams2TrackGeometry.cs` | [`ams2_track_geometry`] |
//! | `Ams2TrackGeometryService.cs` | [`ams2_track_geometry_service`] |
//! | `TrackResearchRecorder.cs` | [`track_research_recorder`] |

pub mod ams2_track_geometry;
pub mod ams2_track_geometry_service;
pub mod track_research_recorder;

pub use ams2_track_geometry::{Ams2TrackGeometry, Observation};
pub use ams2_track_geometry_service::{Ams2TrackGeometryService, GeometryLoadStatus, TrackArchives};
pub use track_research_recorder::TrackResearchRecorder;