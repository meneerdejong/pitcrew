// Fase 0 of the proef van de week (Docs/PROEF-VAN-DE-WEEK.md): plays recorded sessions as if they were proeven, to see
// whether the variants can be told apart from the telemetry, how much a measure varies from pass to pass, how many passes a
// proef needs, and how often a comparison calls a difference where nothing changed.
//
//   ExperimentSim [--db path] [--defs path] [--game text] [--session id] [--min-laps 5] [--max-sessions N] [--check]
//
//   --db      a telemetry.db (default: the owner's profile); a copy of other players' sessions works the same way
//   --defs    the proef definitions (default: ..\Docs\experiments\season-1.json next to the App folder)
//   --check   only the arithmetic, on made-up numbers (no database)
//
// What it measures, per game:
//   - per corner proef (trail-or-straight, apex-speed, throttle-timing): passes per variant, the pass-to-pass spread of each
//     measure, passes needed for a given difference, and the difference itself where a session had both variants;
//   - same-brake-point: the spread of the brake point per corner;
//   - per lap proef (cold-tyres, brake-bias): the same, with the variant from the lap (laps since the pits, brake bias);
//   - A/A: two halves of a session where nothing was changed, alternating laps (A B A B) and blocks (first half, second
//     half), to count false alarms. Blocks also carry learning, fuel and rubber, which alternating laps cancel out.
//   - Carlo's stint comparison (GripEnvelope.Compare) on the same kind of A/A splits: false alarms, what the grip moves
//     between two parts of a session by itself (the floor GripEnvelope.StintFloor stands for), and how often a real shift
//     put into one band is still named.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Experiments;
using PitCrewSharp.Core.Setup;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string Opt(string name, string fallback = "") =>
    args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() is { } v && !v.StartsWith("--") ? v : fallback;

if (args.Contains("--check")) return Checks.Run();

string db = Opt("--db", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "PitCrew", "Users", "André de Jong", "Data", "telemetry.db"));
string defsPath = Opt("--defs", Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "..", "Docs", "experiments", "season-1.json")));
string gameFilter = Opt("--game");
int minLaps = int.Parse(Opt("--min-laps", "5"));
int maxSessions = int.Parse(Opt("--max-sessions", "100000"));
int onlySession = int.Parse(Opt("--session", "0"));

if (!File.Exists(defsPath)) { Console.WriteLine($"definitions not found: {defsPath} (use --defs)"); return 1; }
var defs = JsonDocument.Parse(File.ReadAllText(defsPath)).RootElement.GetProperty("experiments").EnumerateArray()
    .Select(e => (Slug: e.GetProperty("slug").GetString()!, Detector: e.GetProperty("detector").GetString()!))
    .ToList();
Console.WriteLine($"Definitions: {defsPath} ({defs.Count} proeven: {string.Join(", ", defs.Select(d => d.Slug))})");

using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
conn.Open();

var sessions = new List<(int Id, string Game, string Track, string Variation, string Car, float Length)>();
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = @"WITH l AS (SELECT session_id, COUNT(*) n FROM lap_times WHERE valid = 1 AND lap_time > 0 GROUP BY session_id)
                        SELECT s.id, IFNULL(s.game_name,''), IFNULL(s.track,''), IFNULL(s.track_variation,''), IFNULL(s.car,''),
                               IFNULL(s.track_length,0)
                        FROM sessions s JOIN l ON l.session_id = s.id WHERE l.n >= $min ORDER BY s.id";
    cmd.Parameters.AddWithValue("$min", minLaps);
    using var r = cmd.ExecuteReader();
    while (r.Read())
        sessions.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), (float)r.GetDouble(5)));
}
sessions = sessions
    .Where(s => onlySession == 0 || s.Id == onlySession)
    .Where(s => Report.IsCircuit(s.Game))
    .Where(s => gameFilter.Length == 0 || s.Game.Contains(gameFilter, StringComparison.OrdinalIgnoreCase))
    .Take(maxSessions).ToList();
Console.WriteLine($"Database: {db}\nSessions with at least {minLaps} valid laps on a circuit: {sessions.Count}");

var report = new Report();
int done = 0;
foreach (var s in sessions)
{
    if (s.Length < 500) continue;
    var session = LoadSession(s.Id, s.Length);
    if (session == null) continue;
    report.Add(s.Game, s.Id, session);
    if (++done % 25 == 0) Console.WriteLine($"  {done} sessions ...");
}
report.Print();
return 0;

SessionData? LoadSession(int id, float length)
{
    var trace = new SessionTrace(length);
    var laps = new Dictionary<int, LapInfo>();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"SELECT IFNULL(lap_distance,-1), IFNULL(lap_time,-1), IFNULL(speed,0), IFNULL(throttle,0), IFNULL(brake,0),
                        IFNULL(steering,0), IFNULL(gear,0), IFNULL(world_pos_x,0), IFNULL(world_pos_z,0), IFNULL(lap_invalidated,0),
                        IFNULL(pit_mode,0), IFNULL(terrain_fl,0), IFNULL(terrain_fr,0), IFNULL(terrain_rl,0), IFNULL(terrain_rr,0),
                        local_accel_x, local_accel_z, IFNULL(brake_bias,0),
                        IFNULL(tyre_pressure_fl,0) + IFNULL(tyre_pressure_fr,0) + IFNULL(tyre_pressure_rl,0) + IFNULL(tyre_pressure_rr,0)
                        FROM telemetry WHERE session_id = $id ORDER BY id";
    cmd.Parameters.AddWithValue("$id", id);
    using var r = cmd.ExecuteReader();
    int rows = 0;
    bool accel = false;
    while (r.Read())
    {
        rows++;
        var terrain = new uint[4];
        for (int i = 0; i < 4; i++) terrain[i] = (uint)Math.Max(0, r.GetInt32(11 + i));
        float lat = r.IsDBNull(15) ? float.NaN : (float)r.GetDouble(15);
        float lon = r.IsDBNull(16) ? float.NaN : (float)r.GetDouble(16);
        if (lat == 0f && lon == 0f) { lat = float.NaN; lon = float.NaN; }
        accel |= !float.IsNaN(lat);
        var sample = new CoachSample(
            (float)r.GetDouble(0), (float)r.GetDouble(1), (float)r.GetDouble(2), (float)r.GetDouble(3), (float)r.GetDouble(4),
            (float)r.GetDouble(5), r.GetInt32(6), (float)r.GetDouble(7), (float)r.GetDouble(8), r.GetInt32(9) != 0,
            r.GetInt32(10) != 0, OffTrack: TrackSurface.IsOff(terrain), Wide: TrackSurface.IsWide(terrain),
            LatAccel: lat, LonAccel: lon);
        trace.Add(sample);
        int lapIndex = trace.LapIndex;
        if (!laps.TryGetValue(lapIndex, out var info)) laps[lapIndex] = info = new LapInfo();
        if (sample.InPit) info.InPit = true;
        if (sample.Speed > 10f)
        {
            float bias = (float)r.GetDouble(17);
            if (bias > 0.05f && bias < 0.95f) info.Bias.Add(bias);
            float pressure = (float)r.GetDouble(18) / 4f;
            if (pressure > 0) info.Pressure.Add(pressure);
            info.Grip.Add(sample);
        }
    }
    if (rows < 500) return null;

    var fastest = CoachReplay.FastestCleanLap(trace);
    if (fastest == null) return null;
    var map = TrackCornerMap.Build(fastest.Value.Window, length);
    if (map == null || map.Turns.Count < 3) return null;
    var runs = CoachReplay.MeasureAll(trace, map, "proef")
        .Where(x => x.Valid && !x.InTraffic && !x.Towed && x.InvalidReason == null).ToList();

    // Laps since the pits: the first lap after one with a pit flag is 1. Without a pit flag before it, unknown (0).
    int since = 0;
    foreach (var lap in laps.Keys.OrderBy(k => k))
    {
        if (laps[lap].InPit) since = 0;
        else if (since > 0 || laps.ContainsKey(lap - 1) && laps[lap - 1].InPit) since++;
        laps[lap].SincePits = laps[lap].InPit ? 0 : since;
    }
    return new SessionData(map, runs, laps, accel);
}

sealed class LapInfo
{
    public bool InPit;
    public int SincePits;
    public readonly List<float> Bias = new();
    public readonly List<float> Pressure = new();
    public readonly List<CoachSample> Grip = new();
    public float MedianBias => ExperimentStats.Median(Bias);
}

sealed record SessionData(TrackCornerMap Map, List<CornerRun> Runs, Dictionary<int, LapInfo> Laps, bool HasAccel);

/// <summary>Everything measured, per game, and the printout.</summary>
sealed class Report
{
    public static bool IsCircuit(string game) =>
        game.Length > 0 && !game.Contains("Rally", StringComparison.OrdinalIgnoreCase) && !game.Contains("BeamNG", StringComparison.OrdinalIgnoreCase);

    // Per game, per proef and measure: per-turn spreads, per-session pooled effects, pass counts.
    private sealed class Stat
    {
        public readonly List<float> Spreads = new();
        public readonly List<VariantEffect> Sessions = new();
        public int PassesA, PassesB, PassesNone, SessionsBoth;
    }

    private readonly SortedDictionary<string, Dictionary<string, Stat>> _games = new();
    private readonly Dictionary<string, List<float>> _brakeSpread = new();
    private readonly Dictionary<string, (int Sessions, int Accel)> _counts = new();
    private readonly Dictionary<string, GripAA> _aaGrip = new();

    private Stat Get(string game, string key)
    {
        if (!_games.TryGetValue(game, out var g)) _games[game] = g = new();
        if (!g.TryGetValue(key, out var s)) g[key] = s = new();
        return s;
    }

    public void Add(string game, int id, SessionData d)
    {
        var c = _counts.GetValueOrDefault(game);
        _counts[game] = (c.Sessions + 1, c.Accel + (d.HasAccel ? 1 : 0));
        var map = d.Map;
        var byTurn = d.Runs.GroupBy(r => r.TurnNumber).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Lap).ToList());

        // same-brake-point: the spread of the brake point per corner (passes in lap order, at most eight)
        foreach (var passes in byTurn.Values)
            if (SkillLadder.BrakePointSpread(passes, map) is float spread)
                (_brakeSpread.TryGetValue(game, out var l) ? l : _brakeSpread[game] = new()).Add(spread);

        // The corner proeven: variant per pass against what the driver usually does in that corner.
        CornerProef(game, "trail-or-straight", byTurn, (r, passes) => ExperimentVariants.BrakeStyle(r, map),
            ExperimentVariants.Straight, ExperimentVariants.Trail, new[] { "tech_time", "min_speed", "transition_grip" });
        CornerProef(game, "apex-speed", byTurn, (r, passes) =>
            r.Braked ? ExperimentVariants.ApexSpeed(r, ExperimentStats.Median(passes.Select(p => p.MinSpeedKph).ToList())) : null,
            ExperimentVariants.Normal, ExperimentVariants.Faster, new[] { "tech_time", "exit_speed", "min_speed" });
        CornerProef(game, "throttle-timing", byTurn, (r, passes) =>
        {
            if (!r.Braked) return null;
            var usual = passes.Select(p => ExperimentVariants.ThrottleFromApex(p, map)).OfType<float>().ToList();
            return usual.Count < 3 ? null : ExperimentVariants.ThrottleTiming(r, map, ExperimentStats.Median(usual));
        }, ExperimentVariants.Late, ExperimentVariants.Early, new[] { "exit_speed", "tech_time" });

        // The lap proeven: variant per lap.
        CornerProef(game, "cold-tyres", byTurn, (r, _) =>
            d.Laps.TryGetValue(r.Lap, out var lap) ? ExperimentVariants.TyreWarmth(lap.SincePits) : null,
            ExperimentVariants.Warm, ExperimentVariants.Cold, new[] { "tech_time", "apex_grip", "peak_decel" });
        var biases = d.Laps.Values.Select(l => l.MedianBias).Where(b => b > 0).Select(b => MathF.Round(b, 3)).ToList();
        if (biases.Count > 0)
        {
            float baseBias = biases.GroupBy(b => b).OrderByDescending(g => g.Count()).First().Key;
            string? Bias(CornerRun r) =>
                r.Braked && d.Laps.TryGetValue(r.Lap, out var lap) ? ExperimentVariants.BrakeBias(lap.MedianBias, baseBias) : null;
            CornerProef(game, "brake-bias forward", byTurn, (r, _) => Bias(r),
                ExperimentVariants.Base, ExperimentVariants.Forward, new[] { "peak_decel", "tech_time", "min_speed" });
            CornerProef(game, "brake-bias rearward", byTurn, (r, _) => Bias(r),
                ExperimentVariants.Base, ExperimentVariants.Rearward, new[] { "peak_decel", "tech_time", "min_speed" });
        }

        // A/A: nothing changed. Alternating laps (odd against even) and blocks (first half of the laps against the second).
        var lapsWithRuns = d.Runs.Select(r => r.Lap).Distinct().OrderBy(l => l).ToList();
        if (lapsWithRuns.Count >= 6)
        {
            int half = lapsWithRuns[lapsWithRuns.Count / 2];
            CornerProef(game, "A/A alternate", byTurn, (r, _) => r.Lap % 2 == 0 ? "a" : "b", "a", "b",
                new[] { "tech_time", "min_speed", "exit_speed", "apex_grip" });
            CornerProef(game, "A/A blocks", byTurn, (r, _) => r.Lap < half ? "a" : "b", "a", "b",
                new[] { "tech_time", "min_speed", "exit_speed", "apex_grip" });

            // The same per corner on its own (a proef on one corner) and per lap (the lap as the unit: the corners of one
            // lap are not independent, a good lap is good everywhere).
            // aba: the middle third against the first and last thirds together, as a setup proef with a pit stop either side.
            // aba warm: the same without the warm-up, the first two laps of the session and of each stint after the pits.
            int third = lapsWithRuns[lapsWithRuns.Count / 3], twoThirds = lapsWithRuns[lapsWithRuns.Count * 2 / 3];
            bool Warmup(int l) => lapsWithRuns.IndexOf(l) < 2 || d.Laps.TryGetValue(l, out var li) && li.SincePits is 1 or 2;
            foreach (var (design, split) in new (string, Func<int, bool?>)[]
                     { ("alternate", l => l % 2 == 0), ("blocks", l => l < half), ("aba", l => l < third || l >= twoThirds),
                       ("aba warm", l => Warmup(l) ? null : l < third || l >= twoThirds) })
            {
                foreach (var m in new[] { "tech_time", "min_speed", "exit_speed" })
                {
                    var one = Get(game, $"A/A one corner {design}|{m}");
                    foreach (var passes in byTurn.Values)
                    {
                        var va = passes.Where(r => split(r.Lap) == true).Select(r => ExperimentMeasures.Value(m, r)).Where(float.IsFinite).ToList();
                        var vb = passes.Where(r => split(r.Lap) == false).Select(r => ExperimentMeasures.Value(m, r)).Where(float.IsFinite).ToList();
                        if (ExperimentStats.Compare(va, vb) is { } e) { one.Sessions.Add(e); one.SessionsBoth++; }
                    }
                }
                // Per lap: the sum of the technique time over the corners every counted lap has.
                var complete = byTurn.Where(t => t.Value.Count >= lapsWithRuns.Count * 0.8).Select(t => t.Key).ToHashSet();
                var lapSums = d.Runs.Where(r => complete.Contains(r.TurnNumber)).GroupBy(r => r.Lap)
                    .Where(g => g.Count() == complete.Count).ToDictionary(g => g.Key, g => g.Sum(r => r.TechTime));
                var la = lapSums.Where(x => split(x.Key) == true).Select(x => x.Value).ToList();
                var lb = lapSums.Where(x => split(x.Key) == false).Select(x => x.Value).ToList();
                if (complete.Count >= 3 && ExperimentStats.Compare(la, lb) is { } le)
                {
                    var st = Get(game, $"A/A lap {design}|tech_time");
                    st.Sessions.Add(le);
                    st.SessionsBoth++;
                    if (la.Count >= 4) st.Spreads.Add(ExperimentStats.Spread(la));
                }

                // A proef on the three hardest braking corners: their technique time summed per lap (the lap as the unit).
                var three = complete.Where(t => byTurn[t].Count(r => r.Braked) >= byTurn[t].Count * 0.8)
                    .OrderByDescending(t => ExperimentStats.Median(byTurn[t].Select(r => r.EntrySpeed - r.MinSpeed).ToList()))
                    .Take(3).ToHashSet();
                if (three.Count == 3)
                {
                    var sums = d.Runs.Where(r => three.Contains(r.TurnNumber)).GroupBy(r => r.Lap)
                        .Where(g => g.Count() == 3).ToDictionary(g => g.Key, g => g.Sum(r => r.TechTime));
                    var ta = sums.Where(x => split(x.Key) == true).Select(x => x.Value).ToList();
                    var tb = sums.Where(x => split(x.Key) == false).Select(x => x.Value).ToList();
                    if (ExperimentStats.Compare(ta, tb) is { } te)
                    {
                        var st = Get(game, $"A/A three corners {design}|tech_time");
                        st.Sessions.Add(te);
                        st.SessionsBoth++;
                        if (ta.Count >= 4) st.Spreads.Add(ExperimentStats.Spread(ta));
                    }
                }
            }

            // Carlo's stint comparison (GripEnvelope.Compare) on two parts of a session where nothing on the car changed.
            if (d.HasAccel)
            {
                var used = lapsWithRuns.Where(l => d.Laps.TryGetValue(l, out var li) && !li.InPit).ToList();
                // The laps of the later part, as Carlo judges it: on the track after 6 laps, in the box after 4 or more.
                var later = used.Where(l => l >= half).ToList();
                var grip = _aaGrip.TryGetValue(game, out var g) ? g : _aaGrip[game] = new GripAA();
                foreach (var (design, before, after) in new (string, Func<int, bool>, Func<int, bool>)[]
                         {
                             ("halves", l => l < half, l => l >= half),
                             ("aba", l => l < third || l >= twoThirds, l => l >= third && l < twoThirds),
                             ("aba without warm-up", l => !Warmup(l) && (l < third || l >= twoThirds), l => !Warmup(l) && l >= third && l < twoThirds),
                             ("half, next 4 laps", l => l < half, l => later.IndexOf(l) is >= 0 and < 4),
                             ("half, next 6 laps", l => l < half, l => later.Count >= 6 && later.IndexOf(l) is >= 0 and < 6),
                         })
                {
                    var a = GripOf(d, used, before);
                    var b = GripOf(d, used, after);
                    grip.Count(design, a, b);
                    if (design is not ("halves" or "aba")) continue;
                    grip.Measure(a, b);
                    // A real shift in one band of the later part, on top of what the session did by itself: is it still found?
                    foreach (var band in Enum.GetValues<GripBand>())
                        foreach (float pct in GripAA.Shifts)
                            grip.Power(band, pct, a, GripOf(d, used, after, band, 1 + pct / 100f));
                }
            }
        }
    }

    /// <summary>The grip over the laps <paramref name="pick"/> takes; <paramref name="factor"/> on one band, a made-up shift.</summary>
    private static GripEnvelope GripOf(SessionData d, List<int> laps, Func<int, bool> pick, GripBand? band = null, float factor = 1f)
    {
        var env = new GripEnvelope();
        foreach (var lap in laps.Where(pick))
            foreach (var s in d.Laps[lap].Grip)
            {
                float lat = s.LatAccel, lon = s.LonAccel;
                if (band == GripBand.Braking) lon *= factor;
                else if (band is { } b && GripEnvelope.CorneringBand(s.Speed) == b) lat *= factor;
                env.Add(lap, s.Speed, lat, lon, s.Brake);
            }
        // Close the last lap with a lap number no lap has.
        env.Add(int.MaxValue, 0, float.NaN, float.NaN, 0);
        return env;
    }

    /// <summary>Carlo's stint comparison where nothing changed, per game: false alarms, the stint floor, and what it still finds.</summary>
    private sealed class GripAA
    {
        public static readonly float[] Shifts = { 5f, -5f, 8f, -8f };
        private static readonly GripBand[] Corners = { GripBand.Slow, GripBand.Medium, GripBand.Fast };
        public readonly Dictionary<string, int[]> Designs = new();   // compared, clear (all bands), clear (corners only), more grip later
        public readonly Dictionary<GripBand, (List<float> Diff, List<float> LapNoise)> Diffs =
            Enum.GetValues<GripBand>().ToDictionary(b => b, _ => (new List<float>(), new List<float>()));
        public readonly Dictionary<(GripBand, int), int[]> Found = new();   // (band, |shift|): tried, named with the right sign

        public void Count(string design, GripEnvelope a, GripEnvelope b)
        {
            var all = GripEnvelope.Compare(a, b, out float unclear);
            if (float.IsNaN(unclear)) return;
            var corners = GripEnvelope.Compare(a, b, out _, Corners);
            var n = Designs.TryGetValue(design, out var x) ? x : Designs[design] = new int[4];
            n[0]++;
            if (all.Count > 0) n[1]++;
            if (corners.Count > 0) n[2]++;
            if (all.Count > 0 && all[0].Percent > 0) n[3]++;
        }

        public void Measure(GripEnvelope a, GripEnvelope b)
        {
            foreach (var band in Enum.GetValues<GripBand>())
                if (GripEnvelope.Difference(a, b, band, out float lapNoise) is var diff && !float.IsNaN(diff))
                {
                    Diffs[band].Diff.Add(diff);
                    Diffs[band].LapNoise.Add(lapNoise);
                }
        }

        public void Power(GripBand band, float pct, GripEnvelope a, GripEnvelope b)
        {
            if (float.IsNaN(GripEnvelope.Difference(a, b, band, out _))) return;
            var bands = band == GripBand.Braking ? Enum.GetValues<GripBand>() : Corners;
            var key = (band, (int)MathF.Abs(pct));
            var n = Found.TryGetValue(key, out var x) ? x : Found[key] = new int[2];
            n[0]++;
            if (GripEnvelope.Compare(a, b, out _, bands).Any(s => s.Band == band && s.Percent > 0 == pct > 0)) n[1]++;
        }

        /// <summary>
        /// What stints change by themselves (percent): the spread of the differences where nothing changed (the median
        /// distance from zero x 1.48, so a few odd sessions do not decide it) less the lap-to-lap noise in them.
        /// </summary>
        public (float Floor, int Count) Floor(GripBand band)
        {
            var (diff, lapNoise) = Diffs[band];
            if (diff.Count < 5) return (float.NaN, diff.Count);
            float spread = 1.4826f * ExperimentStats.Median(diff.Select(MathF.Abs).ToList());
            float lap = ExperimentStats.Median(lapNoise.Select(x => x * x).ToList());
            return (MathF.Sqrt(MathF.Max(0f, spread * spread - lap)), diff.Count);
        }
    }

    private void CornerProef(string game, string proef, Dictionary<int, List<CornerRun>> byTurn,
        Func<CornerRun, List<CornerRun>, string?> variant, string a, string b, string[] measures)
    {
        var perMeasure = measures.ToDictionary(m => m, _ => new List<VariantEffect>());
        foreach (var passes in byTurn.Values)
        {
            var groups = passes.Select(p => (Run: p, Variant: variant(p, passes))).ToList();
            var ga = groups.Where(x => x.Variant == a).Select(x => x.Run).ToList();
            var gb = groups.Where(x => x.Variant == b).Select(x => x.Run).ToList();
            var first = Get(game, $"{proef}|{measures[0]}");
            first.PassesA += ga.Count;
            first.PassesB += gb.Count;
            first.PassesNone += groups.Count - ga.Count - gb.Count;
            foreach (var m in measures)
            {
                var va = ga.Select(r => ExperimentMeasures.Value(m, r)).Where(float.IsFinite).ToList();
                var vb = gb.Select(r => ExperimentMeasures.Value(m, r)).Where(float.IsFinite).ToList();
                // The pass-to-pass spread within one variant (the driver doing the same thing): the noise of a proef.
                var same = va.Count >= vb.Count ? va : vb;
                if (same.Count >= 4) Get(game, $"{proef}|{m}").Spreads.Add(ExperimentStats.Spread(same));
                if (ExperimentStats.Compare(va, vb) is { } e) perMeasure[m].Add(e);
            }
        }
        foreach (var m in measures)
            if (ExperimentStats.Pool(perMeasure[m]) is { } pooled)
            {
                var st = Get(game, $"{proef}|{m}");
                st.Sessions.Add(pooled);
                st.SessionsBoth++;
            }
    }

    // A difference worth finding, per measure: the size a proef should be able to see.
    private static float Target(string measure) => measure switch
    {
        "tech_time" or "corner_time" => 0.05f,
        "min_speed" or "exit_speed" or "entry_speed" => 2f,
        _ => 0.3f,   // m/s², about 2-3% of a car's grip
    };

    public void Print()
    {
        Console.WriteLine();
        foreach (var (game, (n, accel)) in _counts.OrderByDescending(x => x.Value.Sessions))
            Console.WriteLine($"{game}: {n} sessions, {accel} with the car's accelerations");

        Console.WriteLine("\n== same-brake-point: spread of the brake point per corner (m, standard deviation over at most 8 passes)");
        foreach (var (game, spreads) in _brakeSpread.OrderBy(x => x.Key))
        {
            var s = spreads.OrderBy(x => x).ToList();
            float P(float q) => s[(int)Math.Min(s.Count - 1, q * s.Count)];
            Console.WriteLine($"  {game,-28} corners {s.Count,5}  p25 {P(0.25f),5:F1}  median {P(0.5f),5:F1}  p75 {P(0.75f),5:F1}  under 5 m {s.Count(x => x < 5f) * 100 / s.Count,3}%");
        }

        foreach (var (game, stats) in _games)
        {
            Console.WriteLine($"\n== {game}");
            Console.WriteLine($"  {"proef | measure",-36} {"passes A/B/-",-18} {"spread",8} {"target",7} {"need",5}  {"sessions",8} {"clear",9} {"median",8}  sign p");
            foreach (var (key, st) in stats.OrderBy(x => x.Key))
            {
                var parts = key.Split('|');
                string m = parts[1];
                float spread = st.Spreads.Count > 0 ? ExperimentStats.Median(st.Spreads) : float.NaN;
                int need = float.IsNaN(spread) ? 0 : ExperimentStats.PassesNeeded(spread, Target(m));
                int up = st.Sessions.Count(e => e.Clear && e.Difference > 0), down = st.Sessions.Count(e => e.Clear && e.Difference < 0);
                float med = st.Sessions.Count > 0 ? ExperimentStats.Median(st.Sessions.Select(e => e.Difference).ToList()) : float.NaN;
                string passes = st.PassesA + st.PassesB + st.PassesNone > 0 ? $"{st.PassesA}/{st.PassesB}/{st.PassesNone}" : "";
                Console.WriteLine($"  {key.Replace("|", " | "),-36} {passes,-18} {spread,8:F3} {Target(m),7:F2} {(need == int.MaxValue ? "-" : need.ToString()),5}  "
                    + $"{st.SessionsBoth,8} {up,4}+{down,-4} {med,8:F3}  {ExperimentStats.SignTest(up, down):F3}  {ExperimentMeasures.Unit(m)}");
            }
        }

        Console.WriteLine("\n== A/A with Carlo's stint comparison (GripEnvelope.Compare): two parts of a session, nothing changed on the car");
        Console.WriteLine($"  {"",-28} {"design",-20} {"compared",8} {"clear",11} {"corners only",13} {"more grip later",15}");
        foreach (var (game, aa) in _aaGrip.OrderBy(x => x.Key))
        {
            bool firstLine = true;
            foreach (var (design, n) in aa.Designs)
            {
                string Pct(int k) => $"{n[k]} ({(n[0] > 0 ? n[k] * 100f / n[0] : 0):F0}%)";
                Console.WriteLine($"  {(firstLine ? game : ""),-28} {design,-20} {n[0],8} {Pct(1),11} {Pct(2),13} {n[3],15}");
                firstLine = false;
            }
            if (firstLine) continue;
            Console.WriteLine($"  {"",-28} stint floor (halves + aba): " + string.Join(", ", Enum.GetValues<GripBand>().Select(b =>
                aa.Floor(b) is var (f, c) && !float.IsNaN(f) ? $"{b} {f:F1}% ({c})" : $"{b} - ({c})"))
                + "; in use " + string.Join("/", Enum.GetValues<GripBand>().Select(b => GripEnvelope.StintFloor(b).ToString("0.#"))) + "%");
            foreach (int size in GripAA.Shifts.Select(x => (int)MathF.Abs(x)).Distinct())
                Console.WriteLine($"  {"",-28} a real {size}% in one band, named: " + string.Join(", ", Enum.GetValues<GripBand>().Select(b =>
                    aa.Found.TryGetValue((b, size), out var x) && x[0] > 0 ? $"{b} {x[1] * 100f / x[0]:F0}% ({x[0]})" : $"{b} -")));
        }
        Console.WriteLine("  clear: a shift named in any band; corners only: without braking, as Carlo compares unless his advice touched the"
            + "\n  brakes. aba: the middle third against the outer thirds; without warm-up: not the first two laps of the session and of"
            + "\n  each stint. half, next N laps: the first half against the N laps after it, as Carlo judges a stint (box 4, track 6)."
            + "\n  stint floor: what the grip moves between the parts by itself beyond the lap-to-lap noise"
            + "\n  (n splits). in use: GripEnvelope.StintFloor, slow/medium/fast/braking."
            + "\n  a real N%: that shift put into one band of the later part (halves + aba, up and down), named with the right sign.");

        Console.WriteLine("\nspread: the median over corners of the pass-to-pass standard deviation within one variant."
            + "\ntarget: the difference a proef should see; need: passes per variant for that difference to be clear (2x its noise)."
            + "\nclear: sessions where the pooled difference (B minus A over the corners) was at least twice its noise, up+down."
            + "\nsign p: two-sided sign test over those sessions. For A/A rows every 'clear' is a false alarm."
            + "\nA/A one corner: each corner on its own, so 'sessions' counts corners. A/A lap: the lap's summed technique time"
            + "\nover the corners every lap has, one value per lap (spread: of that sum).");
    }
}

/// <summary>The arithmetic on made-up numbers, as tools/grip-test does it: no database, no game.</summary>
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

        Check("median of 1..5 is 3", ExperimentStats.Median(new List<float> { 5, 1, 3, 2, 4 }) == 3f);
        Check("median of an even count is the middle pair's mean", ExperimentStats.Median(new List<float> { 1, 2, 3, 4 }) == 2.5f);
        float sd = ExperimentStats.Spread(new List<float> { 10, 11, 9, 10, 12, 8, 10 });
        Check("spread is the median distance x 1.4826", MathF.Abs(sd - 1.4826f) < 1e-4f, sd.ToString("F4"));
        Check("one outlier hardly moves the spread",
            MathF.Abs(ExperimentStats.Spread(new List<float> { 10, 11, 9, 10, 12, 8, 60 }) - sd) < 0.01f);

        // Two variants 0.1 s apart with a spread of 0.05 s, ten passes each: clear. With 0.01 s apart: not clear.
        var rng = new Random(7);
        List<float> Passes(float mean, float spread, int n) =>
            Enumerable.Range(0, n).Select(_ => mean + spread * (float)Gauss(rng)).ToList();
        var big = ExperimentStats.Compare(Passes(10f, 0.05f, 10), Passes(10.1f, 0.05f, 10))!.Value;
        Check("0.1 s apart, spread 0.05 s, 10 passes each: clear", big.Clear && big.Difference > 0.05f, $"{big.Difference:F3} ± {big.Noise:F3}");
        var small = ExperimentStats.Compare(Passes(10f, 0.05f, 10), Passes(10.01f, 0.05f, 10))!.Value;
        Check("0.01 s apart: not clear", !small.Clear, $"{small.Difference:F3} ± {small.Noise:F3}");
        Check("fewer than three passes: no comparison", ExperimentStats.Compare(new List<float> { 1, 2 }, new List<float> { 1, 2, 3 }) == null);
        Check("the same value every pass: no noise, never clear",
            ExperimentStats.Compare(new List<float> { 1, 1, 1 }, new List<float> { 2, 2, 2 }) is { Clear: false });

        // Passes needed: spread 0.1, difference 0.1 -> 2 * (2 * w(n) * 1.2533)^2 with w(16) = 1.094 -> 15.03 -> 16.
        // Half the difference: w(54) = 1.028 -> 53.1 -> 54 (a bit under four times, as the widening shrinks).
        Check("passes needed for a difference as big as the spread is 16", ExperimentStats.PassesNeeded(0.1f, 0.1f) == 16,
            ExperimentStats.PassesNeeded(0.1f, 0.1f).ToString());
        Check("half the difference takes 54", ExperimentStats.PassesNeeded(0.1f, 0.05f) == 54,
            ExperimentStats.PassesNeeded(0.1f, 0.05f).ToString());

        // The rule holds on made-up passes: with that many passes a real difference of that size is clear about half the
        // time or more, and with no difference a false alarm comes about one time in twenty, also with few passes.
        foreach (int count in new[] { 6, ExperimentStats.PassesNeeded(0.05f, 0.05f) })
        {
            int hits = 0, alarms = 0;
            for (int i = 0; i < 1000; i++)
            {
                if (ExperimentStats.Compare(Passes(5f, 0.05f, count), Passes(5.05f, 0.05f, count))!.Value.Clear) hits++;
                if (ExperimentStats.Compare(Passes(5f, 0.05f, count), Passes(5f, 0.05f, count))!.Value.Clear) alarms++;
            }
            if (count > 6) Check($"{count} passes each: a difference of one spread is clear about half the time or more", hits >= 400, $"{hits}/1000");
            Check($"{count} passes each, no difference: false alarms at most 7%", alarms <= 70, $"{alarms}/1000");
        }

        // Pooling: two corners with the same difference, one noisy, give that difference with less noise than either.
        var pooled = ExperimentStats.Pool(new[] { new VariantEffect(0.1f, 0.05f, 5, 5), new VariantEffect(0.1f, 0.2f, 5, 5) })!.Value;
        Check("pooled: same difference, less noise than the quieter corner", MathF.Abs(pooled.Difference - 0.1f) < 1e-4f && pooled.Noise < 0.05f,
            $"{pooled.Difference:F3} ± {pooled.Noise:F3}");

        // The sign test: 6 of 6 the same way is p 0.031, 5 of 6 is not; 9 of 10 is p 0.021, 8 of 10 is not.
        Check("sign test 6 of 6: p < 0.05", ExperimentStats.SignTest(6, 0) < 0.05, ExperimentStats.SignTest(6, 0).ToString("F3"));
        Check("sign test 5 of 6: p >= 0.05", ExperimentStats.SignTest(5, 1) >= 0.05, ExperimentStats.SignTest(5, 1).ToString("F3"));
        Check("sign test 9 of 10: p < 0.05", ExperimentStats.SignTest(9, 1) < 0.05, ExperimentStats.SignTest(9, 1).ToString("F3"));
        Check("sign test 8 of 10: p >= 0.05", ExperimentStats.SignTest(8, 2) >= 0.05, ExperimentStats.SignTest(8, 2).ToString("F3"));
        Check("sign test 5 of 5: p >= 0.05 (five drivers can never decide)", ExperimentStats.SignTest(5, 0) >= 0.05);

        // Variants
        Check("brake bias 2% forward is 'forward'", ExperimentVariants.BrakeBias(0.58f, 0.56f) == ExperimentVariants.Forward);
        Check("brake bias 0.3% off is the base", ExperimentVariants.BrakeBias(0.563f, 0.56f) == ExperimentVariants.Base);
        Check("brake bias 1% off is neither", ExperimentVariants.BrakeBias(0.57f, 0.56f) == null);
        Check("apex 3 km/h faster is 'faster'", ExperimentVariants.ApexSpeed(new CornerRun { MinSpeed = 83.5f / 3.6f }, 80f) == ExperimentVariants.Faster);
        Check("apex 2 km/h faster is neither", ExperimentVariants.ApexSpeed(new CornerRun { MinSpeed = 82f / 3.6f }, 80f) == null);
        Check("laps 1-2 after the pits are cold, 3 neither, 4 warm",
            ExperimentVariants.TyreWarmth(1) == "cold" && ExperimentVariants.TyreWarmth(2) == "cold"
            && ExperimentVariants.TyreWarmth(3) == null && ExperimentVariants.TyreWarmth(4) == "warm" && ExperimentVariants.TyreWarmth(0) == null);
        var map = new TrackCornerMap { TrackLength = 3000 };
        Check("brake released 15 m after turn-in is trail",
            ExperimentVariants.BrakeStyle(new CornerRun { BrakePoint = 400, TurnIn = 500, BrakeRelease = 515 }, map) == ExperimentVariants.Trail);
        Check("brake released before turn-in is straight",
            ExperimentVariants.BrakeStyle(new CornerRun { BrakePoint = 400, TurnIn = 500, BrakeRelease = 490 }, map) == ExperimentVariants.Straight);
        Check("brake released 5 m after turn-in is neither",
            ExperimentVariants.BrakeStyle(new CornerRun { BrakePoint = 400, TurnIn = 500, BrakeRelease = 505 }, map) == null);
        Check("over the line: release 10 m past a turn-in 5 m before the line is trail",
            ExperimentVariants.BrakeStyle(new CornerRun { BrakePoint = 2900, TurnIn = 2995, BrakeRelease = 7 }, map) == ExperimentVariants.Trail);
        Check("throttle 12 m earlier than usual is early",
            ExperimentVariants.ThrottleTiming(new CornerRun { ApexPoint = 600, ThrottleOn = 598 }, map, 10f) == ExperimentVariants.Early);

        Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) failed.");
        return failures == 0 ? 0 : 1;
    }

    private static double Gauss(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
