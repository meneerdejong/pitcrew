using System.Net;
using System.Text;
using System.Text.Json;
using System.Reflection;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Desktop;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("These checks run on Linux.");
var failures = 0;
void Check(string name, bool value)
{
    Console.WriteLine($"{(value ? "PASS" : "FAIL")} {name}");
    if (!value) failures++;
}
var server = new RaceServer();
using var api = new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" };
var loader = new DesktopRealRaceContext();
using var first = new CancellationTokenSource();
Check("logged-out context is not fetched", await loader.GetAsync(api, first.Token, "Fred", "How was the race?", "en") == null && server.Calls.Count == 0);
Check("fake login succeeds", (await api.LoginAsync("Driver", "synthetic")).Success);
Check("Jack's unrelated question is not fetched", await loader.GetAsync(api, first.Token, "Jack", "How much fuel?", "en") == null && server.RaceCalls == 0);
var text = await loader.GetAsync(api, first.Token, "Fred", "Tell me about the race", "en");
Check("Fred gets last result and next race", text != null && text.Contains("Last F1 race: Fixture GP") && text.Contains("1. Driver A (Team A)") && text.Contains("Next F1 race: Future GP"));
Check("results are limited to ten", text != null && text.Contains("10. Driver J") && !text.Contains("11. Driver K"));
Check("commentary is bounded", text != null && !text.Contains(new string('x', 1501)) && text.Contains(new string('x', 1500) + "…"));
Check("coach is told not to cite sources", text != null && text.Contains("do not name or cite sources"));
var fetched = server.RaceCalls;
Check("same profile and language use cache", await loader.GetAsync(api, first.Token, "Jack", "How was F1?", "en") == text && server.RaceCalls == fetched);
var dutch = await loader.GetAsync(api, first.Token, "Carlo", "Wat deed Verstappen?", "nl");
Check("another language refetches localized reports", dutch != null && dutch.Contains("Dutch preview") && server.RaceCalls > fetched && server.Calls.Any(c => c.Contains("lang=nl")));

server.PreviousSeasonOnly = true;
using var other = new CancellationTokenSource();
var previous = await loader.GetAsync(api, other.Token, "Fred", "Race?", "en");
Check("early season fetches last year's last result", previous != null && server.Calls.Any(c => c.Contains("season=" + (DateTime.UtcNow.Year - 1))) && previous.Contains("Last F1 race: Fixture GP"));
Check("new profile never reuses old profile cache", server.RaceCalls > fetched);

server.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
server.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
using var changing = new CancellationTokenSource();
var before = server.Calls.Count;
var late = loader.GetAsync(api, changing.Token, "Fred", "Race?", "en");
await server.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
changing.Cancel();
try { await late; Check("cancelled profile drops delayed result", false); }
catch (OperationCanceledException) { Check("cancelled profile drops delayed result", true); }
try { await server.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
catch (TimeoutException) { }
Check("profile cancellation stops the in-flight HTTP request", server.CancelledRequests == 1);
if (server.CancelledRequests != 1) Console.WriteLine($"HTTP cancellation token signalled: {server.RequestToken.IsCancellationRequested}");
server.Block.TrySetResult();
Check("cancelled profile did not reuse cache", server.Calls.Count > before);

server.Block = null;
server.Malformed = true;
using var malformed = new CancellationTokenSource();
Check("malformed race rows are ignored", await loader.GetAsync(api, malformed.Token, "Fred", "Race?", "en") == null);

// A local script stands in for Codex. It accepts the normal argv and emits only a synthetic answer.
var work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "real-race-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
var codexPath = Path.Combine(work, "fake-codex");
File.WriteAllText(codexPath, "#!/bin/sh\ncat >/dev/null\nprintf 'Smooth driving.'\n");
File.SetUnixFileMode(codexPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
using (var codex = new AiChatService())
{
    codex.Configure("codex", null); codex.CodexPath = codexPath;
    var histories = (Dictionary<string, List<ChatMessage>>)typeof(AiChatService).GetField("_conversations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(codex)!;
    var ephemeral = await codex.ChatWithToolsAsync("Jack", "Private test question", Array.Empty<AiTool>(), guardNumbers: false, remember: false);
    Check("Codex does not remember an ephemeral talkback", !ephemeral.Failed && histories["Jack"].Count == 0);
    var persistent = await codex.ChatWithToolsAsync("Jack", "Regular test question", Array.Empty<AiTool>(), guardNumbers: false);
    Check("Codex still remembers an ordinary chat", !persistent.Failed && histories["Jack"].Count == 2);
}
var prompts = new PromptServer();
using (var ai = new AiChatService(prompts))
using (var promptCancellation = new CancellationTokenSource())
{
    ai.Configure("openai", "synthetic"); ai.SetApiBaseUrl("http://127.0.0.1:9");
    var pendingPrompt = ai.ChatWithToolsAsync("Jack", "Question", Array.Empty<AiTool>(), ct: promptCancellation.Token);
    await prompts.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    promptCancellation.Cancel();
    try { await pendingPrompt; Check("cancelling prompt load aborts the AI request", false); }
    catch (OperationCanceledException) { Check("cancelling prompt load aborts the AI request", prompts.Cancelled && prompts.Posts == 0); }
}

var hostServer = new RaceServer { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
var marker = Path.Combine(work, "ai-was-called");
var markerScript = Path.Combine(work, "marker-codex");
File.WriteAllText(markerScript, "#!/bin/sh\n: > \"$PITCREW_REAL_RACE_MARKER\"\ncat >/dev/null\nprintf 'Smooth driving.'\n");
File.SetUnixFileMode(markerScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
Environment.SetEnvironmentVariable("PITCREW_REAL_RACE_MARKER", marker);
using (var beforeStart = new CancellationTokenSource())
{
    beforeStart.Cancel();
    try
    {
        await CodexCli.RunAsync(new CodexCli.Request("Fixture", "Fixture", null, null, TimeSpan.FromSeconds(1)),
            new CodexCli.Found(markerScript, Array.Empty<string>()), null, beforeStart.Token);
        Check("cancelled Codex request does not start a process", false);
    }
    catch (OperationCanceledException) { Check("cancelled Codex request does not start a process", !File.Exists(marker)); }
}
await using (var host = new LinuxDesktopHost(Path.Combine(work, "host"), false,
    () => new PitCrewApiClient(hostServer) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false))
{
    await host.LoginAsync("Driver", "synthetic");
    host.UpdateSettings(s => { s.Language = "en"; s.Game = "AMS2"; s.VoicesEnabled = false; });
    host.Ai.Configure("codex", null); host.Ai.CodexPath = markerScript; host.Ai.McpServerPath = markerScript; host.Ai.TalkBackAi = true;
    var frame = new TelemetryData { Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying,
        SessionState = SessionState.Practice, RaceState = RaceState.Racing, TrackName = "Fixture", TrackVariation = "GP",
        CarName = "Fixture Car", TrackLength = 3000, Speed = 40 };
    host.ProcessFrame(frame, "AMS2");
    var sessionId = host.CurrentSessionId;
    const string question = "Fred what happened in F1";
    Check("session guard fixture starts a synthetic session and AI question", sessionId > 0 && TalkBack.Understand(question, "en") == null && host.SubmitRadioText(question) == "Fred");
    await hostServer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
    await hostServer.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check("ending a session cancels its pending race request before AI", host.CurrentSessionId == 0 && !File.Exists(marker));
}
var menuServer = new RaceServer { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
await using (var host = new LinuxDesktopHost(Path.Combine(work, "menu-host"), false,
    () => new PitCrewApiClient(menuServer) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false))
{
    await host.LoginAsync("Driver", "synthetic");
    host.UpdateSettings(s => { s.Language = "en"; s.Game = "AMS2"; s.VoicesEnabled = false; });
    host.Ai.Configure("codex", null); host.Ai.CodexPath = markerScript; host.Ai.McpServerPath = markerScript; host.Ai.TalkBackAi = true;
    Check("menu question waits for the fake race service", host.CurrentSessionId == 0 && host.SubmitRadioText("Fred what happened in F1") == "Fred");
    await menuServer.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    host.ProcessFrame(new TelemetryData { Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying,
        SessionState = SessionState.Practice, RaceState = RaceState.Racing, TrackName = "Fixture", TrackVariation = "GP",
        CarName = "Fixture Car", TrackLength = 3000, Speed = 40 }, "AMS2");
    await menuServer.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check("starting a session cancels the old menu question", host.CurrentSessionId > 0 && !File.Exists(marker));
}
var running = Path.Combine(work, "codex-running");
var release = Path.Combine(work, "codex-release");
var finished = Path.Combine(work, "codex-finished");
var slowScript = Path.Combine(work, "slow-codex");
File.WriteAllText(slowScript, "#!/bin/sh\n: > \"$PITCREW_SYNTH_RUNNING\"\nwhile [ ! -f \"$PITCREW_SYNTH_RELEASE\" ]; do sleep 0.05; done\n: > \"$PITCREW_SYNTH_FINISHED\"\nprintf 'Smooth driving.'\n");
File.SetUnixFileMode(slowScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
Environment.SetEnvironmentVariable("PITCREW_SYNTH_RUNNING", running);
Environment.SetEnvironmentVariable("PITCREW_SYNTH_RELEASE", release);
Environment.SetEnvironmentVariable("PITCREW_SYNTH_FINISHED", finished);
var answerServer = new RaceServer();
await using (var host = new LinuxDesktopHost(Path.Combine(work, "answer-host"), false,
    () => new PitCrewApiClient(answerServer) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false))
{
    await host.LoginAsync("Driver", "synthetic");
    host.UpdateSettings(s => { s.Language = "en"; s.Game = "AMS2"; s.VoicesEnabled = false; });
    host.Ai.Configure("codex", null); host.Ai.CodexPath = slowScript; host.Ai.McpServerPath = slowScript; host.Ai.TalkBackAi = true;
    host.ProcessFrame(new TelemetryData { Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying,
        SessionState = SessionState.Practice, RaceState = RaceState.Racing, TrackName = "Fixture", TrackVariation = "GP",
        CarName = "Fixture Car", TrackLength = 3000, Speed = 40 }, "AMS2");
    host.SubmitRadioText("Fred what happened in F1");
    for (var i = 0; i < 500 && !File.Exists(running); i++) await Task.Delay(10);
    Check("fake AI starts in the synthetic session", File.Exists(running));
    host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
}
File.WriteAllText(release, "release");
await Task.Delay(100);
Check("ending a session stops the running AI before it answers", File.Exists(running) && !File.Exists(finished));
Environment.SetEnvironmentVariable("PITCREW_SYNTH_RUNNING", null);
Environment.SetEnvironmentVariable("PITCREW_SYNTH_RELEASE", null);
Environment.SetEnvironmentVariable("PITCREW_SYNTH_FINISHED", null);
Environment.SetEnvironmentVariable("PITCREW_REAL_RACE_MARKER", null);
Console.WriteLine($"Real race context: {failures} failed");
return failures == 0 ? 0 : 1;

internal sealed class RaceServer : HttpMessageHandler
{
    public readonly List<string> Calls = [];
    public int RaceCalls;
    public bool PreviousSeasonOnly, Malformed;
    public int CancelledRequests;
    public CancellationToken RequestToken;
    public TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? Block;
    public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var uri = request.RequestUri!;
        lock (Calls) Calls.Add(uri.PathAndQuery);
        if (uri.AbsolutePath == "/api/login") return Json("{\"token\":\"synthetic\",\"username\":\"Driver\",\"user_id\":1}");
        if (uri.AbsolutePath == "/api/real-races")
        {
            RaceCalls++;
            if (Block is { } block)
            {
                RequestToken = token;
                Entered.TrySetResult();
                try { await block.Task.WaitAsync(token); }
                catch (OperationCanceledException) { Interlocked.Increment(ref CancelledRequests); Cancelled.TrySetResult(); throw; }
            }
            if (Malformed) return Json("{\"races\":[null,2,{}, {\"race_id\":null}]}");
            var previous = uri.Query.Contains("season=" + (DateTime.UtcNow.Year - 1));
            var completed = !PreviousSeasonOnly || previous;
            var rows = new List<object>();
            if (completed) rows.Add(new { race_id = "last", race_name = "Fixture GP", circuit_name = "Fixture Circuit", date = "2026-01-01", winner = "Driver A", status = "completed" });
            if (!previous) rows.Add(new { race_id = "next", race_name = "Future GP", circuit_name = "Future Circuit", date = "2026-02-01", winner = "", status = "upcoming" });
            return Json(JsonSerializer.Serialize(new { races = rows }));
        }
        if (uri.AbsolutePath == "/api/real-races/last")
        {
            var results = Enumerable.Range(0, 11).Select(i => new { position = i + 1, driver = "Driver " + (char)('A' + i), constructor = "Team A", time = "" });
            return Json(JsonSerializer.Serialize(new { report = new { race_name = "Fixture GP", circuit_name = "Fixture Circuit", date = "2026-01-01", results, fred_commentary = new string('x', 1600) } }));
        }
        if (uri.AbsolutePath == "/api/real-races/next") return Json(JsonSerializer.Serialize(new { report = new { fred_commentary = uri.Query.Contains("lang=nl") ? "Dutch preview" : "Preview" } }));
        return Json("{}");
    }
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
}

internal sealed class PromptServer : HttpMessageHandler
{
    public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Cancelled;
    public int Posts;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method == HttpMethod.Post) { Posts++; return new(HttpStatusCode.OK); }
        Entered.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, token); }
        catch (OperationCanceledException) { Cancelled = true; throw; }
        return new(HttpStatusCode.OK);
    }
}
