# Linux update shutdown gate fixture

Run on Linux with `dotnet run --project tools/linux-update-lifetime-test/LinuxUpdateLifetimeTest.csproj -c Debug`.

This fixture compiles the actual Linux publication gate and existing checksum-download helper. It uses only synthetic HTTP handlers and temporary files. It tests close-before-publication, a publication already inside the gate, failed-close reopening without reviving stale tickets, the lifecycle of update-only cancellation, and cancellation/cleanup of a real in-flight download. A fresh download remains possible after a failed close and the user's profile/lifetime tokens remain valid. No GUI, PitCrew app, game, real network or user profile is started or changed.

The fixture does not exercise Avalonia's window-closing event or the real desktop host's profile lock; those remain separate UI integration checks. A prior synchronous filesystem move or other non-cooperating operation cannot be preempted; close waits asynchronously for it, without holding the gate across edit flushing. A transport that ignores cancellation may remain alive, but its old ticket cannot publish. The caller takes the publication gate before the host profile lock; close never takes the host profile lock while waiting for this gate.

The actual Avalonia folder picker currently has no cancellation token. A picker already open during a failed close may remain open and keep the download interaction busy until the user dismisses it. Its old generation ticket prevents it from starting a stale download after it returns. The debug window smoke includes an in-memory deferred picker for this behavior; it is not a physical native-dialog test.
