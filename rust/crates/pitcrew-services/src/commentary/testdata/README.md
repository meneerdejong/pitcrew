# Golden files of Fred's commentary

Made by `generator/` (C#) from the real `RaceCommentary` and `ParticipantTracker`; replayed by `../tests.rs`.

| file | what |
|---|---|
| `<name>.tape` | what went into the commentary in one simulated session: the telemetry it was shown, what the tracker knew at every moment the commentary could ask (after each update and at each event), the tracker's events, the calls the simulation made |
| `<name>.golden` | what came out: each line said (time in ticks, voice, trigger, text), the queue of moments whenever it changed (key, priority, routine, the three times, topic), topics asked and claimed, the facts handed to the AI and the AI log, return values, the player's result, and at the end the talk-back lines and the race events |
| `fred_lines.txt` | Fred's English lines (`coaching_responses.json`), a trigger and its variants per row |
| `strings.txt` | the English `speech.` strings |
| `values.txt` | how .NET words and writes a sample of numbers and times (`SecondsText`, `LapTimeText`, `"0"`, `"0.0"`, `DateTime.AddSeconds`, `MathF.Round`) |

The scenarios (the field simulation of `tools/commentary-sim`, fixed seeds): `dry`, `multiclass` (a player pit stop,
topics taken by another coach), `flags` (crashes, the server feed, rain on and off, double yellow, red, blue, a wall),
`continuous` (commentary mode, another coach talking, a spin ahead, a suspend), `join` (a race joined on screen), `ai`
(the AI line: at once, late, too late, failing, nothing), `timed`, `qualify`, `practice`, `nofield`, `pole`, and
`endurance` (two hours on the clock, watched: the narrative and the story).

To make them again (Windows, .NET 10; nothing is written in the repository but this folder):

```powershell
$app = "<the App folder>"
Copy-Item "$app\rust\crates\pitcrew-services\src\commentary\testdata\generator" "$env:TEMP\goldengen" -Recurse -Force
dotnet run --project "$env:TEMP\goldengen\GoldenGen.csproj" -c Release -p:PitCrewRepo="$app" -- "$app\rust\crates\pitcrew-services\src\commentary\testdata"
```

Two runs give the same files. The lines are picked with a seeded `Random` put into `ResponseManager` by reflection;
the tracker's private state is read by reflection too, so no C# file is changed for this.
