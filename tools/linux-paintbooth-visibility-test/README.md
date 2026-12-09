# PaintBooth visibility retry fixture

Run `dotnet run --project tools/linux-paintbooth-visibility-test/VisibilityTest.csproj -c Debug`.
The test compiles the real retry coordinator with synthetic script delegates. It
does not start PitCrew, WebKit, a game or any browser. It covers exception,
negative acknowledgement, timeout, a global limit on outstanding native calls,
coalesced newer revisions, and disposal. If three native calls are still pending,
a newer revision waits for capacity rather than accumulating more; once a call
finishes, the newest waiting revision can resume. If calls never finish, that
revision stays waiting. Recreating the view creates a new coordinator. Three failed or timed-out attempts exhaust that revision;
their later failure does not create a fourth attempt. A newer waiting revision
resumes once a genuinely unfinished call completes and capacity is available.
It does not prove WebKit's actual acknowledgement format,
actual animation frame behavior or the cause of a graphical smoke-test failure.

With Node installed, also exercise the actual generated JavaScript against a
synthetic animation-frame scheduler, including out-of-order late revisions:

```
dotnet run --project tools/linux-paintbooth-visibility-test/VisibilityTest.csproj -c Debug -- --frame-scripts | node tools/linux-paintbooth-visibility-test/test_frame_gate.js
```
