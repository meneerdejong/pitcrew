// Recorded sessions through SessionRecorder alone (Docs/LINUX-SUPPORT.md, stage 1): the frames as the app reads them
// (RecordedSessionReader), the calls in the order the app's tick makes them, the time each frame was recorded, and a
// database in a folder of its own. Prints every call the recorder makes to the app (--quiet: not) and then what it saved,
// in the same form as the "== saved" part of a tools/session-replay trace, so the two can be held side by side.
//
//   RecorderSim <id>[,<id>...] [--db telemetry.db] [--quiet]
//
// Without --db: the copy tools/session-replay made of those sessions, else the user's own database (read only).

using System.Text;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Replay;

Console.OutputEncoding = Encoding.UTF8;
string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
if (args.Length == 0 || args[0].StartsWith("--")) { Console.WriteLine("RecorderSim <id>[,<id>...] [--db telemetry.db] [--quiet]"); return 2; }

var ids = args[0].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
string cached = Path.Combine(Path.GetTempPath(), "pitcrew-replay", $"sessions-{string.Join("-", ids)}.db");
string db = Arg("--db") ?? (File.Exists(cached) ? cached : UserDatabase());
bool quiet = args.Contains("--quiet");

string folder = Path.Combine(Path.GetTempPath(), "pitcrew-recorder-sim", Guid.NewGuid().ToString("N"));
var store = new LocalTelemetryStore();
if (!store.Initialize(folder)) { Console.WriteLine($"store: {store.LastInitError}"); return 1; }

var reader = new RecordedSessionReader(db, ids);
var hooks = new PrintingHooks(() => reader.FramesRead, quiet);
var recorder = new SessionRecorder(store, () => reader.GameName, hooks)
{
    // The drive's own time: the live-lap check compares lap times with it.
    UtcNow = () => reader.RecordedAt,
    Now = () => reader.RecordedAt.ToLocalTime(),
};
Console.WriteLine($"{db}: sessions {string.Join(",", reader.SessionIds)}, {reader.TotalFrames} frames");

// In the order of MainWindow.OnTelemetryTick: the verdict on the frame, the session handling (to its end check unless the
// frame isn't the player's), then the setup and the frame itself.
while (!reader.Finished)
{
    var t = reader.ReadTelemetry();
    if (t == null) break;
    recorder.Classify(t);
    if (recorder.Frame(t)) recorder.EndIfInMenu(t);
    recorder.CaptureSetupIfDue(t);
    recorder.SaveTelemetryIfLive(t);
}
string dbPath = store.GetDatabasePath();
store.Dispose();

Console.WriteLine("== saved");
foreach (var line in Saved(dbPath)) Console.WriteLine(line);
SqliteConnection.ClearAllPools();
try { Directory.Delete(folder, recursive: true); } catch { }
return 0;

static string UserDatabase()
{
    var users = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users");
    return Directory.EnumerateFiles(users, "telemetry.db", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).First();
}

// The same queries as tools/session-replay's trace.
static IEnumerable<string> Saved(string path)
{
    using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
    c.Open();
    var sessions = new List<(long Id, string Text)>();
    using (var cmd = c.CreateCommand())
    {
        cmd.CommandText = "SELECT id, game_name, track, track_variation, car, car_class, session_type, track_length FROM sessions ORDER BY id";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            sessions.Add((r.GetInt64(0), $"{Get(r, 1)} | {Get(r, 2)} {Get(r, 3)} | {Get(r, 4)} ({Get(r, 5)}) | {Get(r, 6)} | {Get(r, 7)} m"));
    }
    var lines = new List<string>();
    int n = 0;
    foreach (var (id, text) in sessions)
    {
        lines.Add($"session {++n}: {text}");
        lines.AddRange(Rows(c, $"SELECT lap_number, lap_time, valid, sector1, sector2, sector3 FROM lap_times WHERE session_id = {id} ORDER BY id").Select(l => "  lap " + l));
        lines.AddRange(Rows(c, $"SELECT lap, COUNT(*), ROUND(MIN(lap_distance)), ROUND(MAX(lap_distance)) FROM telemetry WHERE session_id = {id} GROUP BY lap ORDER BY lap").Select(l => "  telemetry lap " + l));
        lines.AddRange(Rows(c, $"SELECT setup_brake_bias, setup_fuel_capacity, setup_fuel_start, setup_tyre_compound_fl FROM sessions WHERE id = {id}").Select(l => "  setup " + l));
    }
    return lines;
}

static List<string> Rows(SqliteConnection c, string sql)
{
    var rows = new List<string>();
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    using var r = cmd.ExecuteReader();
    while (r.Read()) rows.Add(string.Join(" ", Enumerable.Range(0, r.FieldCount).Select(i => Get(r, i))));
    return rows;
}

static string Get(SqliteDataReader r, int i) => r.IsDBNull(i) ? "-" : r.GetValue(i) switch
{
    double d => d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
    var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "",
};

/// <summary>Every call the recorder makes to the app, with the frame it came on.</summary>
sealed class PrintingHooks(Func<long> frame, bool quiet) : SessionRecorder.IHooks
{
    private void Say(string text) { if (!quiet) Console.WriteLine($"[{frame(),6}] {text}"); }

    public void Log(string action, string detail) => Say($"log {action}: {detail}");
    public void SessionStarting(TelemetryData t) => Say($"starting {t.TrackName} / {t.CarName} / {t.SessionState}");
    public void SessionStarted(TelemetryData t, int sessionId) => Say($"started session {sessionId}");
    public void LapSaved(TelemetryData t, int storedLap, bool valid, bool first) =>
        Say($"lap saved {storedLap}: {t.LastLapTime:F3} s{(valid ? "" : " invalid")}{(first ? " (first)" : "")}");
    public void LapCountChangedUnsaved(TelemetryData t) => Say($"lap count {t.LapsCompleted}, no lap saved");
    public void SessionClosing() { }
    public void SessionEnding(int sessionId) => Say($"ending session {sessionId}");
    public void SessionEnded(int sessionId, int records) => Say($"ended session {sessionId}: {records} frames");
    public void SessionCleared() => Say("cleared");
    public void TelemetrySaved(int records) { }
    public void SetupSaved(TelemetryData t) => Say($"setup saved (brake bias {t.BrakeBias:F2})");
}
