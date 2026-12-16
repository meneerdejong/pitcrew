//! Driving experiments, the "proef van de week" (port of PitCrew.Core/Experiments).
//!
//! | C# (`Experiments/`) | Rust |
//! |---|---|
//! | `ExperimentDefinition.cs` | [`definition`]: the proef and its week as the server sends them |
//! | `ExperimentRunner.cs` | [`runner`]: a proef run on the passes Jack measures |
//! | `ExperimentStats.cs` | [`stats`]: medians, the difference between two variants and its noise, the sign test |
//! | `ExperimentVariants.cs` | [`variants`]: which variant a pass was, and the measures a proef compares |
//!
//! Checked against the C# with the made-up cases of its tools: the arithmetic and the variants of
//! `tools/experiment-sim --check` (with the same `System.Random` draws) and the runner and the reading of
//! `tools/proef-run --check`, each with the tool's own expectations.

pub mod definition;
pub mod runner;
pub mod stats;
pub mod variants;

pub use definition::{ExperimentDefinition, ExperimentWeek};
pub use runner::{ExperimentEvent, ExperimentEventKind, ExperimentMeasureResult, ExperimentOutcome, ExperimentRunner};
pub use stats::{ExperimentStats, VariantEffect};
pub use variants::{ExperimentMeasures, ExperimentVariants};