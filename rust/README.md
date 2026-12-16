# PitCrew RUST

The native Windows and Linux client lives on the `pitcrew-rust` branch. The desktop executable is `pitcrew-rust` on Linux and `pitcrew-rust.exe` on Windows. Launch it without arguments for the HUD. Open **Dashboard** to browse sessions, compare laps, review coaching, manage a championship, use PaintBooth or open the community pages. Settings are saved as you change them.

At Fable’s original checkpoint (`b4c4f85`), the runnable program offered the delta simulator and version command. The core library already included ten simulator readers, timing, scoring, setup and championship logic. The services library included SQLite storage, the API client, multilingual coach phrases and offline analysis. Additional coaching-engine and PaintBooth work was recovered from side branches.

## Desktop status

The comparison baseline on 16 December 2026 is `cb6c8df` on the official client’s `main`. The two desktop applications have separate executables, profile directories and release channels. A Linux trace of a simulated drive checked file writes against that separation.

| Area | Available in PitCrew RUST | How it was checked |
|---|---|---|
| Driving and HUD | Ten simulator readers, automatic or manual game selection, SQLite recording, tyres and pedals, deltas and reference laps, detached HUD, scaled dashboard and SteamVR overlays. The compact and full HUDs show fuel range, a pressure meter when training, drift chains, destruction points and rally-stage progress in their respective modes. | A real Rust window on each OS, simulated DiRT Rally 2.0 packets in a Linux window, recorded game layouts and native VR helper probes. A simulated BeamNG drive recorded 627 frames and closed the session under an isolated Linux profile. |
| Jack, Carlo and Fred | Lap traces and track maps, corner references and evidence, per-car setup controls, setup trials and OCR, analysis for one or all tracks with a saved practice focus, local and AI-assisted session debriefs, fuel and tyre strategy, spotter, commentary, replay controls and game-volume ducking. | C# reference results, simulated laps, replay through the session viewer, rasterised setup text on both platforms and a virtual stereo mixer. Replay leaves the original recording intact. |
| Profiles and races | Separate guest and driver profiles, login and recovery, account management, local ratings, session upload and download with resume, confirmed reset of sync status, specialist event results and corner coaching reports, privacy and optional telemetry diagnostics. | Local SQLite databases and a scripted API, interrupted transfers, retries, recorded results and account switching. |
| Seasons and game integrations | Local careers, online championships, calendars, result reconciliation, dedicated-server setup, AC Content Manager grids, AMS2 custom AI, four game connector installers and Steam launches. Drift, destruction and rally have scoring and event histories. | Fixture seasons with finishes and retirements, temporary game directories, generated configurations, loopback HTTP and captured launch requests. |
| Community and voice | The Paddock, friends, teams, privacy-aware player profiles with recent sessions, activity notifications, forum, conversations, leaderboards, quiz, bets and WebRTC rooms. The radio supports keyboard or wheel bindings, push-to-talk, wake words, voice notes and coach/game/room routes. | Scripted service contracts, two actual local encrypted Opus peers, WebSocket signalling, audio files, configured-input fixtures and offline speech recognition. |
| Voice Lab and coach management | Saved recording projects, previews, training and sharing controls, local and configured cloud voices, phrase editing, language packs, nightly proposals, weekly experiments and AI coach chat. | A local Dutch Piper voice produced audio. Cloud errors, local fallback, replay/consent guards and provider requests were tested with loopback services. The read-only Codex coaching tools served a real SQLite session. Gemini vision requires opt-in and an active game window on Windows or X11/XWayland. Full GPU training and real provider accounts require their own test. |
| PaintBooth | Built-in WebGL editor with a detachable window, local libraries for AC, AMS2, BeamNG and LMU, game-specific installation and undo, native public/private gallery, livery package review and sharing. | The original browser editor exported PNG and DDS. Chromium also exported a two-layer project with a 2048 × 600 preview and tested sharing with and without a car model. The real game libraries on Station were opened read-only. Test game folders exercised installation and restoration for all four games. |
| Updates | Independent signed Rust packages for Windows x64 and Linux x64. Settings accept a release feed and its trusted public key. | Both native verifiers checked real portable archives. Local fixtures cover bad signatures, modified binaries, expiry, an incorrect platform and older metadata. |

Hardware acceptance is outstanding for simulator timing during a drive, wheel and pedal input, the headset compositor and a two-computer voice call. Online workflows were exercised against development fixtures. Each production account action, paid voice request, public release and multi-user race needs a separate real-world check. All ten primary dashboard pages were opened under X11. The eight dashboard menu entries, all nine settings tabs, three coach management tabs and six Voice Lab tabs were also exercised on Linux. Selected screens were compared with the official desktop. A screenshot comparison of every screen, language, DPI and platform is still outstanding.

### Coaching, driving data and account screens on 16 December 2026

Compared the WPF and Avalonia screens and their handlers on `cb6c8df` with the Rust desktop.
The changes in `8a47edb`, `e1126df` and `6908ad4` run on both platforms.

| Where | What changed |
|---|---|
| Settings → Voices & texts → TTS voice | Choose any of the ten Supertonic voices for Jack, Carlo or Fred in all eleven languages. The active local default is shown next to the coach. Each driver and language has its own choices. Existing top-level choices belong to the guest profile. |
| Piper | The build reads the 64 entries from the shared C# catalogue. The menu shows installed voices and download sizes for the selected language. Selection starts a cancellable download. The app checks the configuration and converts the model before publishing it. Existing local files are preserved. |
| Voice Lab | Preview a checkpoint during training, see progress and remaining time, switch languages in the community catalogue and assign an exported or installed voice to a coach. The ten training languages are separate from the eleven speech languages. |
| Coach proposals and AI | Open proposals are counted as decisions change. Earlier nights expand with counts and reasons. Direct analysis uses Jack’s loaded driving profile, reports progress and can be cancelled. Cloud voice settings refresh the list after credential changes and separate the connection test from audio previews. |
| Settings → General | The reference driver picker can show permitted stats, session advice and the selected time. Track measurements show source observations, wheel contacts and extra channels during live sessions and local replay. ACC reports the current lap and tyres out. |
| Carlo → Garage | Hover over an option for its source and votes. Typed limits are sent after an 800 ms pause. Leaving a field or toggling an option commits the edit immediately. |
| Account & sync | Optional registration email, recovery code count and export, browser failure feedback and a one-time automatic sync question per signed-in driver while idle. Answering no leaves manual sync available. |
| Report a problem | Inspect the report and optional screenshot before sending. Cancelling an upload keeps the draft. Closing or changing profiles clears it. Cancellation cannot recall a request already received by the server. |

**Differences and checks still due.** WPF can fetch several default Piper models at launch.
Rust uses available defaults and downloads missing voices on selection. Night dates use a numeric
local format. The catalogue transfer and conversion tests use local data. A real catalogue download,
online accounts, paid speech, GPU training, hardware and the visible Windows layout still need
end-to-end checks. The native Windows tests do not start the full desktop.

**Verification.** At `6908ad4`, the regular debug suites passed on Linux (1,369 tests)
and Windows (1,379). Local HTTP fixtures covered uploads, privacy, server changes, provider
configuration, cancellations and Jack’s use of the loaded driving profile. All 110 literal
localisation keys introduced or reused in the changed lines resolved in eleven dictionaries.
The Linux desktop ran with isolated X11 profiles and no network. Selecting a built-in voice
wrote only Jack’s slot in the Dutch and Japanese profiles. A synthetic fuel question made
the round trip through local synthesis and transcription.

Both hosts passed two brake replay checks, garage OCR and five offline voice checks.
The voice tests generated ten distinct waveforms, exercised coach fallback and rendered a
Piper voice through the saved profile selection. Set `PITCREW_LAB_PIPER` to an existing Dutch
Piper file with its JSON sidecar and `PITCREW_TEST_VOICES` to the bundled runtime’s Voices
directory for the optional model test. The first run of this test on Station picked up the
system ONNX runtime. It passed with the four bundled DLLs next to the desktop test executable
as described below. The hidden WebView2 editor test also passed.

Two Linux simulations each recorded all 1,070 frames in one closed five-lap session.
One test kept audio blocked until shutdown. The other released it in lap two while
PaintBooth was hidden and verified the paint again after the drive.

### Built-in PaintBooth on 16 December 2026

**Using the editor.** Open **Dashboard → PaintBooth**. The example car supports painting and a UV view
without a game or an account. Open **Car library**, choose a game and an installed car, then use its
**Editor** button. AMS2 can require a local archive key file. The editor keeps its document while you
browse the library, switch dashboard tabs, view a public model or move it to a separate window. Closing
that window docks it again on Windows and X11. Hiding the editor pauses animation.
The optional external browser uses separate storage. Only the embedded editor can exchange designs
directly with the native gallery.

**Sharing.** When signed in, choose **Review in gallery** to check the thumbnail, car and visibility in
**Community → Gallery**. The temporary package stays local until you click **Share**. Sending the model
requires a separate opt-in. The original ZIP download and import are also available. Open a shared
model to view it in 3D. To edit a matching design, first open your own car, then choose **Apply to my
car** in the gallery. The app checks the game, car and compressed layers before replacing your existing
layers and undo history with your confirmation. This works even if the author shared only the paint.
Installing the design in the game is a separate action. AMS2 uses separate texture folders when two
slots have the same design name. Undo restores the previous textures and XML.

**Native rendering.** The HUD starts a copy of the Rust executable with a private control pipe. The
renderer uses Microsoft Edge WebView2 on Windows and dynamically loads WebKitGTK 4.1 on Linux.
Both require WebGL 2. Linux uses X11, including XWayland if available, for docking. Setting
`WINIT_UNIX_BACKEND=wayland` keeps a native Wayland session on Wayland, where PaintBooth uses a
separate window. If the renderer is unavailable, the toolbar offers **Open in browser**.
Each Rust profile has separate embedded storage for each game, the demo and the showroom.
Normal reload and shutdown request the editor's existing draft transaction. If a reload cannot save,
the editor stays open. Forced termination or a hung renderer can still lose the last unsaved edits.

**Checks.** With the debug builds at `162ccb8`, the regular tests passed on Linux (1,333) and Windows
(1,343). Both platforms also passed two brake replay tests and garage OCR. A hidden WebView2 test
loaded the actual demo, restored a named layer after immediate reload and blocked a different HTTP
origin. Three offline voice tests passed on Windows. The full PitCrew window was left closed on Station.
On Linux, `python3 tools/check_paintbooth.py` uses Xvfb, Mesa, WebKitGTK, Pillow, XTest and bubblewrap
to paint the demo blue, detach and dock the same window, switch tabs, browse the library, then close
and restart PitCrew. The optional `--drive` combines this check with the five-lap audio retry fixture.
With the editor hidden and ALSA temporarily blocked, SQLite recorded 1,070 of 1,070 samples, five laps
and one closed session. Returning to the same WebKit window showed the restored blue car.
The final desktop refactor at `1d4e10a` passed both desktop suites, the Windows WebView2 test,
the native Linux paint and restart test and the Chromium editable-layer test.

Chromium tested all four games in disposable game folders in both the embedded and standalone layouts.
Additional tests covered local draft transfer, an editable design without a mesh, failed saves, broken
models and an unavailable WebGL context. The compact layout was checked in eleven languages.
Physical multi-monitor and native Wayland operation, the visible Windows dashboard with the new
renderer, real game installs and live sharing still need separate checks. No production service,
driver account or real installation was used for these tests.

### Five-lap recording check on 15 December 2026

**Investigation.** An isolated AMS2 simulation on Linux left one open SQLite session with one completed lap and 205 samples.
The HUD froze about 0.3 seconds into lap two. The last saved frame arrived just as the brake trainer's
five-second audio retry became due. The original process had already exited, so its native stack was unavailable.

With the previous build, holding ALSA open on a private configuration pipe reproduced that failure twice,
at samples 206 and 204. A debugger showed the audio worker waiting in `snd_config_update_r` and the
telemetry worker waiting for `Device::open` inside `brake_frame`. That call followed the SQLite write
and preceded publication of the next HUD frame. This explains how one slow audio retry could stop both.
The original OS-level trigger remains uncertain.

**Fix.** On Windows and Linux the recorder polls the result of opening the countdown device. Only one
such open can be outstanding. The device worker owns native shutdown, so changing sessions can finish
even while the driver is waiting. Expired cues are discarded. A detached microphone ignores late samples.
If the OS never returns from the open call, that device can stay unavailable until restart.

**Regression test.** From `rust/` on Linux, first build the debug desktop. With Xvfb and bubblewrap installed,
run `python3 tools/check_audio_stall.py` and then `python3 tools/check_audio_stall.py --recover`.
Both use isolated profiles, a simulated AMS2 process and a 10 Hz feed on a private display.
The first holds the audio open through the end of the session. The second releases it during lap two
and checks that a new open is attempted. Each checks intermediate progress, five lap records and one
closed session. The sample threshold allows four seconds of scheduler jitter across the 107-second run.

### Desktop changes after the recording investigation

| Screen | Windows and Linux |
|---|---|
| Fred | Browse the latest 20 sessions for the track and return from a report to the list. A cloud-only recording is fetched when opened. Reports show local lap times and can include online commentary, incidents and driver ratings. Six real racing series have season selection and retain half points. |
| Championship | Guests can open local standings and round results. The calendar keeps up to 50 rounds with aligned columns and horizontal scrolling. Previously driven rounds are protected. A new field requires confirmation when replacing a season. An unrecognised field can still produce a valid finish later. |
| Jack | Zooming the replay follows the car. Dragging the map temporarily stops tracking while playback continues. Play or zoom resumes tracking. |
| Sound | Type a question to the coaches with Enter or Send, without a microphone or speech model. An optional note key follows the selected radio destination. Push-to-talk recording outside a voice channel can be disabled. Voice notes take the last six coach lines within 90 seconds from playback, including labelled corner calls and recorded language packs. HUD-only messages, previews and silent clips stay out. This measures signal delivery to the audio backend. Physical audibility is unknown. |
| Voice Lab | Select a microphone for the current run or follow the shared input. Check three seconds of room noise, levels, GPU and free space. A take can stop after 1.4 seconds of silence following speech. The recording page also has shortcuts, progress and quality checks. |
| PaintBooth | Move the library into a separate window and dock it again with the same game, search and car selection. The 16 December update below the desktop status table adds the embedded editor. |

**Verification of `cb44cbd`.** Both Linux runs wrote 1,070 of 1,070 samples, five laps and one closed session apiece. Fred's dashboard opened a saved run and showed all five lap times. The HUD displayed 17.5 litres, 8.8 laps and 2:55 of fuel. All 66 literal UI keys on the changed desktop lines were present in eleven languages. The active Matrix `main` was still `cb6c8df`. There were no differences outside `rust/`.

The regular suites passed 1,313 tests on Linux and 1,323 on Windows. The two brake replay tests,
garage OCR and three voice and fallback tests also passed on both platforms. Additional Linux checks
covered a synthetic spoken fuel question, two wake-word tests, Piper, a virtual ALSA output and two
Chromium editor runs. Only the Linux simulation injected the native audio stall. A physical drive, microphone and speakers, GPU training, VR and live online services still
need their own checks. The simulated sessions used disposable profiles.

### Further desktop checks on 15 December 2026

Compared the WPF and Avalonia screens and their shared services against the Rust desktop.
The latest C# change in `cb6c8df` adds a frame timestamp to the brake trainer replay tool.
The Windows and Linux builds share the following changes.

| Screen | What changed |
|---|---|
| Dashboard, Jack, Carlo and Fred | The overview can show cloud sessions before the local index catches up. Opening a session retrieves its telemetry on demand. A partial download can resume and stays out of analysis and replay. Jack's pickers show time, car, session type, driver and lap number, with a star on the first valid lap in the same-car-first ordering. |
| Carlo | Race plan controls wrap. The report, car drawing and recommendations scroll together. The drawing uses pressure, tread temperatures, wear, brake heat, ride height and setup marks from the report. An available local AMS2, Assetto Corsa or BeamNG model supplies the two views. The caption identifies a model from another simulator. Without a match, Carlo shows a schematic. |
| Voices and texts | Each coach has separate pace and pitch settings. They apply to generated speech, including previews. Recorded packs keep their original audio. Foldable groups count moments, lines and personal edits. Search covers section names and phrases in the chosen language. Each variant can be heard, edited or removed. Placeholder hints give examples. |
| Sound and community | Local peak meter and one-second speaker test, simultaneous team and race listening, a single transmit destination, per-driver mute and protected team credentials. Push-to-talk and wake notes can include the question, reply and track position. Race matching requires opting in under Sound. It shares the track, session type, driver names and lobby identifier. Joining automatically starts with the mic closed. |
| Driving modes and integrations | Switch modes from the HUD, see drift and stunt feedback, stage damage, timing and records. An already configured DiRT installation retains its port. Automatic updates only replace known, unchanged older AC and BeamNG links while the game is closed and the recorder idle. |
| Account | Sign-out and expired or unavailable account messages, recovery link, rename controls and dated export folder. |

**Checks.** The offline workspace suites passed 1,280 tests on Linux and 1,290 on Windows. Both platforms also passed two brake replay tests, native OCR, three speech synthesis and fallback tests, a spoken fuel question, and two wake-word tests with synthetic speech. Linux additionally passed the Piper and two Chromium PaintBooth tests. The browser tests used fixture folders. The 14 replay CSV comparisons against C# matched byte for byte. Historical connector checks used 27 copies in temporary directories. The voice routing test used three local WebRTC participants. No production service was used.

Use the bundled speech DLLs beside the Windows test executable for the optional model checks. On Station, Cargo put that executable deep under `target/debug/build`, where the Windows system ONNX runtime supported API 17. Copying the four DLLs from the app's `target/debug` directory alongside that test executable supplied API 28. No system files changed.

**Replay utility.** From `rust/` on Linux, `cargo run --locked --offline -p pitcrew-services --example brake_trainer -- 42 --db telemetry.db --brake-trainer new.csv` reads session 42 and writes a new CSV. The optional switches are `--history auto|none|12,13` and `--saved-map`. The time column follows the replay clock through the start line.

**Follow-up.** The 205-sample stall and the former use of HUD captions in note context are covered above.
The model reader was checked with synthetic geometry. Real cars still need a practical check.
The recovery page exposes a copyable link but cannot tell if the OS opened its browser.

### Desktop changes on 15 December 2026

The Rust branch includes the latest Windows and Linux source from `main`. The clients still use separate
profiles. These checks cover specific workflows and do not establish complete parity.

- **Settings → Coaches** has one countdown selector for Jack, beeps or silence. Timing appears with either
  countdown. The beeps have a 10–200% volume slider and a preview that also works before the game starts.
  They follow the coach volume and soften during speech. The HUD brake meter works independently.
  Existing Rust profiles keep their previous effective countdown when first opened.
- **General → Lap delta** lists your own sessions first, lets you search drivers and can recover a missing
  best time from a session report. Jack's dashboard can compare laps from the computer and the server,
  including the fastest laps and a track preview when available. Download full telemetry under **Account
  & sync** for offline analysis by Carlo and Fred.
- **Sync now** uploads finished sessions, requests outstanding analyses and refreshes the session index
  and lap times. The separate offline download resumes interrupted transfers. Automatic sync remains
  optional. The Paddock includes public driver reports and keeps the selected feed per profile. Chat
  preserves separate drafts for each conversation.
- Carlo can use the matching championship round or the manual race plan. The garage remembers choices
  per game, the weekly trial shows progress and the championship checks class and circuit assignments.
  LMU, BeamNG, DiRT Rally 2.0 and Richard Burns Rally show setup hints after prolonged silence.
- **Sound** lets coaches and chat use different outputs. Both inherit the former shared output on upgrade.
  **VR** can temporarily use the headset endpoints configured by SteamVR. This is off by default and
  requires an active overlay and an unambiguous audio device name or ID. A disconnect restores the
  profile settings. No system audio defaults are changed.
- Published coach lines refresh on sign-in and can be retrieved manually under **Voices & texts**.
  Personal edits take priority. Clearing a trigger silences it until reset. **AI → Load driving profile**
  prepares per-coach summaries locally for chat. Loading alone makes no model request.

### Verified builds on 15 December 2026

Debug build `443da20` used the locked dependencies on Megatron and Station. The regular suites passed
on both. Each host also passed the optional garage OCR test on a synthetic image. Linux used a temporary
Tesseract 5.5 runtime with English data. Windows used its native OCR engine.

| Host | Core | Desktop | Services | Voice | Regular tests passed | Extra OCR test | Other opt-in tests skipped |
|---|---:|---:|---:|---:|---:|---:|---:|
| Linux | 750 | 212 | 276 | 7 | 1245 | 1 | 13 |
| Windows | 764 | 207 | 277 | 7 | 1255 | 1 | 13 |

All 153 literal localization keys referenced on added desktop lines were present in all 11 languages.
The Windows C# phrase generator reproduced the checked-in reference byte for byte. Its 54,204 records
include updated hashes of the interface text for each language. Tests of account, community and online
lap selection used local HTTP fixtures. SteamVR routing and beep levels used simulated endpoints and audio
samples. A physical headset, game, controls, live provider, production account and two-PC call remain
unverified.

On an isolated Linux display the Dutch settings saved beeps, a level of 150% and an independent HUD meter.
A synthetic AMS2 practice showed the green target zone, 94% brake input and 21.5 litres, 10.7 laps and
3:34 of fuel remaining together. After the simulated game closed, SQLite had the session end time,
1,070 telemetry records and all five lap times. The Windows application was built and its shortcut
checked without launching it.

### Driving changes on 13 December 2026

- The full, compact, detached and SteamVR instruments show litres, laps remaining and fuel time in total minutes and seconds.
  The HUD uses Carlo’s fuel model even if his voice is off. Expect dashes until the first start-line crossing and
  one complete measured lap. The time needs a recorded lap duration. Pit and refuelling laps do not set the pace or
  consumption. Watching a replay or another car suspends the estimate. The next session starts fresh.
- In **Settings → Coaches**, enable the brake trainer to see the target pressure, the current pedal input and a
  score after braking. The sound option counts four beats and follows the target pressure. On the fourth beat,
  start braking. Jack’s spoken countdown resumes according to its saved setting when the tones are switched off.
  Jack reviews braking and identifies the corner leading onto the longest straight, including across the line.
  The spotter glow and spoken calls have independent switches.
- Closing a game from its result screen finishes the session after two consecutive missed process checks.
  A manually selected network feed can still connect without a local game process.
- Coaches can use the Antigravity CLI with its existing sign-in. The CLI tests use a simulated process for status,
  model discovery, chat, read-only tools, timeouts and cleanup. No Google account was connected during testing.

A Linux test used an isolated profile, virtual display and synthetic AMS2 shared memory. The native HUD showed
22.8 litres, 11.4 laps and 3:47 left while driving. The local database held both laps and an end time after the
simulated game closed without returning to a menu. The Dutch full and compact demos, Polish rally layout and
Japanese race layout were inspected. The C# phrase test replays 54,204 records. All ten coaching transcripts
match the new C# generator output. A separate practice replay exercises the trainer, Jack’s feedback and the
transition back to the saved countdown. The test did not use a physical wheel, audio device or VR headset.

A second synthetic AMS2 practice used the manual reader with the brake trainer on. Jack mapped both turns
after three laps. The HUD showed the green pressure band and Jack’s feedback during the next laps. All five
lap times were in SQLite when the simulated process closed. The Windows C# phrase generator independently
produced a byte-identical copy of the checked-in phrase fixture.

### Verified builds on 13 December 2026

Debug builds at `6e89134` passed the regular suites on both hosts. Station used the guarded single-job build
and tests per crate. The PitCrew desktop executable was only run on Megatron. The opt-in checks for devices,
installed models and games, real driver data, browser fixtures and packaged releases were left out.

| Host | Core | Desktop | Services | Voice | Passed | Opt-in tests skipped |
|---|---:|---:|---:|---:|---:|---:|
| Linux | 750 | 177 | 272 | 7 | 1206 | 14 |
| Windows | 764 | 172 | 273 | 7 | 1216 | 14 |

### Verified builds on 9 December 2026

The native application was built on Megatron (Linux x64) and Station (Windows x64) from `83dbafd`. The workspace tests passed on both hosts. The counts below exclude separately run opt-in checks.

| Host | Core | Desktop | Services | Voice | Passed | Opt-in tests skipped in the normal run |
|---|---:|---:|---:|---:|---:|---:|
| Linux | 740 | 150 | 253 | 7 | 1150 | 13 |
| Windows | 754 | 145 | 254 | 7 | 1160 | 13 |

On Windows the native dashboard, session tabs, settings and the translated **More** menu were operated through the window’s own input messages. On Linux, an unpacked build receiving synthetic BeamNG UDP showed 72 km/h in third gear and closed a 250-frame session. The dashboard and Jack opened the same recording. Real game files were read without launching their simulators. The physical driving test was deferred by the owner.

### Review on 9 December 2026

A second pass over the branch on Station, after the desktop work:

- Each crate's tests were run again through the guard: services 254, voice 7 and desktop 145 passed. Core had one
  failure in its first run: the LMU lock test asked for a full 20 ms of waiting where the wait counts whole milliseconds
  and gives up just over 19. The test now says so; core passes with 754, and that test passed four more times in a row.
- Outside `rust/` the branch equals `main`: the only differences were `main`'s own newer commits, merged in.
- The licence line in Settings said "Free software" in eleven languages. It now says "Licensed under GPL-3.0", as
  the official app does: PitCrew's texts carry no words about cost.
- Merging `main` changed the app's language files, and `phrases_golden.txt` holds a hash of every language's
  interface texts: the phrases test failed until the C# generator wrote the file again (eleven lines differ, one
  per language). After every merge of `main` that touches `Localization/Strings` or `coaching_responses.json`, run
  `phrases/testdata/PhrasesGoldenGenerator.cs` again as its header says.
- The coaching engine was then replayed against the C# over ten whole made-up sessions (practice and race in
  English and Dutch, incidents, qualifying, a restart, questions to the coaches, drift, rally): all identical after
  five fixes to the Rust, all of them in how numbers are written in a log line or a percentage. The golden files were
  made a second time from the C#, separately from the first run, and came out byte for byte the same; the services
  tests passed five runs in a row (the tests that switch the app's language, and with it the number culture, hold
  one lock).
- First drive on the rig (10 December 2026, RaceRoom, Nordschleife): the program crashed three times with heap
  corruption (`0xC0000374`). Cause: `miniaudio-sys` 2.6.2 compiles miniaudio 0.10.29 but its pre-generated Rust
  bindings describe 0.10.24 (`ma_context` 448 bytes in Rust, 536 in C; `ma_device` and `ma_device_config` laid out
  differently), so every sound device that was opened overran the heap. `pitcrew-services/native/audio_shim.c`
  (with that crate's own `miniaudio.h`) now allocates, fills and reads those structs. The opt-in test
  `default_device_plays_a_short_silent_clip` crashed with the old code and passes with the new one on Station; it
  has not been run on Linux. `ma_decoder` (cloud voices) has the same size in both versions and still uses the
  bindings.
- Not started on Station in this review: the program itself. It reads the wheel through the Windows joystick
  interface and opens sound devices, and a drive on the rig is the owner's to do.

What this means for trust in each part: the two parity sections below hold for the libraries, where the C# wrote the
expected output. Since the replay of whole sessions (`engine/testdata/README.md`) that includes the coaching engine,
without its voice. The voice, the voice chat and every screen are newer and rest on their own tests; the tables say
so per row. A feature in the desktop table above is reachable and tested with fixtures, not
proven equal to the official app.

## Run and build

On Megatron, from the Rust branch checkout:

```bash
cd rust
cargo test --locked --workspace
cargo build --locked -p pitcrew-rust
./target/debug/pitcrew-rust
```

On Station, run from the Rust branch’s App folder. The guard stops a command and its children above 3 GB or after four minutes.

```powershell
$guard = "$env:USERPROFILE\Documents\Claude\Pitcrew\Server\tools\guarded.ps1"
$cargo = "$env:USERPROFILE\.cargo\bin\cargo.exe"
& $guard -Exe $cargo -Arguments "build -j 1 --locked --manifest-path rust\Cargo.toml -p pitcrew-rust"
foreach ($crate in 'pitcrew-core','pitcrew-services','pitcrew-voice','pitcrew-rust') {
    & $guard -Exe $cargo -Arguments "test -j 1 --locked --manifest-path rust\Cargo.toml -p $crate"
    if ($LASTEXITCODE) { break }
}
```

Launch `rust/target/debug/pitcrew-rust.exe` on Windows. The Debug executable also accepts `--hud-demo [--full] [race|drift|destruction|rally]` to preview the instruments using display-only sample data. The default preview is compact. Run `--hud-demo --full race` to see the fuel display and a simulated braking zone in the full HUD. Omit the mode to cycle through all four. This command never opens the driver database. The chart button at the left of the compact cockpit opens the dashboard. The gear opens settings. Use the tabs above the instruments to switch between pages.

On Windows, the application and SteamVR helper require the Microsoft Visual C++ x64 runtime. Station already has this runtime. The build places the native speech runtime beside the executable and the OpenVR helper and library in `vr/`. Linux also ships `bridge/pitcrew-proton-bridge` and its Win64 helper. For a shared-memory game under Proton, run the launcher against the game’s existing prefix as described in the release guide. Keep these files together. Keep the existing `Voices/` directory beside the binary or in its project tree for local synthesis. Linux screen OCR uses Tesseract with English trained data and an X11 game window. Windows uses the installed WinRT OCR language. The optional gallery and accounts use the configured server. Diagnostic recording and cloud sync have their own upload settings.

Profiles are in `%LOCALAPPDATA%/PitCrew RUST` or `$XDG_DATA_HOME/pitcrew-rust` (default `~/.local/share/pitcrew-rust`). Authenticated telemetry lives under `Users/<numeric id>/Data`. The installation includes `LICENSE.txt` and `THIRD-PARTY-NOTICES.md`. Portable Rust release preparation and authentication are covered in [the release guide](tools/RUST-RELEASES.md). No public Rust signing key or production Rust release feed has been provisioned in this checkout.

## Linux release measurements

On Megatron, the official client was built from the same C# baseline with `dotnet publish -c Release -r linux-x64 --self-contained false`. Both release clients were started three times in alternating order on the same virtual X11 display with software rendering, a new empty profile each time, networking disabled and no simulator. Time to a visible window, resident memory and process CPU were measured independently. In the 9 December sample the medians were:

| Client | Time to a mapped window | Resident memory | Idle CPU, fraction of one logical core |
|---|---:|---:|---:|
| PitCrew RUST | 0.191 s | 189.3 MiB | 16.1% |
| Original PitCrew for Linux | 1.514 s | 536.7 MiB | 31.0% |

The unpacked x64 Rust package occupies 73.3 MiB. The framework-dependent C# publish directory occupies 88.1 MiB after excluding its four PDB files. Both figures exclude optional voice models and the separately installed .NET runtime.

CPU and memory were sampled over six seconds after initialisation. These numbers apply to this idle Linux desktop configuration. In-race frame times and memory with speech models loaded have not been measured on the game PC.

## Core parity at the original library checkpoint

The original Windows core suite counted 751 tests. The module docs (`src/<module>/mod.rs`) have the table per C# file; this is the
table per C# folder.

| C# (`PitCrew.Core`) | Rust (`crates/pitcrew-core/src`) | Tests | Checked against the C# with | Not checked |
|---|---|---|---|---|
| `Models/` (`TelemetryData`, `ReplayTelemetry`, `RaceControl`, `TrackLimitTelemetry` and its codec, `TyreWearScale`, `VehicleDamage`) and `SharedMemory/AMS2Enums.cs` | `models/` (also `Vec3`, the part of `System.Numerics.Vector3` that is used) | 11 | the JSON `System.Text.Json` writes for the track-limit observations, written out by hand in the tests | no run of the C# on record |
| `Timing/` | `timing/` | 6 | recorded sessions through `tools/delta-sim` and the Rust `delta-sim` (below) | |
| `Recording/` | `recording/` | 9 | made-up frames | no run of the C# on record |
| `FuelModel.cs` | `fuel_model.rs` | 6 | the cases of `tools/carlo-sim --fuel-check` | |
| `SharedMemory/` (every reader: AMS2, LMU, RaceRoom, AC, ACC with Broadcasting, AC EVO, AC Rally, BeamNG, DiRT Rally 2.0, RBR, the CSP app's link) | `shared_memory/` | 178 | made-up frames per layout; the reader case of `tools/native-replay-reader-test`; the layouts of `tools/lmu-layout` and `rust/tools/r3e_layout.py` | a running game |
| `Install/` | `install/` | 11 | made-up Steam libraries and Wine prefixes | no run of the C# on record |
| `Championship/` | `championship/` | 122 | `System.Random` number for number; files as `System.Text.Json` writes them; the pieces of `tools/champ-sim`, `tools/league-sim` and `tools/ac-grid-test` | |
| `Coaching/` (all but `TalkBack*.cs`) | `coaching/` | 176 | the made-up laps and expectations of `tools/limit-test`, `lost-laps-test`, `grip-test`, `combined-lap-test`, `awareness-sim`, `practice-sim`, and a recorded run of `tools/spotter-sim` (`testdata/spotter_sim_seed1.tsv`) | the log lines (`F0`/`F1` of a number) only at the values those runs hold |
| `Coaching/TalkBack*.cs` (talking back to the coaches) | `coaching/talk_back/` | 17 | `testdata/talkback_golden.txt`, written by the C# itself (`testdata/TalkBackGoldenGenerator.cs`, .NET 10) and compared line for line | the look-arounds and letters outside ASCII the port had to write differently have tests of their own, without the C# beside them |
| `Setup/` (with `Files/` and `Screen/`) | `setup/` | 82 | `testdata/golden.txt`, written by the C# itself (`testdata/GoldenGenerator.cs`, .NET 10) and compared line for line | |
| `Strategy/` (`RacePlan`, `StrategyCalculator`, `TyreCompounds`, `EngineerSample`, `RaceEngineer`, `EngineerValues`) | `strategy/` | 18 | `testdata/golden.txt` (`testdata/GoldenGenerator.cs`); Carlo himself with the tape `testdata/race_engineer_golden.txt` (`testdata/RaceEngineerGolden.cs`), the whole transcript line for line | |
| `Experiments/` | `experiments/` | 22 | the checks of `tools/experiment-sim --check` (the same `System.Random` draws) and `tools/proef-run --check`, with the tools' own expectations | |
| `Drift/` | `drift/` | 28 | the rides of `tools/drift-sim` | |
| `Destruction/` | `destruction/` | 20 | the rides of `tools/modes-sim` | |
| `Rally/` | `rally/` | 17 | the stages of `tools/modes-sim` | |
| `ForceFeedback/` | `force_feedback/` | 21 | made-up input | no run of the C# on record |
| (.NET itself: how numbers and JSON are written) | `dotnet/` | 7 | `dotnet/testdata/numbers.tsv`: 2581 lines printed by .NET 10 (`NumberProbe.cs`), every one compared | NaN and infinity in a custom format; cultures (that is `pitcrew-services::phrases::dotnet`) |

(`cargo test` counts the two `coaching` rows together: 193.)

Where one module uses another's type, it is the same type: a type that was first ported in the folder that needed
it lives where the C# has it and is re-exported from the old place (`destruction::VehicleDamage` and
`destruction::Vec3` are `models::`, `shared_memory::tyre_wear_scale` is `models::tyre_wear_scale`,
`coaching::shared::GripBand` is `setup::grip_envelope::GripBand`, `championship::RaceLength` and `WeatherForecast`
are `strategy::race_plan`'s).

Three kinds of sentence stay three types (Jack's `coaching::CoachMessage`, Carlo's `strategy::EngineerMessage`, the
answers' `coaching::talk_back::TalkMessage`; one class in the C#, whose values are `object`s). An answer becomes one
of the other two with `TryFrom` when every value has a place there (`coaching/talk_back/bridge.rs`).

### How .NET writes numbers (measured)

`crates/pitcrew-core/src/dotnet/` is the one place for it, for both crates. Measured on .NET 10.0 with
`dotnet/testdata/NumberProbe.cs`; what it printed is `numbers.tsv`, and the tests go through that file.

- `JsonSerializer.Serialize`, `ToString()`, `ToString("R")`, `ToString("G")` and `$"{x}"` print the same text: the
  shortest digits that read back as the same number. Scientific from ten digits before the point for a `float`
  (`1E+09`; `100000000` is still written out), from eighteen for a `double` (`1E+17`), and below 0.0001 (`1E-05`).
  A whole number has no `.0` (`200`), minus zero is `-0`.
- A custom format (`"0.0"`, `"00.000"`, `"0.#"`) first takes seven significant digits of a `float` (fifteen of a
  `double`) and rounds those with a five going up: `1.55f` is `1.6`, `2.5` with `"0"` is `3`. A negative number that
  rounds to zero keeps its minus: `-0.04` is `-0.0`, and so is minus zero. With `"+0.0;-0.0"` it is `-+0.0`.
- `"F1"` rounds the exact value, an exact half to the even digit: `1.55f` is `1.5`, `2.5` with `"F0"` is `2`,
  `0.125` with `"F2"` is `0.12`. The minus stays here too (`-0.0`).

- A number formatted without a culture (`$"{x:F1}"`, `{x:P0}`) follows `CultureInfo.CurrentCulture`, and the app sets
  that to its own language (`LocalizationService.SetLanguage`): "12%" in English and Dutch, "12 %" in German, French,
  Spanish and Russian (and in the invariant culture of a tool), "1,5" in Dutch. `dotnet::current_culture` holds it for
  the core; `LocalizationService::set_app_language` sets it. Found by the engine's session replay (9 December 2026).

Still separate: `pitcrew-services::phrases::dotnet` is a port of .NET's whole `NumberToStringFormat` (sections,
grouping, cultures) for templates out of language packs; a test runs it through the same `numbers.tsv`. The text
helpers (`char.IsLetterOrDigit`, `ToLowerInvariant`, parsing) of `championship::dotnet`, `setup::text`,
`coaching::text` and the services' `text.rs` files were each written against their own golden files and differ in
what they cover; they are not joined.

## Services parity at the original library checkpoint

The following table records the service modules and comparisons that preceded the desktop port. The desktop capabilities table above covers subsequent integration.

| C# (`PitCrew.Services`) | Rust (`crates/pitcrew-services/src`) | Tests | Checked against the C# with | Not checked |
|---|---|---|---|---|
| `LocalTelemetryStore*.cs`, `LocalTelemetryDatabase.cs`, `TelemetryRetention.cs`, `SessionDeletion.cs` (the store's part), `UserFolders.cs`, `CloudSessionCache.cs` | `storage/` | 17 | `testdata/`: the schema, the rows and what every read method gave, written by the C# store itself (`testdata/GoldenGenerator.cs`); `parity_tests` holds the port to that | |
| `AppLog.cs`, `LogRedactor.cs` | `logging/` | 9 | made-up log lines and paths, the expectations written by hand from the C# | no run of the C# on record |
| `PitCrewApiClient*.cs`, `SocialClient.cs`, `ApiRateLimiter.cs`, `ProfileSyncGate.cs`, `UpdateDownloadPolicy.cs`, `ApiKeyProtector.cs`, `CornerPassUpload.cs`, `CornerCoachPayload.cs`, `SessionDeletion.cs`, `BugReport.cs`, `TeamRoomMemory.cs`, `ReferenceLap.cs` (the store) | `api/` | 41 | `testdata/golden_requests.txt`: a tour of every call, each request (method, path, headers, body byte for byte) as the C# client sent it to a recording server on 127.0.0.1 (`testdata/GoldenGenerator.cs`); what each status code does, retries and batches in `tests` against a loopback server | the real server; what differs on the wire is listed in `api/mod.rs` (`User-Agent`, `Content-Length`, gzip) |
| `Localization/`, `ResponseManager.cs`, `CoachTriggerGroups.cs`, `SpeechText.cs`, `CornerCoachPhrases.cs`, `CornerCoachVoice.cs`, `CarloPhrases.cs`, `CoachAdviceBuilder.cs`, `KnowledgeBase.cs`, `LanguagePackManager.cs`, `OfflineCoachingService.cs` | `phrases/` | 36 | `testdata/`: the golden file the real C# wrote (`PhrasesGoldenGenerator.cs`), replayed over the app's own language files and `coaching_responses.json`, read from their place in the repository; the number formats also through the core's `numbers.tsv` | the voice (TTS) and the audio player, which are traits |
| `PostSessionAnalyzer.cs`, `SessionCorners.cs`, `CornerDetectionService.cs`, `CornerAnalysisEngine.cs`, `LocalBenchmarkEngine.cs`, `LocalRatingCalculator.cs`, `LocalSetupAdvisor.cs`, `CoachReportFormatter.cs`, `NightProposals.cs`, `CarSetupPicture.cs`, `SetupValueDisplay.cs`, `ReferenceLap.cs` (loading) | `analysis/` | 32 | `testdata/`: what the C# gave for a database of made-up sessions written by the C# store, line for line (`parity_tests`) | screenshots of corners (switched off in the C#) |
| `RaceCommentary*.cs`, `CommentaryDelivery.cs`, `CoachingEngine.Commentary.cs` (the rule of `IsClear`) | `commentary/` | 21 | `testdata/`: golden files of whole races written by the C# generator (`testdata/generator/`), replayed line for line | the AI's line in a quiet spell (a fake answers in the replays) |
| `AiChatService*.cs`, `AiModelCatalog.cs`, `Ai/` | `ai/` | 34 | `testdata/golden_tour.txt`: a tour of some 690 commands run by the real `AiChatService` (`testdata/GoldenGenerator.cs`) and by the port: every request, answer, tool call and log line | a provider that cannot be reached, the two-minute timeout, a retried 429, cancelling halfway, the real Codex CLI (see `ai/mod.rs`) |
| `ParticipantTracker.cs`, `RaceDetectionService.cs`, `RaceDataSummarizer.cs`, `SessionRecorder.cs`, `DebugRecorder.cs`, `RecordingProfileSwitch.cs`, `SessionHost.cs`, `TrackLimits/`, `Replay/` | `race/` | 26 | `testdata/`: golden files written by the C# generator (`testdata/generator/`, `testdata/README.md`), the tracker with Fred attached replayed line for line | the coaching engine, corner detection, voice chat and AI chat behind the session host (traits until the engine is ported) |
| `CoachingEngine*.cs`, `SpotterAudioGate.cs` | `engine/` | 18 | `testdata/replay/`: nine simulated sessions, ten transcripts (practice and a race with a field each in English and Dutch, a race with flags, rain and damage, qualifying, a restart, talking back, drift, a rally stage) played through the real C# engine with its clock and timers replaced by a virtual clock (`testdata/generator/`, every substituted line in `substitutions.txt`), every line it raised (coach lines, awareness, spotter, Carlo's advice, strategy and measurements, the corner map, Jack's focus, sync.log) compared line for line; and `testdata/engine_golden.txt` (`EngineGolden.cs`) for the driver's requests | speech itself (both run without a voice), the proef of the week, setup talk, AI lines, watching a replay, destruction mode, formation lap, karts, setup files and screens, real game telemetry (`testdata/README.md`) |
| `TtsService.cs`, `SpeechEngine.cs`, `CuePlayer.cs`, the audio devices, wake word, talk button | `audio/` | 19 | not against the C#: written new on sherpa-onnx and miniaudio, with tests of its own | queue order, priorities, gain and ducking as the C# does them; any sound on a real device |
| `PaintBooth/` | `game_server/paint_booth/` | 11 | `testdata/` (`GoldenGenerator.cs`): name folding, a reference file, one small AC and one AMS2 model | real game libraries beyond opening them read-only |
| `SignalingService.cs`, `WebRtcPeerService.cs`, `VoiceChatManager.cs` | crate `pitcrew-voice` | 7 | not against the C#: written new on `webrtc` and `tokio-tungstenite`; two local peers exchange encrypted Opus | a call with the C# client or the real server; two computers |
| (the modules joined to each other) | `joins/` | 10 | each join runs the two real sides together: the real client against a loopback server with the real store in a temp folder, the real language files, the real `coaching_responses.json` | |

### Stand-ins and where the real thing took over

The modules were ported side by side, each with small traits for what it needed of the others. `joins/` implements
those traits for the real types (its `mod.rs` has the table):

- `api`'s `CornerPassStore`, `CornerCoachStore`, `SessionDeletionStore` are `storage::LocalTelemetryStore`; its
  `LogRedactor` is `logging::LogRedactor`. The rows the sync sends (`SyncSession`, `SyncTelemetry`, `SyncLapTime`,
  `TelemetryUploadBatch`, `CornerPassData`) are the store's own types, re-exported by `api::dto`.
- `storage`'s `SessionDeletionApi` and `CloudSessionApi`, and `phrases`' `LanguagePackApi`, are
  `api::PitCrewApiClient`; `phrases`' `LanguagePackStore` is the store.
- `joins::texts::AppTexts` is the localization for `analysis` (`Texts`), `race` (`Localizer`), `api` (`ApiHost`) and
  `ai` (`AiHost`, with the sync log); `KnowledgeBase` is `analysis`' `KnowledgeSource`;
  `joins::texts::CommentaryPhrases` is Fred's `PhraseBook` over `ResponseManager`, `L` and `CornerCoachPhrases`.
- `joins::analysis_users::StoreAnalysis` is the AI coach tools' `SessionAnalyzer` and `SetupAdvisor`
  (`PostSessionAnalyzer`, `LocalSetupAdvisor`); the tools measure corners with `analysis::SessionCorners`. The
  tracker's `Driver` becomes the tools' `FieldCar`, the corner analysis engine's state the chat context's
  `CornerAnalysis`.

The desktop worker now drives the recording, corner detection, coaching and commentary lifecycle. The standalone service seams remain available for deterministic replay and C# parity tests. Differentiate a tested library seam from a feature reachable through the desktop.

## Checking a port against the C#

The rule for every piece: same input, same output as the C#. For the delta timer:

```powershell
# Station: export sessions from the local database (read-only) and replay them through the C# tool
python rust\tools\export_sessions.py --db "$env:LOCALAPPDATA\PitCrew\Users\<name>\Data\telemetry.db" --out sessions.tsv 462 463 500
dotnet run --project tools\delta-sim\DeltaSim -c Release -- 462 463 500 --laps
```

```bash
# Megatron: the same sessions through the Rust timer; the lines for the new timer must match
target/release/pitcrew-rust delta-sim sessions.tsv --laps
```

A golden file comes from the C# itself: a small console program next to the test data (`GoldenGenerator.cs` and
its like) that references the real `PitCrew.Core` or `PitCrew.Services`, built in a folder outside the repository.
