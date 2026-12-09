// Replays recorded sessions from the local database through the delta timer (PitCrew.Core.Timing.DeltaTimer) and through
// the delta MainWindow had until 2 October 2026 (reproduced below), and checks them at every finish line: there the delta must
// be the difference between the lap time and the reference lap's time. Sessions are replayed in the order given, as one run
// of the app: the old delta never forgot its reference, the new one starts every session over and keeps a personal best.
//
//   DeltaSim <session-id> [<session-id> ...] [--db path] [--laps]   (--laps: a line per lap)
using System.Globalization;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Timing;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var ids = args.Where(a => int.TryParse(a, out _)).Select(int.Parse).ToList();
bool perLap = args.Contains("--laps");
int dbIndex = Array.IndexOf(args, "--db");
string db = dbIndex >= 0 ? args[dbIndex + 1] : Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users", "André de Jong", "Data", "telemetry.db");
if (ids.Count == 0) { Console.WriteLine("DeltaSim <session-id> [...] [--db path] [--laps] [--store copy-folder]"); return; }

// --store <folder with a COPY of telemetry.db>: the personal best the app loads at a session start
// (LocalTelemetryStore.GetPersonalBestTrace; Initialize migrates the database, so never point it at the real one).
int storeIndex = Array.IndexOf(args, "--store");
if (storeIndex >= 0)
{
    var store = new PitCrewSharp.Services.LocalTelemetryStore();
    if (!store.Initialize(args[storeIndex + 1])) { Console.WriteLine($"store: {store.LastInitError}"); return; }
    using var sc = new SqliteConnection($"Data Source={Path.Combine(args[storeIndex + 1], "telemetry.db")};Mode=ReadOnly");
    sc.Open();
    foreach (int id in ids)
    {
        using var cmd = sc.CreateCommand();
        cmd.CommandText = "select track, car, coalesce(game_name, ''), track_length from sessions where id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) continue;
        string track = r.GetString(0), car = r.GetString(1), game = r.GetString(2);
        float length = r.GetFloat(3);
        int lengthIndex = Array.IndexOf(args, "--length");   // for sessions saved without one (AC before 28 September)
        if (length <= 0 && lengthIndex >= 0) length = float.Parse(args[lengthIndex + 1], CultureInfo.InvariantCulture);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var pb = store.GetPersonalBestTrace(game, track, car, length);
        float? fastest = store.GetAllTimeBestLap(track, car);
        Console.WriteLine($"session {id} {game} / {track} / {car}: personal best trace {pb?.LapTime:F3} " +
                          $"({pb?.Count} points, {pb?.StartDistance:F0}..{pb?.EndDistance:F0} m, gap {pb?.HasGap}) in {watch.ElapsedMilliseconds} ms; fastest valid lap saved {fastest:F3}");
    }
    return;
}

using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
conn.Open();

var old = new OldDelta();
var personalBest = new Dictionary<string, LapTrace>();      // track/car -> best valid lap of the sessions replayed so far
var modes = new[] { DeltaMode.SessionBest, DeltaMode.PersonalBest, DeltaMode.LastLap, DeltaMode.Optimal };
var errors = modes.ToDictionary(m => m, _ => new List<float>());
var oldErrors = new List<float>();
int oldInvalidRef = 0, oldStaleRef = 0, laps = 0;

foreach (int id in ids)
{
    string track = "", car = "", game = ""; float length = 0;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "select track, car, game_name, track_length from sessions where id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) { Console.WriteLine($"session {id}: not found"); continue; }
        track = r.GetString(0); car = r.GetString(1); game = r.IsDBNull(2) ? "" : r.GetString(2); length = r.GetFloat(3);
    }
    // lap_times.lap_number is the telemetry lap + 1. A recording can hold restarts (AC: three races in one session, the lap
    // count back to 0 each time), so the saved lap is the one written when the frames show the lap change.
    var lapRows = new List<(int Number, float Time, bool Valid, DateTime At)>();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "select lap_number, lap_time, valid, timestamp from lap_times where session_id = $id order by id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        while (r.Read()) lapRows.Add((r.GetInt32(0), r.GetFloat(1), r.GetInt32(2) != 0, DateTime.Parse(r.GetString(3), null, DateTimeStyles.RoundtripKind)));
    }
    var frames = new List<(int Lap, float Dist, float Time, bool Invalid, DateTime At)>();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "select lap, lap_distance, lap_time, lap_invalidated, timestamp from telemetry where session_id = $id order by timestamp, id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        while (r.Read()) frames.Add((r.GetInt32(0), r.GetFloat(1), r.GetFloat(2), !r.IsDBNull(3) && r.GetInt32(3) != 0,
                                     DateTime.Parse(r.GetString(4), null, DateTimeStyles.RoundtripKind)));
    }
    Console.WriteLine($"== session {id}: {game} / {track} / {car}, {length:F0} m, {frames.Count} frames, {lapRows.Count} laps");

    string key = $"{game}|{track}|{car}";
    var timer = new DeltaTimer();
    timer.Reset(length);
    personalBest.TryGetValue(key, out var pb);
    timer.PersonalBest = pb;

    int prevLap = frames.Count > 0 ? frames[0].Lap : 0;
    var lastFrameDelta = modes.ToDictionary(m => m, _ => (float?)null);
    var lastFrameMode = modes.ToDictionary(m => m, m => m);
    float? oldLastDelta = null;
    string? oldRefWhy = null;

    foreach (var f in frames)
    {
        if (f.Lap != prevLap)
        {
            // The game counted lap prevLap: its time and verdict from lap_times.
            var near = lapRows.Where(l => l.Number == prevLap + 1 && Math.Abs((l.At - f.At).TotalSeconds) < 5)
                              .OrderBy(l => Math.Abs((l.At - f.At).TotalSeconds)).ToList();
            if (near.Count > 0 && f.Lap == prevLap + 1 && near[0] is var (_, lapTime, valid, _))
            {
                laps++;
                var line = new List<string>();
                foreach (var m in modes)
                {
                    var effective = lastFrameMode[m];
                    var reference = timer.Reference(effective);
                    if (reference == null || lastFrameDelta[m] is not float shown) continue;
                    float expected = lapTime - reference.LapTime;
                    float err = MathF.Abs(shown - expected);
                    errors[m].Add(err);
                    string via = effective != m ? $" as {Short(effective)}" : "";
                    line.Add($"{Short(m)}{via} {shown:+0.000;-0.000} (should be {expected:+0.000;-0.000})");
                }
                if (old.ReferenceTime > 0 && oldLastDelta is float oldShown)
                {
                    float expected = lapTime - old.ReferenceTime;
                    oldErrors.Add(MathF.Abs(oldShown - expected));
                    line.Add($"OLD {oldShown:+0.000;-0.000} (should be {expected:+0.000;-0.000}{(oldRefWhy != null ? ", ref " + oldRefWhy : "")})");
                    if (old.ReferenceInvalid) oldInvalidRef++;
                    if (old.ReferenceSession != id) oldStaleRef++;
                }
                if (perLap)
                    Console.WriteLine($"  lap {prevLap + 1,2} {lapTime,8:F3}{(valid ? "" : " INVALID")}: {string.Join(" | ", line)}");
                timer.LapCompleted(lapTime, valid, complete: true);
                // The old delta: the game's flag on the first tick of the next lap, the lap time as the game gave it.
                old.LapChanged(lapTime, f.Invalid, id, valid);
            }
            else
            {
                timer.LapCompleted(0f, false, complete: false);
                old.LapChanged(0f, true, id, false);
            }
            prevLap = f.Lap;
        }
        timer.Frame(f.Dist, f.Time);
        old.Frame(f.Dist, f.Time);
        foreach (var m in modes) { lastFrameDelta[m] = timer.Delta(m); lastFrameMode[m] = timer.Effective(m); }
        oldLastDelta = old.Delta(f.Time, f.Dist);
        oldRefWhy = old.ReferenceInvalid ? "an INVALID lap" : old.ReferenceSession != id ? $"from session {old.ReferenceSession}" : null;
    }
    if (timer.SessionBest is { } sb && (!personalBest.TryGetValue(key, out var best) || sb.LapTime < best.LapTime))
        personalBest[key] = sb;
    Console.WriteLine($"   session best {timer.SessionBest?.LapTime:F3}, optimal {timer.Optimal?.LapTime:F3}, personal best {timer.PersonalBest?.LapTime:F3}");
    if (args.Contains("--segments") && timer.SessionBest is { } best0 && timer.Optimal is { } opt)
    {
        // Where the optimal lap gains on the session best, per 100 m stretch (from the line).
        float origin = best0.EndDistance - length;
        float seg = Math.Max(DeltaTimer.MinSegmentLength, length / DeltaTimer.SegmentCount);
        for (float a0 = 0; a0 < length; a0 += seg)
        {
            float b0 = Math.Min(a0 + seg, length);
            float lapSeg = best0.TimeAt(origin + b0) - best0.TimeAt(origin + a0);
            float op = opt.TimeAt(opt.EndDistance - length + b0) - opt.TimeAt(opt.EndDistance - length + a0);
            if (lapSeg - op > 0.15f) Console.WriteLine($"     {a0,5:F0}-{b0,5:F0} m: best lap {lapSeg:F3} s, optimal {op:F3} s ({(b0 - a0) / op * 3.6f:F0} km/h)");
        }
    }
}

Console.WriteLine();
Console.WriteLine($"{laps} laps. At the finish line, |shown delta - (lap time - reference time)|:");
foreach (var m in modes)
    if (errors[m].Count > 0)
        Console.WriteLine($"  new {Short(m),-4} {errors[m].Count,3} laps: mean {errors[m].Average():F3} s, max {errors[m].Max():F3} s, over 0.05 s: {errors[m].Count(e => e > 0.05f)}");
if (oldErrors.Count > 0)
    Console.WriteLine($"  OLD SB   {oldErrors.Count,3} laps: mean {oldErrors.Average():F3} s, max {oldErrors.Max():F3} s, over 0.05 s: {oldErrors.Count(e => e > 0.05f)}");
Console.WriteLine($"  laps the old delta compared with an invalid lap: {oldInvalidRef}, with a lap of an earlier session: {oldStaleRef}");

static string Short(DeltaMode m) => m switch
{
    DeltaMode.SessionBest => "SB", DeltaMode.PersonalBest => "PB", DeltaMode.LastLap => "LAST", DeltaMode.Optimal => "OPT", _ => "?",
};

/// <summary>The delta as MainWindow.UpdateDeltaTimer had it until 2 October 2026 (session best mode), for comparison.</summary>
sealed class OldDelta
{
    private readonly List<(float d, float t)> _current = new();
    private List<(float d, float t)>? _reference;
    private float _lastSample = -1f;
    public float ReferenceTime { get; private set; }
    public bool ReferenceInvalid { get; private set; }
    public int ReferenceSession { get; private set; }

    /// <param name="trulyValid">The saved verdict, only to tell afterwards whether the old delta took an invalid lap.</param>
    public void LapChanged(float lastLapTime, bool flagOnNewLapTick, int session, bool trulyValid)
    {
        if (_current.Count > 10 && lastLapTime > 0 && !flagOnNewLapTick && (_reference == null || lastLapTime < ReferenceTime))
        {
            _reference = new List<(float, float)>(_current);
            ReferenceTime = lastLapTime;
            ReferenceInvalid = !trulyValid;
            ReferenceSession = session;
        }
        _current.Clear();
        _lastSample = -1f;
    }

    public void Frame(float d, float t)
    {
        if (t > 0 && d > 0 && d - _lastSample >= 5f)
        {
            _current.Add((d, t));
            _lastSample = d;
        }
    }

    public float? Delta(float t, float d)
    {
        if (_reference == null || _reference.Count <= 10 || t <= 0 || d <= 0) return null;
        if (d <= _reference[0].d) return t - _reference[0].t;
        if (d >= _reference[^1].d) return t - _reference[^1].t;
        int lo = 0, hi = _reference.Count - 1;
        while (lo < hi - 1) { int mid = (lo + hi) / 2; if (_reference[mid].d <= d) lo = mid; else hi = mid; }
        var (d0, t0) = _reference[lo]; var (d1, t1) = _reference[hi];
        return t - (d1 <= d0 ? t0 : t0 + (d - d0) / (d1 - d0) * (t1 - t0));
    }
}
