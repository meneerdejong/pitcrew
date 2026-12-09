# AMS2 local geometry checks

From App, PowerShell:

```powershell
dotnet run --project tools/track-geometry-test/Ams2GeometryTest
```

Optionally pass two private, locally extracted AIW/GCL paths after `--` to check
the actual runtime parser against installed assets. Do not put those assets or
keys in this repository. The test does not start a simulator or download keys.

Checks cover full GCL bounds/index consumption, overlaps and unknown flags,
vertical triangles, nullable partial availability, source hashes and asynchronous
cache invalidation during an in-flight track change. The synthetic corridor is
not a legal boundary. `Ams2TrackGeometryService.Enrich` performs file IO only in
its background loader, uses exact layout archive names, and queries only finite,
active, nonspectating reference positions. The AIW segment is selected in XYZ;
independent XZ distance/height and second-segment diagnostics expose crossings
and ties. GCL keeps every projected XZ category and its height deltas. Compressed
PAK output is byte-bounded before materializing an oversized member.
Call `ClearCache` after disconnect or
changing the local installation/key setup, and `Dispose` when the owner closes.

BeamNG protocol regressions use `tools/beamng-test/BeamNGReaderTest` (PCB1–PCB7).
The optional `python tools/beamng-test/verify_observations.py` executes the real
Lua bridge with mock engine objects through the local `lupa` runtime; it is an
offline test, not a simulator run.

For an existing private Monza comparison, pass AIW path, GCL path, immutable
frames.jsonl path and the independent research live-alignment.json after `--`.
This checks capture identity, geometry categories and XYZ-vs-XZ projection quality;
it exports no original geometry or telemetry points.
