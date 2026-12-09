// Tests the log rotation of the diagnostic logs (no game, no server, everything in a temp folder).
//
//   LogRotationTest     all tests
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PitCrewSharp.Services;

// Child mode of the multi-process check below: LogRotationTest --writer <file> <tag> <count>
if (args.Length == 4 && args[0] == "--writer")
{
    var childLog = new RotatingLog(args[1], maxBytes: 1L << 30);
    for (var i = 0; i < int.Parse(args[3]); i++) childLog.Append($"{args[2]} {i:D5}\n");
    return 0;
}

var work =Path.Combine(Path.GetTempPath(), "pitcrew-logrotation-test-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(work);

// AppLog has to be pointed at the temp folder before anything logs through it, or the tests below
// would rotate the real %LocalAppData%\PitCrew logs.
var appLogFolder = Path.Combine(work, "applog");
Environment.SetEnvironmentVariable(AppLog.FolderVariable, appLogFolder);

int passed = 0, failed = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}" + (!ok && detail != null ? $"\n        {detail}" : ""));
}

void Section(string title) => Console.WriteLine($"\n== {title}");

var caseNo = 0;
string Fresh(string name = "sync.log")
{
    var dir = Path.Combine(work, "case" + ++caseNo);
    Directory.CreateDirectory(dir);
    return Path.Combine(dir, name);
}

// A numbered line of exactly 100 bytes, so the cap can be hit to the byte.
string Line(int i) => $"line {i:D7} ".PadRight(99, '.') + "\n";
string ReadAll(string path) => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
long Size(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
int[] Numbers(string text) => Regex.Matches(text, @"^line (\d{7}) ", RegexOptions.Multiline).Select(m => int.Parse(m.Groups[1].Value)).ToArray();
bool Consecutive(int[] n) => n.Zip(n.Skip(1), (a, b) => b == a + 1).All(x => x);
string Fmt(int[] n) => n.Length == 0 ? "(none)" : $"{n[0]}..{n[^1]} ({n.Length} lines)";

// Oldest first: the highest generation, down to .1, then the current file.
string Everything(RotatingLog log, int generations)
{
    var sb = new StringBuilder();
    for (var n = generations; n >= 1; n--) sb.Append(ReadAll(log.GenerationPath(n)));
    return sb.Append(ReadAll(log.FilePath)).ToString();
}

int FileCount(RotatingLog log) => Directory.GetFiles(Path.GetDirectoryName(log.FilePath)!).Length;

// ── Rotation at the cap ────────────────────────────────────────────────────────────────
Section("Rotation at the cap");
{
    var path = Fresh();
    var log = new RotatingLog(path, maxBytes: 1000, generations: 2);
    Check("generations are named sync.1.log, sync.2.log", Path.GetFileName(log.GenerationPath(1)) == "sync.1.log"
        && Path.GetFileName(log.GenerationPath(2)) == "sync.2.log", log.GenerationPath(1));

    for (var i = 0; i < 10; i++) log.Append(Line(i));
    Check("ten 100-byte lines fill a 1000-byte cap without rotating", Size(path) == 1000 && !File.Exists(log.GenerationPath(1)));

    log.Append(Line(10));
    Check("the eleventh line triggers the rotation", File.Exists(log.GenerationPath(1)));
    var old = Numbers(ReadAll(log.GenerationPath(1)));
    Check("sync.1.log holds the ten old lines, whole", old.SequenceEqual(Enumerable.Range(0, 10)) && Size(log.GenerationPath(1)) == 1000, Fmt(old));
    var current = Numbers(ReadAll(path));
    Check("the line that caused it is the first of the new file", current.SequenceEqual(new[] { 10 }), Fmt(current));

    var deep = new RotatingLog(Path.Combine(work, "does", "not", "exist", "x.log"));
    deep.Append("hello\n");
    Check("a folder that does not exist yet is created", ReadAll(deep.FilePath) == "hello\n");

    var plain = new RotatingLog(Path.Combine(work, "noextension"));
    Check("a name without extension gets .1 appended", Path.GetFileName(plain.GenerationPath(1)) == "noextension.1");
}

// ── The newest lines, generations ──────────────────────────────────────────────────────
Section("Generations and the newest lines");
{
    var log = new RotatingLog(Fresh(), maxBytes: 1000, generations: 2);
    var missing = new List<int>();
    long biggest = 0;
    for (var i = 0; i < 300; i++)
    {
        log.Append(Line(i));
        if (!ReadAll(log.FilePath).EndsWith(Line(i))) missing.Add(i);
        biggest = Math.Max(biggest, Size(log.FilePath));
    }
    Check("after every append the newest line is the last line of the current file", missing.Count == 0, string.Join(",", missing.Take(10)));
    Check("the current file never goes over the cap", biggest <= 1000, biggest.ToString());
    var all = Numbers(Everything(log, 2));
    Check("two generations keep the last 30 lines, in order, without gaps", all.SequenceEqual(Enumerable.Range(270, 30)), Fmt(all));
    Check("nothing older is left behind (no .3, no temp files)", !File.Exists(log.GenerationPath(3)) && FileCount(log) == 3, FileCount(log).ToString());
}
{
    var log = new RotatingLog(Fresh(), maxBytes: 1000, generations: 1);
    for (var i = 0; i < 300; i++) log.Append(Line(i));
    var all = Numbers(Everything(log, 1));
    Check("one generation keeps the last 20 lines", all.SequenceEqual(Enumerable.Range(280, 20)) && !File.Exists(log.GenerationPath(2)), Fmt(all));
}
{
    var log = new RotatingLog(Fresh(), maxBytes: 1000, generations: 3);
    for (var i = 0; i < 300; i++) log.Append(Line(i));
    var all = Numbers(Everything(log, 3));
    Check("three generations keep the last 40 lines", all.SequenceEqual(Enumerable.Range(260, 40)) && !File.Exists(log.GenerationPath(4)), Fmt(all));
}
{
    var log = new RotatingLog(Fresh(), maxBytes: 1000, generations: 2);
    log.Append("[10:00:00.000] Jack   Ça va très bien — grazie mille\n");
    for (var i = 0; i < 12; i++) log.Append(Line(i));
    Check("non-ASCII text is written as UTF-8 without a byte order mark",
        File.ReadAllBytes(log.GenerationPath(1)).Take(3).SequenceEqual(Encoding.UTF8.GetBytes("[10")) && ReadAll(log.GenerationPath(1)).Contains("très bien — grazie"));
}

// ── A log from before the rotation existed ─────────────────────────────────────────────
Section("A huge log from before the rotation existed");
{
    var path = Fresh();
    using (var w = new StreamWriter(path, false, new UTF8Encoding(false)))
        for (var i = 0; i < 400_000; i++) w.Write(Line(i));
    var startMb = Size(path) / (1024 * 1024);

    var log = new RotatingLog(path);   // the defaults: 5 MB and two generations
    var sw = Stopwatch.StartNew();
    log.Append("[now] first line after the update\n");
    sw.Stop();
    Check($"the first line rotates a {startMb} MB file in {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds < 3000);
    Check("the current file holds only the new line", ReadAll(path) == "[now] first line after the update\n");

    var gen1 = log.GenerationPath(1);
    Check($"the old file was cut down to the cap ({Size(gen1) / 1024} KB), not kept whole",
        Size(gen1) <= RotatingLog.DefaultMaxBytes && Size(gen1) >= RotatingLog.DefaultMaxBytes - 200);
    var kept = Numbers(ReadAll(gen1));
    Check("what is kept is the end of the log, from a whole line, in order", ReadAll(gen1).StartsWith("line ") && Consecutive(kept) && kept[^1] == 399_999, Fmt(kept));
    Check("no temp file is left behind", !File.Exists(gen1 + ".tmp"));
    Check("the whole folder is now about the cap, not 40 MB", Directory.GetFiles(Path.GetDirectoryName(path)!).Sum(f => new FileInfo(f).Length) < RotatingLog.DefaultMaxBytes + 1024);

    for (var i = 0; i < 20; i++) log.Append(Line(i));
    Check("the lines after that just go into the new file", Size(gen1) <= RotatingLog.DefaultMaxBytes && !File.Exists(log.GenerationPath(2)) && Size(path) > 2000);
}

// ── Cheap ──────────────────────────────────────────────────────────────────────────────
Section("The size check is cheap");
{
    var path = Fresh();
    var log = new RotatingLog(path, maxBytes: 100_000, generations: 2);
    log.Append("first\n");
    File.AppendAllText(path, new string('x', 150_000) + "\n");   // somebody else writes a lot behind its back
    for (var i = 0; i < RotatingLog.ResyncEvery + 5; i++) log.Append(Line(i));
    Check($"growth behind its back is noticed within {RotatingLog.ResyncEvery} lines", File.Exists(log.GenerationPath(1)));
    Check("the file that was over the cap is cut to it while rotating", Size(log.GenerationPath(1)) <= 100_000 && !File.Exists(log.GenerationPath(1) + ".tmp"));
    Check("the newest line is in the current file", ReadAll(path).EndsWith(Line(RotatingLog.ResyncEvery + 4)));

    var lines = Enumerable.Range(0, 20_000).Select(Line).ToArray();   // 2 MB, under the default cap
    var baselinePath = Fresh("baseline.log");
    var sw = Stopwatch.StartNew();
    foreach (var l in lines) File.AppendAllText(baselinePath, l);
    var baselineMs = sw.ElapsedMilliseconds;
    var timed = new RotatingLog(Fresh("timed.log"));
    sw.Restart();
    foreach (var l in lines) timed.Append(l);
    var ownMs = sw.ElapsedMilliseconds;
    Check($"20000 appends: {ownMs} ms, against {baselineMs} ms for plain File.AppendAllText", ownMs <= baselineMs * 2 + 300);
    Check("and they all arrived", Numbers(ReadAll(timed.FilePath)).Length == 20_000);
}

// ── Many threads ───────────────────────────────────────────────────────────────────────
Section("Concurrent writers");
{
    var log = new RotatingLog(Fresh(), maxBytes: 64 * 1024, generations: 3);
    const int threads = 8, perThread = 3000;
    var pad = new string('x', 40);
    Task.WaitAll(Enumerable.Range(0, threads).Select(t => Task.Run(() =>
    {
        for (var i = 0; i < perThread; i++) log.Append($"T{t} {i:D5} {pad}\n");
    })).ToArray());

    var pattern = new Regex(@"^T(\d) (\d{5}) x{40}$");
    var lines = Everything(log, 3).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    var bad = lines.Where(l => !pattern.IsMatch(l)).ToList();
    Check($"8 threads x {perThread} lines: every retained line is whole", bad.Count == 0, bad.FirstOrDefault());
    var perThreadIndexes = lines.Select(l => pattern.Match(l)).Where(m => m.Success)
        .GroupBy(m => int.Parse(m.Groups[1].Value))
        .ToDictionary(g => g.Key, g => g.Select(m => int.Parse(m.Groups[2].Value)).ToArray());
    // What is retained is the end of the global order, so per thread it is a run that ends at that thread's last line.
    // (A thread that finished early may have nothing left at all: its lines are in generations that were dropped.)
    Check("per thread the retained lines are in order, without gaps or duplicates, up to its last line",
        perThreadIndexes.Count >= 1 && perThreadIndexes.All(p => Consecutive(p.Value) && p.Value[^1] == perThread - 1),
        string.Join(" ", perThreadIndexes.Select(p => $"T{p.Key}:{p.Value[0]}..{p.Value[^1]}")));
    Check("nothing was dropped inside the window: three full files plus the current one",
        lines.Length >= 3 * (64 * 1024 / 50), lines.Length.ToString());
    var dir = Path.GetDirectoryName(log.FilePath)!;
    Check("it rotated three times over and every file is within the cap",
        File.Exists(log.GenerationPath(3)) && !File.Exists(log.GenerationPath(4)) && Directory.GetFiles(dir).All(f => new FileInfo(f).Length <= 64 * 1024),
        string.Join(", ", Directory.GetFiles(dir).Select(f => $"{Path.GetFileName(f)} {new FileInfo(f).Length}")));
}

// ── Several processes ──────────────────────────────────────────────────────────────────
Section("Several processes");
{
    // The app has no single-instance guard, and the test tools log next to a running app: real processes
    // appending to one file. (No rotation here: the cap is huge. Rotation across processes is best effort.)
    var path = Fresh();
    const int processes = 3, perProcess = 3000;
    var exe = Environment.ProcessPath!;
    var viaDotnet = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
    var children = Enumerable.Range(0, processes).Select(p =>
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        if (viaDotnet) psi.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location);
        foreach (var a in new[] { "--writer", path, "P" + p, perProcess.ToString() }) psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }).ToList();
    foreach (var c in children) c.WaitForExit();

    var lines = ReadAll(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    var pattern = new Regex(@"^P(\d) (\d{5})$");
    var whole = lines.Where(l => pattern.IsMatch(l)).ToList();
    Check("the writer processes exit cleanly", children.All(c => c.ExitCode == 0), string.Join(",", children.Select(c => c.ExitCode)));
    Check($"{processes} processes x {perProcess} lines into one file: every line is whole ({whole.Count} of {lines.Length})", whole.Count == lines.Length);
    var perProcessIndexes = whole.Select(l => pattern.Match(l)).GroupBy(m => m.Groups[1].Value)
        .ToDictionary(g => g.Key, g => g.Select(m => int.Parse(m.Groups[2].Value)).OrderBy(x => x).ToArray());
    Check($"and none of them is lost or overwritten ({whole.Count} of {processes * perProcess})",
        perProcessIndexes.Count == processes && perProcessIndexes.All(p => p.Value.SequenceEqual(Enumerable.Range(0, perProcess))),
        string.Join(" ", perProcessIndexes.Select(p => $"P{p.Key}:{p.Value.Length}")));
}

// ── A file that is in use ──────────────────────────────────────────────────────────────
Section("A locked file");
{
    // Locked completely: nothing can be written. The line is dropped, but nothing throws and the file survives.
    var path = Fresh();
    var log = new RotatingLog(path, maxBytes: 1000, generations: 2);
    log.Append(Line(0));
    var threw = false;
    using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        try { for (var i = 1; i <= 5; i++) log.Append(Line(i)); } catch { threw = true; }
    }
    log.Append(Line(9));
    Check("appending to a file that is locked exclusively does not throw", !threw);
    Check("the file is intact and writable again once the lock is gone", Numbers(ReadAll(path)).SequenceEqual(new[] { 0, 9 }), Fmt(Numbers(ReadAll(path))));
}
{
    // Another writer has the file open right now (a second process, the second half of a concurrent pair).
    var path = Fresh();
    var log = new RotatingLog(path, maxBytes: 1000, generations: 2);
    log.Append(Line(0));
    using (var other = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
    {
        for (var i = 1; i <= 5; i++) log.Append(Line(i));
    }
    Check("appends work while another writer has the file open", Numbers(ReadAll(path)).SequenceEqual(Enumerable.Range(0, 6)), Fmt(Numbers(ReadAll(path))));
}
{
    // Somebody watches the log with a program that allows reading and writing but not renaming.
    var path = Fresh();
    var log = new RotatingLog(path, maxBytes: 1000, generations: 2);
    for (var i = 0; i < 10; i++) log.Append(Line(i));
    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
    {
        log.Append(Line(10));
        log.Append(Line(11));
        var during = Numbers(ReadAll(path));
        Check("a file that cannot be renamed keeps receiving the lines (no rotation, no lost lines)",
            during.SequenceEqual(Enumerable.Range(0, 12)) && !File.Exists(log.GenerationPath(1)), Fmt(during));
    }
    for (var i = 12; i < 17; i++) log.Append(Line(i));
    Check("a failed rotation is not retried on every line (it would cost a failed rename per line)", !File.Exists(log.GenerationPath(1)));
    var last = 12 + RotatingLog.ResyncEvery + 4;
    for (var i = 17; i <= last; i++) log.Append(Line(i));
    Check("after the lock is gone it rotates by itself", File.Exists(log.GenerationPath(1)));
    Check("the newest line is in the current file", ReadAll(path).EndsWith(Line(last)));
    Check("the oversized file was cut to the cap on its way to sync.1.log", Size(log.GenerationPath(1)) <= 1000 && !File.Exists(log.GenerationPath(1) + ".tmp"),
        Size(log.GenerationPath(1)).ToString());
}
{
    // An older generation is open in some viewer: it cannot be shifted, so the rotation waits.
    var path = Fresh();
    var log = new RotatingLog(path, maxBytes: 1000, generations: 2);
    for (var i = 0; i < 11; i++) log.Append(Line(i));
    using (new FileStream(log.GenerationPath(1), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        for (var i = 11; i < 30; i++) log.Append(Line(i));
        var current = Numbers(ReadAll(path));
        var first = Numbers(ReadAll(log.GenerationPath(1)));
        Check("a locked older generation stops the rotation, not the logging; nothing was moved half way",
            current.SequenceEqual(Enumerable.Range(10, 20)) && first.SequenceEqual(Enumerable.Range(0, 10)) && !File.Exists(log.GenerationPath(2)),
            $"current {Fmt(current)}, sync.1.log {Fmt(first)}");
    }
}
{
    // A viewer that shares like the bug report does (read, write, delete) blocks nothing at all.
    var path = Fresh();
    var log = new RotatingLog(path, maxBytes: 1000, generations: 2);
    log.Append(Line(0));
    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
    {
        for (var i = 1; i <= 25; i++) log.Append(Line(i));
    }
    var all = Numbers(Everything(log, 2));
    Check("a reader that shares reading, writing and deleting does not get in the way of appends or rotation (it rotated twice)",
        all.SequenceEqual(Enumerable.Range(0, 26)) && File.Exists(log.GenerationPath(2)), Fmt(all));
}
{
    var blocker = Fresh("blocker");
    File.WriteAllText(blocker, "I am a file, not a folder");
    var unreachable = new RotatingLog(Path.Combine(blocker, "sub", "x.log"));
    var threw = false;
    try { unreachable.Append("a\n"); unreachable.Append("b\n"); } catch { threw = true; }
    Check("a folder that cannot be created does not throw", !threw);

    var readOnly = Fresh();
    File.WriteAllText(readOnly, "x\n");
    File.SetAttributes(readOnly, FileAttributes.ReadOnly);
    threw = false;
    try { new RotatingLog(readOnly).Append("y\n"); } catch { threw = true; }
    File.SetAttributes(readOnly, FileAttributes.Normal);
    Check("a read-only file does not throw and is left as it was", !threw && ReadAll(readOnly) == "x\n");

    var empty = new RotatingLog(Fresh());
    empty.Append("");
    empty.Append(null!);
    Check("empty and null text are ignored", !File.Exists(empty.FilePath));
}

// ── The bug report ─────────────────────────────────────────────────────────────────────
Section("The bug report still reads only the current files");
{
    var folder = Path.Combine(work, "reportlogs");
    Directory.CreateDirectory(folder);

    // A real rotated sync.log, plus the kinds of leftovers rotation makes.
    var sync = new RotatingLog(Path.Combine(folder, "sync.log"), maxBytes: 1000, generations: 2);
    for (var i = 0; i < 35; i++) sync.Append(Line(i));
    File.WriteAllText(Path.Combine(folder, "coaching.log"), "[10:00:01.000] Jack   Brake later.\n");
    File.WriteAllText(Path.Combine(folder, "coaching.1.log"), "OLD COACHING\n");
    File.WriteAllText(Path.Combine(folder, "vr_debug.1.log"), "OLD VR\n");   // rotated away, nothing current yet

    var logs = BugReportBuilder.CollectLogs(folder);
    Check("only sync.log and coaching.log are read", logs.Keys.OrderBy(k => k).SequenceEqual(new[] { "coaching.log", "sync.log" }), string.Join(",", logs.Keys));
    var fromSync = Numbers(logs["sync.log"]);
    Check("sync.log is the current file: the newest lines, none of the generations", fromSync.SequenceEqual(new[] { 30, 31, 32, 33, 34 }), Fmt(fromSync));
    Check("no text from a rotated file gets in", logs.Values.All(v => !v.Contains("OLD ")));
    Check("the log list names no rotated file", BugReportBuilder.LogFiles.All(f => !Regex.IsMatch(f.File, @"\.\d+\.log$")));
}

// ── AppLog, and the two writers of sync.log ────────────────────────────────────────────
Section("AppLog");
{
    Directory.CreateDirectory(appLogFolder);
    var syncFile = Path.Combine(appLogFolder, "sync.log");

    // sync.log 22 KB under the 5 MB cap, before anything logs through AppLog.
    var sb = new StringBuilder();
    for (var i = 0; i < 52_200; i++) sb.Append(Line(i));
    File.WriteAllText(syncFile, sb.ToString(), new UTF8Encoding(false));
    var startSize = Size(syncFile);

    Check("AppLog follows PITCREW_LOG_DIR", AppLog.Folder == appLogFolder, AppLog.Folder);
    // 26 October 2026: a tool without PITCREW_LOG_DIR wrote "Test car" lines into the owner's sync.log
    var playersFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew");
    Check("without PITCREW_LOG_DIR only the apps write into the player's logs; a tool writes to %TEMP%",
        AppLog.FolderFor(null, "PitCrew") == playersFolder && AppLog.FolderFor("", "PitCrew.Linux") == playersFolder
        && AppLog.FolderFor(null, "PracticeSim").StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)
        && AppLog.FolderFor(null, null).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)
        && AppLog.FolderFor(@"C:\x", "PitCrew") == @"C:\x",
        AppLog.FolderFor(null, "PracticeSim"));
    Check("the logs keep their names: sync.log, coaching.log, vr_debug.log",
        AppLog.Sync.FilePath == syncFile
        && AppLog.Coaching.FilePath == Path.Combine(appLogFolder, "coaching.log")
        && AppLog.Vr.FilePath == Path.Combine(appLogFolder, "vr_debug.log"));

    // The two writers of sync.log: the API client (SyncFileLog) and the main window (SyncLog), at the same time.
    const int each = 300;
    var api = new PitCrewApiClient();
    var apiWriter = Task.Run(async () =>
    {
        for (var i = 0; i < each; i++) await api.SendTelemetryBatchAsync(1, new List<TelemetryPayload>());   // not logged in: only writes "SKIP" to sync.log
    });
    var windowWriter = Task.Run(() =>
    {
        for (var i = 0; i < each; i++) AppLog.Sync.Append($"[10:00:00.000] MainWindow line {i:D3}{Environment.NewLine}");
    });
    Task.WaitAll(apiWriter, windowWriter);

    var gen1 = AppLog.Sync.GenerationPath(1);
    Check($"together they crossed the 5 MB cap of a {startSize / 1024} KB file: one rotation", File.Exists(gen1) && !File.Exists(AppLog.Sync.GenerationPath(2)));
    var text = ReadAll(gen1) + ReadAll(syncFile);
    var fromApi = Regex.Matches(text, "SendTelemetryBatch SKIP").Count;
    var fromWindow = Regex.Matches(text, "MainWindow line").Count;
    Check("every line of both writers survived the rotation, exactly once", fromApi == each && fromWindow == each, $"api {fromApi}, window {fromWindow}");
    var allowed = new Regex(@"^(line \d{7} \.+|\[\d\d:\d\d:\d\d\.\d{3}\] (SendTelemetryBatch SKIP: IsLoggedIn=False, data\.Count=0|MainWindow line \d{3}))\r?$");
    var broken = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !allowed.IsMatch(l)).ToList();
    Check("no torn or mixed-up lines", broken.Count == 0, broken.FirstOrDefault());
    Check("the current file is small again and the old one is within the cap", Size(syncFile) < 100 * 1024 && Size(gen1) <= RotatingLog.DefaultMaxBytes,
        $"{Size(syncFile)} / {Size(gen1)}");

    AppLog.Coaching.Append("[10:00:00.000] Jack   Brake later.\r\n");
    AppLog.Vr.Append("[10:00:00.000] VrDetection: headset found\n");
    Check("coaching.log and vr_debug.log are written", ReadAll(AppLog.Coaching.FilePath).Contains("Brake later") && ReadAll(AppLog.Vr.FilePath).Contains("headset found"));
}

try { Directory.Delete(work, true); } catch { /* temp folder; not worth failing over */ }
Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
