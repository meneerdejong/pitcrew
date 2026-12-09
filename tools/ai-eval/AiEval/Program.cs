// The AI coaches' debriefs on the eval sessions (Docs/PLAN-AI-COACHING.md, part 9), through the real report path:
// OfflineCoachingService writes PitCrew's own write-up, then the coach looks deeper with the tools (CoachTools), with the
// number guard on, and Jack plans the next session. Read-only: nothing is saved in the database.
//
//   AiEval run [--name N] [--fake | --replay <run>] [--sessions 286,291 | --limit 10] [--coaches Jack,Carlo,Fred] [--lang en]
//              [--settings ai_settings.json] [--db telemetry.db] [--knowledge dir]
//       live (default): the provider saved in PitCrew's AI tab (costs its tokens); every conversation is recorded
//       --fake: a scripted model, no provider (tests the harness)
//       --replay <run>: the answers recorded in an earlier run, free; the tools and checks run as now
//   AiEval diff <run A> <run B>   what changed between two runs: checks, debriefs, numbers, plans, tokens
//   AiEval selftest               the language and own-voice checks on sentences in all ten languages
//
// A run lands in tools/ai-eval/results/<name>: report.md (the write-up and the debrief side by side, to read), results.json
// (for diff) and cassettes/ (the recorded conversations). Results stay local: they hold your session data.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(Path.GetTempPath(), "pitcrew-ai-eval-logs"));

string here = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));   // tools/ai-eval
string resultsDir = Path.Combine(here, "results");
var json = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

string? Arg(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

if (args.Length >= 3 && args[0] == "diff") return Diff(RunDir(args[1]), RunDir(args[2]));
if (args.Length >= 1 && args[0] == "selftest") return SelfTest();
if (args.Length == 0 || args[0] != "run")
{
    Console.WriteLine("usage: AiEval run [--name N] [--fake | --replay <run>] [--sessions a,b | --limit 10] [--coaches Jack,Carlo,Fred] [--lang en]\n"
                      + "                  [--settings path] [--db path] [--knowledge dir]\n       AiEval diff <run A> <run B>");
    return 2;
}

// ── Run ─────────────────────────────────────────────────────────────────────────────────────
string userFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users", "André de Jong");
string db = Arg("--db") ?? Path.Combine(userFolder, "Data", "telemetry.db");
string settings = Arg("--settings") ?? Path.Combine(userFolder, "ai_settings.json");
string lang = Arg("--lang") ?? "en";
string? replayFrom = Arg("--replay") is { } r ? RunDir(r) : null;
bool fake = args.Contains("--fake");
string mode = fake ? "fake" : replayFrom != null ? "replay" : "live";
string name = Arg("--name") ?? $"{DateTime.Now:yyyyMMdd-HHmm}-{mode}-{lang}";
string outDir = Path.Combine(resultsDir, name);
var coaches = (Arg("--coaches") ?? "Jack,Carlo,Fred").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var sessions = Arg("--sessions") is { } list
    ? list.Split(',').Select(int.Parse).ToList()
    : EvalSessions().Take(int.Parse(Arg("--limit") ?? "10")).ToList();

LocalizationService.Instance.SetLanguage(lang);
var store = LocalTelemetryStore.OpenForReading(db);
var coachTools = new CoachTools(store);
var replay = replayFrom != null ? new ReplayHandler() : null;
var conversations = new List<Conversation>();
string provider = "", model = "";

Console.WriteLine($"AI eval {name}: {mode}, {sessions.Count} sessions × {string.Join("/", coaches)}, language {lang}");
foreach (int sessionId in sessions)
{
    // A fresh service per session: no chat history carried from one session's debrief into the next
    RecordingHandler? recorder = replay == null ? new RecordingHandler(fake ? new FakeModel() : new HttpClientHandler()) : null;
    var ai = new AiChatService(recorder ?? (HttpMessageHandler)replay!);
    if (fake) ai.Configure("openai", "fake", model: "fake-coach");
    else if (replay == null && (!await ai.LoadSettingsAsync(settings) || !ai.IsConfigured))
    {
        Console.WriteLine($"no AI provider set up in {settings} (PitCrew's AI tab): use --fake or --replay");
        return 2;
    }
    AiToolReply? lastReply = null;
    var offline = new OfflineCoachingService(store, ai, Arg("--knowledge"))
        { Tools = coachTools, ToolReplied = (_, _, reply) => lastReply = reply };

    var info = SessionInfo(sessionId);
    Console.WriteLine($"\n== {sessionId}: {info.Track}, {info.Type}, {info.Car}");
    foreach (var coach in coaches)
    {
        string cassettePath = Path.Combine(outDir, "cassettes", $"{sessionId}-{coach}-{lang}.json");
        if (replay != null)
        {
            var cassette = Cassette.Load(Path.Combine(replayFrom!, "cassettes", $"{sessionId}-{coach}-{lang}.json"));
            if (cassette == null)
            {
                Console.WriteLine($"  {coach}: not in the recording");
                continue;
            }
            replay.Begin(cassette);
            if (cassette.Provider == "ollama") ai.Configure("ollama", "", null, cassette.Model);
            else ai.Configure(cassette.Provider, "replay", model: cassette.Model);
            cassette.Save(cassettePath);
        }
        recorder?.Begin(ai.Provider, ai.Model);
        (provider, model) = (ai.Provider, ai.Model);

        lastReply = null;
        var watch = Stopwatch.StartNew();
        var report = await offline.ReportAsync(sessionId, coach);
        watch.Stop();
        recorder?.Current.Save(cassettePath);

        var c = new Conversation
        {
            Session = sessionId, Track = info.Track, SessionType = info.Type, Car = info.Car, Coach = coach, Lang = lang,
            Provider = ai.Provider, Model = ai.Model, Source = report.Source,
            WriteUp = report.RawData ?? "", Debrief = report.Text, Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1),
            Failed = lastReply?.Failed ?? true, Rounds = lastReply?.Rounds ?? 0,
            Tools = lastReply?.Calls.Select(x => new ToolUse(x.Name, x.Arguments, x.Milliseconds, x.Result.Length, x.Failed)).ToList() ?? new(),
            Unbacked = lastReply?.Unbacked.ToList() ?? new(),
            NumberCheck = recorder?.NumberCheckAsked ?? replay!.NumberCheckAsked,
            Plan = lastReply != null ? CoachTools.PlannedFocus(lastReply.Calls).Select(p => $"T{p.Corner} {p.Aspect}").ToList() : new(),
            TokensIn = recorder?.TokensIn ?? 0, TokensOut = recorder?.TokensOut ?? 0,
            Drift = replay?.Drift ?? 0,
        };
        if (replay != null)
            foreach (var e in Cassette.Load(cassettePath)!.Exchanges)
            {
                var (input, output) = AiUsage.Read(e.Response);
                c.TokensIn += input;
                c.TokensOut += output;
            }
        Judge(c, replay?.RanOut == true, HasCornerMap(sessionId));
        conversations.Add(c);
        Console.WriteLine($"  {coach}: {(c.Checks.All(x => x.Ok) ? "PASS" : "FAIL " + string.Join(", ", c.Checks.Where(x => !x.Ok).Select(x => x.Name)))}"
                          + $"  tools {string.Join(" ", c.Tools.Select(t => t.Name))}, {c.Rounds} rounds{(c.NumberCheck ? ", number check" : "")}"
                          + $"{(c.Plan.Count > 0 ? ", plan " + string.Join(" / ", c.Plan) : "")}, {c.Seconds} s{(c.Drift > 0 ? $", drift {c.Drift}" : "")}");
    }
}

Directory.CreateDirectory(outDir);
var run = new Run(name, mode, provider, model, lang, DateTime.Now.ToString("yyyy-MM-dd HH:mm"), conversations);
File.WriteAllText(Path.Combine(outDir, "results.json"), JsonSerializer.Serialize(run, json));
File.WriteAllText(Path.Combine(outDir, "report.md"), Report(run));
int passed = conversations.Count(x => x.Checks.All(k => k.Ok));
Console.WriteLine($"\n{passed}/{conversations.Count} debriefs passed every check; tokens in {conversations.Sum(x => x.TokensIn)}, out {conversations.Sum(x => x.TokensOut)}");
Console.WriteLine($"report: {Path.Combine(outDir, "report.md")}");
return passed == conversations.Count ? 0 : 1;


// ── Checks ──────────────────────────────────────────────────────────────────────────────────

void Judge(Conversation c, bool ranOut, bool hasMap)
{
    c.Checks.Add(new("answered with tools", !c.Failed && c.Source.EndsWith("+tools"), c.Failed ? c.Debrief : c.Source));
    c.Checks.Add(new("every number backed", c.Unbacked.Count == 0, c.Unbacked.Count > 0 ? "left out: " + string.Join(", ", c.Unbacked) : null));
    var said = Checks.Language(c.Debrief);
    c.Checks.Add(new($"in {c.Lang}", said == null || said == c.Lang, said == null ? "too short to tell" : $"reads as {said}"));
    // A plan needs corners: a track without a corner map yet (Buskerud) can't have one
    if (c.Coach == "Jack" && hasMap) c.Checks.Add(new("plan for next time", c.Plan.Count is >= 1 and <= 3, c.Plan.Count == 0 ? "no plan_next_session" : null));
    c.Checks.Add(new("own voice", Checks.NamesASource(c.Debrief) == null, Checks.NamesASource(c.Debrief)));
    if (ranOut) c.Checks.Add(new("replay complete", false, "the conversation went further than the recording: record it again"));
}

// ── Report ──────────────────────────────────────────────────────────────────────────────────

string Report(Run run)
{
    var sb = new StringBuilder();
    var all = run.Conversations;
    sb.AppendLine($"# AI coach eval: {run.Name}").AppendLine();
    sb.AppendLine($"{run.Mode}, {run.Provider} · {run.Model}, language {run.Lang}, {run.Date}. {all.Count(c => c.Checks.All(k => k.Ok))} of {all.Count} "
                  + $"debriefs passed every check. Tokens: in {all.Sum(c => c.TokensIn)}, out {all.Sum(c => c.TokensOut)}.").AppendLine();
    foreach (var session in all.GroupBy(c => c.Session))
    {
        var first = session.First();
        sb.AppendLine($"## Session {first.Session}: {first.Track}, {first.SessionType}, {first.Car}").AppendLine();
        foreach (var c in session)
        {
            var failed = c.Checks.Where(k => !k.Ok).ToList();
            sb.AppendLine($"### {c.Coach}: {(failed.Count == 0 ? "PASS" : "FAIL (" + string.Join("; ", failed.Select(k => k.Name + (k.Detail != null ? ": " + k.Detail : ""))) + ")")}").AppendLine();
            sb.AppendLine($"Tools: {(c.Tools.Count == 0 ? "none" : string.Join(", ", c.Tools.Select(t => t.Name + (t.Arguments is "{}" or "" ? "" : t.Arguments) + (t.Failed ? " (failed)" : ""))))}"
                          + $" · {c.Rounds} rounds · number check: {(c.NumberCheck ? "yes" : "no")}{(c.Plan.Count > 0 ? " · plan: " + string.Join(", ", c.Plan) : "")}"
                          + $" · {c.Seconds} s · tokens {c.TokensIn}/{c.TokensOut}{(c.Drift > 0 ? $" · drift {c.Drift}" : "")}").AppendLine();
            sb.AppendLine("**PitCrew's write-up**").AppendLine().AppendLine(Quote(c.WriteUp)).AppendLine();
            sb.AppendLine("**AI debrief**").AppendLine().AppendLine(Quote(c.Debrief)).AppendLine();
        }
    }
    return sb.ToString();
}

static string Quote(string text) => string.Join("\n", text.Replace("\r\n", "\n").Trim().Split('\n').Select(l => "> " + l));

// ── Diff ────────────────────────────────────────────────────────────────────────────────────

int Diff(string a, string b)
{
    var runA = JsonSerializer.Deserialize<Run>(File.ReadAllText(Path.Combine(a, "results.json")))!;
    var runB = JsonSerializer.Deserialize<Run>(File.ReadAllText(Path.Combine(b, "results.json")))!;
    string Key(Conversation c) => $"{c.Session} {c.Coach} {c.Lang}";
    var byA = runA.Conversations.ToDictionary(Key);
    var byB = runB.Conversations.ToDictionary(Key);
    Console.WriteLine($"{runA.Name} ({runA.Mode}, {runA.Model}) → {runB.Name} ({runB.Mode}, {runB.Model})");
    int worse = 0, better = 0, changed = 0;
    foreach (var key in byA.Keys.Union(byB.Keys).OrderBy(k => k))
    {
        if (!byA.TryGetValue(key, out var x)) { Console.WriteLine($"  {key}: only in B"); continue; }
        if (!byB.TryGetValue(key, out var y)) { Console.WriteLine($"  {key}: only in A"); continue; }
        var notes = new List<string>();
        foreach (var check in x.Checks.Select(k => k.Name).Union(y.Checks.Select(k => k.Name)))
        {
            bool okA = x.Checks.FirstOrDefault(k => k.Name == check)?.Ok ?? true, okB = y.Checks.FirstOrDefault(k => k.Name == check)?.Ok ?? true;
            if (okA && !okB) { notes.Add($"{check}: now FAILS"); worse++; }
            if (!okA && okB) { notes.Add($"{check}: now passes"); better++; }
        }
        if (x.Debrief != y.Debrief) { notes.Add("debrief changed"); changed++; }
        if (string.Join(",", x.Plan) != string.Join(",", y.Plan)) notes.Add($"plan {string.Join("/", x.Plan)} → {string.Join("/", y.Plan)}");
        if (x.NumberCheck != y.NumberCheck) notes.Add($"number check {(y.NumberCheck ? "now needed" : "no longer needed")}");
        if (y.Drift > 0) notes.Add($"drift {y.Drift} (prompts or tool results differ from the recording)");
        if (x.TokensIn + x.TokensOut != y.TokensIn + y.TokensOut) notes.Add($"tokens {x.TokensIn + x.TokensOut} → {y.TokensIn + y.TokensOut}");
        if (notes.Count > 0) Console.WriteLine($"  {key}: {string.Join("; ", notes)}");
    }
    Console.WriteLine($"{worse} checks worse, {better} better, {changed} debriefs changed");
    return worse == 0 ? 0 : 1;
}

// ── Helpers ─────────────────────────────────────────────────────────────────────────────────

string RunDir(string nameOrPath) => Directory.Exists(nameOrPath) ? nameOrPath : Path.Combine(resultsDir, nameOrPath);

IEnumerable<int> EvalSessions() => File.ReadAllLines(Path.Combine(here, "..", "eval", "sessions.txt"))
    .Select(l => l.Split('#')[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
    .Where(s => int.TryParse(s, out _)).Select(s => int.Parse(s!)).Distinct();

(string Track, string Type, string Car) SessionInfo(int sessionId)
{
    // Through the shared tools, so the session's analysis is made once for the overview and the debriefs
    try
    {
        var overview = coachTools.For("Max", sessionId).First(t => t.Name == "session_overview");
        using var doc = JsonDocument.Parse(ToolJson.Serialize(overview.Run(JsonDocument.Parse("{}").RootElement)));
        string S(string p) => doc.RootElement.TryGetProperty(p, out var v) ? v.GetString() ?? "?" : "?";
        return (S("track"), S("session_type"), S("car"));
    }
    catch (Exception ex)
    {
        return ($"? ({ex.Message})", "?", "?");
    }
}

bool HasCornerMap(int sessionId)
{
    try
    {
        var stats = coachTools.For("Jack", sessionId).First(t => t.Name == "corner_stats");
        stats.Run(JsonDocument.Parse("{}").RootElement);
        return true;
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("no corner map"))
    {
        return false;
    }
}

int SelfTest()
{
    var samples = new (string Lang, string Text)[]
    {
        ("en", "Your best lap was quick, but the exit of turn four costs you time on the straight that follows it."),
        ("nl", "Je beste ronde was snel, maar de uitgang van bocht vier kost je tijd op het rechte stuk dat erna komt."),
        ("de", "Deine beste Runde war schnell, aber der Ausgang der vierten Kurve kostet dich Zeit auf der Geraden danach."),
        ("fr", "Ton meilleur tour était rapide, mais la sortie du virage quatre te coûte du temps dans la ligne droite qui suit."),
        ("es", "Tu mejor vuelta fue rápida, pero la salida de la curva cuatro te cuesta tiempo en la recta que viene después."),
        ("it", "Il tuo giro migliore era veloce, ma l'uscita della curva quattro ti costa tempo sul rettilineo che segue."),
        ("pl", "Twoje najlepsze okrążenie było szybkie, ale wyjście z czwartego zakrętu kosztuje cię czas na prostej, która jest po nim."),
        ("pt", "Sua melhor volta foi rápida, mas a saída da curva quatro custa tempo na reta que vem depois dela, e você sente isso."),
        ("ru", "Твой лучший круг был быстрым, но выход из четвёртого поворота стоит тебе времени на прямой после него."),
        ("ko", "가장 빠른 랩은 좋았지만, 네 번째 코너 출구에서 이어지는 직선 구간에서 시간을 잃고 있어요."),
    };
    int failures = 0;
    foreach (var (lang, text) in samples)
    {
        var said = Checks.Language(text);
        bool ok = said == lang;
        if (!ok) failures++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {lang}: reads as {said ?? "?"}");
    }
    foreach (var (text, named) in new[] { ("Watch the video on my channel.", true), ("See www.example.com for more.", true),
                                          ("Brake a little earlier into turn four.", false) })
    {
        bool ok = (Checks.NamesASource(text) != null) == named;
        if (!ok) failures++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  own voice: \"{text}\"");
    }
    Console.WriteLine($"{samples.Length + 3 - failures} passed, {failures} failed");
    return failures == 0 ? 0 : 1;
}

sealed record ToolUse(string Name, string Arguments, long Milliseconds, int Chars, bool Failed);
sealed record CheckResult(string Name, bool Ok, string? Detail);

sealed class Conversation
{
    public int Session { get; set; }
    public string Track { get; set; } = "";
    public string SessionType { get; set; } = "";
    public string Car { get; set; } = "";
    public string Coach { get; set; } = "";
    public string Lang { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Source { get; set; } = "";
    public string WriteUp { get; set; } = "";
    public string Debrief { get; set; } = "";
    public bool Failed { get; set; }
    public int Rounds { get; set; }
    public List<ToolUse> Tools { get; set; } = new();
    public List<string> Unbacked { get; set; } = new();
    public bool NumberCheck { get; set; }
    public List<string> Plan { get; set; } = new();
    public int TokensIn { get; set; }
    public int TokensOut { get; set; }
    public double Seconds { get; set; }
    public int Drift { get; set; }
    public List<CheckResult> Checks { get; set; } = new();
}

sealed record Run(string Name, string Mode, string Provider, string Model, string Lang, string Date, List<Conversation> Conversations);
