// The proef of the week from start to end (Docs/PROEF-VAN-DE-WEEK.md, Fase 1): recorded sessions played through Jack's
// real corner coach, with an ExperimentRunner on CornerCoach.RunMeasured, as CoachingEngine.Experiment does in the app.
// The drivers in the recordings did not drive a proef, so this shows the machinery on real laps: which corner is chosen,
// how passes are sorted into the variants, what counts, when a proef is done and what its outcome says. Natural driving
// has both variants of most proeven now and then, so some sessions finish.
//
//   ProefRun [--db path] [--defs path] [--proef slug] [--game text] [--session id] [--max-sessions N] [--min-laps 8] [--log]
//   ProefRun --check          the runner on made-up passes (no database)
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Experiments;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string Opt(string name, string fallback = "") =>
    args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() is { } v && !v.StartsWith("--") ? v : fallback;

if (args.Contains("--check")) return Checks.Run();

string db = Opt("--db", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "PitCrew", "Users", "André de Jong", "Data", "telemetry.db"));
string defsPath = Opt("--defs", Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "..", "Docs", "experiments", "season-1.json")));
string only = Opt("--proef");
string gameFilter = Opt("--game");
int minLaps = int.Parse(Opt("--min-laps", "8"));
int maxSessions = int.Parse(Opt("--max-sessions", "100000"));
int onlySession = int.Parse(Opt("--session", "0"));
bool log = args.Contains("--log");

var definitions = JsonDocument.Parse(File.ReadAllText(defsPath)).RootElement.GetProperty("experiments").EnumerateArray()
    .Select(ExperimentDefinition.FromJson).Where(d => d.CanRun && (only.Length == 0 || d.Slug == only)).ToList();
Console.WriteLine($"Proeven: {string.Join(", ", definitions.Select(d => d.Slug))}");

using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
conn.Open();
var sessions = new List<(int Id, string Game, string Track, float Length)>();
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = @"WITH l AS (SELECT session_id, COUNT(*) n FROM lap_times WHERE valid = 1 AND lap_time > 0 GROUP BY session_id)
                        SELECT s.id, IFNULL(s.game_name,''), IFNULL(s.track,''), IFNULL(s.track_length,0)
                        FROM sessions s JOIN l ON l.session_id = s.id WHERE l.n >= $min ORDER BY s.id";
    cmd.Parameters.AddWithValue("$min", minLaps);
    using var r = cmd.ExecuteReader();
    while (r.Read()) sessions.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), (float)r.GetDouble(3)));
}
sessions = sessions.Where(s => onlySession == 0 || s.Id == onlySession)
    .Where(s => s.Game.Length > 0 && !s.Game.Contains("Rally", StringComparison.OrdinalIgnoreCase) && !s.Game.Contains("BeamNG"))
    .Where(s => gameFilter.Length == 0 || s.Game.Contains(gameFilter, StringComparison.OrdinalIgnoreCase))
    .Where(s => s.Length >= 500).Take(maxSessions).ToList();
Console.WriteLine($"Database: {db}\nSessions: {sessions.Count} with at least {minLaps} valid laps\n");

var totals = definitions.ToDictionary(d => d.Slug, _ => new Totals());
foreach (var s in sessions)
{
    var rows = Rows(s.Id).ToList();
    var laps = LapTimes(s.Id);
    foreach (var def in definitions)
    {
        var t = totals[def.Slug];
        var runner = new ExperimentRunner(def, startWithB: s.Id % 2 == 1, new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc));
        var output = new QuietOutput();
        var coach = new CornerCoach(output);
        coach.StartSession(s.Length, null, CoachMode.Technique);
        // The proef holds Jack's own corner work, as in the app
        coach.HoldNewWork = () => !runner.Done;
        var kinds = new Dictionary<ExperimentEventKind, int>();
        coach.RunMeasured += (run, counted) =>
        {
            if (coach.Map is not { } map) return;
            foreach (var e in runner.OnRun(run, counted, map, DateTime.UtcNow))
            {
                kinds[e.Kind] = kinds.GetValueOrDefault(e.Kind) + 1;
                if (log)
                    Console.WriteLine($"    [{def.Slug}] lap {run.Lap,2} T{run.TurnNumber,-2} {e.Kind,-12} did {e.Variant,-8} next {e.Next,-8} {e.CountA}/{e.CountB} {e.Value:F2} {e.Reason}");
            }
        };
        float best = float.MaxValue;
        int lastLap = -1;
        foreach (var (sample, lap) in rows)
        {
            if (lastLap >= 0 && lap == lastLap + 1 && laps.TryGetValue(lap, out var lt))
            {
                bool pb = lt.Valid && lt.Time < best;
                if (pb) best = lt.Time;
                coach.OnLapTime(lt.Time, lt.Valid, pb);
            }
            lastLap = lap;
            coach.Update(sample);
        }
        t.Sessions++;
        if (runner.Turn != null || runner.IsScore && runner.LapsDone > 0) t.Started++;
        if (runner.Done) t.Done++;
        foreach (var (k, n) in kinds) t.Events[k] = t.Events.GetValueOrDefault(k) + n;
        string state = runner.IsScore
            ? $"laps {runner.LapsDone}/{def.MinPassesEach}"
            : runner.Turn == null ? "no corner" : $"T{runner.Turn.Number} {runner.CountA}/{runner.CountB} of {def.MinPassesEach}{(float.IsNaN(runner.Usual) ? "" : $" usual {runner.Usual:F1}")}";
        string outcome = "";
        if (runner.Outcome is { } o)
        {
            if (o.Score is float sc) outcome = $"score {sc:F1} m, {o.CornersUnder}/{o.Corners} under the mark";
            else if (o.Primary is { } p)
            {
                outcome = $"{p.Measure} {p.Difference:+0.000;-0.000} ± {p.Noise:F3}{(p.Clear ? " clear" : "")} -> {o.Better(def) ?? "no difference"}";
                t.Directions.Add((s.Game, p.Difference, p.Clear, ExperimentMeasures.HigherIsBetter(p.Measure)));
            }
            else outcome = "no primary measure";
        }
        Console.WriteLine($"{s.Id,5} {s.Game,-28} {def.Slug,-18} {state,-36} {outcome}");
    }
}

Console.WriteLine();
foreach (var def in definitions)
{
    var t = totals[def.Slug];
    Console.WriteLine($"== {def.Slug}: {t.Sessions} sessions, corner/laps started in {t.Started}, done in {t.Done}");
    Console.WriteLine("   events: " + string.Join(", ", t.Events.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}")));
    foreach (var g in t.Directions.GroupBy(d => d.Game))
    {
        int bBetter = g.Count(d => d.HigherBetter ? d.Diff > 0 : d.Diff < 0), aBetter = g.Count(d => d.HigherBetter ? d.Diff < 0 : d.Diff > 0);
        Console.WriteLine($"   {g.Key}: {g.Count()} outcomes, {def.Variants.ElementAtOrDefault(1)} better {bBetter}, {def.Variants.ElementAtOrDefault(0)} better {aBetter}, " +
                          $"clear {g.Count(d => d.Clear)}, sign test p {ExperimentStats.SignTest(bBetter, aBetter):F3} (natural driving, not a proef)");
    }
}
return 0;

IEnumerable<(CoachSample Sample, int Lap)> Rows(int id)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"SELECT IFNULL(lap,0), IFNULL(lap_distance,-1), IFNULL(lap_time,-1), IFNULL(speed,0),
                        IFNULL(throttle,0), IFNULL(brake,0), IFNULL(steering,0), IFNULL(gear,0),
                        IFNULL(world_pos_x,0), IFNULL(world_pos_z,0), IFNULL(lap_invalidated,0), IFNULL(pit_mode,0),
                        IFNULL(terrain_fl,0), IFNULL(terrain_fr,0), IFNULL(terrain_rl,0), IFNULL(terrain_rr,0),
                        local_accel_x, local_accel_z
                        FROM telemetry WHERE session_id = $id ORDER BY id";
    cmd.Parameters.AddWithValue("$id", id);
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var terrain = new uint[4];
        for (int i = 0; i < 4; i++) terrain[i] = (uint)Math.Max(0, r.GetInt32(12 + i));
        float lat = r.IsDBNull(16) ? float.NaN : (float)r.GetDouble(16), lon = r.IsDBNull(17) ? float.NaN : (float)r.GetDouble(17);
        if (lat == 0f && lon == 0f) { lat = float.NaN; lon = float.NaN; }
        yield return (new CoachSample(
            (float)r.GetDouble(1), (float)r.GetDouble(2), (float)r.GetDouble(3),
            (float)r.GetDouble(4), (float)r.GetDouble(5), (float)r.GetDouble(6), r.GetInt32(7),
            (float)r.GetDouble(8), (float)r.GetDouble(9), r.GetInt32(10) != 0, r.GetInt32(11) != 0,
            OffTrack: TrackSurface.IsOff(terrain), Wide: TrackSurface.IsWide(terrain), LatAccel: lat, LonAccel: lon), r.GetInt32(0));
    }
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

sealed class Totals
{
    public int Sessions, Started, Done;
    public readonly Dictionary<ExperimentEventKind, int> Events = new();
    public readonly List<(string Game, float Diff, bool Clear, bool HigherBetter)> Directions = new();
}

/// <summary>Jack says nothing here: only the proef matters.</summary>
sealed class QuietOutput : ICornerCoachOutput
{
    public float Estimate(CoachMessage message) => 2f;
    public void Prepare(CoachMessage message) { }
    public void Say(CoachMessage message) { }
    public void Cue(CueWord word) { }
    public void CueWindow(bool active) { }
    public void MapReady(TrackCornerMap map) { }
    public void Log(string text) { }
}

/// <summary>The runner on made-up passes of a made-up track, as tools/grip-test does: no database, no game.</summary>
static class Checks
{
    public static int Run()
    {
        int failures = 0;
        void Check(string label, bool ok, string detail = "")
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {label}{(ok || detail.Length == 0 ? "" : "  (" + detail + ")")}");
            if (!ok) failures++;
        }

        // A 3 km lap with three braking corners: T1 slow, T2 the hardest braking, T3 before the longest straight.
        var map = new TrackCornerMap { TrackLength = 3000 };
        map.Turns.Add(new TrackTurn { Number = 1, SegmentStart = 200, Start = 300, Apex = 350, End = 400, MinSpeedKph = 60, Braked = true });
        map.Turns.Add(new TrackTurn { Number = 2, SegmentStart = 700, Start = 800, Apex = 850, End = 900, MinSpeedKph = 90, Braked = true });
        map.Turns.Add(new TrackTurn { Number = 3, SegmentStart = 1100, Start = 1200, Apex = 1250, End = 1300, MinSpeedKph = 110, Braked = true });
        var now = new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc);

        ExperimentDefinition Def(string slug, string detector, string corners, string[] variants, string[] measures, int min = 3) => new()
        {
            Slug = slug, Detector = detector, Corners = corners, Variants = variants, Measures = measures, MinPassesEach = min,
        };
        CornerRun Pass(int turn, int lap, float release = 0, float minKph = 80, float throttleAt = 0, float tech = 5f, float entry = 200) => new()
        {
            TurnNumber = turn, Lap = lap, Valid = true, BrakePoint = 300 + (turn - 1) * 500 - 100, PeakBrake = 1,
            TurnIn = 300 + (turn - 1) * 500, BrakeRelease = 300 + (turn - 1) * 500 + release, ApexPoint = 350 + (turn - 1) * 500,
            ThrottleOn = 350 + (turn - 1) * 500 + throttleAt, MinSpeed = minKph / 3.6f, EntrySpeed = entry / 3.6f,
            CornerTime = tech, ExitTime = 0,
        };

        // ── trail or straight, the hardest braking corner chosen after a lap ──
        var trail = new ExperimentRunner(Def("trail-or-straight", "brake_style", "one_heavy_braking", new[] { "straight", "trail" },
            new[] { "tech_time" }), startWithB: false, now);
        trail.OnRun(Pass(1, 1, entry: 150), true, map, now);
        trail.OnRun(Pass(2, 1, entry: 260), true, map, now);       // the most speed lost on the brakes
        trail.OnRun(Pass(3, 1, entry: 180), true, map, now);
        var chosen = trail.OnRun(Pass(1, 2), true, map, now);
        Check("the hardest braking corner is chosen after a lap", trail.Turn?.Number == 2 && chosen.Any(e => e.Kind == ExperimentEventKind.CornerChosen),
            $"T{trail.Turn?.Number}");
        Check("the first variant is the one drawn (A)", trail.Next == "straight");
        var e1 = trail.OnRun(Pass(2, 2, release: -5, tech: 5.2f), true, map, now);
        Check("a straight pass counts for straight, next is trail", e1.Single().Kind == ExperimentEventKind.Counted && trail.CountA == 1 && trail.Next == "trail");
        var e2 = trail.OnRun(Pass(2, 3, release: -2, tech: 5.2f), true, map, now);
        Check("asked trail, drove straight: counted for straight, trail asked again",
            e2.Single().Kind == ExperimentEventKind.CountedOther && trail.CountA == 2 && trail.Next == "trail");
        var e3 = trail.OnRun(Pass(2, 4, release: 5), true, map, now);
        Check("released 5 m past the turn-in is neither: trail again", e3.Single().Kind == ExperimentEventKind.Unclear && trail.Next == "trail");
        var e4 = trail.OnRun(Pass(2, 5, release: 20, tech: 5.0f), false, map, now);
        Check("a pass Jack did not count does not count", e4.Single().Kind == ExperimentEventKind.NotCounted && trail.CountB == 0);
        Check("a pass of another corner does nothing", trail.OnRun(Pass(1, 5, release: 20), true, map, now).Count == 0);
        float[] times = { 5.0f, 4.98f, 5.01f };
        for (int i = 0; i < 3; i++) trail.OnRun(Pass(2, 6 + i, release: 20, tech: times[i]), true, map, now);
        Check("the trail side is full: the rest is straight", trail.CountB == 3 && trail.Next == "straight", $"{trail.CountA}/{trail.CountB} next {trail.Next}");
        var last = trail.OnRun(Pass(2, 9, release: -5, tech: 5.21f), true, map, now);
        Check("done with three of each", trail.Done && last.Any(e => e.Kind == ExperimentEventKind.Done), $"{trail.CountA}/{trail.CountB}");
        var o = trail.Outcome!;
        Check("trail 0.2 s quicker with a spread of 0.01: clear, trail better",
            o.Primary is { Clear: true } p && p.Difference < -0.15f && o.Better(trail.Definition) == "trail", $"{o.Primary?.Difference:F3} ± {o.Primary?.Noise:F3}");
        Check("after the end nothing more happens", trail.OnRun(Pass(2, 10, release: 20), true, map, now).Count == 0);

        // ── apex speed: the slowest corner from the map, two usual passes first ──
        var apex = new ExperimentRunner(Def("apex-speed", "apex_speed", "one_slow", new[] { "normal", "faster" }, new[] { "tech_time" }, 2),
            startWithB: true, now);
        var c = apex.OnRun(Pass(3, 1), true, map, now);
        Check("the slowest corner is chosen from the map, usual passes first",
            apex.Turn?.Number == 1 && c.Single().Kind == ExperimentEventKind.CornerChosen && c[0].Next == null);
        apex.OnRun(Pass(1, 1, minKph: 60), true, map, now);
        var refDone = apex.OnRun(Pass(1, 2, minKph: 61), true, map, now);
        Check("after two usual passes: the usual is known and the drawn variant (B) is asked",
            refDone.Single().Kind == ExperimentEventKind.ReferenceDone && MathF.Abs(apex.Usual - 60.5f) < 0.01f && apex.Next == "faster");
        apex.OnRun(Pass(1, 3, minKph: 63), true, map, now);
        Check("2.5 km/h over the usual counts as faster", apex.CountB == 1 && apex.Next == "normal");
        apex.OnRun(Pass(1, 4, minKph: 59.5f), true, map, now);
        Check("1 km/h under the usual counts as the usual", apex.CountA == 1);
        var mid = apex.OnRun(Pass(1, 5, minKph: 62.2f), true, map, now);
        Check("1.7 km/h over is neither", mid.Single().Kind == ExperimentEventKind.Unclear);

        // ── throttle timing: before the longest straight ──
        var thr = new ExperimentRunner(Def("throttle-timing", "throttle_timing", "one_onto_straight", new[] { "late", "early" },
            new[] { "exit_speed", "tech_time" }, 2), startWithB: false, now);
        thr.OnRun(Pass(1, 1), true, map, now);
        Check("the corner before the longest straight is chosen", thr.Turn?.Number == 3, $"T{thr.Turn?.Number}");
        thr.OnRun(Pass(3, 1, throttleAt: 10), true, map, now);
        thr.OnRun(Pass(3, 2, throttleAt: 12), true, map, now);
        thr.OnRun(Pass(3, 3, throttleAt: 20), true, map, now);
        Check("9 m later than usual counts as late", thr.CountA == 1 && thr.Next == "early");
        thr.OnRun(Pass(3, 4, throttleAt: 3), true, map, now);
        Check("8 m earlier than usual counts as early", thr.CountB == 1);

        // ── the same brake point: every braking corner, lap by lap ──
        var score = new ExperimentRunner(Def("same-brake-point", "brake_point_spread", "braked", Array.Empty<string>(),
            new[] { "brake_point_spread" }, 5), startWithB: false, now);
        float[] spreadFor = { 0, 2, -1, 1, -2, 0 };
        for (int lap = 1; lap <= 6; lap++)
            for (int turn = 1; turn <= 3; turn++)
            {
                var pass = Pass(turn, lap);
                // brake points within a couple of metres in T1 and T2, all over the place in T3
                var shifted = new CornerRun
                {
                    TurnNumber = pass.TurnNumber, Lap = pass.Lap, Valid = true, PeakBrake = 1, EntrySpeed = pass.EntrySpeed,
                    BrakePoint = pass.BrakePoint + (turn == 3 ? spreadFor[lap - 1] * 12 : spreadFor[lap - 1]),
                    MinSpeed = pass.MinSpeed, ApexPoint = pass.ApexPoint, CornerTime = 5,
                };
                score.OnRun(shifted, true, map, now);
            }
        score.OnRun(Pass(1, 7), true, map, now);   // lap 6 completes when lap 7 starts
        Check("the score proef is done after its laps", score.Done && score.LapsDone == 5, $"{score.LapsDone}");
        Check("two of three corners under the mark: target met", score.Outcome is { TargetMet: true, CornersUnder: 2, Corners: 3 },
            $"{score.Outcome?.CornersUnder}/{score.Outcome?.Corners} {score.Outcome?.Score:F1}");

        // ── a provisional map is waited for ──
        var wait = new ExperimentRunner(Def("trail-or-straight", "brake_style", "one_slow", new[] { "straight", "trail" }, new[] { "tech_time" }), false, now);
        var provisional = new TrackCornerMap { TrackLength = 3000, Provisional = true };
        provisional.Turns.AddRange(map.Turns);
        Check("nothing happens on a provisional map", wait.OnRun(Pass(1, 1), true, provisional, now).Count == 0 && wait.Turn == null);

        // ── the definition from the server ──
        var json = JsonDocument.Parse("""{"slug":"apex-speed","kind":"technique","detector":"apex_speed","corners":"one_slow","variants":["normal","faster"],"measures":["tech_time","exit_speed"],"min_passes_each":8}""").RootElement;
        var parsed = ExperimentDefinition.FromJson(json);
        Check("a definition from the server reads back", parsed.CanRun && parsed.MinPassesEach == 8 && parsed.Variants[1] == "faster");
        var week = ExperimentWeek.FromJson(JsonDocument.Parse("""{"week_start":"2026-10-26","starts_at":"2026-10-26T00:00:00Z","ends_at":"2026-11-02T00:00:00Z","experiment":{"slug":"x","detector":"brake_style","variants":["straight","trail"]},"texts":{"title":"T","a_label":"Brake straight"}}""").RootElement)!;
        Check("a week reads back with its labels", week.Label("straight") == "Brake straight" && week.Label("trail") == "trail"
            && week.IsOn(new DateTime(2026, 11, 1, 23, 0, 0, DateTimeKind.Utc)) && !week.IsOn(new DateTime(2026, 11, 2, 0, 0, 1, DateTimeKind.Utc)));

        Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) failed.");
        return failures == 0 ? 0 : 1;
    }
}
