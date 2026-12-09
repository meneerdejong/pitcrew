#if DEBUG
// Native smoke uses the actual signed services with injected in-memory HTTP handlers.
// The Linux UI activates its test hooks only for an isolated offline smoke host.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("PitCrew.Linux")]
#endif
