// Recorded sessions through the whole app, to see that a change to the app's session handling changes nothing
// (Docs/LINUX-SUPPORT.md, stage 1). The coaching sims run the coaching engine; this runs PitCrew.exe itself.
//
//   SessionReplay <id>[,<id>...] [--db telemetry.db] [--app PitCrew.exe] [--out folder]
//       copies those sessions into a small database of their own (kept: the same input every run, also after the data
//       retention has thinned the originals), makes a throwaway profile, runs PitCrew.exe --replay in it (debug build,
//       minimised, no login, no voices) and waits until it closes itself. Then writes <out>\trace.txt: the sessions, laps and
//       telemetry rows the app saved, every coach line (coaching.log) and the session and lap decisions (sync.log), all
//       without times. Takes as long as the sessions took to drive.
//   SessionReplay --compare <trace.txt> <trace.txt>
//       identical, or the lines that differ.
//
// The app runs with USERPROFILE, LOCALAPPDATA and APPDATA in <out>\profile, so the real profile is never touched.

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

Console.OutputEncoding = Encoding.UTF8;
string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

if (args.Length >= 3 && args[0] == "--compare") return Compare(args[1], args[2]);
if (args.Length == 0 || args[0].StartsWith("--"))
{
    Console.WriteLine("SessionReplay <id>[,<id>...] [--db telemetry.db] [--app PitCrew.exe] [--out folder]");
    Console.WriteLine("SessionReplay --compare <trace.txt> <trace.txt>");
    return 2;
}

var ids = args[0].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList();
string root = FindAppRoot();
string sourceDb = Arg("--db") ?? FindUserDatabase();
string app = Arg("--app") ?? Path.Combine(root, "PitCrew.App", "bin", "Debug", "net10.0-windows", "PitCrew.exe");
string work = Path.Combine(Path.GetTempPath(), "pitcrew-replay");
string outDir = Path.GetFullPath(Arg("--out") ?? Path.Combine(work, $"run-{DateTime.Now:yyyyMMdd-HHmmss}"));
if (!File.Exists(app)) { Console.WriteLine($"No app at {app} (build PitCrew.App in Debug)"); return 1; }

// 1. The sessions in a database of their own.
string replayDb = Path.Combine(work, $"sessions-{string.Join("-", ids)}.db");
Directory.CreateDirectory(work);
if (!File.Exists(replayDb))
{
    Console.WriteLine($"Copying sessions {string.Join(",", ids)} from {sourceDb}");
    CopySessions(sourceDb, replayDb, ids);
}
long frames;
using (var c = Open(replayDb, readOnly: true))
    frames = Scalar(c, $"SELECT COUNT(*) FROM telemetry WHERE session_id IN ({string.Join(",", ids)})");
Console.WriteLine($"{replayDb}: {frames} frames (about {frames / 20 / 60} min at 20 Hz)");

// 2. A throwaway profile and the app in it.
if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
string home = Path.Combine(outDir, "profile", "home"), local = Path.Combine(outDir, "profile", "local"),
    roaming = Path.Combine(outDir, "profile", "roaming"), logs = Path.Combine(outDir, "logs");
foreach (var d in new[] { home, local, roaming, logs }) Directory.CreateDirectory(d);

var psi = new ProcessStartInfo(app) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(app)! };
psi.ArgumentList.Add("--replay");
psi.ArgumentList.Add(replayDb);
psi.ArgumentList.Add(string.Join(",", ids));
psi.Environment["USERPROFILE"] = home;
psi.Environment["LOCALAPPDATA"] = local;
psi.Environment["APPDATA"] = roaming;
psi.Environment["PITCREW_LOG_DIR"] = logs;
psi.Environment["PITCREW_REPLAY_PROFILE"] = "1";

var limit = TimeSpan.FromSeconds(frames * 0.15 + 300);
Console.WriteLine($"Running {app} (stops itself; at most {limit.TotalMinutes:F0} min)");
var sw = Stopwatch.StartNew();
using (var process = Process.Start(psi)!)
{
    if (!process.WaitForExit(limit))
    {
        Console.WriteLine("The app did not finish in time: stopped.");
        try { process.Kill(entireProcessTree: true); } catch { }
    }
    Console.WriteLine($"App closed after {sw.Elapsed.TotalMinutes:F1} min, exit code {(process.HasExited ? process.ExitCode : -1)}");
}

// 3. The trace.
string trace = Path.Combine(outDir, "trace.txt");
File.WriteAllLines(trace, Trace(local, logs), new UTF8Encoding(false));
Console.WriteLine($"Trace: {trace}");
return 0;

static IEnumerable<string> Trace(string localAppData, string logs)
{
    var db = Directory.Exists(localAppData)
        ? Directory.EnumerateFiles(localAppData, "telemetry.db", SearchOption.AllDirectories).FirstOrDefault()
        : null;
    yield return "== saved";
    if (db == null) { yield return "no database"; }
    else
    {
        using var c = Open(db, readOnly: true);
        var sessions = new List<(long Id, string Text)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, game_name, track, track_variation, car, car_class, session_type, track_length FROM sessions ORDER BY id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                sessions.Add((r.GetInt64(0), $"{Get(r, 1)} | {Get(r, 2)} {Get(r, 3)} | {Get(r, 4)} ({Get(r, 5)}) | {Get(r, 6)} | {Get(r, 7)} m"));
        }
        int n = 0;
        foreach (var (id, text) in sessions)
        {
            yield return $"session {++n}: {text}";
            foreach (var line in Rows(c, $"SELECT lap_number, lap_time, valid, sector1, sector2, sector3 FROM lap_times WHERE session_id = {id} ORDER BY id"))
                yield return "  lap " + line;
            foreach (var line in Rows(c, $"SELECT lap, COUNT(*), ROUND(MIN(lap_distance)), ROUND(MAX(lap_distance)) FROM telemetry WHERE session_id = {id} GROUP BY lap ORDER BY lap"))
                yield return "  telemetry lap " + line;
            foreach (var line in Rows(c, $"SELECT setup_brake_bias, setup_fuel_capacity, setup_fuel_start, setup_tyre_compound_fl FROM sessions WHERE id = {id}"))
                yield return "  setup " + line;
        }
    }

    var stamp = new Regex(@"^\[\d\d:\d\d:\d\d(\.\d+)?\]\s*");
    yield return "== coaching.log";
    foreach (var line in ReadLines(Path.Combine(logs, "coaching.log")))
        yield return stamp.Replace(line, "");

    // The decisions the session handling logs, and anything that went wrong; not the startup, the paths or the timings.
    var wanted = new Regex(@"^(Recording|RecordingSkipped|LapRejected|LapCounterBack|SessionChange|TelemetryDbError|CoachMemoryError|" +
        @"Awareness|Spotter|Replay|RaceLobby|Jack|Carlo|Fred|Ed|Max)\b|exception|error", RegexOptions.IgnoreCase);
    yield return "== sync.log";
    foreach (var raw in ReadLines(Path.Combine(logs, "sync.log")))
    {
        var line = stamp.Replace(raw, "");
        if (wanted.IsMatch(line)) yield return line;
    }
}

static IEnumerable<string> ReadLines(string path)
{
    if (!File.Exists(path)) return new[] { "(none)" };
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    using var reader = new StreamReader(stream, Encoding.UTF8);
    return reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
}

static List<string> Rows(SqliteConnection c, string sql)
{
    var rows = new List<string>();
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    using var r = cmd.ExecuteReader();
    while (r.Read())
        rows.Add(string.Join(" ", Enumerable.Range(0, r.FieldCount).Select(i => Get(r, i))));
    return rows;
}

static string Get(SqliteDataReader r, int i) => r.IsDBNull(i) ? "-" : r.GetValue(i) switch
{
    double d => d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
    var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "",
};

static int Compare(string a, string b)
{
    var x = File.ReadAllLines(a);
    var y = File.ReadAllLines(b);
    if (x.SequenceEqual(y)) { Console.WriteLine($"identical ({x.Length} lines)"); return 0; }

    // Lines one has more often than the other, per section, in their order: enough to see what changed.
    int shown = 0;
    foreach (var section in x.Concat(y).Where(l => l.StartsWith("== ")).Distinct())
    {
        var xs = Section(x, section);
        var ys = Section(y, section);
        if (xs.SequenceEqual(ys)) { Console.WriteLine($"{section}: identical ({xs.Count} lines)"); continue; }
        var left = Bag(ys);
        var onlyX = xs.Where(l => !Take(left, l)).ToList();
        var right = Bag(xs);
        var onlyY = ys.Where(l => !Take(right, l)).ToList();
        Console.WriteLine($"{section}: {xs.Count} vs {ys.Count} lines, {onlyX.Count} only in the first, {onlyY.Count} only in the second" +
            (onlyX.Count == 0 && onlyY.Count == 0 ? " (same lines, another order)" : ""));
        foreach (var l in onlyX.Take(25)) { Console.WriteLine($"  - {l}"); shown++; }
        foreach (var l in onlyY.Take(25)) { Console.WriteLine($"  + {l}"); shown++; }
    }
    return 1;

    static List<string> Section(string[] lines, string name) =>
        lines.SkipWhile(l => l != name).Skip(1).TakeWhile(l => !l.StartsWith("== ")).ToList();
    static Dictionary<string, int> Bag(List<string> lines) => lines.GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count());
    static bool Take(Dictionary<string, int> bag, string line)
    {
        if (!bag.TryGetValue(line, out var n) || n == 0) return false;
        bag[line] = n - 1;
        return true;
    }
}

static void CopySessions(string source, string target, List<int> ids)
{
    string list = string.Join(",", ids);
    using var c = Open(target, readOnly: false);
    using var cmd = c.CreateCommand();
    cmd.CommandText = $@"ATTACH DATABASE $src AS src;
        CREATE TABLE sessions AS SELECT * FROM src.sessions WHERE id IN ({list});
        CREATE TABLE lap_times AS SELECT * FROM src.lap_times WHERE session_id IN ({list});
        CREATE TABLE telemetry AS SELECT * FROM src.telemetry WHERE session_id IN ({list}) ORDER BY id;
        DETACH DATABASE src;";
    cmd.Parameters.AddWithValue("$src", source);   // only read from
    cmd.ExecuteNonQuery();
}

static SqliteConnection Open(string path, bool readOnly)
{
    var c = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        Pooling = false,
    }.ToString());
    c.Open();
    if (!readOnly)
    {
        using var uri = c.CreateCommand();
        uri.CommandText = "PRAGMA journal_mode = DELETE";
        uri.ExecuteNonQuery();
    }
    return c;
}

static long Scalar(SqliteConnection c, string sql)
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(cmd.ExecuteScalar());
}

static string FindAppRoot()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        if (File.Exists(Path.Combine(dir.FullName, "PitCrew.sln"))) return dir.FullName;
    throw new InvalidOperationException("PitCrew.sln not found above " + AppContext.BaseDirectory);
}

static string FindUserDatabase()
{
    var users = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users");
    var db = Directory.Exists(users)
        ? Directory.EnumerateFiles(users, "telemetry.db", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
        : null;
    return db ?? throw new InvalidOperationException("No telemetry.db under " + users + " (give one with --db)");
}
