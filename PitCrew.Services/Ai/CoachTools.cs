using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Data.Common;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Ai;

/// <summary>
/// What the coaches see while a session runs. The app gives it; a test tool or the MCP server has none (no live session),
/// and the live tools then say so.
/// </summary>
public interface ICoachLive
{
    /// <summary>The session being recorded now; 0 when none.</summary>
    int SessionId { get; }
    /// <summary>Carlo's latest fuel and stop plan (RaceEngineer.LatestSnapshot).</summary>
    StrategySnapshot? Strategy { get; }
    /// <summary>The cars in the session in order (ParticipantTracker.Field); empty outside a race with a field.</summary>
    IReadOnlyList<ParticipantTracker.Driver> Field { get; }
    float? GapBetween(string ahead, string behind);
    /// <summary>What the coaches said this session, oldest first.</summary>
    IReadOnlyList<CoachLine> RecentLines { get; }
}

public sealed record CoachLine(DateTime At, string Coach, string Text);

/// <summary>
/// PitCrew's knowledge as read-only tools for the AI coaches (Docs/PLAN-AI-COACHING.md, part 3): the AI asks for what it
/// needs instead of getting a wall of text, and every number it may say comes from here. The data is what the rule coaches
/// use: the session analysis (as the report), Jack's own corner replay (CoachReplay, with the circuit's corner numbers, so
/// the AI says the same corner as Jack and the track guide), Carlo's strategy, the race field and the coaches' memory.
///
/// Results are small JSON objects with the unit in the field name (speed_kmh, fuel_l, gap_s): the local database mixes
/// units (m/s, fuel 0..1, kPa or psi), so the conversion happens here and the model never sees a raw value. Everything is
/// read on read-only connections, so it runs next to the recorder, and from another process (the MCP server) as well.
/// </summary>
public sealed class CoachTools
{
    /// <summary>A live session's analysis is measured again after this long; a finished session's is kept.</summary>
    private static readonly TimeSpan LiveCacheTime = TimeSpan.FromSeconds(20);
    private const int MaxLaps = 40;
    private const int MaxLines = 15;

    private readonly LocalTelemetryStore _store;
    private readonly ICoachLive? _live;
    private readonly PostSessionAnalyzer _analyzer;
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<(string Db, int Session, string Lang), (DateTime At, SessionAnalysis Analysis)> _analyses = new();
    private readonly Dictionary<(string Db, int Session), (DateTime At, CornerSet? Corners)> _corners = new();

    public CoachTools(LocalTelemetryStore store, ICoachLive? live = null, Func<DateTime>? clock = null)
    {
        _store = store;
        _live = live;
        _analyzer = new PostSessionAnalyzer(store);
        _clock = clock ?? (() => DateTime.Now);
        All = Build(names: false);
        _withNames = Build(names: true);
    }

    /// <summary>The session the tools talk about: 0 = the live one while driving, otherwise the latest with timed laps.</summary>
    public int SessionId { get; set; }

    /// <summary>Every tool, for an unknown persona and the MCP server (race_state without other drivers' names).</summary>
    public IReadOnlyList<AiTool> All { get; }
    private readonly IReadOnlyList<AiTool> _withNames;

    /// <summary>
    /// Each coach gets the tools of his job. The track guide is Jack's knowledge (owner, 17 Oct 2026), so only he gets it.
    /// Other drivers' names go only to Fred and Ed, who commentate the whole field; the others get positions and gaps.
    /// </summary>
    private static readonly Dictionary<string, string[]> PersonaTools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Jack"] = new[] { "session_overview", "lap_list", "lap_compare", "corner_stats", "track_guide", "coach_memory", "coach_log", "driver_profile", "plan_next_session" },
        ["Carlo"] = new[] { "session_overview", "lap_list", "fuel_plan", "tyres_brakes", "setup_advice", "race_state", "coach_memory", "coach_log" },
        ["Fred"] = new[] { "session_overview", "lap_list", "race_state", "coach_memory", "coach_log", "driver_profile" },
    };

    /// <param name="sessionId">The session these tools talk about; 0: <see cref="SessionId"/>, the live one, or the latest.
    /// A report on one session passes its id, so two reports at once never share a setting.</param>
    public IReadOnlyList<AiTool> For(string persona, int sessionId = 0)
    {
        bool withNames = persona.Equals("Fred", StringComparison.OrdinalIgnoreCase);
        var source = sessionId > 0 ? Build(withNames, sessionId) : withNames ? _withNames : All;
        var tools = PersonaTools.TryGetValue(persona, out var names)
            ? names.Select(n => source.First(t => t.Name == n))
            : source.Where(t => t.Name != "track_guide");
        // The command-line providers get the same tools from PitCrew's MCP server: it needs the session as a number. The
        // MCP server reads the database only, so the live tools (race now, Carlo's live plan, the coach log) are the API
        // providers' alone.
        return new CoachToolList(tools, () => new McpLaunch(_store.GetDatabasePath(), Session(sessionId), persona,
            LocalizationService.Instance.CurrentLanguage));
    }

    /// <summary>A coach's tools, and how PitCrew's MCP server starts with the same ones (IMcpToolSource).</summary>
    private sealed class CoachToolList : List<AiTool>, IMcpToolSource
    {
        private readonly Func<McpLaunch> _launch;
        public CoachToolList(IEnumerable<AiTool> tools, Func<McpLaunch> launch) : base(tools) => _launch = launch;
        public McpLaunch Launch => _launch();
    }

    /// <summary>The latest session with timed laps on a track (as the sessions table names it), or 0.</summary>
    public int LatestSessionOn(string track)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT MAX(s.id) FROM sessions s WHERE s.track = $t
                            AND EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)";
        cmd.Parameters.AddWithValue("$t", track);
        return cmd.ExecuteScalar() is long id ? (int)id : 0;
    }

    /// <summary>Runs one tool and returns its JSON, for the test tool and the MCP server. Errors come back as {"error": ...}.</summary>
    public string Run(string name, string argumentsJson = "{}", bool withNames = false)
    {
        var tool = (withNames ? _withNames : All).FirstOrDefault(t => t.Name == name)
                   ?? throw new ArgumentException($"no tool '{name}'");
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            return ToolJson.Serialize(tool.Run(doc.RootElement.Clone()));
        }
        catch (Exception ex)
        {
            return ToolJson.Error(ex.Message);
        }
    }

    private IReadOnlyList<AiTool> Build(bool names, int session = 0) => new List<AiTool>
    {
        new("session_overview",
            "The session the driver is in or just drove: game, track, car, session type, laps, best and average lap, " +
            "consistency, lap time trend, weather, offs and crashes.",
            ToolSchema.None(), a => SessionOverview(a, Session(session))),
        new("lap_list",
            "Every lap of the session with its time, sector times, whether it was valid and the gap to the best lap; " +
            "also the best sectors and the theoretical best lap.",
            ToolSchema.None(), a => LapList(a, Session(session))),
        new("lap_compare",
            "Where one lap won or lost time against another: per sector and per corner (positive delta = the lap was slower " +
            "there). Use it to explain why a lap was slow or fast.",
            ToolSchema.Object(
                ("lap", ToolSchema.Integer("The lap number to look at (from lap_list)."), true),
                ("against", ToolSchema.Text("What to compare with: 'best' (the best valid lap), 'previous', or a lap number."), false),
                ("run", ToolSchema.Integer("Only when lap_list shows runs: which run the laps are in. Default: the last."), false)),
            a => LapCompare(a, Session(session))),
        new("corner_stats",
            "How the driver takes the corners, measured the way Jack measures them, with the circuit's corner numbers. " +
            "Without a corner: every corner with the time lost against the driver's own best pass, worst first, and " +
            "best_corners_together: his fastest corners of the session joined into one lap, next to his best lap. " +
            "With a corner: the best and the typical pass (braking point, speeds, gear, throttle) and what differs.",
            ToolSchema.Object(("corner", ToolSchema.Integer("The corner number, as in the summary. Leave out for all corners."), false)),
            a => CornerStats(a, Session(session))),
        new("track_guide",
            "PitCrew's own notes for this track: character, learning order, and per corner the braking reference, apex, exit " +
            "and the usual mistake. Pass them on in your own words.",
            ToolSchema.Object(("corner", ToolSchema.Integer("One corner's note only. Leave out for the whole guide."), false)),
            a => TrackGuide(a, Session(session))),
        new("fuel_plan",
            "Fuel: while driving, Carlo's live plan (fuel now, litres per lap, laps of fuel, laps to go, planned stops and " +
            "what to add); after a session, what the session used.",
            ToolSchema.None(), a => FuelPlan(a, Session(session))),
        new("tyres_brakes",
            "Tyre temperatures and wear per lap, inner/centre/outer temperatures with pressure and what they suggest, brake " +
            "temperatures and bottoming. Wheel order is always FL, FR, RL, RR.",
            ToolSchema.None(), a => TyresBrakes(a, Session(session))),
        new("setup_advice",
            "The car's current setup values and PitCrew's setup advice for this session, most important first.",
            ToolSchema.None(), a => SetupAdvice(a, Session(session))),
        new("race_state",
            "The race now: position (in the class in a multiclass race), the cars just ahead and behind with gaps, laps and " +
            "pit stops. After a race: where the driver started and finished.",
            ToolSchema.None(), a => RaceState(a, Session(session), names)),
        new("coach_log",
            "What the PitCrew coaches already said this session, newest last, so you don't repeat them.",
            ToolSchema.Object(("count", ToolSchema.Integer("How many lines, newest first. Default 15."), false)),
            a => CoachLog(a, Session(session))),
        new("coach_memory",
            "The driver's earlier sessions on this track: date, car, best lap, spins and offs, race results, Carlo's last " +
            "setup step and the corner Jack worked on last time; and the sessions on the same circuit in other games (the " +
            "corners and lines carry over, the lap times do not: another car, other physics).",
            ToolSchema.None(), a => CoachMemory(a, Session(session))),
        new("driver_profile",
            "The driver over all sessions: how many, which tracks most, and the latest sessions with their best laps.",
            ToolSchema.None(), DriverProfile),
        new("plan_next_session",
            "At the end of a debrief: plan the driver's next session on this track. Call it once per point, at most three, the " +
            "most important first: a corner (from corner_stats) and what to work on there. Jack starts the next session on " +
            "this track with the first point, when the data still points there.",
            ToolSchema.Object(
                ("corner", ToolSchema.Integer("The corner number, as corner_stats gives it."), true),
                ("aspect", ToolSchema.Text("What to work on, lowest rung first: consistency (the same brake marker and pressure " +
                    "every lap), minimum_speed (speed through the middle), line (turn-in, using the width, back on the throttle), " +
                    "trail_braking, brake_point (only once the rest holds).", FocusPoint.Aspects.Keys.ToArray()), true),
                ("why", ToolSchema.Text("One short sentence in the driver's language: why this corner and this point."), false)),
            a => PlanNextSession(a, Session(session))),
    };

    /// <summary>Added to Jack's debrief question when he has plan_next_session. English, like the other rules.</summary>
    public const string PlanInstruction =
        "At the end, plan the next session on this track with plan_next_session: one to three points, the most important first, " +
        "and say them in your answer too.";

    /// <summary>
    /// The plan a conversation made: its plan_next_session calls that went through, in order, one point per corner, at most
    /// three. The caller saves it (LocalTelemetryStore.SaveCoachFocusPlan, on the UI thread): the tools only read.
    /// </summary>
    public static IReadOnlyList<FocusPoint> PlannedFocus(IEnumerable<AiToolCall> calls)
    {
        var points = new List<FocusPoint>();
        foreach (var call in calls.Where(c => c.Name == "plan_next_session" && !c.Failed))
        {
            try
            {
                using var doc = JsonDocument.Parse(call.Result);
                if (!doc.RootElement.TryGetProperty("planned", out var p)) continue;
                var point = new FocusPoint(p.GetProperty("session_id").GetInt32(), p.GetProperty("corner").GetInt32(),
                    p.GetProperty("aspect").GetString() ?? "", p.TryGetProperty("why", out var why) ? why.GetString() : null);
                if (!FocusPoint.Aspects.ContainsKey(point.Aspect) || points.Any(x => x.Corner == point.Corner)) continue;
                points.Add(point);
                if (points.Count == 3) break;
            }
            catch (JsonException) { }
        }
        return points;
    }

    // ── Session and caches ──────────────────────────────────────────────────────────────────

    private bool IsLive(int sessionId) => _live is { SessionId: > 0 } live && live.SessionId == sessionId;

    private int Session(int fixedSession = 0)
    {
        if (fixedSession > 0) return fixedSession;
        if (SessionId > 0) return SessionId;
        if (_live is { SessionId: > 0 } live) return live.SessionId;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MAX(session_id) FROM lap_times WHERE lap_time > 0";
        return cmd.ExecuteScalar() is long id && id > 0
            ? (int)id
            : throw new InvalidOperationException("no session with timed laps yet");
    }

    private DbConnection Open()
    {
        var conn = _store.CreateReadConnection();
        conn.Open();
        return conn;
    }

    private SessionAnalysis Analysis(int sessionId)
    {
        // Keyed by database and language: a login opens another driver's database with the same session ids, and the
        // analysis holds texts in the language it was made in (wheel labels, tyre diagnoses)
        var key = (_store.GetDatabasePath(), sessionId, LocalizationService.Instance.CurrentLanguage);
        lock (_analyses)
        {
            if (_analyses.TryGetValue(key, out var cached) && (!IsLive(sessionId) || _clock() - cached.At < LiveCacheTime))
                return cached.Analysis;
            var analysis = _analyzer.AnalyzeSession(sessionId);
            if (!analysis.HasData) throw new InvalidOperationException($"session {sessionId} has no recorded data");
            _analyses[key] = (_clock(), analysis);
            return analysis;
        }
    }

    private sealed record TrackInfo(string Game, string Track, string Variation, float Length);

    private TrackInfo Track(int sessionId) =>
        _store.GetSessionTrackInfo(sessionId) is { } t
            ? new TrackInfo(t.Game, t.Track, t.Variation, t.Length)
            : throw new InvalidOperationException($"session {sessionId} not found");

    private TrackCornerMap? Map(TrackInfo info) =>
        _store.LoadCoachTrackMap(info.Game, info.Track, info.Variation)
        ?? _store.LoadCoachTrackMapSameLength(info.Game, info.Track, info.Variation, info.Length);

    /// <summary>Jack's corner map and every pass of every corner in the session, measured as he measures them.</summary>
    private sealed record CornerSet(TrackInfo Info, TrackCornerMap Map, List<CornerRun> Runs, Dictionary<int, int> GuideCorners)
    {
        /// <summary>The session's fastest corners as one lap, and the corner where the best lap leaves the most to it.</summary>
        public CombinedLap? Combined { get; init; }
        public (TrackTurn Turn, float Seconds)? CombinedMost { get; init; }
    }

    private CornerSet? Corners(int sessionId)
    {
        var key = (_store.GetDatabasePath(), sessionId);
        lock (_corners)
        {
            if (_corners.TryGetValue(key, out var cached) && (!IsLive(sessionId) || _clock() - cached.At < LiveCacheTime))
                return cached.Corners;
            var info = Track(sessionId);
            CornerSet? set = null;
            // Measured as the write-up measures them (SessionCorners): the same corners and time lost everywhere
            if (SessionCorners.Measure(_store, sessionId) is { } measured)
                set = new CornerSet(info, measured.Map, measured.Runs,
                    TrackGuides.AlignTurns(info.Track, info.Variation, measured.Map.Turns, measured.Map.TrackLength))
                { Combined = measured.Combined, CombinedMost = measured.CombinedMost() };
            _corners[key] = (_clock(), set);
            return set;
        }
    }

    // ── Laps ────────────────────────────────────────────────────────────────────────────────

    /// <param name="Run">1, or the run within the session when its lap count started again (see <see cref="Laps"/>).</param>
    private sealed record LapRow(int Lap, float Time, float S1, float S2, float S3, bool Valid, int Run);

    /// <summary>
    /// The session's timed laps in the order they were driven. A lap saved twice keeps its last row. Before sessions were
    /// split at a new event (25 Sep 2026), one session could hold two races whose lap numbers both start at 1 (Donington 288:
    /// laps 1-10, then 1-21): when the number goes back, a new run starts, so no lap hides another.
    /// </summary>
    private List<LapRow> Laps(int sessionId)
    {
        var laps = new List<LapRow>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT lap_number, lap_time, IFNULL(sector1, 0), IFNULL(sector2, 0), IFNULL(sector3, 0), IFNULL(valid, 1)
                            FROM lap_times WHERE session_id = $s AND lap_time > 0 ORDER BY id";
        cmd.Parameters.AddWithValue("$s", sessionId);
        using var r = cmd.ExecuteReader();
        int run = 1;
        while (r.Read())
        {
            int number = r.GetInt32(0);
            if (laps.Count > 0 && number < laps[^1].Lap) run++;
            var lap = new LapRow(number, (float)r.GetDouble(1), (float)r.GetDouble(2), (float)r.GetDouble(3),
                (float)r.GetDouble(4), r.GetInt32(5) != 0, run);
            if (laps.Count > 0 && number == laps[^1].Lap) laps[^1] = lap;
            else laps.Add(lap);
        }
        return laps;
    }

    private static int Runs(List<LapRow> laps) => laps.Count == 0 ? 0 : laps[^1].Run;

    /// <summary>
    /// The laps that went through the pit lane (out laps and in laps), numbered as in the laps table. The game marks them
    /// valid, so without this the model explains a pit stop as a slow corner (Donington 286: lap 10, 18 s lost "in T12",
    /// the pit entry). Older sessions keep only their fastest lap's telemetry: for them it is unknown, not "no".
    /// </summary>
    private HashSet<int> PitLaps(int sessionId, List<LapRow> lapRows)
    {
        var laps = new HashSet<int>();
        // With two runs in one session the telemetry's lap numbers overlap: which run went through the pits is unknown
        if (Runs(lapRows) > 1) return laps;
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT lap FROM telemetry WHERE session_id = $s AND IFNULL(pit_mode, 0) != 0";
        cmd.Parameters.AddWithValue("$s", sessionId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) if (!r.IsDBNull(0)) laps.Add(r.GetInt32(0) + 1);
        return laps;
    }

    private static LapRow? BestValid(IEnumerable<LapRow> laps, LapRow? except = null) =>
        laps.Where(l => l.Valid && l != except).OrderBy(l => l.Time).FirstOrDefault();

    private object SessionOverview(JsonElement _, int sid)
    {
        var a = Analysis(sid);
        var laps = Laps(sid);
        var safety = a.SafetyMetrics;
        bool surface = safety?.SurfaceKnown == true;
        return new
        {
            session_id = sid,
            live = IsLive(sid),
            game = a.GameName,
            track = a.Track,
            car = a.Car,
            session_type = a.SessionType,
            started = a.StartedAt,
            duration_min = Positive(a.DurationMinutes, 0),
            track_length_m = Positive(a.TrackLength, 0),
            laps = laps.Count,
            valid_laps = laps.Count(l => l.Valid),
            runs = Runs(laps) > 1 ? Runs(laps) : (int?)null,
            best_lap = LapTime(a.BestLapTime),
            best_lap_s = Positive(a.BestLapTime, 3),
            average_lap_s = Positive(a.AvgLapTime, 3),
            consistency = a.ConsistencyLaps > 0
                ? new { rating = a.ConsistencyRating, over_laps = a.ConsistencyLaps, spread_s = Round(a.LapTimeStd, 3) }
                : null,
            // Second half of the comparable laps minus the first half: negative = getting faster
            trend_s = Round(a.LapTimeTrendSeconds, 2),
            weather = new
            {
                air_c = Positive(a.AmbientTemp, 0),
                track_c = Positive(a.TrackTemp, 0),
                wet = a.RainDensity > 0.05f,
            },
            offs = surface ? safety!.OffTrackEvents : (int?)null,
            crashes = surface ? safety!.CrashCount : (int?)null,
        };
    }

    private object LapList(JsonElement _, int sid)
    {
        var laps = Laps(sid);
        if (laps.Count == 0) throw new InvalidOperationException($"session {sid} has no timed laps");
        var best = BestValid(laps);
        var valid = laps.Where(l => l.Valid).ToList();
        float[] bestSectors =
        {
            valid.Where(l => l.S1 > 0).Select(l => l.S1).DefaultIfEmpty(0).Min(),
            valid.Where(l => l.S2 > 0).Select(l => l.S2).DefaultIfEmpty(0).Min(),
            valid.Where(l => l.S3 > 0).Select(l => l.S3).DefaultIfEmpty(0).Min(),
        };
        var shown = laps.TakeLast(MaxLaps).ToList();
        var pit = PitLaps(sid, laps);
        bool runs = Runs(laps) > 1;
        return new
        {
            session_id = sid,
            runs_note = runs
                ? $"this session holds {Runs(laps)} runs whose lap numbers each start at 1: a lap is its run and its number"
                : null,
            laps = shown.Select(l => new
            {
                run = runs ? l.Run : (int?)null,
                lap = l.Lap,
                time = LapTime(l.Time),
                time_s = Round(l.Time, 3),
                s1_s = Positive(l.S1, 3),
                s2_s = Positive(l.S2, 3),
                s3_s = Positive(l.S3, 3),
                valid = l.Valid,
                pit_lane = pit.Contains(l.Lap) ? true : (bool?)null,
                to_best_s = best != null && l.Valid ? Round(l.Time - best.Time, 3) : null,
            }),
            earlier_laps_left_out = laps.Count > shown.Count ? laps.Count - shown.Count : (int?)null,
            best_lap = best?.Lap,
            best_lap_run = runs ? best?.Run : null,
            best_lap_s = best != null ? Round(best.Time, 3) : null,
            best_sectors_s = bestSectors.All(s => s > 0) ? bestSectors.Select(s => Round(s, 3)) : null,
            theoretical_best_s = bestSectors.All(s => s > 0) ? Round(bestSectors.Sum(), 3) : null,
        };
    }

    private object LapCompare(JsonElement args, int sid)
    {
        var laps = Laps(sid);
        int runs = Runs(laps);
        int lapNumber = Int(args, "lap") ?? throw new InvalidOperationException("'lap' is required");
        int run = Math.Clamp(Int(args, "run") ?? runs, 1, Math.Max(1, runs));
        var lap = laps.FirstOrDefault(l => l.Lap == lapNumber && l.Run == run)
                  ?? throw new InvalidOperationException($"no timed lap {lapNumber} in this session (laps: {LapRange(laps, run)})");

        string against = (Str(args, "against") ?? "best").Trim().ToLowerInvariant();
        LapRow other = against switch
        {
            "best" => BestValid(laps, except: BestValid(laps) == lap ? lap : null)
                      ?? throw new InvalidOperationException("no other valid lap to compare with"),
            "previous" => laps.TakeWhile(l => l != lap).LastOrDefault(l => l.Run == run)
                          ?? throw new InvalidOperationException($"lap {lap.Lap} is the first timed lap"),
            _ when int.TryParse(against, out int n) => laps.FirstOrDefault(l => l.Lap == n && l.Run == run)
                          ?? throw new InvalidOperationException($"no timed lap {n} in this session (laps: {LapRange(laps, run)})"),
            _ => throw new InvalidOperationException("'against' must be 'best', 'previous' or a lap number"),
        };

        var sectors = new List<object>();
        float[] a = { lap.S1, lap.S2, lap.S3 }, b = { other.S1, other.S2, other.S3 };
        for (int i = 0; i < 3; i++)
            if (a[i] > 0 && b[i] > 0)
                sectors.Add(new { sector = i + 1, lap_s = Round(a[i], 3), against_s = Round(b[i], 3), delta_s = Round(a[i] - b[i], 3) });

        // Per corner: the time from one corner's start to the next one's, read from the recorded lap (the laps table's
        // lap N is the telemetry's lap N-1). Kept for every lap for 30 days, then only the session's fastest.
        List<object>? corners = null;
        string? missing = null;
        var info = Track(sid);
        var map = Map(info);
        if (map == null || map.Turns.Count == 0) missing = "no corner map for this track yet";
        else if (runs > 1) missing = "this session holds more than one run with the same lap numbers, so the recording can't tell its laps apart";
        else
        {
            float length = info.Length > 0 ? info.Length : map.TrackLength;
            var traceA = LapClock.Read(Open, sid, lap.Lap - 1, lap.Time, length);
            var traceB = LapClock.Read(Open, sid, other.Lap - 1, other.Time, length);
            if (traceA == null || traceB == null)
                missing = $"the recording of lap {(traceA == null ? lap.Lap : other.Lap)} is not complete or no longer kept";
            else
                corners = Segments(map, length)
                    .Select(s => (s.Corner, Delta: (traceA.Between(s.From, s.To) - traceB.Between(s.From, s.To))))
                    .Select(s => (object)new { corner = s.Corner == 0 ? null : (int?)s.Corner, from_line = s.Corner == 0 ? true : (bool?)null, delta_s = Round(s.Delta, 2) })
                    .ToList();
        }

        var pit = PitLaps(sid, laps);
        object Lap(LapRow l) => new
        {
            run = runs > 1 ? l.Run : (int?)null,
            lap = l.Lap, time = LapTime(l.Time), time_s = Round(l.Time, 3), valid = l.Valid,
            pit_lane = pit.Contains(l.Lap) ? true : (bool?)null,
        };
        return new
        {
            session_id = sid,
            lap = Lap(lap),
            against = Lap(other),
            delta_s = Round(lap.Time - other.Time, 3),
            sectors,
            corners,
            corner_detail_missing = missing,
        };
    }

    private static string LapRange(List<LapRow> laps, int run)
    {
        var inRun = laps.Where(l => l.Run == run).ToList();
        return inRun.Count == 0 ? "none" : $"{inRun[0].Lap}-{inRun[^1].Lap}" + (Runs(laps) > 1 ? $" in run {run}" : "");
    }

    /// <summary>
    /// Each corner's stretch of the lap: from where its time window starts (its braking zone) to where the next one's
    /// starts. The bit from the line to the first corner is corner 0.
    /// </summary>
    private static List<(int Corner, float From, float To)> Segments(TrackCornerMap map, float length)
    {
        var turns = map.Turns.OrderBy(t => t.SegmentStart).ToList();
        var result = new List<(int, float, float)>();
        if (turns[0].SegmentStart > 1f) result.Add((0, 0f, turns[0].SegmentStart));
        for (int i = 0; i < turns.Count; i++)
            result.Add((turns[i].Number, turns[i].SegmentStart, i + 1 < turns.Count ? turns[i + 1].SegmentStart : length));
        return result;
    }

    // ── Corners ─────────────────────────────────────────────────────────────────────────────

    private object CornerStats(JsonElement args, int sid)
    {
        var set = Corners(sid) ?? throw new InvalidOperationException(
            "no corner map for this track yet: Jack builds one from the first clean laps");
        if (Int(args, "corner") is int number)
        {
            var turn = set.Map.Turns.FirstOrDefault(t => t.Number == number) ?? throw new InvalidOperationException(
                $"no corner {number} on this map; corners are {string.Join(", ", set.Map.Turns.Select(t => t.Number))}");
            return new { session_id = sid, track = set.Info.Track, corner = Turn(set, turn, full: true) };
        }

        var all = set.Map.Turns.Select(t => (Turn: t, Lost: TimeLost(set, t))).ToList();
        return new
        {
            session_id = sid,
            track = set.Info.Track,
            corners_on_map = all.Count,
            // Time lost: the typical clean pass against the driver's own best one this session
            corners = all.OrderByDescending(c => c.Lost ?? -1).Take(10).Select(c => Turn(set, c.Turn, full: false)),
            // The driver's own fastest corners of this session joined into one lap (CombinedLap): what his laps already
            // show is possible. Left out with fewer than three laps.
            best_corners_together = set.Combined is { Laps: >= 3 } together
                ? new
                {
                    lap = LapTime(together.LapTime),
                    lap_s = Round(together.LapTime, 3),
                    best_lap_s = Round(together.BestLapTime, 3),
                    gain_s = Round(together.Gain, 3),
                    made_of_laps = together.LapsUsed,
                    most_in_corner = set.CombinedMost?.Turn.Number,
                    most_in_corner_s = set.CombinedMost is { } most ? Round(most.Seconds, 3) : null,
                    thin = together.Thin ? true : (bool?)null,
                }
                : null,
        };
    }

    private static float? TimeLost(CornerSet set, TrackTurn turn)
    {
        var valid = set.Runs.Where(r => r.TurnNumber == turn.Number && r.Valid).ToList();
        if (valid.Count < 2) return null;
        return Median(valid.Select(r => r.TechTime)) - valid.Min(r => r.TechTime);
    }

    private static Dictionary<string, object?> Turn(CornerSet set, TrackTurn turn, bool full)
    {
        var passes = set.Runs.Where(r => r.TurnNumber == turn.Number).ToList();
        var valid = passes.Where(r => r.Valid).ToList();
        var result = new Dictionary<string, object?>
        {
            ["corner"] = turn.Number,
            ["name"] = turn.Name,
            ["direction"] = turn.Left ? "left" : "right",
            ["angle_deg"] = Round(Math.Abs(turn.AngleDeg), 0),
            ["passes"] = passes.Count,
            ["clean_passes"] = valid.Count,
        };
        // Jack never measures against a pass made in another car's tow
        var best = valid.Where(r => !r.Towed).OrderBy(r => r.TechTime).FirstOrDefault()
                   ?? valid.OrderBy(r => r.TechTime).FirstOrDefault();
        if (best == null) return Compact(result);

        float typical = Median(valid.Select(r => r.TechTime));
        result["best_s"] = Round(best.TechTime, 2);
        result["typical_s"] = Round(typical, 2);
        result["time_lost_s"] = valid.Count >= 2 ? Round(typical - best.TechTime, 2) : null;

        var recent = valid.Where(r => r != best).OrderByDescending(r => r.Lap).Take(5).ToList();
        var findings = recent.Count == 0
            ? new List<CornerFinding>()
            : CornerDiagnosis.Diagnose(recent, best, turn, set.Map).Where(f => f.Score >= 1f).Take(full ? 3 : 2).ToList();

        if (!full)
        {
            if (findings.Count > 0) result["differs_from_best"] = findings.Select(f => Snake(f.Kind.ToString())).ToList();
            return Compact(result);
        }

        result["best_pass"] = Pass(best, turn, set.Map);
        result["typical_pass"] = new
        {
            brake_m_before_apex = Median(valid, r => r.BrakePoint is float bp ? set.Map.Delta(bp, turn.Apex) : null, 0),
            entry_kmh = Median(valid, r => r.EntrySpeed * 3.6f, 0),
            min_speed_kmh = Median(valid, r => r.MinSpeedKph, 0),
            exit_kmh = Median(valid, r => r.ExitSpeed * 3.6f, 0),
            throttle_on_m_after_apex = Median(valid, r => r.ThrottleOn is float on ? set.Map.Delta(turn.Apex, on) : null, 0),
        };
        result["differs_from_best"] = findings.Select(f => new
        {
            kind = Snake(f.Kind.ToString()),
            difference = Round(f.Value, 1),
            best = f.Reference != 0 ? Round(f.Reference, 1) : null,
            unit = Unit(f.Kind),
        }).ToList();
        var notCounted = passes.Where(r => !r.Valid).GroupBy(r => r.InvalidReason ?? "other").ToDictionary(g => g.Key, g => g.Count());
        if (notCounted.Count > 0) result["not_counted"] = notCounted;
        if (set.GuideCorners.TryGetValue(turn.Number, out int guideCorner)
            && TrackGuides.CornerContextFor(set.Info.Track, set.Info.Variation, guideCorner) is { } note)
            result["track_guide"] = note;
        return Compact(result);
    }

    /// <summary>The serializer leaves out null properties but not null dictionary entries.</summary>
    private static Dictionary<string, object?> Compact(Dictionary<string, object?> values)
    {
        foreach (var key in values.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList()) values.Remove(key);
        return values;
    }

    private static object Pass(CornerRun run, TrackTurn turn, TrackCornerMap map) => new
    {
        brake_m_before_apex = run.BrakePoint is float bp ? Round(map.Delta(bp, turn.Apex), 0) : null,
        peak_brake_pct = run.Braked ? Round(run.PeakBrake * 100f, 0) : null,
        entry_kmh = Round(run.EntrySpeed * 3.6f, 0),
        min_speed_kmh = Round(run.MinSpeedKph, 0),
        exit_kmh = Round(run.ExitSpeed * 3.6f, 0),
        gear = run.ApexGear > 0 ? run.ApexGear : (int?)null,
        throttle_on_m_after_apex = run.ThrottleOn is float on ? Round(map.Delta(turn.Apex, on), 0) : null,
    };

    /// <summary>The unit of a finding's difference (CornerDiagnosis: metres, percent of pedal or lock, km/h, a gear).</summary>
    private static string Unit(FindingKind kind) => kind switch
    {
        FindingKind.BrakeTooSoft or FindingKind.BrakeTooHard => "% brake pedal",
        FindingKind.BrakeWhileTurning => "% steering lock",
        FindingKind.LiftInFlat or FindingKind.LiftTooMuch => "% throttle",
        FindingKind.ApexSlow or FindingKind.ApexFast or FindingKind.ExitSlow => "km/h",
        FindingKind.Gear => "gear",
        _ => "m",
    };

    private object TrackGuide(JsonElement args, int sid)
    {
        var info = Track(sid);
        if (Int(args, "corner") is int corner)
        {
            // The guide is matched to the map's corners by shape (TrackGuides.AlignTurns). A corner it can't match gets no
            // note: nothing from the guide rather than another corner's note, as Jack does. Without a map the number is all
            // there is.
            int? guideCorner = Map(info) is { } map
                ? TrackGuides.AlignTurns(info.Track, info.Variation, map.Turns, map.TrackLength).TryGetValue(corner, out int g) ? g : null
                : corner;
            return new
            {
                track = info.Track,
                corner,
                note = (guideCorner is int c ? TrackGuides.CornerContextFor(info.Track, info.Variation, c)?.Replace("\r\n", "\n") : null)
                       ?? throw new InvalidOperationException($"the guide has no note it can match to corner {corner}"),
            };
        }
        return new
        {
            track = info.Track,
            guide = TrackGuides.ContextFor(info.Track, info.Variation)?.Replace("\r\n", "\n")
                    ?? throw new InvalidOperationException("PitCrew has no guide for this track yet"),
        };
    }

    // ── Car ─────────────────────────────────────────────────────────────────────────────────

    private object FuelPlan(JsonElement _, int sid)
    {
        if (IsLive(sid) && _live!.Strategy is { } s)
        {
            var plan = s.Result;
            // Before a race starts (a practice, the grid) Carlo's plan is for the race ahead: its "laps to go" are the race's,
            // not this session's (carlo-sim 401 --tools: a practice said "lap 0, 21 to go")
            bool beforeRace = plan?.PreRace == true;
            return new
            {
                live = true,
                race_not_started = beforeRace ? true : (bool?)null,
                lap = beforeRace || s.NowLap <= 0 ? null : (int?)s.NowLap,
                total_laps = Positive(s.TotalLaps, 1),
                // 0 at the start of a session means not read yet, not an empty tank
                fuel_now_l = Positive(s.FuelNow, 1),
                litres_per_lap = Positive(s.LitresPerLap, 2),
                litres_per_lap_from = s.FuelSource.Length > 0 ? s.FuelSource : null,
                laps_of_fuel = s.LitresPerLap > 0 ? Round(s.FuelNow / s.LitresPerLap, 1) : null,
                laps_to_go = plan != null ? Positive(plan.LapsToGo, 1) : null,
                litres_to_finish = plan != null ? Positive(plan.LitresToFinish, 1) : null,
                margin_at_flag_l = plan != null ? Round(plan.MarginAtFlag, 1) : null,
                save_per_lap_l = plan != null ? Positive(plan.FuelSavePerLap, 2) : null,
                pit_loss_s = Positive(s.PitLoss, 0),
                stops = plan?.Stops.Select(p => new
                {
                    lap = p.Lap,
                    fuel_to_add_l = Round(p.FuelToAdd, 1),
                    fuel_on_arrival_l = Round(p.FuelOnArrival, 1),
                    change_tyres = p.ChangeTyres,
                    compound = p.ChangeTyres ? p.Compound.ToString() : null,
                    reason = p.Reason.ToString(),
                }).ToList(),
            };
        }

        var analysis = Analysis(sid);
        var fuel = analysis.FuelAnalysis;
        if (fuel == null || fuel.FuelStart <= 0)
            return new { live = false, note = "no fuel data for this session" };
        // Start minus end is only what was used when nothing went in on the way (Donington 286: 1.9 L "used" over ten laps
        // at 2.3 L a lap, after a stop)
        int laps = analysis.LapTimes.Count;
        bool refuelled = fuel.FuelPerLap > 0 && laps >= 2 && fuel.FuelUsedTotal < fuel.FuelPerLap * (laps - 1) * 0.8f;
        return new
        {
            live = false,
            fuel_start_l = Round(fuel.FuelStart, 1),
            fuel_end_l = Round(fuel.FuelEnd, 1),
            used_l = refuelled ? null : Positive(fuel.FuelUsedTotal, 1),
            refuelled = refuelled ? true : (bool?)null,
            litres_per_lap = Positive(fuel.FuelPerLap, 2),
        };
    }

    private object TyresBrakes(JsonElement _, int sid)
    {
        var a = Analysis(sid);
        var tyres = a.TyreDegradation;
        var brakes = a.BrakeTemperatures;
        var ride = a.RideHeightAnalysis;
        return new
        {
            session_id = sid,
            wheel_order = "FL, FR, RL, RR",
            tyres_per_lap = tyres?.PerLapData.TakeLast(8).Select(l => new
            {
                lap = l.Lap,
                temp_c = Four(l.AvgTempFL, l.AvgTempFR, l.AvgTempRL, l.AvgTempRR, 0),
                worn_pct = Four(l.WearFL * 100f, l.WearFR * 100f, l.WearRL * 100f, l.WearRR * 100f, 1),
            }).ToList(),
            wear_this_session_pct = tyres != null ? Four(tyres.TotalWearFL, tyres.TotalWearFR, tyres.TotalWearRL, tyres.TotalWearRR, 1) : null,
            temperature_trend = tyres?.TempTrend is { Length: > 0 } trend ? trend : null,
            tyre_surface = a.TyreSurfaceAnalysis?.Wheels.Select(w => new
            {
                wheel = w.Wheel,
                inner_c = Positive(w.InnerTemp, 0),
                centre_c = Positive(w.CenterTemp, 0),
                outer_c = Positive(w.OuterTemp, 0),
                pressure_bar = Positive(w.Pressure, 2),
                suggests = w.Diagnosis.Length > 0 ? w.Diagnosis : null,
            }).ToList(),
            brakes = brakes != null && brakes.MaxFL > 0
                ? new
                {
                    average_c = Four(brakes.AvgFL, brakes.AvgFR, brakes.AvgRL, brakes.AvgRR, 0),
                    max_c = Four(brakes.MaxFL, brakes.MaxFR, brakes.MaxRL, brakes.MaxRR, 0),
                }
                : null,
            ride_height = ride != null && ride.AvgFL_mm > 0
                ? new
                {
                    bottoming_pct = Round(ride.BottomingPct, 1),
                    lowest_mm = Four(ride.MinFL_mm, ride.MinFR_mm, ride.MinRL_mm, ride.MinRR_mm, 0),
                    rake_mm = Round(ride.Rake_mm, 0),
                }
                : null,
        };
    }

    private object SetupAdvice(JsonElement _, int sid)
    {
        var a = Analysis(sid);
        var advice = new LocalSetupAdvisor().Diagnose(a);
        // Only the setup values whose meaning is the same in every game. Brake bias is not one of them: Le Mans Ultimate
        // stores the rear share, Assetto Corsa the front, and AMS2's ratio isn't known for sure (0.40 on a GT3 at
        // Donington, where 40 % front would be odd), so the model could tell the driver the wrong end of the car.
        return new
        {
            session_id = sid,
            car = a.Car,
            track = a.Track,
            wet = advice.IsWet,
            current = new
            {
                front_wing_setting = Positive(a.SetupWingFront, 0),
                rear_wing_setting = Positive(a.SetupWingRear, 0),
                abs_level = a.SetupAntiLock > 0 ? a.SetupAntiLock : (int?)null,
                traction_control_level = a.SetupTractionControl > 0 ? a.SetupTractionControl : (int?)null,
            },
            advice = advice.PriorityRecommendations.Take(5).Select(r => new
            {
                severity = r.Severity,
                text = r.Text,
                detail = r.Detail.Length > 0 ? r.Detail : null,
                changes = r.Adjustments?.Select(x => new { setting = x.Setting, direction = x.Direction, label = x.Label }).ToList(),
            }).ToList(),
            summary = advice.Narrative.Length > 0 ? advice.Narrative : null,
        };
    }

    // ── Race and coaches ────────────────────────────────────────────────────────────────────

    private object RaceState(JsonElement _, int sid, bool names)
    {
        if (IsLive(sid) && _live!.Field is { Count: >= 2 } field && field.FirstOrDefault(d => d.IsPlayer) is { } me)
        {
            bool classes = field.Select(d => d.Class).Where(c => c.Length > 0).Distinct().Count() > 1;
            object Car(ParticipantTracker.Driver d, float? gap) => new
            {
                position = d.Position,
                class_position = classes && d.ClassPosition > 0 ? d.ClassPosition : (int?)null,
                car_class = classes && d.Class.Length > 0 ? d.Class : null,
                name = names ? d.Name : null,
                gap_s = gap is float g ? Round(g, 1) : null,
                best_lap_s = Positive(d.BestLap, 3),
                laps = d.LapsCompleted,
                in_pit = d.InPit ? true : (bool?)null,
                pit_stops = d.PitStops,
            };
            var ahead = field.Where(d => d.Position < me.Position).OrderByDescending(d => d.Position).Take(3)
                .Select(d => Car(d, _live.GapBetween(d.Name, me.Name))).ToList();
            var behind = field.Where(d => d.Position > me.Position).OrderBy(d => d.Position).Take(3)
                .Select(d => Car(d, _live.GapBetween(me.Name, d.Name))).ToList();
            return new
            {
                live = true,
                position = me.Position,
                class_position = classes && me.ClassPosition > 0 ? me.ClassPosition : (int?)null,
                car_class = classes && me.Class.Length > 0 ? me.Class : null,
                cars = field.Count,
                grid = me.Grid > 0 ? me.Grid : (int?)null,
                laps = me.LapsCompleted,
                best_lap_s = Positive(me.BestLap, 3),
                pit_stops = me.PitStops,
                ahead,
                behind,
            };
        }

        // After the race: the coaches' note of the session (SaveCoachNote at its end)
        var info = Track(sid);
        var note = _store.GetSessionMemories(info.Game, info.Track, info.Variation, sid + 1, 1).FirstOrDefault(m => m.SessionId == sid);
        if (note?.FinishRank is int finish)
            return new
            {
                live = false,
                finish_position = finish,
                grid_position = note.GridRank,
                cars = note.FieldSize,
                car_class = note.ClassName,
            };
        return new { live = false, note = "no race data for this session" };
    }

    private object CoachLog(JsonElement args, int sid)
    {
        if (!IsLive(sid)) return new { live = false, lines = Array.Empty<object>(), note = "the coach log is only kept while driving" };
        int count = Math.Clamp(Int(args, "count") ?? MaxLines, 1, 40);
        var now = _clock();
        return new
        {
            live = true,
            lines = _live!.RecentLines.TakeLast(count).Select(l => new
            {
                seconds_ago = Math.Max(0, (int)Math.Round((now - l.At).TotalSeconds)),
                coach = l.Coach,
                text = l.Text,
            }).ToList(),
        };
    }

    private object CoachMemory(JsonElement _, int sid)
    {
        var info = Track(sid);
        var memories = _store.GetSessionMemories(info.Game, info.Track, info.Variation, sid, 5);
        var others = _store.GetOtherGameMemories(info.Game, info.Track, info.Variation, info.Length, sid, 5);
        var now = _clock();
        string? car = SessionCar(sid);
        int? focus = car is { Length: > 0 } ? _store.GetCoachFocusTurn(info.Game, info.Track, info.Variation, car, sid) : null;
        // The plan of an earlier debrief here with this car: did the driver gain where it said?
        var plan = car is { Length: > 0 } ? _store.GetCoachFocusPlan(info.Game, info.Track, info.Variation, car, sid) : null;
        return new
        {
            track = info.Track,
            earlier_sessions = memories.Select(m => new
            {
                date = m.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                days_ago = Math.Max(0, (int)(now - m.StartedUtc.ToLocalTime()).TotalDays),
                car = m.Car,
                session_type = m.SessionType,
                wet = m.Wet ? true : (bool?)null,
                laps = m.Laps,
                best_lap = LapTime(m.BestLap),
                best_lap_s = Positive(m.BestLap, 3),
                spins = m.Spins,
                offs = m.OffDistances.Count,
                finish_position = m.FinishRank,
                grid_position = m.GridRank,
                cars = m.FieldSize,
                car_class = m.ClassName,
                carlo_last_setup_step = SetupStep(m.SetupStep),
            }).ToList(),
            // The same circuit in other games: known corners and lines, but other cars and physics, so no lap time to beat
            same_circuit_other_games = others.Select(m => new
            {
                game = m.Game,
                date = m.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                car = m.Car,
                session_type = m.SessionType,
                laps = m.Laps,
                best_lap = LapTime(m.BestLap),
            }).ToList(),
            jack_focus_corner_last_time = focus,
            last_debrief_plan = plan is { } p
                ? new
                {
                    after_session = p.SessionId,
                    date = p.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    points = p.Points.Select(x => new { corner = x.Corner, aspect = x.Aspect, why = x.Why }).ToList(),
                }
                : null,
        };
    }

    /// <summary>
    /// One point of the plan for the next session (see <see cref="FocusPoint"/>). Checked here, saved by the caller: the
    /// corner must be on this track's corner map, and the session must be over (a plan made while driving would be replaced
    /// by Jack's own focus at once).
    /// </summary>
    private object PlanNextSession(JsonElement args, int sid)
    {
        if (IsLive(sid)) throw new InvalidOperationException("plan the next session after this one has ended");
        int corner = Int(args, "corner") ?? throw new InvalidOperationException("'corner' is required");
        string aspect = (Str(args, "aspect") ?? "").Trim().ToLowerInvariant();
        if (!FocusPoint.Aspects.ContainsKey(aspect))
            throw new InvalidOperationException($"'aspect' must be one of {string.Join(", ", FocusPoint.Aspects.Keys)}");
        var info = Track(sid);
        var map = Map(info) ?? throw new InvalidOperationException("no corner map for this track yet: no corner to plan");
        if (map.TurnByNumber(corner) == null)
            throw new InvalidOperationException($"no corner {corner} on this map; corners are {string.Join(", ", map.Turns.Select(x => x.Number))}");
        string? why = Str(args, "why")?.Trim();
        if (why is { Length: > 200 }) why = why[..200];
        return new
        {
            planned = new { session_id = sid, corner, aspect, why = string.IsNullOrEmpty(why) ? null : why },
            note = "saved when the debrief is done; Jack opens the next session here with the first point",
        };
    }

    /// <summary>Carlo's setup step as stored, "Param|Axle|Direction|Symptom" (SetupChange).</summary>
    private static object? SetupStep(string? step)
    {
        if (string.IsNullOrEmpty(step)) return null;
        var p = step.Split('|');
        return new
        {
            setting = p.ElementAtOrDefault(0),
            axle = p.ElementAtOrDefault(1) is { Length: > 0 } axle ? axle : null,
            direction = p.ElementAtOrDefault(2),
            symptom = p.ElementAtOrDefault(3) is { Length: > 0 } symptom ? symptom : null,
        };
    }

    private string? SessionCar(int sessionId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT car FROM sessions WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", sessionId);
        return cmd.ExecuteScalar() as string;
    }

    private object DriverProfile(JsonElement _)
    {
        using var conn = Open();
        const string withLaps = "EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)";

        int sessions, tracks, cars;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT COUNT(*), COUNT(DISTINCT s.track), COUNT(DISTINCT s.car) FROM sessions s WHERE {withLaps}";
            using var r = cmd.ExecuteReader();
            r.Read();
            (sessions, tracks, cars) = (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
        }

        var top = new List<object>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT s.track, COUNT(*) AS n FROM sessions s WHERE {withLaps} GROUP BY s.track ORDER BY n DESC LIMIT 5";
            using var r = cmd.ExecuteReader();
            while (r.Read()) top.Add(new { track = r.GetString(0), sessions = r.GetInt32(1) });
        }

        var recent = new List<object>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $@"SELECT s.id, s.track, s.car, s.session_type, s.started_at,
                    (SELECT MIN(l.lap_time) FROM lap_times l WHERE l.session_id = s.id AND l.valid = 1 AND l.lap_time > 0)
                FROM sessions s WHERE {withLaps} ORDER BY s.id DESC LIMIT 5";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                float best = r.IsDBNull(5) ? 0 : (float)r.GetDouble(5);
                recent.Add(new
                {
                    session_id = r.GetInt32(0),
                    track = r.GetString(1),
                    car = r.GetString(2),
                    session_type = r.GetString(3),
                    date = r.GetString(4).Length >= 10 ? r.GetString(4)[..10] : r.GetString(4),
                    best_lap = LapTime(best),
                    best_lap_s = Positive(best, 3),
                });
            }
        }

        return new { sessions, tracks, cars, most_driven_tracks = top, latest_sessions = recent };
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────

    private static int? Int(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out int i) => i,
            JsonValueKind.Number when v.TryGetDouble(out double d) => (int)Math.Round(d),
            JsonValueKind.String when int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int j) => j,
            _ => null,
        };
    }

    private static string? Str(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static double? Round(float value, int digits) =>
        float.IsFinite(value) ? Math.Round(value, digits, MidpointRounding.AwayFromZero) : null;

    /// <summary>A value the game reports as 0 when it doesn't know it (temperatures, lengths, times).</summary>
    private static double? Positive(float value, int digits) => value > 0 ? Round(value, digits) : null;

    private static double?[]? Four(float fl, float fr, float rl, float rr, int digits) =>
        fl <= 0 && fr <= 0 && rl <= 0 && rr <= 0 ? null : new[] { Round(fl, digits), Round(fr, digits), Round(rl, digits), Round(rr, digits) };

    private static string? LapTime(float seconds)
    {
        if (!(seconds > 0) || !float.IsFinite(seconds)) return null;
        int minutes = (int)(seconds / 60);
        return minutes > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00.000}", minutes, seconds - minutes * 60)
            : seconds.ToString("0.000", CultureInfo.InvariantCulture);
    }

    private static float Median(IEnumerable<float> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0) return float.NaN;
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2f;
    }

    private static double? Median(IEnumerable<CornerRun> runs, Func<CornerRun, float?> value, int digits)
    {
        var values = runs.Select(value).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return values.Count == 0 ? null : Round(Median(values), digits);
    }

    private static string Snake(string pascal)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < pascal.Length; i++)
        {
            if (char.IsUpper(pascal[i]) && i > 0) sb.Append('_');
            sb.Append(char.ToLowerInvariant(pascal[i]));
        }
        return sb.ToString();
    }
}

/// <summary>
/// One recorded lap as distance against time, for the time between two points of the lap. Built from the telemetry rows of
/// that lap (lap_distance, lap_time), with the line at 0 s and the lap's own time at the far end, so the stretches add up
/// to the lap time exactly.
/// </summary>
internal sealed class LapClock
{
    private readonly float[] _distance;
    private readonly float[] _time;

    private LapClock(float[] distance, float[] time)
    {
        _distance = distance;
        _time = time;
    }

    /// <summary>The lap, or null when its recording doesn't cover it (an out lap, a garage visit, or no longer kept).</summary>
    public static LapClock? Read(Func<DbConnection> open, int sessionId, int telemetryLap, float lapTime, float length)
    {
        if (length <= 0 || lapTime <= 0) return null;
        var distance = new List<float> { 0f };
        var time = new List<float> { 0f };
        using (var conn = open())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT lap_distance, lap_time FROM telemetry
                                WHERE session_id = $s AND lap = $l AND lap_time > 0 AND lap_distance >= 0 ORDER BY id";
            cmd.Parameters.AddWithValue("$s", sessionId);
            cmd.Parameters.AddWithValue("$l", telemetryLap);
            using var r = cmd.ExecuteReader();
            bool started = false;
            while (r.Read())
            {
                float d = (float)r.GetDouble(0), t = (float)r.GetDouble(1);
                // Rows before the line (the end of the lap before, the pit exit) are skipped; after it, only forward
                if (!started)
                {
                    if (d > 200f) continue;
                    started = true;
                }
                if (d <= distance[^1] || t < time[^1] || d >= length || t >= lapTime) continue;
                distance.Add(d);
                time.Add(t);
            }
        }
        // Covered from near the line to near the end, without a hole longer than a few hundred metres
        if (distance.Count < 20 || distance[1] > 60f || distance[^1] < length - 60f) return null;
        for (int i = 1; i < distance.Count; i++)
            if (distance[i] - distance[i - 1] > 300f) return null;
        distance.Add(length);
        time.Add(lapTime);
        return new LapClock(distance.ToArray(), time.ToArray());
    }

    public float At(float d)
    {
        if (d <= 0) return 0;
        if (d >= _distance[^1]) return _time[^1];
        int i = Array.BinarySearch(_distance, d);
        if (i >= 0) return _time[i];
        i = ~i;
        float f = (d - _distance[i - 1]) / (_distance[i] - _distance[i - 1]);
        return _time[i - 1] + f * (_time[i] - _time[i - 1]);
    }

    public float Between(float from, float to) => At(to) - At(from);
}
