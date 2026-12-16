//! PitCrew RUST core: the port of `PitCrew.Core`.
//!
//! Each module names the C# file it follows; behaviour is kept the same, arithmetic in `f32` where the original uses
//! `float`, so both can be replayed over the same sessions and compared. `rust/README.md` lists what is ported.
//!
//! Time: where the C# takes a `DateTime`, these take seconds as `f64` on any clock that only runs forward.

pub mod championship;
pub mod coaching;
pub mod destruction;
pub mod dotnet;
pub mod drift;
pub mod experiments;
pub mod force_feedback;
pub mod fuel_model;
pub mod install;
pub mod models;
pub mod rally;
pub mod recording;
pub mod setup;
pub mod shared_memory;
pub mod strategy;
pub mod timing;