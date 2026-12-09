# AC/CSP named replay field

```powershell
dotnet run --project tools\csp-replay-test -c Debug
python tools\csp-replay-test\verify_bridge.py
```

The first suite verifies bounded RF1 parsing, canonical native track/layout joins, camera identity without player physics,
legacy PCA1 compatibility, and actual loopback WebSocket delivery, stale data and connection cleanup. The Python suite
uses `lupa` to execute the **shipped** `pitcrew.lua` with a fake read-only CSP API: standalone playback, zero-dt pause
heartbeats, names, native enums, unknown values and return to live driving. It does not launch a game or modify settings.

RF1 follows `ac.getSim().carsCount`, `ac.getCar(i)` and `ac.getDriverName(i)`. Vehicle identity is car index plus native car
model ID; only explicit rank, lap count, spline progress, world position and speed become field observations. There are no
inferred classes, individual finishes, retirements, input values or wheel physics. Snapshots require explicit replay and
pause flags, a canonical track/layout match, and freshness below 500 ms. Original AC replay speed/time are preserved.

Primary API evidence: [CSP state SDK](https://github.com/ac-custom-shaders-patch/acc-lua-sdk/blob/main/common/ac_state.lua)
and [CSP's own Silverstone display](https://github.com/ac-custom-shaders-patch/acc-extension-config/blob/master/config/tracks/silverstone_display.lua).
These establish the data APIs. A real AC replay must still qualify their update behaviour and the final audio output.
