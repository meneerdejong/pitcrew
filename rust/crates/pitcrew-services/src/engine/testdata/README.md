# The engine against the C#, whole sessions

`replay/` holds simulated sessions played through the real C# `CoachingEngine` and what it raised;
`../replay_tests.rs` plays the same sessions through the Rust engine and compares line for line.
`engine_golden.txt` (`EngineGolden.cs`) is the older fifteen-line check of the driver's requests.

| tape | transcript | what happens |
|---|---|---|
| `practice.tape.gz` | `practice_en.golden`, `practice_nl.golden` (the same frames in Dutch) | AMS2 practice, out-lap and nine laps on a made-up 2.36 km circuit with seven corners: a lockup (ABS), coasting, an off over the grass, a spin, laps getting faster; corner map, Jack's corner work, Carlo's stint advice, the box at the end |
| `race.tape.gz` | `race_en.golden`, `race_nl.golden` | a five-lap race from the grid, six cars: the start, a faster car alongside (spotter), overtakes, a rival's pit stop, too little fuel and the player's stop, a spin, the flag and the cool-down lap (Fred all the way) |
| `incidents.tape.gz` | `incidents_en.golden` | a three-lap race with a yellow flag, a blue flag, rain coming, a hit with aero and suspension damage, worn tyres, hot brakes, and questions about tyres, damage, weather and brakes |
| `qualify.tape.gz` | `qualify_en.golden` | qualifying: out-lap, three flying laps with three cars on track, the in-lap |
| `restart.tape.gz` | `restart_en.golden` | a practice restarted after three laps (new intros), and again half a minute later (the same session within 90 s: no intros) |
| `talkback.tape.gz` | `talkback_en.golden` | the driver talks: a radio check, fuel, how am I doing, tyres, where to brake, what the car can do, everyone quiet and back, how was that lap, stop saying that, where am I losing time, thanks, brakes, best lap, who is leading |
| `drift.tape.gz` | `drift_en.golden` | Assetto Corsa, drift mode: sideways through the corners, the `DriftScorer`'s events to Jack |
| `rally.tape.gz` | `rally_en.golden` | DiRT Rally 2.0, rally mode: one lap as a stage, a hit, a stop off the road and back on, the finish (`RallyStageTracker`'s events) |

## How the C# was made deterministic

The C# engine reads the wall clock and schedules work on timers. `generator/rewrite_clock.py` copies `PitCrew.Core`
and `PitCrew.Services` out of the repository and replaces, by text only:

- `DateTime.Now`, `UtcNow`, `Today`, `DateTimeOffset.Now`/`UtcNow`, `Environment.TickCount(64)` and the
  `Stopwatch` type with `VirtualClock` (`generator/VirtualClock.cs`): time moves only when the generator sets it,
  a sixteenth of a second per frame;
- in the engine's own files (`CoachingEngine*.cs`, `CornerCoachVoice.cs`), `Task.Delay(` and `Task.Run(` with
  `VirtualClock.Delay(` / `.Run(`: the work waits in a list and runs, in the order of (due, scheduled), when the
  generator pumps, which it does before every call into the engine and after `AnalyzeTelemetry` and
  `OnLapCompleted`, as the Rust engine's `pump` does;
- two sandboxes, not time: `Environment.GetFolderPath(` points into the run's scratch folder (the engine never reads
  the player's `%LOCALAPPDATA%\PitCrew`, such as the night's `Reference\car-limits.json`), and
  `AudioDevices.CreateOutput(`/`CreateInput(` throw as with no sound device (the cue player stays "not ready": no
  device is opened).

Every changed line, before and after, is in `generator/substitutions.txt` (352 lines). The script stops when an
engine file still has a timer or thread it does not know. `Ai/CalmMoments.cs` keeps a `ContinueWith` on the AI's
answer: it is not on the path (no AI is configured). Seeds: `ReplayMode.Start(1)` before the coaches are made; the
Rust engine gets `Some(1)` and its `ResponseManager` `DotNetRandom::new(1)` (every `Random` of the path is
`ReplayMode.NewRandom()`, the same seed).

The generator builds for plain `net10.0` (no DirectInput, no Windows audio); no speech model, game or device is
started; the logs go to the sandbox (`PITCREW_LOG_DIR`). Two runs give the same bytes.

## What the generator does that the app does slightly differently

- The frames are written with `generator/Codec.cs` (the race generator's, plus the player's world velocity, the
  last collision's size and each car's world position) and read back: the C# engine is given the read-back frame,
  so both engines see exactly the same values.
- The host is `generator/Drive.cs`, in `SessionHost.Tick`'s order: the replay check, the spotter, the HUD modes, the
  session start or lap (the recorder's hooks), the field, the analysis, once the setup.
- The drift scorer's and the stage tracker's events go to the engine after their update (the C# app calls the
  engine from inside the update; the Rust host cannot): both engines get them the same way.
- The Rust test's corner voice drops its 15 s release of a held speech queue: with no speech it changes nothing.

## The transcript

Per call that raised anything: `@<call number> <seconds> <call>`, then in order the coach lines (`say`), awareness
(`aware`), spotter (`spot`), Carlo's advice, strategy, measurements, the corner map and Jack's focus, and after them
the sync.log lines (`log`, without the time). Floats are their bits in hex.

## Not covered

Speech itself (both engines run with the speech service off: queue order, holds and pre-recorded pack audio are not
replayed), the proef of the week, setup talk, AI calm moments and the screenshot question, watching a replay, the
destruction mode, a formation lap, a kart, LMU/AC setup files, the setup screens, `OnJackEvidence` and
`OnSetupTest`, and every real game: the sessions are made up.

## Making them again

```powershell
$app = "<the App folder>"; $scratch = "$env:TEMP\enginegen"
python "$app\rust\crates\pitcrew-services\src\engine\testdata\generator\rewrite_clock.py" $app "$scratch\cs"
Copy-Item "$app\rust\crates\pitcrew-services\src\engine\testdata\generator" "$scratch\gen" -Recurse -Force
dotnet build "$scratch\gen\EngineGen.csproj" -c Release -p:PitCrewCopy="$scratch\cs" --artifacts-path "$scratch\art"
& "$scratch\art\bin\EngineGen\release\EngineGen.exe" "$app\rust\crates\pitcrew-services\src\engine\testdata\replay" "$scratch\sandbox"
```

A last argument names the sessions to make (`practice_en race_en ...`). On Station, run the build and the generator
through `Server\tools\guarded.ps1`.
