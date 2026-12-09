// Tests the bug report pipeline (no server, no game needed).
//
//   BugReportTest                     all tests
//   BugReportTest --render out.png    draw the report window to a PNG (layout check)
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

// The API client logs to sync.log through AppLog. That goes to a temp folder: writing there would rotate
// (and cut down) the real %LocalAppData%\PitCrew\sync.log of whoever runs this.
var appLogFolder = Path.Combine(Path.GetTempPath(), "pitcrew-bugreport-test-applog-" + Guid.NewGuid().ToString("N")[..8]);
Environment.SetEnvironmentVariable(AppLog.FolderVariable, appLogFolder);

var renderIndex =Array.IndexOf(args, "--render");
if (renderIndex >= 0)
{
    var png = renderIndex + 1 < args.Length ? args[renderIndex + 1] : "bug-report-window.png";
    var lang = Array.IndexOf(args, "--lang") is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : "en";
    return RenderWindow.Run(png, lang, crash: args.Contains("--crash"), preview: args.Contains("--preview"),
        sent: args.Contains("--sent"), feature: args.Contains("--feature"));
}

int passed = 0, failed = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}" + (!ok && detail != null ? $"\n        {detail}" : ""));
}

void Section(string title) => Console.WriteLine($"\n== {title}");

var work = Path.Combine(Path.GetTempPath(), "pitcrew-bugreport-test-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(work);
LocalizationService.Instance.SetLanguage("en");

// ── Redaction ──────────────────────────────────────────────────────────────────────────
Section("Redaction");
{
    string? R(string s) => LogRedactor.Redact(s, windowsUser: "jantje", machineName: "GAME-PC-01");

    Check("Windows profile in a path", R(@"DBInit: OK path=C:\Users\jantje\AppData\Local\PitCrew\telemetry.db")
        == @"DBInit: OK path=C:\Users\<user>\AppData\Local\PitCrew\telemetry.db");
    Check("profile in JSON-escaped path", R("{\"path\":\"C:\\\\Users\\\\jantje\\\\AppData\"}") == "{\"path\":\"C:\\\\Users\\\\<user>\\\\AppData\"}",
        R("{\"path\":\"C:\\\\Users\\\\jantje\\\\AppData\"}"));
    Check("profile with forward slashes", R("C:/Users/jantje/x") == "C:/Users/<user>/x");
    Check("profile name with spaces", R(@"D:\Users\Jan de Vries\Documents\a.txt") == @"D:\Users\<user>\Documents\a.txt");
    Check("Windows user name outside paths", R("opened by Jantje today") == "opened by <user> today");
    Check("machine name", R("host GAME-PC-01 up") == "host <pc> up");
    Check("short Windows user names are left alone", LogRedactor.Redact("Jo went to the pits", "Jo", "PC") == "Jo went to the pits");
    Check("name inside another word is left alone", R("jantjes bike") == "jantjes bike");

    Check("Bearer token", !R("Authorization: Bearer abcdEFGH1234567890xyz")!.Contains("abcdEFGH"), R("Authorization: Bearer abcdEFGH1234567890xyz"));
    Check("JWT", !R("t=eyJhbGciOiJIUzI1NiJ9.eyJ1c2VyX2lkIjo3fQ.abcdefghijk")!.Contains("eyJ"));
    Check("Anthropic key", R("key sk-ant-api03-abcdefghijklmnopqrstuvwxyz0123") == "key <api-key>");
    Check("OpenAI key", R("sk-proj-abcdefghijklmnopqrstuvwxyz") == "<api-key>");
    Check("Google key", R("AIzaSyA1234567890abcdefghijklmnopqrstuvw") == "<api-key>");
    Check("key=value", R("api_key=hunter2secret next") == "api_key=<redacted> next", R("api_key=hunter2secret next"));
    Check("JSON secret keeps the name", R("{\"password\": \"hunter2\", \"x\": 1}") == "{\"password\": \"<redacted>\", \"x\": 1}",
        R("{\"password\": \"hunter2\", \"x\": 1}"));
    Check("email address", R("mail bob@example.com now") == "mail <email> now");

    Check("PitCrew account name is kept (the report belongs to that account anyway)",
        R("AutoLogin: OK user=André de Jong") == "AutoLogin: OK user=André de Jong");
    Check("ordinary log lines are untouched", R("Session 133 (ImolaAMS2): 16 orphaned lap times") == "Session 133 (ImolaAMS2): 16 orphaned lap times");
    Check("'TOKEN EXPIRED' log line is untouched", R("TOKEN EXPIRED: Server returned 401 — clearing token")
        == "TOKEN EXPIRED: Server returned 401 — clearing token");
    Check("max_tokens is not a token", R("max_tokens: 200") == "max_tokens: 200");
    Check("null and empty pass through", LogRedactor.Redact(null) == null && LogRedactor.Redact("") == "");

    var big = string.Concat(Enumerable.Repeat(@"[12:00:01.123] POST /api/x C:\Users\jantje\a.log Bearer abcdEFGH1234567890xyz sk-abcdefghijklmnopqrstu" + "\n", 5000));
    var sw = Stopwatch.StartNew();
    var cleaned = R(big);
    sw.Stop();
    Check($"a {big.Length / 1024} KB log is cleaned in {sw.ElapsedMilliseconds} ms", cleaned != null && sw.ElapsedMilliseconds < 2000
        && !cleaned.Contains("jantje") && !cleaned.Contains("abcdEFGH") && !cleaned.Contains("sk-abc"));
}

// ── Report #9 (25 October 2026): the record button and the crash title ─────────────────────
Section("Report #9");
{
    var crash = new CrashInfo
    {
        Type = "System.IO.FileNotFoundException",
        Message = @"Could not find file 'C:\Users\jantje\Documents\PitCrew\DebugLogs'.",
    };
    var title = BugReportBuilder.CrashTitle(crash, "jantje", "GAME-PC-01");
    Check("the suggested crash title has no Windows user name", title == @"FileNotFoundException: Could not find file 'C:\Users\<user>\Documents\PitCrew\DebugLogs'.", title);

    // Documents refuses the folder (here: a file stands where the folder should be), the app's own folder takes it
    var blocked = Path.Combine(work, "documents-blocked");
    File.WriteAllText(blocked, "not a folder");
    var fallback = Path.Combine(work, "debug-fallback");
    var recorder = new DebugRecorder { FallbackDirectory = fallback };
    Exception? thrown = null;
    try { recorder.StartRecording(Path.Combine(blocked, "DebugLogs")); }
    catch (Exception ex) { thrown = ex; }
    Check("the record button does not crash when Documents refuses the folder", thrown == null && recorder.IsRecording, thrown?.GetType().Name);
    Check("the recording goes to the app's own folder instead", recorder.OutputPath?.StartsWith(fallback) == true, recorder.OutputPath);
    var saved = recorder.StopRecording();
    Check("and is saved there", saved != null && File.Exists(saved), saved);
}

// ── Reading the end of a log ───────────────────────────────────────────────────────────
Section("ReadTail");
{
    Check("missing file is null", BugReportBuilder.ReadTail(Path.Combine(work, "nope.log"), 1000) == null);
    var empty = Path.Combine(work, "empty.log");
    File.WriteAllText(empty, "");
    Check("empty file is null", BugReportBuilder.ReadTail(empty, 1000) == null);

    var small = Path.Combine(work, "small.log");
    File.WriteAllText(small, "line 1\nline 2\n");
    Check("a small file comes back whole, without a truncation note", BugReportBuilder.ReadTail(small, 1000) == "line 1\nline 2\n");

    // 20 MB of numbered lines, like a sync.log that was never rotated.
    var huge = Path.Combine(work, "huge.log");
    using (var w = new StreamWriter(huge, false, new UTF8Encoding(false)))
        for (var i = 0; i < 300_000; i++) w.Write($"[00:00:00.000] line {i:D7} é ü — padding padding padding\n");
    var hugeKb = new FileInfo(huge).Length / 1024;
    var sw = Stopwatch.StartNew();
    var tail = BugReportBuilder.ReadTail(huge, 64 * 1024)!;
    sw.Stop();
    Check($"a {hugeKb / 1024} MB file is read in {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds < 500);
    Check("result stays within the cap", Encoding.UTF8.GetByteCount(tail) < 64 * 1024 + 200, $"{Encoding.UTF8.GetByteCount(tail)} bytes");
    Check("starts with a truncation note", tail.StartsWith("[... only the last 64 KB of "), tail[..Math.Min(60, tail.Length)]);
    var lines = tail.Split('\n');
    Check("first content line is a whole line", lines[1].StartsWith("[00:00:00.000] line "), lines[1]);
    Check("ends with the last line of the file", tail.TrimEnd().EndsWith("line 0299999 é ü — padding padding padding"));
    Check("no broken characters at the cut", !tail.Contains('\uFFFD'));

    // The app keeps sync.log open for appending while a report is made.
    var locked = Path.Combine(work, "locked.log");
    using (var writer = new FileStream(locked, FileMode.Create, FileAccess.Write, FileShare.Read))
    {
        writer.Write(Encoding.UTF8.GetBytes("still being written\n"));
        writer.Flush();
        Check("a log that is still open for writing can be read", BugReportBuilder.ReadTail(locked, 1000) == "still being written\n");
    }
}

// ── Building the report ────────────────────────────────────────────────────────────────
Section("Build");
var logs = Path.Combine(work, "logs");
Directory.CreateDirectory(logs);
{
    File.WriteAllText(Path.Combine(logs, "sync.log"),
        string.Concat(Enumerable.Repeat(@"[10:00:00.000] DBInit: OK path=C:\Users\jantje\AppData\Local\PitCrew\x.db" + "\n", 6000)) + "LAST SYNC LINE\n");
    File.WriteAllText(Path.Combine(logs, "coaching.log"), "[10:00:01.000] Jack   Brake later.\n");
    File.WriteAllText(Path.Combine(logs, "crash.log"), "=== 2026-09-13 ===\nNullReferenceException at C:\\Users\\jantje\\src\\X.cs\n");
    File.WriteAllText(Path.Combine(logs, "unrelated.log"), "this file is not on the list");
    // What the log rotation leaves next to the current files: never part of a report.
    File.WriteAllText(Path.Combine(logs, "sync.1.log"), "OLD SYNC GENERATION ONE\n");
    File.WriteAllText(Path.Combine(logs, "sync.2.log"), "OLD SYNC GENERATION TWO\n");
    File.WriteAllText(Path.Combine(logs, "coaching.1.log"), "OLD COACHING GENERATION\n");

    Dictionary<string, object?> Context() => new()
    {
        ["app_version"] = "0.8.2", ["os"] = "Windows 11 X64", ["ui_language"] = "nl", ["game"] = "AMS2",
        ["database"] = new Dictionary<string, object?> { ["path"] = @"C:\Users\jantje\AppData\Local\PitCrew\x.db", ["records"] = 42 },
        ["ai"] = new Dictionary<string, object?> { ["provider"] = "openai", ["model"] = "gpt-6-luna" },
    };

    var full = BugReportBuilder.Build(new BugReportInput
    {
        Area = BugReportAreas.Coaching, Title = "  Jack praat door Carlo heen ", Description = "Bij de pitstop", Steps = "1. pit",
        Context = Context(), Screenshot = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 },
    }, logs, "jantje", "GAME-PC-01");

    Check("user text is trimmed, not altered", full.Title == "Jack praat door Carlo heen" && full.Description == "Bij de pitstop" && full.Steps == "1. pit");
    Check("version, Windows, language and game are lifted out of the context",
        full is { AppVersion: "0.8.2", OsInfo: "Windows 11 X64", Language: "nl", Game: "AMS2" });
    Check("only the known log files are read", full.Logs.Keys.OrderBy(k => k).SequenceEqual(new[] { "coaching.log", "crash.log", "sync.log" }),
        string.Join(",", full.Logs.Keys));
    Check("rotated generations (sync.1.log, coaching.1.log, ...) are not read", full.Logs.Values.All(v => !v.Contains("OLD ")));
    Check("sync.log is cut to its cap and ends on the last line", full.Logs["sync.log"].Length < 200 * 1024 && full.Logs["sync.log"].TrimEnd().EndsWith("LAST SYNC LINE"));
    Check("total log text stays inside the budget", full.Logs.Values.Sum(v => Encoding.UTF8.GetByteCount(v)) <= BugReportBuilder.TotalLogBudget + 1024);
    Check("Windows user name is gone from every log", full.Logs.Values.All(v => !v.Contains("jantje")));
    Check("Windows user name is gone from the context", !JsonSerializer.Serialize(full.Context).Contains("jantje"));
    Check("non-secret context is kept", ((Dictionary<string, object?>)full.Context["ai"]!)["model"]!.ToString() == "gpt-6-luna");
    Check("screenshot is attached", full.ScreenshotJpeg is { Length: 7 });
    Check("normal report is kind bug", full.Kind == BugReportKinds.Bug && full.Crash == null);

    var bare = BugReportBuilder.Build(new BugReportInput { Title = "Alleen tekst", IncludeDiagnostics = false, Context = Context() }, logs, "jantje", "GAME-PC-01");
    Check("without diagnostics: no logs and no context", bare.Logs.Count == 0 && bare.Context.Count == 0);
    Check("without diagnostics the basics still go (a report without a version is useless)", bare is { AppVersion: "0.8.2", Language: "nl" });
    Check("no screenshot unless given", bare.ScreenshotJpeg == null);

    var tooBig = BugReportBuilder.Build(new BugReportInput { Title = "x", Context = Context(), Screenshot = new byte[BugReportBuilder.MaxScreenshotBytes + 1] }, logs);
    Check("an oversized screenshot is dropped, the report still builds", tooBig.ScreenshotJpeg == null);

    var crash = BugReportBuilder.Build(new BugReportInput
    {
        Kind = BugReportKinds.Bug, Title = "Crash", Context = Context(),
        Crash = new CrashInfo
        {
            Type = "System.NullReferenceException", Message = @"cannot read C:\Users\jantje\a.txt", At = "2026-09-24T10:00:00", Origin = "UI Thread Exception",
            Stack = @"   at PitCrewSharp.App.X.Y() in C:\Users\jantje\src\X.cs:line 12",
        },
    }, logs, "jantje", "GAME-PC-01");
    Check("a crash makes it a crash report", crash.Kind == BugReportKinds.Crash);
    Check("crash text is redacted", crash.Crash!.Message == @"cannot read C:\Users\<user>\a.txt" && !crash.Crash.Stack.Contains("jantje"));
    Check("crash origin travels in the context", crash.Context["crash_origin"]?.ToString() == "UI Thread Exception");

    var idea = BugReportBuilder.Build(new BugReportInput
    {
        Kind = BugReportKinds.Feature, Area = BugReportAreas.Coaching, Title = "Meer stemmen voor Carlo",
        Description = "Een tweede stem, graag.", IncludeDiagnostics = false, Context = Context(),
    }, logs, "jantje", "GAME-PC-01");
    Check("an idea stays kind feature", idea.Kind == BugReportKinds.Feature && idea.Crash == null && idea.Kind == "feature");
    Check("an idea without diagnostics carries no logs", idea.Logs.Count == 0 && idea.Context.Count == 0);
    Check("the preview names an idea an idea", BugReportBuilder.RenderText(idea).Contains("The idea") && !BugReportBuilder.RenderText(idea).Contains("What happened"));
    Check("a problem is still called what happened", BugReportBuilder.RenderText(full).Contains("What happened"));
    var ideaAsCrash = BugReportBuilder.Build(new BugReportInput
    {
        Kind = BugReportKinds.Feature, Title = "x", Context = Context(),
        Crash = new CrashInfo { Type = "System.Exception", Message = "m", Stack = "s", At = "2026-09-24T10:00:00" },
    }, logs);
    Check("crash data always wins over the chosen kind", ideaAsCrash.Kind == BugReportKinds.Crash);

    var text = BugReportBuilder.RenderText(full);
    Check("the preview text shows what is sent", text.Contains("Jack praat door Carlo heen") && text.Contains("── sync.log") && text.Contains("LAST SYNC LINE")
        && text.Contains("database.path: C:\\Users\\<user>") && text.Contains("included (0 KB)"));
    Check("the preview says when there is no screenshot", BugReportBuilder.RenderText(bare).Contains("not included"));
}

// ── Over the wire ──────────────────────────────────────────────────────────────────────
Section("Submit");
{
    var handler = new FakeServer();
    var api = new PitCrewApiClient(handler);
    var payload = BugReportBuilder.Build(new BugReportInput
    {
        Kind = BugReportKinds.Crash, Area = BugReportAreas.Vr, Title = "VR valt weg", Description = "d", Steps = "s",
        Screenshot = new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 },
        Crash = new CrashInfo { Type = "T", Message = "m", Stack = "at A()", At = "2026-09-24T10:00:00", Origin = "Fatal Exception" },
        Context = new() { ["app_version"] = "0.8.2", ["os"] = "Windows", ["ui_language"] = "de", ["game"] = "AC", ["vr_active"] = true },
    }, logs, "jantje", "GAME-PC-01");

    var early = await api.SubmitBugReportAsync(payload);
    Check("not logged in: no request is made", early.Error == BugReportSendError.NotLoggedIn && handler.Requests.Count == 0);

    handler.Reply = _ => Json(HttpStatusCode.OK, """{"token":"tok-123","username":"tester","user_id":7}""");
    var login = await api.LoginAsync("tester", "pw");
    Check("fake login works", login.Success && api.IsLoggedIn, login.Error);

    handler.Requests.Clear();
    handler.Reply = _ => Json(HttpStatusCode.Created, """{"success":true,"report_id":5,"reference":"BR-00005"}""");
    var ok = await api.SubmitBugReportAsync(payload);
    Check("accepted: reference comes back", ok is { Success: true, Reference: "BR-00005", StatusCode: 201 }, $"{ok.Error} {ok.StatusCode}");

    var request = handler.Requests.Single();
    Check("posted to /api/bug-reports with the login", request.Method == HttpMethod.Post && request.Uri.AbsolutePath == "/api/bug-reports"
        && request.Authorization == "Bearer tok-123" && request.Source == "app");
    Check("body is gzip", request.ContentEncoding == "gzip" && request.RawBody.Length > 2 && request.RawBody[0] == 0x1F && request.RawBody[1] == 0x8B);

    // For checking the client against the real server code: the exact gzip bytes that went over the wire.
    if (Environment.GetEnvironmentVariable("BUGREPORT_WIRE_DUMP") is { Length: > 0 } dumpPath)
        File.WriteAllBytes(dumpPath, request.RawBody);

    using var doc = JsonDocument.Parse(request.Body);
    var root = doc.RootElement;
    Check("wire fields are snake_case", new[] { "kind", "area", "title", "description", "steps", "app_version", "os_info", "language", "game", "context", "logs", "crash", "screenshot_jpeg" }
        .All(n => root.TryGetProperty(n, out _)), string.Join(",", root.EnumerateObject().Select(p => p.Name)));
    Check("field values", root.GetProperty("kind").GetString() == "crash" && root.GetProperty("area").GetString() == "vr"
        && root.GetProperty("app_version").GetString() == "0.8.2" && root.GetProperty("language").GetString() == "de");
    Check("screenshot is base64 text of the JPEG bytes", Convert.FromBase64String(root.GetProperty("screenshot_jpeg").GetString()!).SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 }));
    Check("crash has type, message, stack, at, version - and not the app-only origin",
        root.GetProperty("crash").EnumerateObject().Select(p => p.Name).OrderBy(n => n).SequenceEqual(new[] { "at", "message", "stack", "type", "version" }));
    Check("logs go as {file: text}", root.GetProperty("logs").GetProperty("coaching.log").GetString()!.Contains("Brake later"));
    Check("nothing on the wire holds the Windows user name", !request.Body.Contains("jantje"));
    Check("the login token is not part of the body (it only travels in the header)", !request.Body.Contains("tok-123"));
    Check("gzip made it much smaller than the JSON", request.RawBody.Length < request.Body.Length / 2, $"{request.RawBody.Length} vs {request.Body.Length}");

    async Task<BugReportSendResult> With(HttpStatusCode code, string body = "{}", bool loggedIn = true)
    {
        handler.Reply = _ => Json(code, body);
        if (loggedIn && !api.IsLoggedIn)
        {
            handler.Reply = _ => Json(HttpStatusCode.OK, """{"token":"tok-123","username":"tester","user_id":7}""");
            await api.LoginAsync("tester", "pw");
            handler.Reply = _ => Json(code, body);
        }
        return await api.SubmitBugReportAsync(payload);
    }

    Check("404: server too old", (await With(HttpStatusCode.NotFound, "<html>404</html>")).Error == BugReportSendError.NotSupported);
    Check("405: server too old", (await With(HttpStatusCode.MethodNotAllowed)).Error == BugReportSendError.NotSupported);
    Check("429: rate limited", (await With((HttpStatusCode)429)).Error == BugReportSendError.RateLimited);
    Check("413: too large", (await With(HttpStatusCode.RequestEntityTooLarge)).Error == BugReportSendError.TooLarge);
    Check("500: server error", (await With(HttpStatusCode.InternalServerError, "<html>boom</html>")).Error == BugReportSendError.Server);
    Check("accepted with an unreadable body still counts as sent", (await With(HttpStatusCode.Created, "<html>proxy</html>")) is { Success: true, Reference: "" });

    handler.Reply = _ => throw new HttpRequestException("no route to host");
    Check("network failure", (await api.SubmitBugReportAsync(payload)).Error == BugReportSendError.Network);

    using var cts = new CancellationTokenSource();
    handler.Reply = _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };
    Check("cancelled", (await api.SubmitBugReportAsync(payload, cts.Token)).Error == BugReportSendError.Cancelled);

    // HttpClient reports its own 120 s timeout as a TaskCanceledException as well. Nobody pressed Cancel, so
    // the window has to say "network problem"; "cancelled" would make it quietly hide the sending status.
    handler.Reply = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 120 seconds elapsing.", new TimeoutException());
    Check("timeout is a network problem, not a cancellation", (await api.SubmitBugReportAsync(payload)).Error == BugReportSendError.Network);

    handler.Reply = _ => Json(HttpStatusCode.Unauthorized, """{"error":"Token expired"}""");
    var expired = await api.SubmitBugReportAsync(payload);
    Check("401: not logged in any more, and the client knows it", expired.Error == BugReportSendError.NotLoggedIn && !api.IsLoggedIn);
}

// ── Save as file ───────────────────────────────────────────────────────────────────────
Section("Zip");
{
    var payload = BugReportBuilder.Build(new BugReportInput
    {
        Title = "Zip test", Description = "desc", Screenshot = new byte[] { 0xFF, 0xD8, 0xFF, 9 },
        Context = new() { ["app_version"] = "0.8.2", ["os"] = "Windows", ["ui_language"] = "en", ["game"] = "AMS2" },
    }, logs, "jantje", "GAME-PC-01");
    var zipPath = Path.Combine(work, "report.zip");
    BugReportBuilder.WriteZip(payload, zipPath);

    using var zip = ZipFile.OpenRead(zipPath);
    var names = zip.Entries.Select(e => e.FullName).OrderBy(n => n).ToArray();
    Check("zip holds report, json, logs and screenshot", names.SequenceEqual(new[] { "logs/coaching.log", "logs/crash.log", "logs/sync.log", "report.json", "report.txt", "screenshot.jpg" }),
        string.Join(",", names));
    string Read(string name) { using var r = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8); return r.ReadToEnd(); }
    using var json = JsonDocument.Parse(Read("report.json"));
    Check("report.json is the message that would be sent", json.RootElement.GetProperty("title").GetString() == "Zip test"
        && json.RootElement.GetProperty("app_version").GetString() == "0.8.2");
    Check("report.txt is readable and complete", Read("report.txt").Contains("── System ──") && Read("report.txt").Contains("Zip test"));
    Check("no Windows user name anywhere in the zip", zip.Entries.All(e => !Read(e.FullName.EndsWith(".jpg") ? "report.txt" : e.FullName).Contains("jantje")));
    Check("screenshot bytes survive", zip.GetEntry("screenshot.jpg")!.Length == 4);
}

// ── The crash of last time ─────────────────────────────────────────────────────────────
Section("PendingCrash");
{
    var folder = Path.Combine(work, "crash");
    Check("nothing pending in an empty folder", PendingCrash.Load(folder) == null);

    Exception thrown;
    try { try { throw new InvalidOperationException("inner cause"); } catch (Exception inner) { throw new System.Reflection.TargetInvocationException("wrapper", inner); } }
    catch (Exception ex) { thrown = ex; }
    PendingCrash.Save(folder, thrown, "UI Thread Exception");
    var loaded = PendingCrash.Load(folder);
    Check("saved and loaded", loaded != null);
    Check("the root cause is kept, not the wrapper", loaded?.Type == "System.InvalidOperationException" && loaded.Message == "inner cause");
    Check("origin and time survive", loaded?.Origin == "UI Thread Exception" && DateTime.TryParse(loaded?.At, out _));
    Check("stack is kept", loaded?.Stack.Contains("at ") == true);
    Check("the version that crashed is kept", !string.IsNullOrEmpty(loaded?.Version) && loaded!.Version.Count(c => c == '.') == 2, loaded?.Version);

    // Bug report #7 (19 October 2026): a crash of 0.8.4 sent after the update to 0.8.5 said 0.8.5 and looked like a regression
    var late = BugReportBuilder.Build(new BugReportInput
    {
        Crash = new CrashInfo { Type = "T", Message = "m", Stack = "at A()", At = "2026-10-14T02:10:56", Version = "0.8.4" },
        Context = new() { ["app_version"] = "0.8.5", ["os"] = "Windows", ["ui_language"] = "it", ["game"] = "AMS2" },
    }, work, "jantje", "PC-1");
    Check("a crash sent by a newer version reports the version that crashed", late.AppVersion == "0.8.4" && late.Crash?.Version == "0.8.4", late.AppVersion);
    Check("and the sending version stays in the diagnostics", late.Context.TryGetValue("app_version", out var sent) && sent?.ToString() == "0.8.5"
        && late.Context.TryGetValue("crash_app_version", out var cv) && cv?.ToString() == "0.8.4");
    var older = BugReportBuilder.Build(new BugReportInput
    {
        Crash = new CrashInfo { Type = "T", Message = "m", Stack = "at A()", At = "2026-10-01T10:00:00" },
        Context = new() { ["app_version"] = "0.8.5" },
    }, work, "jantje", "PC-1");
    Check("a crash saved before versions were kept falls back to the sending version", older.AppVersion == "0.8.5");

    Check("a crash older than the maximum age is not asked about", PendingCrash.Load(folder, DateTime.Now + PendingCrash.MaxAge + TimeSpan.FromDays(1)) == null);
    PendingCrash.Clear(folder);
    Check("cleared", PendingCrash.Load(folder) == null && !File.Exists(Path.Combine(folder, "last_crash.json")));
    PendingCrash.Clear(folder);   // and clearing twice is fine

    File.WriteAllText(Path.Combine(folder, "last_crash.json"), "{ this is not json");
    Check("a damaged file is ignored", PendingCrash.Load(folder) == null);
    File.WriteAllText(Path.Combine(folder, "last_crash.json"), "{}");
    Check("an empty crash is ignored", PendingCrash.Load(folder) == null);

    PendingCrash.Save(Path.Combine(work, "bad|folder?*"), thrown, "x");
    Check("saving to an impossible place does not throw", true);
}

// ── Translations ───────────────────────────────────────────────────────────────────────
Section("Translations");
{
    var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "PitCrew.Services", "Localization", "Strings"));
    if (!Directory.Exists(dir))
    {
        Check("strings folder found", false, dir);
    }
    else
    {
        Dictionary<string, string> Load(string lang) =>
            JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(dir, lang + ".json")))!
                .Where(p => p.Key.StartsWith("bug.")).ToDictionary(p => p.Key, p => p.Value);

        var en = Load("en");
        Check($"English has the strings ({en.Count})", en.Count >= 40);
        var keysUsed = new HashSet<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(dir, "..", "..", "..", "PitCrew.App"), "*.cs").Concat(Directory.GetFiles(Path.Combine(dir, "..", "..", "..", "PitCrew.App"), "*.xaml")))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), "\"(bug\\.[a-z_.]+)\""))
                if (m.Groups[1].Value != "bug.area.") keysUsed.Add(m.Groups[1].Value);   // the prefix the area names are built from
        // The area names are built as "bug.area." + name.
        foreach (var area in BugReportAreas.All) keysUsed.Add("bug.area." + area);
        Check("every key the window uses exists in English", keysUsed.All(en.ContainsKey), string.Join(", ", keysUsed.Where(k => !en.ContainsKey(k))));
        Check("every English key is used somewhere", en.Keys.All(keysUsed.Contains), string.Join(", ", en.Keys.Where(k => !keysUsed.Contains(k))));

        var sameAsEnglishAllowed = new HashSet<string> { "bug.area.vr", "bug.kind_bug" };   // "VR" and German "Problem" are the same word in English
        foreach (var lang in new[] { "nl", "de", "fr", "es", "it" })
        {
            var t = Load(lang);
            Check($"{lang}: same keys as English", t.Keys.OrderBy(k => k).SequenceEqual(en.Keys.OrderBy(k => k)),
                "missing: " + string.Join(", ", en.Keys.Except(t.Keys)));
            Check($"{lang}: same placeholders as English", en.All(p => !t.ContainsKey(p.Key) ||
                Regex.Matches(p.Value, @"\{\d\}").Select(m => m.Value).OrderBy(x => x).SequenceEqual(Regex.Matches(t[p.Key], @"\{\d\}").Select(m => m.Value).OrderBy(x => x))),
                string.Join(", ", en.Where(p => t.ContainsKey(p.Key) && Regex.Matches(p.Value, @"\{\d\}").Count != Regex.Matches(t[p.Key], @"\{\d\}").Count).Select(p => p.Key)));
            Check($"{lang}: actually translated", en.Where(p => t.TryGetValue(p.Key, out var v) && v == p.Value && !sameAsEnglishAllowed.Contains(p.Key)).Count() == 0,
                string.Join(", ", en.Where(p => t.TryGetValue(p.Key, out var v) && v == p.Value).Select(p => p.Key)));
            Check($"{lang}: the filter for the save dialog is valid", Regex.IsMatch(t["bug.save_filter"], @"^[^|]+\|\*\.zip$"), t["bug.save_filter"]);
        }

        // And the running app really resolves them (embedded resources).
        foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it" })
        {
            LocalizationService.Instance.SetLanguage(lang);
            Check($"{lang}: resolved from the app, formatting works", L.Get("bug.sent", "BR-00042").Contains("BR-00042") && L.Get("bug.button") != "bug.button" && L.Get("bug.crash_prompt", "X").Contains('X'));
        }
        LocalizationService.Instance.SetLanguage("en");
    }
}

try { Directory.Delete(work, true); } catch { /* temp folder; not worth failing over */ }
try { Directory.Delete(appLogFolder, true); } catch { /* temp folder, may not even exist */ }
Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

static HttpResponseMessage Json(HttpStatusCode code, string body) =>
    new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

/// <summary>Plays the PitCrew server: records every request, answers with whatever Reply says.</summary>
sealed class FakeServer : HttpMessageHandler
{
    public sealed record Seen(HttpMethod Method, Uri Uri, string? Authorization, string? Source, string? ContentEncoding, byte[] RawBody, string Body);

    public List<Seen> Requests { get; } = new();
    public Func<HttpRequestMessage, HttpResponseMessage> Reply { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var raw = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var encoding = request.Content?.Headers.ContentEncoding.FirstOrDefault();
        string body;
        if (encoding == "gzip")
        {
            using var zip = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
            using var reader = new StreamReader(zip, Encoding.UTF8);
            body = reader.ReadToEnd();
        }
        else body = Encoding.UTF8.GetString(raw);

        Requests.Add(new Seen(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-Client-Source", out var s) ? s.FirstOrDefault() : null, encoding, raw, body));
        return Reply(request);
    }
}
