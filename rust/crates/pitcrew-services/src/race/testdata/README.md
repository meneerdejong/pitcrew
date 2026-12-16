# Golden files of the field, the recording and the replay

Made by `generator/` (C#, .NET 10) from the real classes of `PitCrew.Services`; replayed by `../fred_replay_tests.rs`
and `../golden_tests.rs`. Large files are gzipped (`name.gz`).

| file | what |
|---|---|
| `<name>.frames` (the twelve names of `commentary/testdata`) | the raw frames the C# `ParticipantTracker` was given in the commentary's simulated sessions, and where in that session's tape each call fell (`generator/Frames.cs` has the format). With them the Rust tracker replaces the tape's tracker; the tape's tracker lines and the commentary's golden files are what it is compared with |
| `field_watched.tape.gz`, `.frames` | a watched replay for the tracker (`InferRetirementWhenMissing = false`): vehicle ids, two cars with one name, a driver change and back, rows that go missing and return, a pit stop, a retirement, a spin, a crash, the finish. Tracker lines as in the commentary's tapes, a `U` before each update and `Q` lines with what the tracker answers when asked (the field, gaps, why places were lost, names) |
| `field_live.tape.gz`, `.frames` | the same race live: a formation lap, a player, a car that disappears and is retired, a frame with one participant, frames without a track length |
| `replay.golden.gz` | `ReplayFrameClock` on a field, a native position and picture movement (`in` a frame, `step` what the clock made of it), `ReplayDrivingReview`, `ReplaySoloCommentary` and a `ReplayCoachSession` (pause, scrub, focus change, a field that goes away, another game, live frames, manual viewing) with what was said |
| `recorder.golden.gz` | `SessionRecorder` over a practice, the race of the same event and a time attack cut off by another game: every frame in (`in`), every hook, and the rows of `sessions`, `lap_times` and `telemetry` it wrote (without the columns that hold the time of the run) |
| `recorded.db.gz` | that database as the C# wrote it |
| `reader.golden.gz` | every frame `RecordedSessionReader` gives of `recorded.db` |
| `summarizer.golden` | `RaceDataSummarizer` on `recorded.db`, without and with a live frame (no coaching engine, no corner analysis); the date of a session is taken out (`<date>`: it is written in the PC's culture and time zone) |
| `geometry.golden.gz` | `Ams2TrackGeometry.Parse` and `Query` on made-up AIW and GCL files (whole, subdivided, flawed in thirteen ways), and `MatchArchiveNames` |
| `debug.golden.json`, `debug.status.txt` | a `DebugRecorder` file and its status messages, the times of the run and the header taken out |
| `research.golden.jsonl` | a `TrackResearchRecorder` file, the times of the run taken out |
| `strings.txt` | the English `race.` and `ui.debug.` strings |
| `coach_lines.txt` | Jack's and Carlo's English `replay_` lines |

Frames in the text files are written by `generator/Codec.cs` and read by `../codec.rs`: the fields the code under
test reads, as changes against the frame before.

No golden file: `RaceDetectionService` (the C# needs the server) and `SessionHost` (the C# needs the whole coaching
engine); both have a test written by hand in `../golden_tests.rs`. `Ams2TrackGeometryService` is covered for
`MatchArchiveNames` only.

To make them again (Windows, .NET 10; nothing is written in the repository but this folder):

```powershell
$app = "<the App folder>"
Copy-Item "$app\rust\crates\pitcrew-services\src\race\testdata\generator" "$env:TEMP\racegen" -Recurse -Force
dotnet run --project "$env:TEMP\racegen\RaceGen.csproj" -c Release -p:PitCrewRepo="$app" -- "$app\rust\crates\pitcrew-services\src\race\testdata" "$env:TEMP\racegen-check"
```

The second folder gets the tapes and golden files of the commentary's sessions again: they must be those of
`commentary/testdata` (apart from line endings), or the `.frames` do not belong to those tapes. A third argument
`commentary` or `race` makes only that half. `generator/Commentary.cs` is the commentary generator's `Program.cs`
with the frames added (marked `race:`).
