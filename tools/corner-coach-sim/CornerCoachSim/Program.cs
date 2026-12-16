// Speelt een opgenomen sessie uit de lokale database door Jacks bochtcoach.
// Laat zien welke bochten hij vindt, waar je tijd laat liggen, en wat hij
// zegt - met de plek op de baan erbij, zodat het aftellen te controleren is.
//
//   CornerCoachSim <sessie-id> [--mode technique|race] [--history auto|none|id,id]
//                  [--db pad] [--turns] [--quiet]
//                  [--engine [--rally] [--calm]]   --calm: Jack's AI line in calm moments (Ai/CalmMoments) with a fake AI that
//                  answers at once; at the end, where the lines fell and whether another line came while one was being said
//                  [--engine [--rally]]   --rally: de coach in rally-modus (een proef), --warnings: ook de gewone waarschuwingen (Speak; de pauzes tussen zinnen op de klok van de rijen)
//                  [--saved-map]   the corner map the app saved for this track (the turn numbers the driver heard)
//                  [--seed N]   the coaches' randomness from a fixed seed (ReplayMode): two runs say the same, so a change
//                               shows (--calm against without it)
//                  [--decisions file]   per completed lap Jack's own loss ranking and focus as JSON, with the corner positions
//                                       (Server tools/archive/jack_replay.py compares them with the archive measurements)
//                  [--brake-trainer <csv|->]   the brake trainer's meter (BrakeTrainer) along the replay: per braking zone
//                                          how much was in the green, per corner at the end, and every frame to the csv
//                                          (tools/brake-trainer-test --trace renders it); with --engine through CoachingEngine
//                  [--brake-beeps <wav>] [--beep-laps a-b]   with --brake-trainer: its beeps (BrakeBeeper, BrakeBeepVoice) as
//                                          the driver would hear them, laps a to b of the trace (default all, at most 15
//                                          minutes), and how far the third count-down beep was from the brake point
//                  [--race-place P] [--finish-lap N]   with --engine, a race: the place in a field of P cars (the rest is
//                                          not recorded), and the lap after which the game says "finished"
//                  [--session-minutes M]   a timed session of M minutes from the first row (wall clock of the rows,
//                                          the clock runs on in the garage like AMS2's practice clock); the end of the
//                                          rows is the game going to the menu
using System.Globalization;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (Array.IndexOf(args, "--seed") is int seedAt and >= 0 && seedAt + 1 < args.Length)
    PitCrewSharp.Services.Replay.ReplayMode.Start(int.Parse(args[seedAt + 1]));

if (args.Length == 0)
{
    Console.WriteLine("gebruik: CornerCoachSim <sessie-id> [--mode technique|race] [--history auto|none|id,id] [--db pad] [--turns] [--quiet]");
    return 1;
}

// --audio-test <map met (of onder) Voices\supertonic-3>: de aftel-woorden inspreken en meten, zonder sessie.
//   [--lang ru]   in a language of the app: its count-down words and a few coach lines as Jack, Carlo and Fred say them
//   [--save dir]  every clip as a WAV file, to listen to (a new language: does the voice read it?)
if (args[0] == "--audio-test")
{
    string Opt(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() ?? "";
    string lang = Opt("--lang") is { Length: > 0 } l ? l : "en";
    string saveDir = Opt("--save");
    if (saveDir.Length > 0) Directory.CreateDirectory(saveDir);
    var tts = new TtsService();
    tts.Initialize(args.Length > 1 && !args[1].StartsWith("--") ? args[1] : ".");
    if (!tts.SpeechAvailable) { Console.WriteLine(@"Stemmen (Voices\supertonic-3) niet gevonden"); return 1; }
    tts.Language = lang;
    // --voice a.onnx[,b.onnx]: the coaches with these voices (Piper models in Voices or the user's voices), Jack first
    if (Opt("--voice") is { Length: > 0 } voiceList)
    {
        var voices = voiceList.Split(',');
        var coaches = new[] { "Jack", "Carlo", "Fred", "Ed" };
        for (int i = 0; i < coaches.Length; i++) tts.SetCoachVoice(coaches[i], voices[Math.Min(i, voices.Length - 1)]);
    }
    PitCrewSharp.Services.Localization.LocalizationService.Instance.SetLanguage(lang);
    var testResponses = new ResponseManager();
    testResponses.SetLanguage(lang);
    var phr = new CornerCoachPhrases(testResponses);
    var lines = Enum.GetValues<CueWord>().Select(w => (Speaker: "Jack", Text: phr.CueText(w))).ToList();
    if (lang == "en")
    {
        lines.Add(("Jack", "Turn 5 next. Brake 90 percent."));
        // Decimals as the coaches say them (15 October: "I still hear the coaches say comma instead of point")
        lines.Add(("Jack", "You're not using the full width on the exit, 3.5 metres inside your best line."));
        lines.Add(("Jack", "Slower GT4 traffic ahead, 8.9 seconds up the road. You're catching it at 19.7 seconds a lap."));
        lines.Add(("Carlo", "Fuel is good to the flag with 6.5 litres to spare. Nothing to save. Push."));
        lines.Add(("Fred", "De Jong leads with a 1:25.6; Thompson is 1.2 seconds behind."));
        lines.Add(("Ed", "The stopwatch said it first, Fred: Barnes, 1.8 seconds a lap quicker."));
        if (args.Contains("--controls"))
        {
            lines.Add(("Jack", "Control with a comma: 3,5 metres inside your best line."));
            lines.Add(("Fred", "A lap of 1:53.160 for the lead."));
        }
    }
    else
    {
        // A few lines with numbers, lap times and names in them, filled in the way the app fills them
        string Line(string who, string trigger, params object[] values) =>
            PitCrewSharp.Services.Localization.L.Agree(string.Format(CultureInfo.InvariantCulture, testResponses.GetRandomResponse(who, trigger), values));
        lines.Add(("Jack", Line("Jack", "session_intro_practice")));
        lines.Add(("Jack", Line("Jack", "cc_diag_brake_early", PitCrewSharp.Services.Localization.L.Count("speech.meters", 12, "12"))));
        lines.Add(("Carlo", Line("Carlo", "fuel_pit_needed", 24f, 3f, 5f, 12f)));
        lines.Add(("Carlo", Line("Carlo", "tyres_rear_hot", 106, 7)));
        lines.Add(("Fred", Line("Fred", "fastest_lap", "Max Verstappen", "1:53.160")));
        lines.Add(("Fred", Line("Fred", "battle", "Lewis Hamilton", "Charles Leclerc", 4, "0,4s")));
    }
    int n = 0;
    foreach (var (speaker, text) in lines)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var wav = await tts.RenderWavAsync(text, speaker);
        long ms = sw.ElapsedMilliseconds;
        if (wav == null) { Console.WriteLine($"{text,-34} MISLUKT"); continue; }
        if (saveDir.Length > 0) File.WriteAllBytes(Path.Combine(saveDir, $"{lang}-{++n:00}-{speaker}.wav"), wav);
        using var rd = new NAudio.Wave.WaveFileReader(new MemoryStream(wav));
        var clip = CuePlayer.Load(wav);
        Console.WriteLine($"{text,-34} {rd.WaveFormat.SampleRate} Hz, ruw {rd.TotalTime.TotalSeconds:F2}s, bijgesneden {clip?.Duration:F2}s, inspreken {ms} ms");
    }
    if (args.Contains("--play"))
    {
        var player = new CuePlayer();
        player.EnsureStarted(-1);
        foreach (var text in new[] { "Three.", "Two.", "One.", "Brake!" })
        {
            var wav = await tts.RenderWavAsync(text, "Jack");
            if (wav != null && CuePlayer.Load(wav) is { } c) player.Play(c);
            await Task.Delay(1000);
        }
        await Task.Delay(800);
        player.Dispose();
    }
    tts.Dispose();
    return 0;
}

int sessionId = int.Parse(args[0]);
string modeArg = Arg("--mode") ?? "";
string historyArg = Arg("--history") ?? "auto";
bool showTurns = args.Contains("--turns");
bool quiet = args.Contains("--quiet");
string db = Arg("--db") ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "PitCrew", "Users", "André de Jong", "Data", "telemetry.db");

using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
conn.Open();
// The telemetry columns this database has. One it lacks (an older local database, the archive night's export) is read as
// NULL instead of stopping the replay: from 11 to 12 November 2026 every replay of the night's evaluation died on
// "no such column: local_accel_y", and the night reported 0 sessions as if there had been nothing to say.
var telemetryColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
using (var columnInfo = conn.CreateCommand())
{
    columnInfo.CommandText = "PRAGMA table_info(telemetry)";
    using var columnReader = columnInfo.ExecuteReader();
    while (columnReader.Read()) telemetryColumns.Add(columnReader.GetString(1));
}
string Optional(string column) => telemetryColumns.Contains(column) ? column : "NULL";

var info = SessionInfo(sessionId);
if (info == null) { Console.WriteLine($"sessie {sessionId} niet gevonden"); return 1; }
Console.WriteLine($"Sessie {sessionId}: {info.Game} / {info.Track} ({info.Variation}) / {info.Car} / {info.Type}, {info.Length:F0} m");

// ── Geschiedenis: eerdere sessies op deze baan met deze auto ──
var historyIds = historyArg switch
{
    "none" => new List<int>(),
    "auto" => PreviousSessions(info, sessionId),
    _ => historyArg.Split(',').Select(int.Parse).ToList(),
};

TrackCornerMap? map = null;
var historyRuns = new List<CornerRun>();
var historyTraces = new List<SessionTrace>();
foreach (var id in historyIds)
{
    var trace = CoachReplay.Replay(Samples(id), info.Length);
    historyTraces.Add(trace);
}

// --saved-map: the map the app saved for this track (coach_track_maps), so the turn numbers are the ones the driver heard.
if (args.Contains("--saved-map"))
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT map_json FROM coach_track_maps WHERE game = $g AND track = $t AND variation = $v";
    cmd.Parameters.AddWithValue("$g", info.Game);
    cmd.Parameters.AddWithValue("$t", info.Track);
    cmd.Parameters.AddWithValue("$v", info.Variation);
    if (cmd.ExecuteScalar() is string json) map = TrackCornerMap.FromJson(json);
    Console.WriteLine(map != null ? $"Bewaarde kaart: {map.Turns.Count} bochten" : "Geen bewaarde kaart");
    // Real corner names, as the app applies them: the saved names are cleared first (MainWindow does the same).
    if (map != null && args.Contains("--names")) map.ClearNames();
    if (map != null && CornerNameCatalog.For(info.Game, info.Track, info.Variation) is var (names, exact))
        Console.WriteLine($"Bochtnamen: {map.ApplyNames(names, exact)} uit de ingebouwde lijst{(exact ? " (met de hand geplaatst)" : "")}");
    // --names: only the corners with their names, no replay.
    if (map != null && args.Contains("--names"))
    {
        foreach (var t in map.Turns)
            Console.WriteLine($"  T{t.Number,-2} {t.Start,6:F0}-{t.End,6:F0} {(t.Left ? "L" : "R")} {t.AngleDeg,4:F0}° {t.MinSpeedKph,4:F0} km/h  {t.Name}");
        return 0;
    }
}

// --control (with --saved-map): the dashboard's control score of this session, as Jack's tab shows it.
if (args.Contains("--control"))
{
    if (map == null) { Console.WriteLine("--control needs --saved-map and a saved map"); return 1; }
    var laps = new List<float>();
    using (var lc = conn.CreateCommand())
    {
        lc.CommandText = "SELECT lap_time FROM lap_times WHERE session_id = $s AND valid = 1 AND lap_time > 0";
        lc.Parameters.AddWithValue("$s", sessionId);
        using var lr = lc.ExecuteReader();
        while (lr.Read()) laps.Add((float)lr.GetDouble(0));
    }
    var controlRuns = CoachReplay.MeasureAll(CoachReplay.Replay(Samples(sessionId), info.Length), map, $"dashboard:{sessionId}");
    var score = SkillLadder.Score(controlRuns, map, laps);
    Console.WriteLine($"Control: brake points {score.BrakePointSpread:F1} m over {score.Corners} corners, laps {score.LapSpread:F3} s "
        + $"({laps.Count} valid), min speed left {score.MinSpeedDelta:F1} km/h -> {SkillLadder.WeakestRung(score)}");
    foreach (var turn in controlRuns.Where(r => r.Valid).GroupBy(r => r.TurnNumber).OrderBy(g => g.Key))
        if (SkillLadder.BrakePointSpread(turn.OrderBy(r => r.Lap), map) is float sp)
            Console.WriteLine($"  T{turn.Key,-2} {sp,5:F1} m over {turn.Count(r => r.BrakePoint.HasValue)} braked passes");
    return 0;
}

// --passes (with --saved-map): every pass of every corner against the quickest one: speed, shifts down, line and exit. What
// the limits of Jack's corner remarks (CornerCoach.CornerTalk) are set on.
if (args.Contains("--passes"))
{
    if (map == null) { Console.WriteLine("--passes needs --saved-map and a saved map"); return 1; }
    var passes = CoachReplay.MeasureAll(CoachReplay.Replay(Samples(sessionId), info.Length), map, "passes");
    foreach (var turn in map.Turns)
    {
        var runs = passes.Where(r => r.TurnNumber == turn.Number && r.Valid && r.Lap > 0).OrderBy(r => r.Lap).ToList();
        if (runs.Count < 2) continue;
        var b = runs.MinBy(r => r.TechTime)!;
        Console.WriteLine($"T{turn.Number} {turn.Name}: straight in {map.Forward(map.Previous(turn).End, turn.Start):F0} m, out {map.Forward(turn.End, map.Next(turn).Start):F0} m, best lap {b.Lap} {b.EntrySpeed * 3.6f:F0}>{b.MinSpeedKph:F0}>{b.ExitSpeed * 3.6f:F0} km/h, gear {b.ApexGear}");
        foreach (var r in runs)
        {
            string ds = r.Downshifts is { } s ? $"{s.Count} gears, first {s.Delay,5:F2} s, span {s.Span,5:F2} s, per gear {s.PerGear,5:F2}, past turn-in {s.PastTurnIn,5:F2}" : "-";
            string At(float at) => CornerDiagnosis.LineOffset(r, b, at, turn, map) is float o ? $"{o,5:F1}" : "    -";
            Console.WriteLine($"   lap {r.Lap,2} {r.CornerTime - b.CornerTime,6:F2} s apex {(r.MinSpeed - b.MinSpeed) * 3.6f,5:F1} exit {(r.ExitSpeed - b.ExitSpeed) * 3.6f,5:F1} km/h | line {At(b.TurnIn ?? turn.Start)} {At(b.ApexPoint)} {At(turn.End)} | {ds}{(r.ThrottleLifted ? " | lifted" : "")}");
        }
    }
    return 0;
}

// De kaart uit de snelste schone ronde van de geschiedenis, zoals de app dat ook doet.
var fastest = historyTraces
    .Select(t => CoachReplay.FastestCleanLap(t))
    .Where(x => x != null)
    .OrderBy(x => x!.Value.LapTime)
    .FirstOrDefault();
if (fastest != null && map == null)
{
    map = TrackCornerMap.Build(fastest.Value.Window, info.Length);
    Console.WriteLine($"Kaart uit geschiedenis ({fastest.Value.LapTime:F2}s): {map?.Turns.Count} bochten");
}
if (map != null)
    foreach (var (t, id) in historyTraces.Zip(historyIds))
        historyRuns.AddRange(CoachReplay.TopPerTurn(CoachReplay.MeasureAll(t, map, $"history:{id}")));
// The same sessions lap by lap, for the driver's own best corners as one lap (CombinedLap), as the app reads them
var historyLaps = historyTraces.Zip(historyIds).SelectMany(x => CoachReplay.GridLaps(x.First, $"history:{x.Second}")).ToList();
Console.WriteLine($"Geschiedenis: {historyIds.Count} sessies ({string.Join(",", historyIds)}), {historyRuns.Count} beste doorkomsten, {historyLaps.Count} ronden");

// --engine: door de echte CoachingEngine, zoals de app (spraak uit, tekst naar het scherm).
if (args.Contains("--engine"))
{
    var rm = new ResponseManager();
    var engineTts = new TtsService();
    var engine = new CoachingEngine(rm, engineTts) { TtsEnabled = args.Contains("--warnings"), RallyMode = args.Contains("--rally") };
    engine.InitCornerCoach(new CornerCoachPhrases(rm), new CuePlayer());
    DateTime engineNow = DateTime.MinValue;
    DateTime engineStart = DateTime.MinValue;   // the first sample: tools/eval merges the other sims' lines on this clock
    // --summary <file>: the lines as data for tools/eval (who said what when), written when the replay ends.
    var said = new List<(DateTime At, string Persona, string Text)>();
    // --no-engineer: Carlo's race engineer stays quiet here (tools/eval plays him with carlo-sim, which has the fuel and tyres)
    engine.EngineerSilent = args.Contains("--no-engineer");
    engine.OnCoachMessage += (_, e) => said.Add((engineNow, e.Persona, e.Message));
    engine.OnCoachMessage += (_, e) => Console.WriteLine($"  {engineNow:HH:mm:ss} [{e.Persona}] {e.Message}");
    engine.OnAwareness += a => Console.WriteLine($"  {engineNow:HH:mm:ss} (awareness) {a}");
    engine.OnCornerMapReady += (_, m) => Console.WriteLine($"  (kaart klaar: {m.Turns.Count} bochten)");
    engine.CornerClock = () => engine.CornerCoach?.Trace?.LatestTime ?? 0f;
    engine.SpeechClock = () => engineNow;
    engine.BrakeTrainerEnabled = Arg("--brake-trainer") != null;
    var engineMeter = new Dictionary<BrakeMeterPhase, int>();
    var calmLines = new List<(DateTime At, string Text)>();
    if (args.Contains("--calm"))
    {
        engine.Calm = new PitCrewSharp.Services.Ai.CalmMoments((r, _) => Task.FromResult<string?>(r.Lap is { } facts ? FakeCalmLine(facts) : null), () => engineNow);
        engine.Calm.Log += m => Console.WriteLine($"  {engineNow:HH:mm:ss} (calm) {m}");
        engine.OnCoachMessage += (_, e) => { if (e.Message.StartsWith("Next lap")) calmLines.Add((engineNow, e.Message)); };
    }

    var state = modeArg == "race" ? PitCrewSharp.Core.SharedMemory.SessionState.Race
              : modeArg == "technique" ? PitCrewSharp.Core.SharedMemory.SessionState.Practice
              : Enum.TryParse<PitCrewSharp.Core.SharedMemory.SessionState>(info.Type, out var st) ? st
              : PitCrewSharp.Core.SharedMemory.SessionState.Practice;
    var laps = LapTimes(sessionId);
    bool started = false;
    int prevLap = -1;
    float best = 0;
    var engineMinutes = Arg("--session-minutes") is { } esm ? float.Parse(esm, CultureInfo.InvariantCulture) : 0f;
    DateTime? engineFirst = null;
    int racePlace = Arg("--race-place") is { } rp ? int.Parse(rp) : 1;
    int finishLap = Arg("--finish-lap") is { } fl ? int.Parse(fl) : int.MaxValue;
    foreach (var (sample, lap, at, terrain, rpm) in Rows(sessionId))
    {
        engineFirst ??= at;
        engineNow = at;
        if (engineStart == DateTime.MinValue) engineStart = at;
        bool ac = info.Game == "Assetto Corsa";
        var t = new PitCrewSharp.Core.Models.TelemetryData
        {
            Terrain = terrain,
            SessionTimeRemaining = engineMinutes > 0 ? engineMinutes * 60f - (float)(at - engineFirst.Value).TotalSeconds : 0f,
            GameState = PitCrewSharp.Core.SharedMemory.GameState.IngamePlaying,
            SessionState = state,
            TrackName = info.Track, TrackVariation = info.Variation, CarName = info.Car, CarClass = info.CarClass, NumGears = info.NumGears,
            // As the AC reader gives them: the names in ui_car.json / ui_track.json of the Assetto Corsa on this PC
            CarDisplayName = ac ? AcContentNames.Car(info.Car) ?? "" : "", TranslatedTrackName = ac ? AcContentNames.Track(info.Track, info.Variation) ?? "" : "",
            TranslatedTrackVariation = ac ? AcContentNames.Track(info.Track, info.Variation) ?? "" : "",
            TrackLength = info.Length, PlayerName = "Player", Position = racePlace, NumParticipants = racePlace,
            RaceState = lap >= finishLap ? PitCrewSharp.Core.SharedMemory.RaceState.Finished : PitCrewSharp.Core.SharedMemory.RaceState.Racing,
            LastLapTime = laps.TryGetValue(lap, out var lastDone) ? lastDone.Time : 0f, BestLapTime = best,
            SessionDuration = engineMinutes * 60f,
            LapDistance = sample.LapDistance, CurrentLapTime = sample.LapTime,
            Speed = sample.Speed, Throttle = sample.Throttle, Brake = sample.Brake,
            Steering = sample.Steering, Gear = sample.Gear, RPM = rpm,
            WorldPosition = new[] { sample.X, 0f, sample.Z },
            LapInvalidated = sample.LapInvalidated,
            PitMode = sample.InPit ? PitCrewSharp.Core.SharedMemory.PitMode.InPit : PitCrewSharp.Core.SharedMemory.PitMode.None,
            LapsCompleted = lap, FuelLevel = 0.5f,
        };
        if (!started)
        {
            started = true;
            engine.OnSessionStart(t, info.Game);
            engine.ApplyCornerData(map, historyRuns);
            engine.AddCornerHistoryLaps(historyLaps);
            // The coaches' memory of the earlier sessions here, as the app reads it (--no-memory: without)
            if (!args.Contains("--no-memory"))
            {
                var memories = LocalTelemetryStore.ReadSessionMemories(conn, info.Game, info.Track, info.Variation, sessionId);
                var others = LocalTelemetryStore.ReadOtherGameMemories(conn, info.Game, info.Track, info.Variation, info.Length, sessionId);
                var recall = new SessionRecall(memories, info.Car) { OtherGames = others };
                engine.SetSessionRecall(recall);
                Console.WriteLine($"Geheugen: {memories.Count} eerdere sessies hier, {recall.BestsSameCar.Count} met deze auto (beste {recall.BestSameCar:F3}), "
                    + $"{others.Count} in andere games ({string.Join(", ", others.Select(o => o.Game).Distinct())})"
                    + (map != null && recall.TroubleTurn(map) is { } tt ? $", lastige bocht T{tt.Turn.Number} ({tt.Count}x)" : ""));
            }
        }
        if (prevLap >= 0 && lap == prevLap + 1 && laps.TryGetValue(lap, out var lt))
        {
            if (lt.Valid && (best <= 0 || lt.Time < best)) best = lt.Time;
            Console.WriteLine($"-- ronde {lap}: {lt.Time:F3}");
            engine.OnLapCompleted(lt.Time, best, lap, lt.Valid);
        }
        prevLap = lap;
        engine.AnalyzeTelemetry(t);
        if (engine.BrakeMeterNow is { } meterNow) engineMeter[meterNow.Phase] = engineMeter.GetValueOrDefault(meterNow.Phase) + 1;
    }
    if (engine.BrakeTrainerEnabled)
        Console.WriteLine($"Brake meter through the engine: {string.Join(", ", engineMeter.Select(kv => $"{kv.Value} {kv.Key}"))} frames");
    if (args.Contains("--calm"))
    {
        // Another line while the calm line is still being said: the voice would make it wait (a countdown cue too late)
        int overlaps = 0, cueOverlaps = 0;
        foreach (var (at, text) in calmLines)
        {
            var until = at.AddSeconds(PitCrewSharp.Services.Ai.CalmMoments.SpeakSeconds(text));
            foreach (var other in said.Where(x => x.At > at && x.At < until && x.Text != text))
            {
                overlaps++;
                bool cue = other.Persona == "Jack";
                if (cue) cueOverlaps++;
                Console.WriteLine($"  OVERLAP {other.At:HH:mm:ss} [{other.Persona}] '{other.Text}' while the calm line from {at:HH:mm:ss} was being said");
            }
        }
        int validLaps = laps.Values.Count(l => l.Valid);
        Console.WriteLine($"Calm moments: {calmLines.Count} lines over {laps.Count} laps ({validLaps} valid), {overlaps} lines while one was being said ({cueOverlaps} of Jack's)");
    }
    if (Arg("--summary") is { } summaryPath)
    {
        // Repeats: the same text again within five minutes. Silences: the longest gap without any line while driving.
        var byPersona = said.GroupBy(x => x.Persona).ToDictionary(g => g.Key, g => g.Count());
        int repeats = said.Select((x, i) => said.Take(i).Any(y => y.Text == x.Text && (x.At - y.At).TotalMinutes < 5)).Count(r => r);
        double longestGap = said.Count > 1 ? said.Zip(said.Skip(1)).Max(p => (p.Second.At - p.First.At).TotalSeconds) : 0;
        var summary = new
        {
            session = sessionId, track = info.Track, car = info.Car, type = info.Type,
            laps = laps.Count, lines = said.Count, per_persona = byPersona, repeats_5min = repeats,
            longest_silence_s = Math.Round(longestGap), start = engineStart.ToString("HH:mm:ss"),
            lines_said = said.Select(x => new { t = x.At.ToString("HH:mm:ss"), who = x.Persona, text = x.Text }),
        };
        File.WriteAllText(summaryPath, System.Text.Json.JsonSerializer.Serialize(summary,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
    return 0;
}

// A stand-in for the AI's calm-moment line (--calm): about the length of a real one, from the facts it was given
static string FakeCalmLine(PitCrewSharp.Services.Ai.CalmMoments.LapFacts f) => f.Corners.FirstOrDefault() is { } c
    ? $"Next lap, corner {c.Corner}: carry more speed through the middle."
    : f.Offs ? "Next lap, same marks, a touch less speed in." : "Next lap, same marks, smooth hands.";

// ── De sessie zelf, rij voor rij, zoals live ──
// --lang nl|de|fr|es|it: the coach speaks that language (the built-in translations and the spoken pieces).
{
    var langIndex = Array.IndexOf(args, "--lang");
    if (langIndex >= 0 && langIndex + 1 < args.Length)
        PitCrewSharp.Services.Localization.LocalizationService.Instance.SetLanguage(args[langIndex + 1]);
}
var responses = new ResponseManager();
responses.SetLanguage(PitCrewSharp.Services.Localization.LocalizationService.Instance.CurrentLanguage);
var phrases = new CornerCoachPhrases(responses);
var output = new SimOutput(phrases, quiet);
var coach = new CornerCoach(output) { TrackName = info.Track, TrackVariation = info.Variation };
output.Coach = coach;
// --cue-shift <ms>: the player's count-down slider (positive is earlier), to see the words move
if (Arg("--cue-shift") is { } cueShiftArg) coach.Options.CueShift = float.Parse(cueShiftArg, CultureInfo.InvariantCulture) / 1000f;
// --how-often <percent>: the player's slider for Jack, the same draws every run
var howOften = new Random(1);
if (Arg("--how-often") is { } often && int.Parse(often, CultureInfo.InvariantCulture) is var share) coach.LeaveOut = () => howOften.Next(100) >= share;

var mode = modeArg switch
{
    "race" => CoachMode.Race,
    "technique" => CoachMode.Technique,
    _ => info.Type is "Race" or "FormationLap" ? CoachMode.Race : CoachMode.Technique,
};
coach.StartSession(info.Length, map, mode);
// What the car holds in this game (CarLimits, the set the app ships with): Jack holds the session against it, like in the app.
coach.CarLimit = CarLimits.Find(info.Game, info.Car, info.CarClass);
Console.WriteLine(coach.CarLimit is { } carLimit ? $"Grens van de auto: {carLimit}" : $"Grens van de auto: geen voor {info.Game} / {info.Car}");
if (historyRuns.Count > 0) coach.AddHistory(historyRuns);
if (historyLaps.Count > 0) coach.AddHistoryLaps(historyLaps);

// --fastest <session-id>: the fastest valid lap of that session as "the fastest driver here" (the app fetches one from the
// server), thinned to ~800 points like the server's fastest-lap route.
if (Arg("--fastest") is { } fastestArg)
{
    int fid = int.Parse(fastestArg);
    var flaps = LapTimes(fid).Where(kv => kv.Value.Valid && kv.Value.Time > 0).OrderBy(kv => kv.Value.Time).ToList();
    var byLap = Rows(fid).GroupBy(r => r.Item2).ToDictionary(g => g.Key, g => g.Select(r => r.Item1).ToList());
    foreach (var (lapNo, lt) in flaps)
    {
        // lap_times = telemetry.lap + 1
        if (!byLap.TryGetValue(lapNo - 1, out var rows) || rows.Count < 100) continue;
        rows = rows.SkipWhile(r => r.LapDistance > info.Length * 0.5f).ToList();
        int step = Math.Max(1, rows.Count / 800);
        var thin = rows.Where((_, i) => i % step == 0).ToList();
        if (thin.Count == 0 || thin[^1].LapDistance - thin[0].LapDistance < info.Length * 0.9f) continue;
        coach.SetRival($"session {fid}", lt.Time, thin);
        Console.WriteLine($"Snelste ronde: sessie {fid} ronde {lapNo}, {lt.Time:F3} ({thin.Count} punten)");
        break;
    }
}

// --reference <folder>: the reference lap of this combination from an archive's reference folder (night.py: the fastest tenth
// of the laps folded into one), as the app reads it from %LOCALAPPDATA%\PitCrew\Reference. Jack then compares with "the fast laps".
if (Arg("--reference") is { } referenceFolder)
{
    var store = new ReferenceLapStore(referenceFolder);
    var refInfo = store.Find(info.Game, info.Track, info.Variation, info.Car);
    var refLap = refInfo != null ? store.Load(refInfo) : null;
    var refSamples = refLap != null && refInfo != null ? RivalLap.Samples(refLap.Points, refInfo.LapTime, info.Length) : null;
    if (refInfo != null && refSamples != null)
    {
        coach.SetRival("reference", refInfo.LapTime, refSamples, group: true);
        Console.WriteLine($"Referentieronde: de snelste {refInfo.FastLaps} van {refInfo.Laps} ronden, {refInfo.Drivers} rijders, " +
                          $"{refInfo.LapTime:F3} ({refSamples.Count} punten, {refInfo.File})");
        // What the car itself can do on that line (the night's ideal lap, beside the reference lap), as the app reads it
        var carLap = store.LoadIdeal(refInfo);
        coach.SetCarLap(carLap);
        Console.WriteLine(carLap == null ? "Ideale ronde van de auto: geen"
            : $"Ideale ronde van de auto: {carLap.LapTime:F3} tegen {carLap.QuickLapTime:F3} van de snelle ronden, {carLap.Trust}" +
              $"{(carLap.Good ? "" : " (niet gebruikt)")}, {carLap.Corners.Count} bochten, {carLap.Points} punten");
        // And the lap made of every driver's fastest corners (the night's combined lap), as the app reads it
        var fieldLap = store.LoadCombined(refInfo);
        coach.SetFieldLap(fieldLap);
        Console.WriteLine(fieldLap == null ? "Snelste bochten van alle rijders: geen"
            : $"Snelste bochten van alle rijders: {fieldLap.LapTime:F3} tegen een beste ronde van {fieldLap.BestLapTime:F3}, {fieldLap.Laps} ronden van " +
              $"{fieldLap.Drivers} rijders, {fieldLap.Trust}{(fieldLap.Good ? "" : " (niet gebruikt)")}, {fieldLap.Pieces.Count} stukken, {fieldLap.Points} punten");
    }
    else
        Console.WriteLine($"Geen referentieronde voor {info.Game} / {info.Track} ({info.Variation}) / {info.Car} in {store.Folder}" +
                          (store.Available ? "" : " (geen index.json)") + (refInfo != null ? " (punten onbruikbaar)" : ""));
    // Where this game takes the lap on this track and layout (the night's track limits, TrackVerdicts): per game and
    // track, whatever the car, as the app reads it from the same folder
    var verdicts = store.LoadTrackVerdicts(info.Game, info.Track, info.Variation);
    coach.SetTrackVerdicts(verdicts);
    Console.WriteLine(verdicts == null ? $"Waar het spel de ronde afkeurt: niets voor {info.Game} / {info.Track} ({info.Variation})"
        : $"Waar het spel de ronde afkeurt: {verdicts.Lost} van {verdicts.Laps} ronden kwijt, {verdicts.Drivers} rijders" +
          (verdicts.FourOffLostShare is float fourOff ? $", vier wielen ernaast kost de ronde in {fourOff * 100f:F0}%" : ""));
}

// Racetactiek. De database kent de andere auto's niet; met --rival gap,perLap rijdt er
// een nep-tegenstander voor je die elke ronde perLap seconden dichterbij komt.
var tactics = new RaceTactics(coach);
tactics.StartSession();
tactics.SetPlayer("Player");
var rivalArg = Arg("--rival");
float rivalGap = 0, rivalClose = 0;
if (rivalArg != null)
{
    var parts = rivalArg.Split(',');
    rivalGap = float.Parse(parts[0]);
    rivalClose = parts.Length > 1 ? float.Parse(parts[1]) : 0;
}
var history = new List<(float T, float U)>();
var workload = new List<(float T, bool Busy, bool Braking)>();
Console.WriteLine($"Modus: {mode}");
Console.WriteLine();

// --talk 4@1500=another,6@800=turn5,7@2000=traffic,9@3000=gear: the driver talking to Jack (TalkBack, CornerCoach.Talk) at that lap of the
// trace and lap distance: another corner, a corner by the number Jack says, or traffic in the way.
var talks = (Arg("--talk") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(s => s.Split('@', '='))
    .Select(p => (Lap: int.Parse(p[0]), At: float.Parse(p[1], CultureInfo.InvariantCulture), What: p[2], Done: false))
    .ToList();
// --fake-traffic 8@2400-3000[,...]: a car close by on that stretch of that lap of the trace (recordings keep no other cars), so
// Jack can throw a pass away as traffic, and "notraffic" in --talk can bring it back. "8@2400-3000ahead": the car is close in
// front (its tow), so a quick pass there is counted but not made the best.
var fakeTraffic = (Arg("--fake-traffic") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(s => (Ahead: s.EndsWith("ahead"), Parts: s.Replace("ahead", "").Split('@', '-')))
    .Select(x => (Lap: int.Parse(x.Parts[0]), From: float.Parse(x.Parts[1], CultureInfo.InvariantCulture),
        To: float.Parse(x.Parts[2], CultureInfo.InvariantCulture), x.Ahead))
    .ToList();
// The laps so far, for the talk-back questions about laps ("how was that lap?", "how am I doing?")
float talkLastLap = 0f, talkBestLap = 0f;
void Talk(int i)
{
    var (_, _, what, _) = talks[i];
    talks[i] = talks[i] with { Done = true };
    // Questions about the driving (TalkBack.Chat): Jack's answer as he would say it
    CoachMessage? asked = what switch
    {
        "losing" => coach.WhereLosing(),
        "brake" => coach.BrakePointFor(null),
        "lap" => coach.LapReview(talkLastLap, talkBestLap),
        "workon" => coach.WhatToWorkOn(),
        "limits" => coach.WhereLapsAreTaken(),
        _ when what.StartsWith("brake") && coach.Map is { } bm
            => coach.BrakePointFor(TalkBack.TurnFor(new CornerAsk(CornerAskKind.Turn, int.Parse(what[5..])), bm)),
        _ => null,
    };
    if (asked != null || what == "workon")
    {
        output.Note($"BESTUURDER: \"{what}?\" -> JACK \"{(asked == null ? "(starts on a corner)" : output.Text(asked))}\"");
        return;
    }
    if (what == "notraffic")
    {
        var (back, focusBack) = coach.NoteNoTraffic();
        output.Note($"BESTUURDER: \"traffic did not hinder me\" -> {back} doorkomsten weer meegeteld{(focusBack != null ? $", de focusbocht T{focusBack.Label} ook" : "")}");
        return;
    }
    if (what == "gear")
    {
        var now = coach.GearNow();
        output.Note($"BESTUURDER: \"what about the gear?\" -> {(now is var (t, b, l) ? $"T{t.Label} ({CornerCoachPhrases.ShortName(t)}): beste {b}, laatste {l}" : "geen bocht met een beste doorkomst")}");
        return;
    }
    if (what == "traffic")
    {
        var (passes, focus) = coach.NoteTraffic();
        output.Note($"BESTUURDER: \"there was traffic\" -> {passes} doorkomsten niet meegeteld{(focus != null ? $", de focusbocht T{focus.Label} ook" : "")}");
        return;
    }
    TrackTurn? wanted = null;
    if (what.StartsWith("turn") && coach.Map is { } m)
        wanted = TalkBack.TurnFor(new CornerAsk(CornerAskKind.Turn, int.Parse(what[4..])), m);
    var result = coach.RequestCorner(wanted);
    output.Note($"BESTUURDER: \"{(wanted == null ? "another corner" : "let's work on " + what)}\" -> {result}");
}

// --decisions: what Jack would work on at every lap line, for the comparison in Server tools/archive/jack_replay.py
var decisions = new List<object>();
int decisionLap = -1;
var decisionClock = System.Diagnostics.Stopwatch.StartNew();
var focusEvents = new List<object>();
coach.FocusChosen += (turn, kind, rung) => focusEvents.Add(new { lap = coach.Trace?.LapIndex ?? -1, turn, kind = kind.ToString(), rung = rung.ToString() });
var lapTimes = LapTimes(sessionId);
float bestLap = float.MaxValue;
int lastLap = -1;
var sessionMinutes = Arg("--session-minutes") is { } sm ? float.Parse(sm, CultureInfo.InvariantCulture) : 0f;
DateTime? firstRow = null;
// --brake-trainer: the meter along the replay, as the HUD would show it
var brakeTrainer = Arg("--brake-trainer") is { } btArg ? new BrakeTrainer() : null;
using var brakeCsv = Arg("--brake-trainer") is { } btPath && btPath != "-" ? new StreamWriter(btPath) : null;
brakeCsv?.WriteLine("lap,distance,phase,turn,source,pressure,target,low,high,next,progress,score,time");
var brakeScores = new List<(int Lap, int Turn, BrakeTraceSource Source, float Score)>();
BrakeMeterState? lastMeter = null;
// --brake-beeps: the beeps into a WAV, on the replay's own clock (no time to the ear: the third beep on the brake point)
var beepWav = brakeTrainer != null && Arg("--brake-beeps") is { } bwPath
    ? new NAudio.Wave.WaveFileWriter(bwPath, new NAudio.Wave.WaveFormat(PitCrewSharp.Services.BrakeBeepVoice.SampleRate, 16, 1)) : null;
var beepLaps = Arg("--beep-laps") is { } bl ? (From: int.Parse(bl.Split('-')[0]), To: int.Parse(bl.Split('-')[^1])) : (From: 0, To: int.MaxValue);
var beeper = new BrakeBeeper { Latency = 0f };
var beepVoice = new PitCrewSharp.Services.BrakeBeepVoice { Volume = 1f };
float beepClock = 0f, lastBeepFrame = float.NaN;
long beepSamples = 0;
const long MaxBeepSamples = PitCrewSharp.Services.BrakeBeepVoice.SampleRate * 60L * 15;
float? pendingThird = null;   // when the last third beep sounds, on the recording's clock
var thirdErrors = new List<float>();
int beepsPlayed = 0;
// Braking zones without a third beep, by why: Jack counting down to it, already braking, seen too late (a short straight)
int zonesBeeped = 0, missJack = 0, missBraking = 0, missLate = 0;
bool approachJack = false, approachBraking = false;
var lateTurns = new List<int>();
var dbgRing = new Queue<string>();
var beepBuffer = new float[4096];
foreach (var (sample, lap, at, _, _) in Rows(sessionId))
{
    firstRow ??= at;
    if (sessionMinutes > 0 && at != DateTime.MinValue)
        coach.SetSessionClock(sessionMinutes * 60f - (float)(at - firstRow.Value).TotalSeconds);
    if (lastLap >= 0 && lap == lastLap + 1 && lapTimes.TryGetValue(lap, out var lt))
    {
        bool pb = lt.Valid && lt.Time < bestLap;
        if (pb) bestLap = lt.Time;
        talkLastLap = lt.Time;
        if (pb) talkBestLap = lt.Time;
        output.Note($"ronde {lap} klaar: {lt.Time:F3}s{(lt.Valid ? "" : " (ongeldig)")}{(pb ? " PB" : "")}");
        coach.OnLapTime(lt.Time, lt.Valid, pb);
        if (mode == CoachMode.Race) tactics.OnLapCompleted(lt.Time, lt.Valid);
    }
    lastLap = lap;
    output.Current = sample;
    output.Lap = coach.Trace?.LapIndex ?? 0;
    // The driver's hands and feet, for the speech-load count: busy = on the brakes or turning (the moments Jack's own gate keeps clear)
    if (coach.Trace is { } loadTrace && !float.IsNaN(loadTrace.LatestU))
        workload.Add((loadTrace.LatestTime, sample.Speed > 10f && (sample.Brake >= 0.30f || MathF.Abs(sample.Steering) >= 0.20f),
            sample.Speed > 10f && sample.Brake >= 0.30f));
    var fake = coach.Trace is { } ft
        ? fakeTraffic.FirstOrDefault(f => f.Lap == ft.LapIndex && sample.LapDistance >= f.From && sample.LapDistance <= f.To)
        : default;
    var fed = fake.Lap > 0 ? sample with { Traffic = true, TrafficAhead = fake.Ahead } : sample;
    coach.Update(fed);
    if (brakeTrainer != null && !sample.InPit && coach.Trace is { } btTrace)
    {
        var meter = brakeTrainer.Update(coach, sample.LapDistance, sample.Speed, sample.Brake, btTrace.LatestTime);
        if (meter != null)
            brakeCsv?.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{btTrace.LapIndex},{sample.LapDistance:F1},{meter.Phase},{meter.Turn},{meter.Source},{meter.Pressure:F3},{meter.Target:F3},{meter.Low:F3},{meter.High:F3},{meter.Next:F3},{meter.Progress:F3},{meter.Score:F3},{btTrace.LatestTime:F3}"));
        if (meter is { Phase: BrakeMeterPhase.Result } && lastMeter is not { Phase: BrakeMeterPhase.Result })
        {
            brakeScores.Add((btTrace.LapIndex, meter.Turn, meter.Source, meter.Score));
            if (!quiet) Console.WriteLine($"  [brake trainer] lap {btTrace.LapIndex} T{meter.Turn} ({meter.Source}): {meter.Score * 100:F0}% in the green");
        }
        if (beepWav != null)
        {
            bool inRange = btTrace.LapIndex >= beepLaps.From && btTrace.LapIndex <= beepLaps.To && beepSamples < MaxBeepSamples;
            if (!inRange) { beeper.Reset(); beepVoice.Stop(); lastBeepFrame = float.NaN; }
            else
            {
                // The sound up to this frame (a pause in the rows counts as at most half a second)
                float dt = float.IsNaN(lastBeepFrame) ? 0f : Math.Clamp(btTrace.LatestTime - lastBeepFrame, 0f, 0.5f);
                lastBeepFrame = btTrace.LatestTime;
                beepClock += dt;
                long until = (long)(beepClock * PitCrewSharp.Services.BrakeBeepVoice.SampleRate);
                while (beepSamples < until)
                {
                    int n = (int)Math.Min(beepBuffer.Length, until - beepSamples);
                    beepVoice.Read(beepBuffer, 0, n);
                    beepWav.WriteSamples(beepBuffer, 0, n);
                    beepSamples += n;
                }
                bool jack = coach.CueWindowActive;
                var due = beeper.Count(brakeTrainer.NextBrake, sample.Speed, sample.Brake, jack, btTrace.LatestTime);
                if (brakeTrainer.NextBrake is { } ahead && sample.Speed > 5f && ahead.Gap / sample.Speed < 1.2f)
                {
                    approachJack |= jack;
                    approachBraking |= sample.Brake >= BrakeBeeper.BrakingAlready;
                }
                dbgRing.Enqueue($"{beepClock:F2} next={brakeTrainer.NextBrake} v={sample.Speed:F1} b={sample.Brake:F2} jack={jack} due={due.Count} meter={meter?.Phase} T{meter?.Turn}"); if (dbgRing.Count > 50) dbgRing.Dequeue();
                foreach (var b in due)
                {
                    beepVoice.Count(b.Count, b.Delay);
                    beepsPlayed++;
                    if (b.Count == BrakeBeeper.Counts) pendingThird = beepClock + b.Delay;
                }
                beepVoice.SetRate(BrakeBeeper.Interval(meter));
                // Into a braking zone: when the car was on the brake point, against when the third beep sounded
                if (meter is { Phase: BrakeMeterPhase.Braking } && lastMeter is not { Phase: BrakeMeterPhase.Braking })
                {
                    if (pendingThird is float third && coach.Map is { } bm && bm.TurnByNumber(meter.Turn) is { } bturn
                        && brakeTrainer.TraceFor(bturn, bm, coach) is { } btrace && sample.Speed > 5f)
                    {
                        float past = bm.Forward(btrace.Start, bm.Normalize(sample.LapDistance));
                        thirdErrors.Add(third - (beepClock - past / sample.Speed));
                        zonesBeeped++;
                    }
                    else if (approachJack) missJack++;
                    else if (approachBraking) missBraking++;
                    else { missLate++; lateTurns.Add(meter.Turn); if (Environment.GetEnvironmentVariable("BEEP_DEBUG") == "1") { Console.WriteLine($"MISS T{meter.Turn} lap {btTrace.LapIndex}"); foreach (var r in dbgRing) Console.WriteLine("   " + r); } }
                    pendingThird = null;
                    approachJack = approachBraking = false;
                }
            }
        }
        lastMeter = meter;
    }
    if (Arg("--decisions") != null && coach.Trace is { } decisionTrace && decisionTrace.LapIndex != decisionLap)
    {
        decisionLap = decisionTrace.LapIndex;
        if (coach.Map is { } decisionMap)
            decisions.Add(new
            {
                lap = decisionLap,
                epoch = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                provisional = decisionMap.Provisional,
                focus = coach.FocusTurn is { } ft2 ? new { number = ft2.Number, apex = ft2.Apex } : null,
                ranking = coach.LossRanking().Select(x => new { number = x.Turn.Number, apex = x.Turn.Apex, loss = x.Loss }).ToList(),
            });
    }
    for (int i = 0; i < talks.Count; i++)
        if (!talks[i].Done && coach.Trace is { } tt && (tt.LapIndex > talks[i].Lap || tt.LapIndex == talks[i].Lap && sample.LapDistance >= talks[i].At))
            Talk(i);

    if (mode == CoachMode.Race && coach.Trace is { } tr && !float.IsNaN(tr.LatestU))
    {
        var cars = new List<RaceCar> { new("Player", 2, sample.LapDistance, sample.InPit, true) };
        if (rivalArg != null)
        {
            history.Add((tr.LatestTime, tr.LatestU));
            float gap = Math.Max(0.3f, rivalGap - rivalClose * tr.LapIndex);
            // De tegenstander is waar jij "gap" seconden geleden... andersom: hij rijdt
            // voor je, dus waar jij over "gap" seconden bent. Benadering: jouw plek
            // van nu plus gap seconden aan jouw snelheid.
            float rivalU = tr.LatestU + gap * Math.Max(sample.Speed, 1f);
            cars.Add(new RaceCar("Rival", 1, rivalU % info.Length, false, false));
        }
        tactics.Update(tr.LatestTime, 2, cars);
    }
}
// The rows end: the game went to the menu (in AMS2 right at the line after the flag).
coach.Pause();
if (Arg("--decisions") is { } decisionsPath)
{
    var process = System.Diagnostics.Process.GetCurrentProcess();
    File.WriteAllText(decisionsPath, System.Text.Json.JsonSerializer.Serialize(new
    {
        session = sessionId, replay_ms = decisionClock.ElapsedMilliseconds, peak_working_set_mb = process.PeakWorkingSet64 / (1024 * 1024),
        cpu_ms = (long)process.TotalProcessorTime.TotalMilliseconds, decisions, focus_events = focusEvents,
    }));
}

// ── Samenvatting ──
Console.WriteLine();
if (brakeTrainer != null)
{
    // Per corner: how many braking zones, the share in the green over the first and the second half of them, and the target's source
    Console.WriteLine($"Brake trainer: {brakeScores.Count} braking zones scored");
    foreach (var g in brakeScores.GroupBy(b => b.Turn).OrderBy(g => g.Key))
    {
        var list = g.ToList();
        int half = list.Count / 2;
        string Avg(IEnumerable<(int, int, BrakeTraceSource, float Score)> xs) => xs.Any() ? $"{xs.Average(x => x.Score) * 100:F0}%" : "-";
        Console.WriteLine($"  T{g.Key,-2} {list.Count,2} passes, {Avg(list)} in the green (first half {Avg(list.Take(half))}, second half {Avg(list.Skip(half))}), " +
                          $"target from {string.Join("/", list.Select(x => x.Source).Distinct())}" +
                          // The meter's peak against the number Jack speaks for the corner (CornerTargets.BrakePercent), and his name for it
                          (coach.Map?.TurnByNumber(g.Key) is { } bt && brakeTrainer.TraceFor(bt, coach.Map, coach) is { } btt
                              ? $"; meter peak {btt.Peak * 100:F0}%" + (coach.BestRun(g.Key) is { Braked: true } bb
                                  ? $", Jack says {new CornerTargets { Turn = bt, Best = bb }.BrakePercent}% (his turn {bt.Label})" : "")
                              : ""));
    }
    if (beepWav != null)
    {
        Console.WriteLine($"Brake beeps: {beepsPlayed} count-down beeps, {beepSamples / (float)PitCrewSharp.Services.BrakeBeepVoice.SampleRate:F0} s of sound"
                          + $" to {Arg("--brake-beeps")}");
        Console.WriteLine($"  braking zones: {zonesBeeped} with the count-down; without: {missJack} Jack counting down himself, "
                          + $"{missBraking} already on the brakes (30%+), {missLate} brake point in view too late or the zone not in this stretch"
                          + (lateTurns.Count > 0 ? $" ({string.Join(", ", lateTurns.GroupBy(x => x).Select(g => $"T{g.Key} x{g.Count()}"))})" : ""));
        if (thirdErrors.Count > 0)
        {
            var abs = thirdErrors.Select(MathF.Abs).OrderBy(x => x).ToList();
            Console.WriteLine($"  third beep against the brake point over {thirdErrors.Count} zones: median {abs[abs.Count / 2] * 1000:F0} ms, "
                              + $"95% within {abs[(int)(abs.Count * 0.95)] * 1000:F0} ms, mean {thirdErrors.Average() * 1000:+0;-0} ms (+ = late)");
        }
        beepWav.Dispose();
    }
    Console.WriteLine();
}
var finalMap = coach.Map;
if (finalMap == null) { Console.WriteLine("Geen kaart gebouwd."); return 0; }

if (showTurns)
{
    Console.WriteLine("Bochten:");
    foreach (var t in finalMap.Turns)
        Console.WriteLine($"  T{t.Number,-2} {t.Start,6:F0}-{t.End,6:F0}  top {t.Apex,6:F0}  {(t.Left ? "L" : "R")} {t.AngleDeg,5:F0}°  " +
                          $"{t.MinSpeedKph,5:F0} km/h  {t.Kind,-7} {(t.Braked ? "rem" : t.Lifted ? "lift" : "vol")}  vak vanaf {t.SegmentStart,6:F0}" +
                          $"{(t.GroupedWithNext ? "  (chicane)" : "")}  \"{CornerCoachPhrases.Describe(t, finalMap)}\"");
    Console.WriteLine();
}

if (coach.Overview is { } overview) Console.WriteLine($"Overzicht: {overview}");
if (TrackGuides.Find(info.Track, info.Variation) is { } guideName && coach.Map is { } guideMap)
    Console.WriteLine($"Gids {guideName}: " + string.Join(" ", guideMap.Turns.Select(t =>
        $"T{t.Number}:{t.Label}{(coach.GuideTurn(t.Number) is { } g ? "*" : "")}{(t.Name is { } nm ? "(" + nm + ")" : "")}")));
// --steer: steering (% of lock) at the brake point of the best and the last passes per braked corner (BrakeWhileTurning)
if (args.Contains("--steer"))
    foreach (var t in finalMap.Turns)
    {
        float S(CornerRun r)
        {
            if (r.Window is not { } w || r.BrakePoint is not float bp) return float.NaN;
            float along = finalMap.Forward(finalMap.Normalize(w.StartU), bp);
            return along > w.EndU - w.StartU ? float.NaN : MathF.Abs(w.Steering[w.IndexAt(w.StartU + along)]) * 100f;
        }
        var best = coach.BestRun(t.Number);
        if (best?.BrakePoint == null) continue;
        Console.WriteLine($"  T{t.Number,-2} best {S(best),5:F1}%  last {string.Join(" ", coach.SessionRuns(t.Number).TakeLast(4).Select(r => S(r).ToString("F1")))}");
    }
// --runs N: every counted pass through map turn N (time, apex speed and gear, brake, full throttle), to see what changed
if (Arg("--runs") is { } runsArg && int.TryParse(runsArg, out int runsTurn))
{
    var best = coach.BestRun(runsTurn);
    Console.WriteLine($"Doorkomsten T{runsTurn}:");
    foreach (var r in coach.SessionRuns(runsTurn))
        Console.WriteLine($"  lap {r.Lap,2}{(r == best ? "*" : " ")} tech {r.TechTime,6:F3}s (bocht {r.CornerTime:F3} + uit {r.ExitTime:F3})  "
                          + $"top {r.MinSpeedKph,5:F1} km/h in {r.ApexGear}  uit {r.ExitSpeed * 3.6f,5:F1}  "
                          + $"rem {r.BrakePoint?.ToString("F0") ?? "-",5} {r.PeakBrake * 100f,3:F0}%  vol gas {r.FullThrottle?.ToString("F0") ?? "-",5}"
                          + $"  grip rem {r.PeakDecel / 9.81f,4:F2} overgang {r.TransitionGrip / 9.81f,4:F2} top {r.ApexLat / 9.81f,4:F2}g r{r.ApexRadius,4:F0} uit {r.ExitGrip / 9.81f,4:F2}"
                          + (r.Valid ? "" : $"  ({r.InvalidReason})"));
}
if (args.Contains("--grip"))
{
    // How well each grip measure follows the corner time over the valid passes (Pearson r; negative: more grip, quicker),
    // and its normal spread from lap to lap (median distance from the median, in g): the base for the thresholds.
    Console.WriteLine("Grip per bocht: r met bochttijd / spreiding (g)  [rem, overgang, top, straal(m), uit]");
    foreach (var turn in (coach.Map ?? map)!.Turns)
    {
        var runs = coach.SessionRuns(turn.Number).Where(r => r.Valid && !r.InTraffic).ToList();
        if (runs.Count < 5) continue;
        string Col(Func<CornerRun, float> f, float scale)
        {
            var pts = runs.Select(r => (x: f(r), t: r.CornerTime)).Where(p => !float.IsNaN(p.x)).ToList();
            if (pts.Count < 5) return "      -      ";
            double mx = pts.Average(p => p.x), mt = pts.Average(p => p.t);
            double sxy = pts.Sum(p => (p.x - mx) * (p.t - mt)), sxx = pts.Sum(p => (p.x - mx) * (p.x - mx)), stt = pts.Sum(p => (p.t - mt) * (p.t - mt));
            double rr = sxx > 0 && stt > 0 ? sxy / Math.Sqrt(sxx * stt) : double.NaN;
            var xs = pts.Select(p => p.x).OrderBy(x => x).ToList();
            float med = xs[xs.Count / 2];
            var dev = xs.Select(x => MathF.Abs(x - med)).OrderBy(x => x).ToList();
            return $"{rr,5:+0.00;-0.00} {dev[dev.Count / 2] / scale,5:F2}  ";
        }
        Console.WriteLine($"  T{turn.Number,-2} n={runs.Count,2}  {Col(r => r.PeakDecel, 9.81f)}{Col(r => r.TransitionGrip, 9.81f)}{Col(r => r.ApexLat, 9.81f)}{Col(r => r.ApexRadius, 1f)}{Col(r => r.ExitGrip, 9.81f)}");
    }
}
if (coach.CarLimit != null) Console.WriteLine($"Tegen de grens van de auto: {coach.LimitVerdictNow()}");
if (output.ActionLeads.Count > 0)
{
    // How long before the point of the best run the action word ("brake", "turn", "power") was sent out: what the count-down
    // slider moves (--cue-shift).
    var leads = output.ActionLeads.OrderBy(x => x).ToList();
    Console.WriteLine($"Aftelwoorden: {leads.Count} keer rem/instuur/gas, mediaan {leads[leads.Count / 2]:F2} s voor het punt (schuif {coach.Options.CueShift * 1000f:+0;-0;0} ms)");
}
{
    // Speech load: how much of what Jack says (the count-down words apart) is heard while the driver brakes or turns, and how
    // many lines run into a braking zone that began after the line started. A coach should talk on the straights.
    var lines = output.Spoken.Where(x => !x.Timed && x.Seconds > 0).ToList();
    float total = 0, busy = 0;
    int intoBraking = 0;
    int w0 = 0;
    foreach (var (at, seconds, _) in lines)
    {
        while (w0 < workload.Count && workload[w0].T < at) w0++;
        bool brakingAtStart = w0 < workload.Count && workload[w0].Braking, ran = false;
        for (int i = w0; i + 1 < workload.Count && workload[i].T < at + seconds; i++)
        {
            float dt = MathF.Min(workload[i + 1].T, at + seconds) - workload[i].T;
            if (dt <= 0 || dt > 2f) continue;
            total += dt;
            if (workload[i].Busy) busy += dt;
            if (!brakingAtStart && workload[i].Braking) ran = true;
        }
        if (ran) intoBraking++;
    }
    Console.WriteLine($"Spraak: {lines.Count} zinnen, {total:F0} s, waarvan {busy:F0} s ({(total > 0 ? busy / total * 100f : 0):F0}%) terwijl de rijder remt of instuurt; "
                      + $"{intoBraking} zinnen ({(lines.Count > 0 ? intoBraking * 100f / lines.Count : 0):F0}%) lopen een remzone in");
}
Console.WriteLine("Verlies per bocht (mediaan laatste 3 tegen beste):");
foreach (var (turn, loss) in coach.LossRanking().Take(8))
{
    var diag = coach.DiagnoseTurn(turn);
    Console.WriteLine($"  T{turn.Number,-2} {loss,6:F3}s  {string.Join(", ", diag.Take(3).Select(f => $"{f.Kind} {f.Value:F0}"))}");
}
// The driver's own best corners as one lap (CombinedLap): today's alone, and with the earlier sessions
foreach (bool todayOnly in new[] { true, false })
{
    string label = todayOnly ? "vandaag" : "met de eerdere sessies";
    if (coach.OwnCombined(todayOnly) is not { } own) { Console.WriteLine($"Beste bochten samen ({label}): geen"); continue; }
    Console.WriteLine($"Beste bochten samen ({label}): {own.LapTime:F3} tegen een beste ronde van {own.BestLapTime:F3} ({own.Gain:F3} s; aansluiten {own.Joins:F3} s), " +
                      $"{own.Pieces.Count} stukken uit {own.LapsUsed} van {own.Laps} ronden, {own.SourcesUsed} sessie(s){(own.Thin ? ", dun" : "")}");
    foreach (var p in own.Pieces)
        Console.WriteLine($"  {p.From,5:F0}-{p.To,5:F0} m  {p.Time,7:F3} s  {p.Lap.Source} ronde {p.Lap.Lap,-3} traagst {p.MinSpeed * 3.6f,5:F1} km/h  " +
                          $"beste ronde {(float.IsNaN(p.BestLapTime) ? "      -" : $"{p.BestLapTime,7:F3}")}  winst {(float.IsNaN(p.Gain) ? "     -" : $"{p.Gain,6:+0.000;-0.000}")}  " +
                          $"aansluiten {p.Join:F3}  ({p.Passes} schone doorkomsten)");
}
if (coach.OwnCombinedMost() is { } ownMost) Console.WriteLine($"  het meeste in T{ownMost.Turn.Label}: {ownMost.Seconds:F3} s");
if (coach.FieldHasMost() is { } fieldMost) Console.WriteLine($"Tegen de snelste bochten van alle rijders het meeste in T{fieldMost.Turn.Label}: {fieldMost.Seconds:F3} s");
return 0;

// ═══════════════════════════════════════════════════════════════════

string? Arg(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

Info? SessionInfo(int id)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT track, IFNULL(track_variation,''), car, session_type, IFNULL(game_name,''), IFNULL(track_length,0), IFNULL(car_class,''), IFNULL(setup_num_gears,0) FROM sessions WHERE id = $id";
    cmd.Parameters.AddWithValue("$id", id);
    using var r = cmd.ExecuteReader();
    if (!r.Read()) return null;
    return new Info(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), (float)r.GetDouble(5),
        r.GetString(6), Convert.ToInt32(r.GetValue(7)));
}

List<int> PreviousSessions(Info s, int before)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"SELECT id FROM sessions WHERE track = $t AND IFNULL(track_variation,'') = $v
                        AND car = $c AND IFNULL(game_name,'') = $g AND id < $id ORDER BY id DESC LIMIT 10";
    cmd.Parameters.AddWithValue("$t", s.Track);
    cmd.Parameters.AddWithValue("$v", s.Variation);
    cmd.Parameters.AddWithValue("$c", s.Car);
    cmd.Parameters.AddWithValue("$g", s.Game);
    cmd.Parameters.AddWithValue("$id", before);
    using var r = cmd.ExecuteReader();
    var ids = new List<int>();
    while (r.Read()) ids.Add(r.GetInt32(0));
    return ids;
}

Dictionary<int, (float Time, bool Valid)> LapTimes(int id)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT lap_number, lap_time, valid FROM lap_times WHERE session_id = $id";
    cmd.Parameters.AddWithValue("$id", id);
    using var r = cmd.ExecuteReader();
    var d = new Dictionary<int, (float, bool)>();
    while (r.Read()) d[r.GetInt32(0)] = ((float)r.GetDouble(1), r.GetInt32(2) == 1);
    return d;
}

IEnumerable<CoachSample> Samples(int id) => SamplesWithLap(id).Select(x => x.Sample);

IEnumerable<(CoachSample Sample, int Lap)> SamplesWithLap(int id) => Rows(id).Select(x => (x.Sample, x.Lap));

IEnumerable<(CoachSample Sample, int Lap, DateTime At, uint[] Terrain, float Rpm)> Rows(int id)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = $@"SELECT IFNULL(lap,0), IFNULL(lap_distance,-1), IFNULL(lap_time,-1), IFNULL(speed,0),
                        IFNULL(throttle,0), IFNULL(brake,0), IFNULL(steering,0), IFNULL(gear,0),
                        IFNULL(world_pos_x,0), IFNULL(world_pos_z,0), IFNULL(lap_invalidated,0), IFNULL(pit_mode,0),
                        IFNULL({Optional("terrain_fl")},0), IFNULL({Optional("terrain_fr")},0), IFNULL({Optional("terrain_rl")},0),
                        IFNULL({Optional("terrain_rr")},0), timestamp, IFNULL({Optional("rpm")},0),
                        {Optional("local_accel_x")}, {Optional("local_accel_z")}, {Optional("local_accel_y")}
                        FROM telemetry WHERE session_id = $id ORDER BY id";
    cmd.Parameters.AddWithValue("$id", id);
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var terrain = new uint[4];
        for (int i = 0; i < 4; i++) terrain[i] = (uint)Math.Max(0, r.GetInt32(12 + i));
        var at = DateTime.TryParse(r.IsDBNull(16) ? "" : r.GetString(16), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal, out var ts) ? ts : DateTime.MinValue;
        yield return (new CoachSample(
            (float)r.GetDouble(1), (float)r.GetDouble(2), (float)r.GetDouble(3),
            (float)r.GetDouble(4), (float)r.GetDouble(5), (float)r.GetDouble(6), r.GetInt32(7),
            (float)r.GetDouble(8), (float)r.GetDouble(9), r.GetInt32(10) != 0, r.GetInt32(11) != 0,
            OffTrack: TrackSurface.IsOff(terrain), Wide: TrackSurface.IsWide(terrain),
            LatAccel: r.IsDBNull(18) ? float.NaN : (float)r.GetDouble(18), LonAccel: r.IsDBNull(19) ? float.NaN : (float)r.GetDouble(19),
            VertAccel: r.IsDBNull(20) ? float.NaN : (float)r.GetDouble(20)),
            r.GetInt32(0), at, terrain, (float)r.GetDouble(17));
    }
}

record Info(string Track, string Variation, string Car, string Type, string Game, float Length, string CarClass = "", int NumGears = 0);

sealed class SimOutput : ICornerCoachOutput
{
    private readonly CornerCoachPhrases _phrases;
    private readonly bool _quiet;
    public CornerCoach? Coach { get; set; }
    public CoachSample Current { get; set; }
    public int Lap { get; set; }

    public SimOutput(CornerCoachPhrases phrases, bool quiet)
    {
        _phrases = phrases;
        _quiet = quiet;
    }

    private string Where => $"[r{Lap,2} {Current.LapDistance,6:F0} m {Current.Speed * 3.6f,4:F0} km/h]";

    public float Estimate(CoachMessage message) => CornerCoachPhrases.EstimateSeconds(_phrases.Text(message));
    public void Prepare(CoachMessage message) { }

    /// <summary>What Jack said and when (trace time, how long it takes to say), for the speech-load count at the end.</summary>
    public List<(float At, float Seconds, bool Timed)> Spoken { get; } = new();

    public void Say(CoachMessage message)
    {
        Spoken.Add((Coach?.Trace?.LatestTime ?? 0f, Estimate(message), message.Timed));
        Console.ForegroundColor = message.Timed ? ConsoleColor.Yellow : ConsoleColor.Cyan;
        Console.WriteLine($"{Where} JACK{(message.Timed ? "*" : " ")} \"{_phrases.Text(message)}\"");
        Console.ResetColor();
    }

    /// <summary>Seconds from each action word to its point on the best run (the count-down slider moves these).</summary>
    public List<float> ActionLeads { get; } = new();

    public void Cue(CueWord word)
    {
        string extra = "";
        if (Coach?.FocusTurn is { } turn && Coach.BestRun(turn.Number) is { } best && Coach.Map is { } map)
        {
            float? target = word switch
            {
                CueWord.Brake => best.BrakePoint,
                CueWord.TurnIn => best.TurnIn,
                CueWord.Power => best.ThrottleOn,
                CueWord.Lift => best.LiftPoint,
                _ => null,
            };
            if (target is float t)
            {
                float ahead = map.Delta(Current.LapDistance, t);
                extra = $"   (doel {t:F0} m: {ahead:F0} m / {ahead / Math.Max(1, Current.Speed):F2}s verderop)";
                ActionLeads.Add(ahead / Math.Max(1, Current.Speed));
            }
        }
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"{Where}   ♪ {_phrases.CueText(word)}{extra}");
        Console.ResetColor();
    }

    public void CueWindow(bool active)
    {
        if (!_quiet) Console.WriteLine($"{Where}   {(active ? "┌ aftellen" : "└ klaar")}");
    }

    public void MapReady(TrackCornerMap map) => Note($"kaart klaar: {map.Turns.Count} bochten{(map.Provisional ? " (voorlopig)" : "")}");

    public void Log(string text)
    {
        if (_quiet) return;
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"{Where}   · {text}");
        Console.ResetColor();
    }

    /// <summary>A message in Jack's words (the talk-back answers).</summary>
    public string Text(CoachMessage message) => _phrases.Text(message);

    public void Note(string text)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"{Where} {text}");
        Console.ResetColor();
    }
}
