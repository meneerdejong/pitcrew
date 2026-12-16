# Native Linux verification and local packaging

## Release preparation on Megatron (Ubuntu, bash)

The release mode builds the current version as a self-contained Release archive with the pinned public voice assets,
GPL licence and third-party notices. It does not sign or publish. Run from the App clone; use a new empty output path:

```bash
dotnet restore PitCrew.Linux/PitCrew.Linux.csproj -r linux-x64 -p:SelfContained=true --configfile tools/linux-desktop-test/NuGet.Config
bash tools/proton-shm-bridge/build.sh
PITCREW_RELEASE_PACKAGE=1 PITCREW_VOICES_SOURCE=../Voices \
  bash tools/linux-desktop-test/package-linux.sh /absolute/new-release-output
dotnet build tools/linux-offline-signing/LinuxOfflineSigning.csproj -c Debug -p:UseSharedCompilation=false -m:1
dotnet build tools/linux-release-verify/LinuxReleaseVerify.csproj -c Release -p:UseSharedCompilation=false -m:1
```

The archive is `PitCrew-<current-version>-linux-x64.tar.gz`. The version is never changed by these scripts. Without
`PITCREW_RELEASE_PACKAGE=1`, packages remain explicitly marked local tests and the signer refuses them. See the
[offline signer](../linux-offline-signing/README.md) for the owner's offline key procedure and the
[separate verifier](../linux-release-verify/README.md) for verification before the first installation. Product trust
is currently empty: no real release key is provisioned. A successful build or signature is not authorization to publish.

`publish-linux-release.sh` defaults to local verification only. Its `--apply` mode requires product pins and a new private
state directory for the channel backup and rollback. Explicit public-key/fingerprint overrides are limited to dry runs
with independently supplied test keys. It never uses the bundle's own public key as a trust anchor. Its static release
files are also copied to the Pi download backup; the signed API during Pi fallback remains a separate availability choice.
No live publication is part of a throwaway-key chain test.

## Existing container test runner

The following Docker Desktop example is for Station (PowerShell 5.1) with Linux containers. Native Megatron commands
above use bash; do not copy this Windows PATH onto Megatron.

```powershell
$env:PATH = 'C:\Users\menee\AppData\Local\Programs\DockerDesktop\resources\bin;' + $env:PATH
$env:PYTHONDONTWRITEBYTECODE = '1'
python tools/linux-desktop-test/run_linux_tests.py --bridge --skip-image-build --desktop --voices ../Voices
```

For a fresh setup, first build the base image with `python tools/linux-desktop-test/run_linux_tests.py --prepare-only`, then run `prepare_wine_image.py` and `prepare_winehq_image.py` from this directory. These prepare local disposable test dependencies only. The command above reuses the prepared image and includes the mandatory bridge in the desktop package.

The runner builds an Ubuntu 24.04/.NET 10 image, snapshots public source files with SHA-256 hashes, restores from the public NuGet feed, and executes Linux binaries as a non-root user. BuildKit and the test container each have a 2 GiB/two-CPU cap. Tests run after disconnecting the container's external network. They use their own home, SQLite files, `/dev/shm` fixtures, PulseAudio devices and Xvfb display. No real game, account, production database, Station application or system-wide installation is used.

Evidence is preserved under `../.review-evidence/linux/run-*`: exact source manifest/revision, OS/native package/.NET versions, separate suite logs, exit codes, JSON results, captured PCM, screenshot, package hashes and ownership-checked container cleanup. A failed suite does not suppress later suites. `--evidence PATH` selects another durable output directory. Temporary files are not used for evidence.

After the image has been built, use `--skip-image-build`. An older local image is augmented with the GUI packages inside its bounded container, avoiding a duplicate SDK download. `--suite platform` runs only the SDL2/PulseAudio/X11/joystick suite; `--suite keys` executes the multi-process key regression on both the native Linux filesystem and the host's shared filesystem. `--voices ../Voices` mounts existing voice fixtures read-only, records their hashes and runs native speech synthesis. `--desktop` adds a self-contained `linux-x64` Debug package and launches its actual apphost under Xvfb with `--smoke-test`; the version is read without changing it. With `--voices`, the package includes those models and their licence files. The package includes the launcher, `.desktop` template and an explicit per-user launcher installer. Nothing is published.

The native suite checks both actual SQLite providers, persistence and profile separation, encrypted credentials, Steam paths with spaces, synthetic process detection, real `/dev/shm` AMS2/AC layouts, safe bridge truncation/replacement in child processes, and the real drift/destruction/rally scorers through their SQLite/upload ledgers. Existing sync, BeamNG UDP and AC WebSocket tools execute unchanged. The platform suite measures PCM tone coherence through SDL2/PulseAudio, MP3 decoding/playback, capture lifecycle, X11/focused keyboard PTT and a native SDL virtual wheel. The Pulse fixture is a null sink with an explicitly named remapped microphone; it is an audio loopback device, not a substitute that discards or invents PCM.

Host tests send synthetic frames through the actual LinuxDesktopHost/SessionHost/SessionRecorder pipeline, including a full virtual-clock lap. They cover profile/login/401 races, pinned SQLite storage during an expired ongoing recording, compatible settings, delayed coaching callbacks and awaited disposal. The virtual clock uses SessionRecorder's existing clock seam; it is not a claim that a physical driving session was completed. The actual credential serializer writes a staged file before a controlled saver gate exercises cancellation. Private FIFOs delay startup reads to test startup/login/disposal ordering. Filesystem failures and late voice-note callbacks have separate regressions.

With the optional local Whisper fixture present, native tests transcribe PitCrew's own generated speech. No microphone recording or personal audio is used. Whisper remains a separate optional download and is excluded from the package. The upstream KWS model is Apache-2.0; the complete third-party distribution notices and public release chain remain unreviewed. These archives are for local tests only.

`prepare_wine_image.py` derives `pitcrew-linux-wine-test:net10` from the already local base image by installing Wine64 and MinGW in a separate 2 GiB/two-CPU container. It records exact package versions, image identity and verified cleanup. The Ubuntu Wine9 package crashed even on an independent `cmd /c exit0` check; `prepare_winehq_image.py` replaces only that container runtime with WineHQ's official amd64 runtime and matching loader, checking archive size/SHA-256 against the official package index. `--bridge --skip-image-build --suite bridge` selects that separate image. `--prepare-only` proves compilation only and explicitly records `runtime_tested=false`. The Wine fixture uses an isolated prefix and synthetic Win32 named mappings; it does not launch games. It tests publication, close/reopen, SDK lock handling, live updates, crash heartbeat expiry, ownership-safe restart and cleanup. The normal application uses the running game's existing Proton build/prefix; the test-only Wine package is not bundled.

The WebRTC test explicitly binds both native peer transports to 127.0.0.1 for real local ICE candidates. Like the other runtime suites, it runs after disconnecting the external Docker network. No STUN/TURN service or external signaling is used; there are no other network interfaces or peer containers.

The desktop smoke test exercises real Avalonia controls, navigation and recording on a synthetic telemetry stream. This proves native startup and control integration. Real Proton games, physical wheel/microphone hardware, a compositor's Wayland permissions and a live driving session still require testing on the owner's Linux system.

For a focused UI/package follow-up, `--suite desktop --desktop --bridge --skip-image-build --voices ../Voices` builds the helper and self-contained package, then runs only the real native UI and its JSON success gate. `--suite native --desktop --bridge` additionally repeats the backend and bridge checks when those components changed. Shell scripts and launchers in this directory have explicit LF Git attributes so fresh Windows clones remain executable on Linux.

## Native prerequisites

A killed PitCrew bridge may leave private hardlinks proving that its old raw inode is owned. A third-party bridge that reuses that same inode in place is deliberately refused, even if its bytes or timestamp changed. Before switching: stop the third-party bridge, start and normally stop the bundled PitCrew bridge in the selected existing prefix so its ownership-checked cleanup runs, then start the third-party bridge. Do not delete unknown `/dev/shm` files. A new legacy inode with one link remains supported. This conservative limit prevents a helper crash between heartbeat/raw publication from reviving permanently stale data.

Quiz traffic signs additionally require the Linux runtime libraries `librsvg-2.so.2`, `libcairo.so.2`, `libglib-2.0.so.0` and `libgobject-2.0.so.0` (on Debian/Ubuntu provided by `librsvg2-2`, `libcairo2`, and `libglib2.0-0`/`libglib2.0-0t64`). They are loaded only for SVG signs; when a library is missing the quiz remains usable and shows an image error. SVG support is deliberately limited to bounded, self-contained basic shapes, text and gradients: filters, masks, reusable `use` elements, external references, stylesheets and large/complex files are refused. PNG, JPEG and WebP are accepted only after bounded dimension checks. Downloads are limited and restricted to PitCrew HTTPS hosts, with redirects disabled.

The self-contained application carries the .NET runtime and a pinned private SDL2.32.10 build with its licence. This avoids the proven PulseAudio capture stall in Ubuntu's SDL2.30 without replacing the host library. The application still needs system libraries: X11 (`libx11`, `libice`, `libsm`, `libxrandr`, `libxi`, `libxcursor`, `libxcb`), fontconfig/freetype and Noto fonts (including CJK), xkbcommon, GL/EGL/Mesa, ALSA/PulseAudio, GTK3/GIO and desktop portal support, SQLite, libgomp, libatomic and the normal .NET OS prerequisites. The image also retains the distribution SDL for the separate red reproduction. Xvfb, xdotool and ffmpeg are test tools; ffmpeg only creates the MP3 fixture and is not a runtime dependency. Managed NLayer decodes MP3.

For a native Linux build after restoring dependencies:

The package builder also requires Python 3 to parse and verify the native VR build provenance. The resulting app does not depend on Python. The private desktop/VR test image includes this build tool.

The pinned SDL shared library and `runtime.sha256` are release inputs. Rebuild them on Megatron with `powershell -NoProfile -ExecutionPolicy Bypass -File tools/linux-sdl/build.ps1` (optionally `-SkipImageBuild` after preparing the bounded builder). Rebuild the VR helper/client inputs on Megatron with the corresponding `tools/linux-vr/build.ps1`. Packaging verifies those exact artifacts before and after publishing; it does not select arbitrary host libraries.

```sh
dotnet restore PitCrew.Linux/PitCrew.Linux.csproj -r linux-x64 -p:SelfContained=true --configfile tools/linux-desktop-test/NuGet.Config
bash tools/proton-shm-bridge/build.sh
PITCREW_ALLOW_VOICE_TEST_PACKAGE=1 bash tools/linux-desktop-test/package-linux.sh /absolute/test-output
```

The output directory must be empty; existing files are never overwritten or silently included. Packaging finds voice fixtures in `App/Voices`, then `../Voices`, or takes the explicit `PITCREW_VOICES_SOURCE` directory. The Supertonic model and its two licences, eSpeak data including `COPYING`, and the wake-word assets must match `public_voice_assets.sha256`; unlisted files such as the user's downloaded Piper and Whisper/Speech models are not copied. The list is included as `Voices/SHA256SUMS.txt`. The hashes record the current locally available inputs and detect changes; they are not independent proof of model origin or redistribution rights. A maintainer must review and deliberately update the manifest when changing those inputs. The local wake-word README is not among the pinned inputs. The upstream maintainer confirms [Apache-2.0 for the GigaSpeech KWS model](https://github.com/k2-fsa/sherpa-onnx/issues/3802); see Licenses/README.md for model and VAD provenance. The builder fails if the required assets are absent or changed. For a local test, PITCREW_ALLOW_VOICE_TEST_PACKAGE=1 explicitly selects a non-redistributable voice bundle. These test archives contain a NON-REDISTRIBUTABLE-TEST-PACKAGE.txt warning and must not be published. Only PITCREW_RELEASE_PACKAGE=1 selects the separate Release mode described above; the resulting archive still needs independent verification and offline signing. Only an explicitly non-release test may set `PITCREW_ALLOW_SILENT_PACKAGE=1` when no voice directory exists; the container smoke runner does this when `--voices` is omitted.

The archive includes a `release-manifest.json` with the existing version and `linux-x64` identity. It is not a signature. The actual archive can be checked against the experimental managed-install validation in an isolated throwaway root with `dotnet run --project tools/linux-managed-install-test/LinuxManagedInstallTest.csproj -c Debug -- --package /absolute/package.tar.gz <version>`. This is a compatibility check, not an installation, signature check or application launch.

For local testing only, extract the resulting `PitCrew-LOCAL-TEST-DO-NOT-PUBLISH-<existing-version>-linux-x64.tar.gz` into its permanent directory and run `PitCrew/pitcrew`. To add a menu entry, explicitly run `PitCrew/install-user.sh` after extraction. If the directory is moved, first inspect and move or remove the old menu entry before rerunning the installer; it refuses to overwrite a different existing entry. The runner never installs the menu entry on the host.

## Wayland, VR contracts and clean installation

`prepare_desktop_vr_image.py` prepares the bounded `pitcrew-linux-desktop-vr:net10` image with Weston, XWayland, Mesa and Python. Select it with `--image pitcrew-linux-desktop-vr:net10 --skip-image-build`. Use `--suite desktop --desktop --bridge --display-session wayland-headless`, `wayland-nested`, or `xwayland` for distinct real compositor paths. Native Wayland starts without `DISPLAY` and must report the actual Wayland window implementation plus this app's own protocol trace and compositor surface commits. A null platform-handle descriptor is valid on this backend. The nested case additionally sends real X11 keyboard events to Weston, which delivers native Wayland input to the app's focused field; it does not call Avalonia's synthetic input helpers. The outer compositor screenshot is separate from the app's RenderTargetBitmap smoke screenshot.

`--suite installed --desktop --bridge` extracts the actual archive into a new Linux filesystem home with a second non-root UID, once with default XDG paths and once with explicit paths. It runs the real per-user installer and GIO menu entry, waits for the actual app window and SQLite database, and sends WM_DELETE for graceful shutdown. It never installs into the host user home. `--suite vr` runs native preferences, managed service tests with an explicitly fake compositor, actual owned-child/mock pipe protocol tests, and the actual production native helper/client with the external network disconnected and no SteamVR runtime. These distinguish lifecycle/codec/privacy proof from actual headset or SteamVR compositor testing; no physical headset or SteamVR compositor is claimed.

Add `--upgrade-from /absolute/path/to/previous/PitCrew-<version>-linux-x64.tar.gz` to the installed suite to run the actual previous package first, create only owned local SQLite/settings fixtures, close it with an observed zero kernel wait status, replace only the app directory, and start the new package through the same user menu entry. Both archives are hashed. The test requires retained history, coach/profile/machine preferences, launcher contents and unchanged application version. Old application files are kept in an owned backup inside that disposable home; user profile directories are never replaced.

The current upgrade regression pins the exact previously verified `87da1328` archive hash; it is a same-version release-candidate test, not a general installer for arbitrary old releases. Its history fixture uses plain SQL in the database created by the actual old app. The harness never runs the current application's schema migration itself. A descriptor in `/proc/<app>/fd` must show the real replacement app opening that exact database, while file values and the independent screenshot document retained preferences.

For independent harness diagnosis while product source is being edited, `--candidate-package /absolute/verified/PitCrew-<version>-linux-x64.tar.gz` reuses that explicitly hashed archive instead of compiling the current desktop. Only the desktop and installed suites allow it. `candidate-package-input.json` explicitly records that the product was not built from this run's source snapshot. Final package verification should omit this option and build the frozen current product source.

Native VR packaging validates `runtime.sha256`, then every `build_inputs` source hash in `tools/linux-vr/build-provenance.json`, and the resulting copied helper/client hashes. A source edit after the native build is rejected before `dotnet publish`. The build record is a local consistency record, not a signed provenance attestation.

Primary documentation: [.NET 10 container base images](https://learn.microsoft.com/en-us/dotnet/core/compatibility/containers/10.0/default-images-use-ubuntu), [Avalonia platforms and native prerequisites](https://docs.avaloniaui.net/docs/supported-platforms), [bounded Docker container builders](https://docs.docker.com/build/builders/drivers/docker-container).
