using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services;

var fixture = Path.Combine(Path.GetTempPath(), "pitcrew-demand-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixture);
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(fixture, "logs"));
int failed = 0, checks = 0;
void Check(string name, bool okay)
{ checks++; if (!okay) failed++; Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}"); }
using var store = new LocalTelemetryStore();
if (!store.Initialize(Path.Combine(fixture, "profile"))) throw new Exception(store.LastInitError);
var wire = new FixtureHttp();
using var api = new PitCrewApiClient(wire);
await api.LoginAsync("Fixture", "synthetic");
var gate = new object(); using var queue = new SemaphoreSlim(1, 1);
var cache = new CloudSessionCache(store, api, gate, queue);
var token = CancellationToken.None;
await cache.RefreshIndexAsync(token);
var first = store.LocalSessionIdForServer(101)!.Value;
var second = store.LocalSessionIdForServer(102)!.Value;
Check("Index includes every session and its laps without requesting telemetry", store.GetAllSessions().Count == 2 && store.GetLapTimesForSession(first).Count == 1 && store.GetLapTimesForSession(first)[0].Valid && wire.TelemetryRequests == 0);
await cache.EnsureSessionAsync(first, null, token);
Check("Opening a session fetches only that session", store.GetAllSessions().Single(s => s.Id == first).RecordCount == 2 && store.GetAllSessions().Single(s => s.Id == second).RecordCount == 0 && wire.RequestedSessions.All(id => id == 101));
int before = wire.TelemetryRequests;
await cache.EnsureSessionAsync(first, null, token);
Check("Reopening a cached session does not request telemetry again", wire.TelemetryRequests == before);
await cache.RefreshIndexAsync(token);
Check("Repeated metadata sync preserves cached samples and replaces rather than duplicates laps", store.GetAllSessions().Single(s => s.Id == first).RecordCount == 2 && store.GetLapTimesForSession(first).Count == 1 && wire.TelemetryRequests == before);
using (var offlineApi = new PitCrewApiClient(new RejectHttp()))
{
    var offline = new CloudSessionCache(store, offlineApi, gate, queue);
    await offline.EnsureSessionAsync(first, null, token);
    Check("Cached session opens offline without authentication or HTTP", store.GetCloudDownloadState(first).Complete);
    bool missing = false;
    try { await offline.EnsureSessionAsync(second, null, token); } catch (InvalidOperationException) { missing = true; }
    Check("An uncached offline session reports unavailability without marking it complete", missing && !store.GetCloudDownloadState(second).Complete);
}
wire.BlockSecond = true;
using (var cancel = new CancellationTokenSource())
{
    var pending = cache.EnsureSessionAsync(second, null, cancel.Token);
    await wire.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
    cancel.Cancel(); bool stopped = false;
    try { await pending; } catch (OperationCanceledException) { stopped = true; }
    Check("Cancellation retains committed samples and the resume cursor", stopped && store.GetPullOffset(second) == 1 && !store.GetCloudDownloadState(second).Complete);
}
wire.BlockSecond = false;
before = wire.TelemetryRequests;
await Task.WhenAll(cache.EnsureSessionAsync(second, null, token), cache.EnsureSessionAsync(second, null, token));
Check("Concurrent opens share the cache and resume without duplicate requests or rows", wire.TelemetryRequests == before + 1 && store.GetAllSessions().Single(s => s.Id == second).RecordCount == 2 && store.GetLapTimesForSession(second).Count == 1);
await cache.DownloadAllAsync(null, token);
Check("Optional offline download skips sessions already cached", wire.TelemetryRequests == before + 1);
// A busy server must not turn an otherwise successful summary sync into a partial-history failure.
wire.ThrottleIndexOnce = true;
await cache.RefreshIndexAsync(token);
Check("A rate-limited summary request retries without downloading telemetry", !wire.ThrottleIndexOnce && wire.TelemetryRequests == before + 1);
using (var backoff = new CancellationTokenSource())
{
    wire.ThrottleIndexOnce = true; wire.RetryDelay = TimeSpan.FromSeconds(30);
    var pending = cache.RefreshIndexAsync(backoff.Token);
    await wire.Throttled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    backoff.Cancel(); bool cancelled = false;
    try { await pending; } catch (OperationCanceledException) { cancelled = true; }
    Check("Cancellation interrupts a server-requested retry delay", cancelled);
    wire.RetryDelay = TimeSpan.Zero;
}
// A different fixture proves full offline is an explicit operation rather than a side effect of indexing.
using (var full = new LocalTelemetryStore())
{
    if (!full.Initialize(Path.Combine(fixture, "full-offline"))) throw new Exception(full.LastInitError);
    var download = new CloudSessionCache(full, api, new object(), new SemaphoreSlim(1, 1));
    await download.RefreshIndexAsync(token);
    await download.DownloadAllAsync(null, token);
    Check("Explicit full offline download caches all indexed sessions", full.GetAllSessions().All(s => s.RecordCount == 2) && full.GetIncompleteDownloadCount() == 0);
}
// A profile cancellation after HTTP must be checked again before the shared writer can be reinitialized.
using (var switched = new LocalTelemetryStore())
using (var profile = new CancellationTokenSource())
{
    switched.Initialize(Path.Combine(fixture, "old-profile"));
    var profileWire = new FixtureHttp(); using var profileApi = new PitCrewApiClient(profileWire);
    await profileApi.LoginAsync("Fixture", "synthetic");
    var downloads = new CloudSessionCache(switched, profileApi, new object(), new SemaphoreSlim(1, 1));
    await downloads.RefreshIndexAsync(profile.Token);
    int id = switched.LocalSessionIdForServer(101)!.Value;
    profileWire.BeforePage = () => { profile.Cancel(); switched.Initialize(Path.Combine(fixture, "new-profile")); };
    bool cancelled = false;
    try { await downloads.EnsureSessionAsync(id, null, profile.Token); } catch (OperationCanceledException) { cancelled = true; }
    Check("A late response cannot write into the next profile", cancelled && switched.GetAllSessions().Count == 0);
}
int local = store.StartSession("Local circuit", "Local car", "Practice");
store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 20 }); store.EndSession();
before = wire.TelemetryRequests;
await cache.EnsureSessionAsync(local, null, token);
Check("Opening a local recording never downloads or overwrites its samples", wire.TelemetryRequests == before && store.GetAllSessions().Single(s => s.Id == local).RecordCount == 1);
Console.WriteLine($"RESULT {checks-failed}/{checks} passed");
return failed == 0 ? 0 : 1;

sealed class RejectHttp : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => throw new Exception("Unexpected offline network request");
}
sealed class FixtureHttp : HttpMessageHandler
{
    public int TelemetryRequests;
    public bool ThrottleIndexOnce;
    public TimeSpan RetryDelay = TimeSpan.Zero;
    public TaskCompletionSource Throttled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<int> RequestedSessions = [];
    public bool BlockSecond;
    public Action? BeforePage;
    public TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        string path = request.RequestUri!.AbsolutePath;
        string json = "{\"success\":true}";
        if (path == "/api/login") json = "{\"token\":\"synthetic-cache\",\"username\":\"Fixture\",\"user_id\":1}";
        else if (path == "/api/sync/sessions")
        {
            if (ThrottleIndexOnce)
            {
                ThrottleIndexOnce = false;
                if (RetryDelay > TimeSpan.Zero) Throttled.TrySetResult();
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(RetryDelay);
                return limited;
            }
            json = JsonSerializer.Serialize(new { sessions = new[] { 101, 102 }.Select(id => new { id, track_name = "Fixture circuit " + id, car_name = "Fixture car", session_type = "Practice", started_at = "2026-01-01T00:00:00Z", total_telemetry = 2, total_laps = 1 }) });
        }
        else if (path.EndsWith("/telemetry"))
        {
            TelemetryRequests++; RequestedSessions.Add(int.Parse(path.Split('/')[^2]));
            bool second = request.RequestUri.Query.Contains("after_id=1", StringComparison.Ordinal);
            if (second && BlockSecond) { Blocked.TrySetResult(); await Task.Delay(Timeout.Infinite, token); }
            json = second ? "{\"telemetry\":[{\"id\":2,\"lap\":1,\"lap_time\":60,\"speed\":30}],\"next_after_id\":2,\"has_more\":false}"
                : "{\"telemetry\":[{\"id\":1,\"lap\":1,\"lap_time\":1,\"speed\":30}],\"next_after_id\":1,\"has_more\":true}";
            BeforePage?.Invoke();
        }
        else if (path.EndsWith("/laps")) json = "{\"laps\":[{\"lap_number\":1,\"lap_time\":60,\"valid\":true,\"timestamp\":\"2026-01-01T00:01:00Z\"}]}";
        return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
