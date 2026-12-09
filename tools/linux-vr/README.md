# Linux OpenVR overlay host

The Linux app renders its HUD/dashboard in Avalonia and sends bounded, straight-alpha **RGBA8, top-left-first** frames to its own native process. That process uses the official Valve OpenVR client and a real X11/GLX OpenGL context, uploads `GL_RGBA8` textures, and submits `TextureType_OpenGL` overlays. It does not emulate a compositor or use Windows/OVRSharp ABI layouts.

The vendored, unmodified [OpenVR SDK v2.5.1](https://github.com/ValveSoftware/openvr/tree/ae46a8dd0172580648c8922658a100439115d3eb) supplies the matching `IVRSystem_022` / `IVROverlay_027` C++ header and Linux client. These stable interface versions deliberately avoid requiring the newest SteamVR interface. The source archive SHA256 is `500b6bc63a70161cb1b07fe7d5e498daa5ea067c05165447e516e686167d6dca`; the client SHA256 is `9ba64e5288d450e4b856b7bfbb5de0fa0dcdbdbaba1ae71ccd5a7ae3ae7d6662`. Valve's complete BSD-3-Clause notice is included under `vendor/` and copied into the application package. SteamVR itself is not bundled. Its official client locates the user's registered runtime.

The transport follows Valve's [OpenGL dashboard sample](https://github.com/ValveSoftware/openvr/blob/ae46a8dd0172580648c8922658a100439115d3eb/samples/helloworldoverlay/openvroverlaycontroller.cpp). `SetOverlayRaw` is an asynchronous, size-bounded image-loading API; this implementation instead uses GL textures for the continuously changing HUD. Each surface uses a three-texture ring, explicit complete filtering/clamping, GPU fences and `glFlush`. The compositor-facing bounds are `{uMin:0,vMin:1,uMax:1,vMax:0}`. OpenVR mouse coordinates are separately converted from the SDK's bottom-left origin to the UI's top-left pixel coordinates.

## Build and package

On Megatron, from `App` in Windows PowerShell 5.1:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/linux-vr/build.ps1
```

This uses the existing Ubuntu22.04 native C builder prepared by `tools/linux-sdl/build.ps1`, adds GLX/X11 development headers in a **separate** bounded image, and compiles as a non-root user with networking disabled, two CPUs and 2 GiB. `-SkipImageBuild` reuses the prepared `pitcrew-vr-builder:jammy`. No host library, Steam installation or production service changes. Only label-verified owned containers are removed; evidence remains outside TEMP under `.review-evidence/linux-vr/build-*`.

Header, client and licence hashes are checked before compilation. Input hashes are checked again after compilation. The generated `runtime.sha256` and `build-provenance.json` bind the ELF host/client to their source and compiler. Services copies them to `vr/` beside the managed output, and the Linux publish target rejects missing artifacts or the Valve notice. The package builder must verify `runtime.sha256`, the copied artifacts and ELF dependencies, and set executable mode on **only** `vr/pitcrew-vr-host`. The host uses a private `$ORIGIN` RPATH for its pinned client.

## Lifecycle and privacy

The helper requires the user's already running `vrserver`, registered runtime, HMD presence and X11/XWayland `DISPLAY`. It performs a non-launching background connection before attaching as an overlay. Missing runtime/display/HMD produces an unavailable status. It never changes X11 permissions, starts a game, takes over an existing overlay key, or kills `vrserver`/the compositor.

Overlay keys contain the helper's PID, nonce and serial. Clear retires only its own HUD/dashboard/thumbnail handles, closes its own keyboard and recreates empty handles. This prevents old pointer events referring to the previous handles from reaching another profile. Frames and events carry a content generation; keyboard results additionally carry a request ID so an older field cannot overwrite a later field in the same profile. UI callbacks must check these IDs after dispatch as well.

Wire version **3** is little-endian and bounded. The 24-byte header contains magic `0x56524350`, version, command, payload size and sequence; each response echoes command/sequence. Clear acknowledges its accepted generation. The helper duplicates its private pipe descriptors with `CLOEXEC` and redirects standard descriptors to `/dev/null`, so library logs and subprocesses cannot acquire frame/keyboard streams. EOF and a parent-PID watchdog retire orphan helpers. Normal quit clears/destroys owned resources and shuts down OpenVR before exiting. On blocked external calls, managed cancellation kills only the exact owned helper PID. Keyboard text and pixel data are never logged.

Command 10 cancels a keyboard with a 16-byte generation/request-ID pair. It is a no-op for a stale generation, different request, mismatching cookie or unowned dialog. Only the exact owned match can call `HideKeyboard`; a completed but still owned dialog can also be retired. Managed show/cancel operations are serialized so cancellation cannot overtake a queued show. The helper and managed backend are packaged together with source-bound hashes; the v3 event/header layouts are unchanged.

## Evidence levels

- `--probe-abi`: real official header sizes, wire layout and pose math. No compositor.
- `--probe-keyboard-owner`: the actual native cancellation predicate/state transitions with no initialized SDK keyboard; checks current, newer, stale-generation, cookie-mismatch, unowned and completed-dialog cases. This is state-machine evidence, not a compositor keyboard test.
- `--probe-client`: the genuine bundled client is loaded; reports runtime/HMD availability **without runtime initialization**. Run with a private HOME/XDG configuration for offline checks.
- `--probe-gl`: real GLX upload, readback and framebuffer sampling for 12 asymmetric RGBA frames, including alpha and ring reuse. Software Mesa is legitimate GL transport evidence; it does **not** prove that a SteamVR compositor displayed the image or that its apparent orientation/input scale is correct.
- `tools/linux-vr-test`: managed lifecycle tests with explicitly named fake backends/protocol fixtures. These prove cancellation, generation fencing, framing and owned-process retirement, not SteamVR rendering.
- A real SteamVR runtime/headset or controlled official compositor/null-driver run is needed to qualify visible HUD/dashboard rendering, pointer rays, keyboard behavior, GPU interoperability and reconnect after runtime loss. Physical controllers and native Linux VR hardware have not been qualified by the container probes.

Run native probes with a bounded outer timeout. XWayland may be required for the VR host even when the Avalonia desktop itself uses native Wayland. A GPU/driver mismatch or unsupported GL context is reported; the host does not silently substitute a mock or pretend raw CPU data is a submitted GPU texture.
