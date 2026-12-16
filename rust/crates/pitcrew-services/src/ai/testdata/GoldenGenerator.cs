// The generator of golden_tour.txt and analysis.jsonl: runs tour_script.txt through the C# AI layer (AiChatService,
// CoachTools, NumberGuard, SpokenLineCheck, CalmMoments, AiUsage, AiModelCatalog, CodexCli) and writes every request
// that arrives at its own recording server on 127.0.0.1 and everything the C# gives back. The Rust test `ai::tour`
// runs the same script through the port and must write the same lines.
//
// Nothing here talks to a provider: a handler sends every request of the service to the recording server, with the
// host it was meant for in a header. The Codex CLI is never started: the "codex" of the tour is this program itself,
// started with "exec" as its first argument, which notes what it was started with and plays a scripted outcome.
// The tools read telemetry.db, the database the store's own generator wrote (storage/testdata), copied here.
//
// Not part of any project in the repository. To run it again: a console project outside the repository
// (GoldenGenerator.csproj.txt), then `dotnet run -- <this testdata folder>`. Made-up keys and names only.

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

// ── The fake Codex: this program started by CodexCli ──
if (args.Length > 0 && (args[0] == "exec" || args[0] == "login"))
{
    string fakeDir = Environment.GetEnvironmentVariable("PITCREW_FAKE_CODEX_DIR") ?? "";
    string stdin = Console.In.ReadToEnd();
    var queuePath = Path.Combine(fakeDir, "queue.txt");
    var queue = File.Exists(queuePath) ? File.ReadAllLines(queuePath).ToList() : new List<string>();
    string outcome = queue.Count > 0 ? queue[0] : "0\t-\t\t\t-";
    if (queue.Count > 0) File.WriteAllLines(queuePath, queue.Skip(1));
    File.AppendAllText(Path.Combine(fakeDir, "seen.txt"), string.Join("\u001f", args.Select(T.Esc)) + "\t" + T.Esc(stdin) + "\n");
    var o = outcome.Split('\t').Select(T.Unesc).ToArray();
    string After(string flag) { int i = Array.IndexOf(args, flag); return i >= 0 && i + 1 < args.Length ? args[i + 1] : ""; }
    if (o[1] != "-") File.WriteAllText(After("-o"), o[1], new UTF8Encoding(false));
    if (o[4] != "-") File.WriteAllText(Path.Combine(Path.GetDirectoryName(After("-C"))!, "calls.jsonl"), o[4], new UTF8Encoding(false));
    Console.Out.Write(o[2]);
    Console.Error.Write(o[3]);
    if (o[0] == "TIMEOUT") { Thread.Sleep(30000); return 0; }
    return int.Parse(o[0]);
}

if (args.Length < 1) { Console.WriteLine("GoldenGenerator <testdata folder>"); return 1; }
string testdata = Path.GetFullPath(args[0]);
var scratch = Path.Combine(Path.GetTempPath(), "pitcrew-ai-golden-" + Environment.ProcessId);
Directory.CreateDirectory(Path.Combine(scratch, "logs"));
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(scratch, "logs"));
Environment.SetEnvironmentVariable("PITCREW_FAKE_CODEX_DIR", scratch);
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
LocalizationService.Instance.SetLanguage("en");
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string dbPath = Path.Combine(scratch, "telemetry.db");
File.Copy(Path.Combine(testdata, "telemetry.db"), dbPath, true);
var store = LocalTelemetryStore.OpenForReading(dbPath);
// Noon on this PC's clock, so the dates of the tour do not depend on its time zone
var clockNow = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Local);
var live = new FakeLive(clockNow);

// The analysis and the setup advice the tools get, for the Rust test's stand-ins
var fixture = new List<string>
{
    JsonSerializer.Serialize(new { clock_unix = new DateTimeOffset(clockNow).ToUnixTimeSeconds() }),
};
var analyzer = new PostSessionAnalyzer(store);
foreach (int id in new[] { 1, 2, 3, 5, 6, 7, 8 })
{
    SessionAnalysis a;
    try { a = analyzer.AnalyzeSession(id); }
    catch (Exception e) { fixture.Add(JsonSerializer.Serialize(new { session = id, error = e.Message })); continue; }
    var advice = a.HasData ? new LocalSetupAdvisor().Diagnose(a) : null;
    float?[] F(params float[] v) => v.Select(x => float.IsFinite(x) ? x : (float?)null).ToArray();
    fixture.Add(JsonSerializer.Serialize(new
    {
        session = id,
        has_data = a.HasData, track = a.Track, car = a.Car, session_type = a.SessionType, game_name = a.GameName, started_at = a.StartedAt,
        nums = F(a.SetupWingFront, a.SetupWingRear, a.AmbientTemp, a.TrackTemp, a.RainDensity, a.TrackLength, a.DurationMinutes, a.BestLapTime,
            a.AvgLapTime, a.LapTimeStd, a.LapTimeTrendSeconds),
        ints = new[] { a.SetupAntiLock, a.SetupTractionControl, a.LapTimes.Count, a.ConsistencyLaps },
        consistency_rating = a.ConsistencyRating,
        safety = a.SafetyMetrics == null ? null : new { known = a.SafetyMetrics.SurfaceKnown, offs = a.SafetyMetrics.OffTrackEvents, crashes = a.SafetyMetrics.CrashCount },
        fuel = a.FuelAnalysis == null ? null : F(a.FuelAnalysis.FuelStart, a.FuelAnalysis.FuelEnd, a.FuelAnalysis.FuelPerLap, a.FuelAnalysis.FuelUsedTotal),
        tyres = a.TyreDegradation == null ? null : new
        {
            trend = a.TyreDegradation.TempTrend,
            total = F(a.TyreDegradation.TotalWearFL, a.TyreDegradation.TotalWearFR, a.TyreDegradation.TotalWearRL, a.TyreDegradation.TotalWearRR),
            laps = a.TyreDegradation.PerLapData.Select(l => new { lap = l.Lap, v = F(l.AvgTempFL, l.AvgTempFR, l.AvgTempRL, l.AvgTempRR, l.WearFL, l.WearFR, l.WearRL, l.WearRR) }),
        },
        surface = a.TyreSurfaceAnalysis?.Wheels.Select(w => new { wheel = w.Wheel, diagnosis = w.Diagnosis, v = F(w.InnerTemp, w.CenterTemp, w.OuterTemp, w.Pressure) }),
        brakes = a.BrakeTemperatures is { } b ? F(b.AvgFL, b.AvgFR, b.AvgRL, b.AvgRR, b.MaxFL, b.MaxFR, b.MaxRL, b.MaxRR) : null,
        ride = a.RideHeightAnalysis is { } r ? F(r.AvgFL_mm, r.MinFL_mm, r.MinFR_mm, r.MinRL_mm, r.MinRR_mm, r.BottomingPct, r.Rake_mm) : null,
        advice = advice == null ? null : new
        {
            wet = advice.IsWet, narrative = advice.Narrative,
            recs = advice.PriorityRecommendations.Select(x => new
            {
                severity = x.Severity, text = x.Text, detail = x.Detail,
                adjustments = x.Adjustments?.Select(j => new { setting = j.Setting, direction = j.Direction, label = j.Label }),
            }),
        },
    }));
}
File.WriteAllLines(Path.Combine(testdata, "analysis.jsonl"), fixture);

var server = new RecordingServer();
var lines = new List<string>();
var gateway = new Func<HttpMessageHandler>(() => new Gateway(server.Url));
AiChatService ai = new(gateway());
var tools = new CoachTools(store, null, () => clockNow);
string fakeCodex = Environment.ProcessPath!;
string syncLog = AppLog.Sync.FilePath;
long logAt = 0;
var guardSources = new List<string>();

string? N(string f) => f == "-" ? null : f == "SELF" ? server.Url : f;

void Out(string text) => lines.Add(text.Replace(server.Url, "<self>"));

void TakeSide()
{
    foreach (var request in server.Take()) Out("> " + request);
    // What the service wrote to sync.log since the last step
    if (File.Exists(syncLog))
    {
        using var file = new FileStream(syncLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        file.Position = Math.Min(logAt, file.Length);
        string added = new StreamReader(file, Encoding.UTF8).ReadToEnd();
        logAt = file.Length;
        foreach (var l in added.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Out("log " + T.MaskLog(Regex.Replace(l.TrimEnd('\r'), @"^\[[0-9:.]+\] ", "")));
    }
    var seenPath = Path.Combine(scratch, "seen.txt");
    if (File.Exists(seenPath))
    {
        foreach (var l in File.ReadAllLines(seenPath))
        {
            var parts = l.Split('\t');
            var a = parts[0].Split('\u001f').Select(T.Unesc).ToArray();
            int c = Array.IndexOf(a, "-C");
            string run = c >= 0 ? Path.GetDirectoryName(a[c + 1])! : "";
            string Mask(string s)
            {
                if (run.Length > 0) s = s.Replace(run, "<RUN>").Replace(run.Replace("\\", "\\\\"), "<RUN>");
                return s.Replace(fakeCodex, "<FAKE>").Replace(fakeCodex.Replace("\\", "\\\\"), "<FAKE>").Replace(dbPath, "<DB>").Replace(dbPath.Replace("\\", "\\\\"), "<DB>");
            }
            Out("codex args=" + string.Join(" ", a.Select(x => "[" + T.Esc(Mask(x)) + "]")) + " stdin=" + parts[1]);
        }
        File.Delete(seenPath);
    }
}

void State()
{
    string D(Dictionary<string, string> d) => string.Join(",", d.Select(kv => kv.Key + "=" + kv.Value));
    Out($"state provider={ai.Provider} model={ai.Model} key={ai.HasApiKey} configured={ai.IsConfigured} ollama={ai.OllamaUrl}|{ai.OllamaModel} "
        + $"tts={ai.TtsProvider} calm={ai.CalmLines} talk={ai.TalkBackAi} eleven={ai.ElevenLabsApiKey}|{D(ai.ElevenLabsVoices)} "
        + $"custom={ai.CustomTtsApiUrl}|{ai.CustomTtsApiKey}|{ai.CustomTtsModel}|{ai.CustomTtsPreset}|{D(ai.CustomTtsVoices)} voices="
        + (ai.LoadedCoachVoices == null ? "none" : "[" + string.Join(",", ai.LoadedCoachVoices.Select(kv =>
            $"{kv.Key}:{kv.Value.ModelFile}:{kv.Value.Speed.ToString("R", CultureInfo.InvariantCulture)}:{kv.Value.Pitch.ToString("R", CultureInfo.InvariantCulture)}")) + "]"));
}

void Reply(AiToolReply r)
{
    Out("= " + T.Esc(r.Text));
    Out($"  rounds={r.Rounds} failed={r.Failed} unbacked=[{string.Join(",", r.Unbacked)}] plan=[{string.Join(",", CoachTools.PlannedFocus(r.Calls).Select(p => $"{p.SessionId}/{p.Corner}/{p.Aspect}/{p.Why}"))}]");
    foreach (var c in r.Calls) Out($"  call {c.Name}({T.Esc(c.Arguments)}) failed={c.Failed} -> {T.Esc(c.Result)}");
}

foreach (var raw in File.ReadAllLines(Path.Combine(testdata, "tour_script.txt")))
{
    if (raw.Length == 0 || raw.StartsWith('#')) { if (raw.StartsWith("##")) Out(raw); continue; }
    var f = raw.Split('\t').Select(T.Unesc).ToArray();
    Out("$ " + raw);
    try
    {
        switch (f[0])
        {
            case "new": ai = new AiChatService(gateway()); break;
            case "configure": ai.Configure(f[1], N(f[2]), N(f[3]), N(f[4]), N(f[5])); break;
            case "push": server.Push(int.Parse(f[1]), f[2]); break;
            case "chat": Out("= " + T.Esc(await ai.ChatAsync(f[1], f[2], N(f[3]), N(f[4])))); break;
            case "image": Out("= " + T.Esc(await ai.ChatWithImageAsync(f[1], f[2], Convert.FromHexString(f[3]), N(f[4])))); break;
            case "analyze": Out("= " + T.Esc(await ai.AnalyzeDataAsync(f[1], f[2], N(f[3])))); break;
            case "warmup": await ai.WarmUpOllamaAsync(); break;
            case "models":
                try { Out("= " + string.Join(",", await ai.FetchModelsAsync(N(f[1]), N(f[2]), N(f[3])))); }
                catch (HttpRequestException e) { Out($"! {(int?)e.StatusCode} {T.Esc(e.Message)}"); }
                break;
            case "custom": ai.SetCustomPrompt(f[1], f[2]); break;
            case "apibase": ai.SetApiBaseUrl(N(f[1])!); break;
            case "prompt": Out("= " + T.Esc(ai.GetPrompt(f[1], N(f[2])))); break;
            case "default": Out("= " + T.Esc(f[2] == "NONE" ? ai.GetDefaultPrompt(f[1]) : ai.GetDefaultPrompt(f[1], f[2]))); break;
            case "history":
                foreach (var persona in new[] { "Jack", "Carlo", "Fred" })
                {
                    var history = (List<ChatMessage>)((System.Collections.IDictionary)typeof(AiChatService)
                        .GetField("_conversations", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(ai)!)[persona]!;
                    foreach (var m in history) Out($"  {persona} {m.Role}: {T.Esc(m.Content)}");
                }
                break;
            case "usage": Out($"= requests={ai.Usage.Requests} in={ai.Usage.TokensIn} out={ai.Usage.TokensOut}"); break;
            case "state": State(); break;
            case "load":
            {
                var path = Path.Combine(scratch, "settings.json");
                File.WriteAllText(path, f[1], new UTF8Encoding(false));
                Out("= " + await ai.LoadSettingsAsync(path));
                State();
                break;
            }
            case "save":
            {
                var path = Path.Combine(scratch, "saved.json");
                var voices = f[1] == "-" ? null : f[1].Split(',').Select(v => v.Split(':')).ToDictionary(v => v[0],
                    v => new CoachVoiceConfig { ModelFile = v[1], Speed = float.Parse(v[2], CultureInfo.InvariantCulture), Pitch = float.Parse(v[3], CultureInfo.InvariantCulture) });
                await ai.SaveSettingsAsync(path, voices);
                Out("= " + Regex.Replace(File.ReadAllText(path), "\"(apiKey|elevenLabsApiKey|customTtsApiKey)\":\"[^\"]+\"", "\"$1\":\"<protected>\""));
                var again = new AiChatService(gateway());
                Out("= reload " + await again.LoadSettingsAsync(path) + " key=" + again.HasApiKey + " eleven=" + again.ElevenLabsApiKey + " custom=" + again.CustomTtsApiKey);
                break;
            }
            case "set":
                switch (f[1])
                {
                    case "tts": ai.TtsProvider = f[2]; break;
                    case "calm": ai.CalmLines = f[2] == "1"; break;
                    case "talk": ai.TalkBackAi = f[2] == "1"; break;
                    case "eleven": ai.ElevenLabsApiKey = f[2]; ai.ElevenLabsVoices = new() { ["Jack"] = "v-jack", ["Fred"] = "v-fred" }; break;
                    case "customtts":
                        ai.CustomTtsApiUrl = f[2]; ai.CustomTtsApiKey = "tts-key-made-up"; ai.CustomTtsModel = "tts-1"; ai.CustomTtsPreset = "openai";
                        ai.CustomTtsVoices = new() { ["Carlo"] = "alloy" };
                        break;
                }
                break;
            case "reset": ai.ResetProfileSettings(); break;
            case "live": tools = new CoachTools(store, f[1] == "1" ? live : null, () => clockNow); break;
            case "session": tools.SessionId = int.Parse(f[1]); break;
            case "run":
                try { Out("= " + T.Esc(tools.Run(f[1], f[2], f[3] == "1"))); }
                catch (ArgumentException e) { Out("! " + e.Message); }
                break;
            case "for":
            {
                var set = tools.For(f[1], int.Parse(f[2]));
                Out("= " + string.Join(",", set.Select(t => t.Name)));
                try
                {
                    var l = ((IMcpToolSource)set).Launch;
                    Out($"  launch db={(l.DbPath == dbPath ? "<DB>" : l.DbPath)} session={l.SessionId} persona={l.Persona} lang={l.Lang}");
                }
                catch (InvalidOperationException e) { Out("  launch ! " + e.Message); }
                break;
            }
            case "latest": Out("= " + tools.LatestSessionOn(f[1])); break;
            case "tools":
            {
                IReadOnlyList<AiTool> set = f[9] == "NONE" ? Array.Empty<AiTool>() : f[9] == "ALL" ? tools.All : tools.For(f[9], int.Parse(f[2]));
                using var cancel = new CancellationTokenSource();
                if (f[10] == "1") cancel.Cancel();
                try
                {
                    Reply(await ai.ChatWithToolsAsync(f[1], f[3], set, int.Parse(f[4]), N(f[5]), N(f[6]), f[7] == "1", cancel.Token, f[8] == "1"));
                }
                catch (OperationCanceledException) { Out("! cancelled"); }
                break;
            }
            case "codexpath": ai.CodexPath = f[1] == "FAKE" ? fakeCodex : N(f[1]); break;
            case "mcppath": ai.McpServerPath = f[1] == "FAKE" ? fakeCodex : N(f[1]); break;
            case "codexlimit": ai.CodexTimeLimit = TimeSpan.FromSeconds(int.Parse(f[1])); break;
            case "codexplay": File.AppendAllText(Path.Combine(scratch, "queue.txt"), string.Join("\t", raw.Split('\t').Skip(1)) + "\n"); break;
            case "sources": guardSources = f.Skip(1).ToList(); break;
            case "guard":
            {
                var guard = new NumberGuard(guardSources);
                Out($"= unbacked=[{string.Join("|", guard.Unbacked(f[1]))}] kept={T.Esc(guard.KeepBacked(f[1]))}");
                break;
            }
            case "inlang": Out("= " + SpokenLineCheck.InLanguage(f[1], f[2])); break;
            case "wrong": Out("= " + string.Join(",", SpokenLineCheck.WrongCorners(f[1], f[2].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToList(), f[3]))); break;
            case "refuse": Out("= " + (SpokenLineCheck.Refuse(f[1], f[2], f[3], f[4] == "LAP" ? Fixed.Lap() : null) ?? "null")); break;
            case "usageread": { var (i, o) = AiUsage.Read(N(f[1])); Out($"= {i} {o}"); break; }
            case "parse":
                Out("= " + f[1] switch
                {
                    "openai" => string.Join(",", AiModelCatalog.ParseOpenAi(f[2])),
                    "gemini" => string.Join(",", AiModelCatalog.ParseGemini(f[2])),
                    "openrouter" => string.Join(",", AiModelCatalog.ParseOpenRouter(f[2])),
                    "ollama" => string.Join(",", AiModelCatalog.ParseOllama(f[2])),
                    _ => AiModelCatalog.ParseAnthropic(f[2]) is var (ids, more, last) ? $"{string.Join(",", ids)} more={more} last={last ?? "null"}" : "",
                });
                break;
            case "catalog":
                foreach (var p in new[] { "openai", "anthropic", "gemini", "openrouter", "ollama", "codex", "other" })
                    Out($"  {p}: default={AiModelCatalog.DefaultModel(p)} suggested={string.Join(",", AiModelCatalog.SuggestedModels(p))} needsKey={AiModelCatalog.ListNeedsApiKey(p)} "
                        + $"id={AiModelCatalog.NormalizeModelId(p, " Models/x-1 ")}");
                break;
            case "toml": Out("= " + T.Esc(CodexCli.Toml(f[1]))); break;
            case "ownvoice": Out("= " + T.Esc(AiChatService.WithOwnVoice(f[1]))); break;
            case "langinst": Out("= " + AiChatService.LanguageInstruction(f[1])); break;
            case "replay": Out("= " + T.Esc(AiChatService.ReplayContext(f[1], f[2]))); break;
            case "speak": Out("= " + CalmMoments.SpeakSeconds(f[1]).ToString("0.000", CultureInfo.InvariantCulture)); break;
            case "native": Fixed.Native(f[1], Out, tools); break;
            default: Out("! unknown command"); break;
        }
    }
    catch (Exception e) { Out($"! threw {e.GetType().Name}"); }
    TakeSide();
    server.ClearScript();
}

File.WriteAllLines(Path.Combine(testdata, "golden_tour.txt"), lines);
server.Stop();
Console.WriteLine($"{lines.Count} lines, {lines.Count(l => l.StartsWith("> "))} requests, {lines.Count(l => l.StartsWith("! "))} exceptions");
try { Directory.Delete(scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
return 0;

static class T
{
    public static string Esc(string? s) => s == null ? "null" : s.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    public static string Unesc(string s)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 == s.Length) { sb.Append(s[i]); continue; }
            i++;
            sb.Append(s[i] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => s[i] });
        }
        return sb.ToString();
    }

    public static string MaskLog(string l) =>
        Regex.Replace(Regex.Replace(l, @"\) [0-9]+ ms,", ") <ms> ms,"), @", [0-9]+\.[0-9] s, ", ", <s> s, ");
}

/// <summary>The fixed values both tours build by hand.</summary>
static class Fixed
{
    public static CalmMoments.LapFacts Lap() => new(7, 91.234f, false, 89f, 59.5f, true, new[]
    {
        new CalmMoments.CornerLoss(5, "Old Hairpin", 0.42f, new[] { "apex_slow 8.6 km/h (best 120.9)", "brake_early 12 m" }),
        new CalmMoments.CornerLoss(2, null, 0.125f, Array.Empty<string>()),
    }, 3);

    public static CalmMoments.StrategyFacts Strategy(string call) => new(4, call, true, 30f, 2.5f, 20f, 52f, 2f, 0.15f,
        new[] { "in at the end of lap 14, add 25.0 l, for fuel" }, 31.4f, 2.75f);

    public static StrategySnapshot Snapshot(bool preRace)
    {
        var result = new StrategyResult { PreRace = preRace, TotalLaps = 30f, LapsToGo = 21.5f, LitresPerLap = 2.45f, LitresToFinish = 55.25f };
        result.FuelSavePerLap = 0.125f;
        result.MarginAtFlag = -1.25f;
        result.LitresShortWithoutStop = 3.5f;
        result.Stops.Add(new PlannedStop { Lap = 14, FuelOnArrival = 3.25f, FuelToAdd = 26.5f, ChangeTyres = true, Compound = CompoundKind.Medium, Reason = StopReason.Fuel | StopReason.Tyres });
        result.Stops.Add(new PlannedStop { Lap = 22, FuelOnArrival = 5f, FuelToAdd = 0f, ChangeTyres = false, Reason = StopReason.Mandatory });
        return new StrategySnapshot { Result = result, LitresPerLap = 2.45f, FuelSource = "measured over 6 laps", TotalLaps = 30f, NowLap = 9, PitLoss = 31.4f, FuelNow = 29.75f };
    }

    public static void Native(string what, Action<string> o, CoachTools tools)
    {
        switch (what)
        {
            case "calm":
            {
                var lap = Lap();
                o("= " + T.Esc(CalmMoments.Question(lap)));
                o("= " + T.Esc(CalmMoments.Question(new CalmMoments.LapFacts(2, 49.32f, true, 0f, 0f, false, Array.Empty<CalmMoments.CornerLoss>(), null))));
                o($"= worth {CalmMoments.WorthSaying(lap)} {CalmMoments.WorthSaying(new CalmMoments.LapFacts(2, 89.25f, true, 89f, 0f, false, Array.Empty<CalmMoments.CornerLoss>(), null))} "
                  + $"{CalmMoments.WorthSaying(new CalmMoments.LapFacts(2, 89.3f, true, 89f, 0f, false, Array.Empty<CalmMoments.CornerLoss>(), null))}");
                foreach (var call in new[] { "Box at the end of lap 14.", "Box at the end of lap 13, save 0.15 a lap." })
                {
                    o("= " + T.Esc(CalmMoments.CarloQuestion(Strategy(call))));
                    o("= explains " + CalmMoments.Explains(Strategy(call)));
                }
                o("= " + T.Esc(CalmMoments.CarloQuestion(new CalmMoments.StrategyFacts(0, "Fuel for 21 laps.", false, 0f, 2.45f, 0f, 0f, null, 0f, Array.Empty<string>(), 0f))));
                foreach (bool pre in new[] { false, true })
                {
                    var facts = CalmMoments.Facts(Snapshot(pre), 8, "Box, box.");
                    o("= " + T.Esc(CalmMoments.CarloQuestion(facts)));
                }
                o("= " + T.Esc(CalmMoments.CarloQuestion(CalmMoments.Facts(new StrategySnapshot { LitresPerLap = 2f, FuelNow = 10f }, 3, "Push."))));
                var race = new CalmMoments.RaceFacts("Donington Park", 12, 30, 24, "Ann", new[]
                {
                    new CalmMoments.RaceCar(1, 1, "Bo Li", "GT3", null, false, 0, false) { CompletedLaps = 11, RecentPaceSeconds = 88.456f },
                    new CalmMoments.RaceCar(2, 0, "Ann", "GT3", 1.25f, false, 1, true),
                    new CalmMoments.RaceCar(3, 1, "Cy", "GT4", 12.04f, true, 2, false),
                    new CalmMoments.RaceCar(4, 0, "Di", null, 0.3f, false, 0, false),
                })
                {
                    Replay = true, ElapsedSeconds = 1234.5, RemainingSeconds = 600.4, RainDensity = 0.125f, TrackTemperature = 31.5f,
                    RecentEvents = Enumerable.Range(1, 14).Select(i => $"event {i}").ToArray(),
                    RecentCommentary = Enumerable.Range(1, 8).Select(i => $"said {i}").ToArray(),
                    Background = Enumerable.Range(1, 6).Select(i => $"background {i}").ToArray(),
                    Angle = "the gap at the front",
                };
                o("= " + T.Esc(CalmMoments.ColourQuestion(race, "Fred")));
                o("= " + T.Esc(CalmMoments.ColourQuestion(new CalmMoments.RaceFacts("Spa", 3, 0, 2, "Ann", Array.Empty<CalmMoments.RaceCar>()), "Ed")));
                foreach (var finding in new[]
                {
                    new CornerFinding(FindingKind.ApexSlow, 8.64f, 120.94f, 2f), new CornerFinding(FindingKind.BrakeEarly, 12f, 0f, 2f),
                    new CornerFinding(FindingKind.BrakeWhileTurning, 30.26f, 5f, 2f), new CornerFinding(FindingKind.BrakeTooSoft, 12.5f, 80.05f, 1f),
                    new CornerFinding(FindingKind.LiftTooMuch, 0.04f, -0.04f, 1f), new CornerFinding(FindingKind.Gear, 1f, 3f, 1f),
                    new CornerFinding(FindingKind.GripUnusedEntry, 7.25f, 0f, 1f), new CornerFinding(FindingKind.ExitSlow, 4.449f, 151.25f, 1f),
                })
                    o("= " + CalmMoments.Describe(finding));

                // The engine with a fake AI and a clock of its own
                var now = new DateTime(2026, 12, 1, 12, 0, 0);
                var calm = new CalmMoments((r, _) => Task.FromResult<string?>(r.Coach == "Jack" ? "  Brake later into five.  " : r.Strategy!.Call.Contains("14") ? "" : throw new InvalidOperationException("no model")), () => now);
                calm.Log += l => o("  calm " + l);
                calm.OnLap(lap);
                o("= take " + (calm.Take((_, _) => false)?.Text ?? "null"));
                calm.OnLap(lap with { Lap = 8 });
                calm.OnStrategyCall(Strategy("Box at the end of lap 14."));
                calm.OnStrategyCall(Strategy("Box at the end of lap 13."));
                now = now.AddSeconds(12.34);
                var said = calm.Take((coach, seconds) => coach == "Jack" && Math.Abs(seconds - (1.0 + 4 / 2.7)) < 1e-9);
                o($"= take {said?.Coach} {said?.Text} spoken={calm.Spoken} jack={calm.SpokenBy("Jack")} carlo={calm.SpokenBy("Carlo")}");
                calm.OnLap(lap with { Lap = 10 });
                calm.OnStrategyCall(Strategy("Save 0.15 a lap.") with { Lap = 8 });
                now = now.AddSeconds(10);
                o("= take " + (calm.Take((_, _) => true)?.Text ?? "null"));
                now = now.AddSeconds(31);
                o("= take " + (calm.Take((_, _) => true)?.Text ?? "null"));
                calm.OnLap(lap with { Lap = 12 });
                now = now.AddSeconds(26);
                o("= take " + (calm.Take((_, _) => true)?.Text ?? "null"));
                calm.OnLap(lap with { Lap = 3 });
                o($"= spoken={calm.Spoken}");
                calm.Reset();
                break;
            }
            case "codexargs":
            {
                var with = new CodexCli.Request("You are Jack.", "How was lap 7?", "gpt-6-sol", new McpLaunch(@"C:\Users\it's me\telemetry.db", 286, "Jack", "nl"), TimeSpan.FromMinutes(3));
                var server = (@"C:\App\PitCrew.Mcp.exe", (IReadOnlyList<string>)new[] { "first arg" });
                o("= " + string.Join(" ", CodexCli.ExecArguments(with, @"C:\t\work", @"C:\t\answer.txt", @"C:\t\instructions.md", @"C:\t\calls.jsonl", server).Select(a => "[" + a + "]")));
                o("= " + string.Join(" ", CodexCli.ExecArguments(with with { Model = null, Tools = null }, "w", "a", "i", "l", server).Select(a => "[" + a + "]")));
                o("= " + string.Join(" ", CodexCli.ExecArguments(with with { Model = "" }, "w", "a", "i", "l", null).Select(a => "[" + a + "]")));
                break;
            }
            case "tooldefs":
                foreach (var t in tools.All) o($"  {t.Name} | {t.HasParameters} | {t.Description} | {t.Parameters.ToJsonString()}");
                o("= " + CoachTools.PlanInstruction);
                o("= " + AiChatService.ToolRule);
                o("= " + AiChatService.NumberCheck);
                o("= " + AiChatService.OwnVoice);
                o("= " + ToolJson.Error("no tool 'x' é \"q\" <b>"));
                o("= " + ToolJson.Serialize(null) + " " + ToolJson.Serialize("as it is") + " " + ToolJson.Serialize(new { a_b = 1.5, none = (string?)null, list = new double?[] { 1, null }, t = "é\u00a0\u2028😀<&'+" }));
                break;
            case "statusnames":
                o("= " + string.Join(" ", Enumerable.Range(100, 500).Where(i => ((HttpStatusCode)i).ToString() != i.ToString()).Select(i => $"{i}={(HttpStatusCode)i}")));
                break;
            case "planned":
            {
                AiToolCall Call(string name, string result, bool failed = false) => new(name, "{}", result, 1, failed);
                var points = CoachTools.PlannedFocus(new[]
                {
                    Call("lap_list", "{\"planned\":{\"session_id\":1,\"corner\":9,\"aspect\":\"line\"}}"),
                    Call("plan_next_session", "{\"planned\":{\"session_id\":1,\"corner\":2,\"aspect\":\"minimum_speed\",\"why\":\"Most time there\"}}"),
                    Call("plan_next_session", "{\"planned\":{\"session_id\":1,\"corner\":2,\"aspect\":\"line\"}}"),
                    Call("plan_next_session", "{\"planned\":{\"session_id\":1,\"corner\":3,\"aspect\":\"nonsense\"}}"),
                    Call("plan_next_session", "{\"error\":\"no corner 8\"}", true),
                    Call("plan_next_session", "{\"note\":\"nothing planned\"}"),
                    Call("plan_next_session", "not json"),
                    Call("plan_next_session", "{\"planned\":{\"session_id\":1,\"corner\":1,\"aspect\":\"line\",\"why\":null}}"),
                    Call("plan_next_session", "{\"planned\":{\"session_id\":1,\"corner\":3,\"aspect\":\"brake_point\"}}"),
                    Call("plan_next_session", "{\"planned\":{\"session_id\":1,\"corner\":4,\"aspect\":\"consistency\"}}"),
                });
                o("= " + string.Join(" ", points.Select(p => $"{p.SessionId}/{p.Corner}/{p.Aspect}/{p.Why ?? "null"}")));
                break;
            }
        }
    }
}

/// <summary>A running session for the live tools: session 5 of the database, Carlo's plan, a field of two classes, three lines.</summary>
sealed class FakeLive : ICoachLive
{
    private readonly DateTime _now;
    public FakeLive(DateTime now) => _now = now;
    public int SessionId => 5;
    public StrategySnapshot? Strategy => Fixed.Snapshot(false);
    public IReadOnlyList<ParticipantTracker.Driver> Field => new[]
    {
        new ParticipantTracker.Driver("Bo Li", 1, 2, 9, 88.456f, null, false, 0, 9, false, false, "GT3", 1),
        new ParticipantTracker.Driver("Cy", 2, 1, 9, 88.9f, null, true, 1, 0, false, false, "GT3", 2),
        new ParticipantTracker.Driver("Ann", 3, 4, 9, 89.0625f, null, false, 1, 0, true, false, "GT3", 3),
        new ParticipantTracker.Driver("Di", 4, 3, 8, 0f, null, false, 0, 0, false, false, "GT4", 1),
        new ParticipantTracker.Driver("Ed", 5, 5, 8, 95.5f, null, false, 2, 0, false, false, "", 0),
    };
    public float? GapBetween(string ahead, string behind) => (ahead, behind) switch
    {
        ("Cy", "Ann") => 1.25f,
        ("Bo Li", "Ann") => 4.449f,
        ("Ann", "Di") => 12.04f,
        _ => null,
    };
    public IReadOnlyList<CoachLine> RecentLines => new[]
    {
        new CoachLine(_now.AddSeconds(-90.5), "Jack", "Brake a little later into turn two."),
        new CoachLine(_now.AddSeconds(-30.4), "Carlo", "Box at the end of lap 14."),
        new CoachLine(_now.AddSeconds(5), "Fred", "Ann is closing on Cy — what a lap!"),
    };
}

/// <summary>Sends every request of the service to the recording server, with where it was meant to go in a header.</summary>
sealed class Gateway : DelegatingHandler
{
    private readonly Uri _server;
    public Gateway(string server) : base(new HttpClientHandler()) => _server = new Uri(server);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var meant = request.RequestUri!;
        request.Headers.Add("X-PitCrew-Origin", meant.GetLeftPart(UriPartial.Authority));
        request.RequestUri = new UriBuilder(meant) { Scheme = _server.Scheme, Host = _server.Host, Port = _server.Port }.Uri;
        return base.SendAsync(request, ct);
    }
}

/// <summary>Listens on 127.0.0.1 on a port of the system's choosing, notes each request and plays scripted answers.</summary>
sealed class RecordingServer
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<string> _requests = new();
    private readonly Queue<(int Status, string Body)> _script = new();
    private readonly Thread _thread;
    private volatile bool _stop;

    public string Url { get; }

    public RecordingServer()
    {
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _thread = new Thread(Run) { IsBackground = true };
        _thread.Start();
    }

    public void Push(int status, string body) { lock (_script) _script.Enqueue((status, body)); }
    public void ClearScript() { lock (_script) _script.Clear(); }

    public List<string> Take()
    {
        lock (_requests)
        {
            var copy = new List<string>(_requests);
            _requests.Clear();
            return copy;
        }
    }

    public void Stop()
    {
        _stop = true;
        _listener.Stop();
    }

    private void Run()
    {
        while (!_stop)
        {
            try
            {
                using var client = _listener.AcceptTcpClient();
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                Serve(client.GetStream());
            }
            catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // A broken connection: on to the next
            }
        }
    }

    private static string ReadLine(Stream stream)
    {
        var bytes = new List<byte>();
        for (int i = 0; i < 1 << 20; i++)
        {
            int b = stream.ReadByte();
            if (b < 0 || b == '\n') break;
            if (b != '\r') bytes.Add((byte)b);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private void Serve(Stream stream)
    {
        var first = ReadLine(stream).Split(' ');
        if (first.Length < 2) return;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 200; i++)
        {
            var line = ReadLine(stream);
            if (line.Length == 0) break;
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        byte[] body = Array.Empty<byte>();
        if (headers.TryGetValue("Transfer-Encoding", out var transfer) && transfer.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            using var whole = new MemoryStream();
            for (int i = 0; i < 100000; i++)
            {
                int size = Convert.ToInt32(ReadLine(stream).Split(';')[0].Trim(), 16);
                if (size == 0) { ReadLine(stream); break; }
                var chunk = new byte[size];
                stream.ReadExactly(chunk, 0, size);
                whole.Write(chunk);
                ReadLine(stream);
            }
            body = whole.ToArray();
        }
        else if (headers.TryGetValue("Content-Length", out var length) && int.TryParse(length, out int n) && n > 0)
        {
            body = new byte[n];
            stream.ReadExactly(body, 0, n);
        }
        string H(string name) => headers.TryGetValue(name, out var v) ? v : "-";
        string origin = H("X-PitCrew-Origin");
        if (origin == Url) origin = "<self>";
        lock (_requests)
            _requests.Add($"{first[0]} {first[1]} | origin={origin} | auth={H("Authorization")} | key={H("x-api-key")} | ver={H("anthropic-version")} "
                          + $"| goog={H("x-goog-api-key")} | ref={H("HTTP-Referer")} | title={H("X-OpenRouter-Title")} | ct={H("Content-Type")} | {Encoding.UTF8.GetString(body)}");

        (int Status, string Body) answer;
        lock (_script) answer = _script.Count > 0 ? _script.Dequeue() : (200, "{}");
        var payload = Encoding.UTF8.GetBytes(answer.Body);
        var head = $"HTTP/1.1 {answer.Status} Status\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        stream.Write(Encoding.ASCII.GetBytes(head));
        stream.Write(payload);
        stream.Flush();
    }
}
