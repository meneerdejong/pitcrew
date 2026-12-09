using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class SyncProgressTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var transport = new ProgressHttp();
        await using var host = new LinuxDesktopHost(Path.Combine(fixture, "sync-progress"), offline: false,
            apiFactory: () => new PitCrewApiClient(transport));
        // Authenticate only the fake HTTP client; do not start online voice or any real network transport.
        await host.Api.LoginAsync("Fixture", "synthetic");
        var index = await host.SynchronizeAsync();
        check("Ordinary sync fetches laps and summaries without telemetry", index.Errors.Count == 0 && host.GetSessions().Single().RecordCount == 0 && host.GetLaps(host.GetSessions().Single().Id).Count == 1, null);
        var first = host.SynchronizeAsync(downloadAllTelemetry: true);
        await transport.SecondPageEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        check("Background download publishes committed frame progress", host.SyncProgress.IsRunning && host.SyncProgress.Stage == DesktopSyncStage.Downloading && host.SyncProgress.DownloadedFrames == 1, null);
        var before = transport.Requests;
        var duplicate = await host.SynchronizeAsync();
        check("A second sync reports busy instead of a false empty success", duplicate.AlreadyRunning && transport.Requests == before && host.SyncProgress.IsRunning, null);
        host.CancelSynchronization();
        bool cancelled = false;
        try { await first; } catch (OperationCanceledException) { cancelled = true; }
        check("Cancelling stops only the sync and retains its partial download", cancelled && host.Api.IsLoggedIn && host.IncompleteDownloads == 1
            && host.SyncProgress.Stage == DesktopSyncStage.Cancelled && host.SyncProgress.DownloadedFrames == 1, null);
        transport.BlockSecondPage = false;
        var resumed = await host.SynchronizeAsync(downloadAllTelemetry: true);
        var session = host.GetSessions().Single();
        check("Resuming completes telemetry and lap times without duplicate rows", !resumed.AlreadyRunning && resumed.Errors.Count == 0
            && session.RecordCount == 2 && host.GetLaps(session.Id).Count == 1 && host.IncompleteDownloads == 0, null);
        check("Completion progress is available after the worker finishes", host.SyncProgress.Stage == DesktopSyncStage.Complete
            && host.SyncProgress.DownloadedSessions == 1 && host.SyncProgress.DownloadedFrames == 1, null);
        await host.LogoutAsync();
        check("Sync progress does not leak into a different profile", host.SyncProgress.Stage == DesktopSyncStage.Idle, null);

        var failure = new ProgressHttp { FailTelemetry = true, BlockSecondPage = false };
        await using var failing = new LinuxDesktopHost(Path.Combine(fixture, "sync-progress-error"), offline: false,
            apiFactory: () => new PitCrewApiClient(failure));
        await failing.Api.LoginAsync("Fixture", "synthetic");
        var failed = await failing.SynchronizeAsync(downloadAllTelemetry: true);
        check("A failed cloud page is reported rather than called an empty success", failed.Errors.Count > 0
            && failing.SyncProgress.Stage == DesktopSyncStage.Failed && failing.IncompleteDownloads == 1, null);
    }

    private sealed class ProgressHttp : HttpMessageHandler
    {
        public TaskCompletionSource SecondPageEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockSecondPage = true, FailTelemetry;
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            var path = request.RequestUri!.AbsolutePath;
            string json = "{\"success\":true}";
            if (path == "/api/login") json = "{\"token\":\"synthetic-progress\",\"username\":\"Fixture\",\"user_id\":1}";
            else if (path == "/api/sync/sessions")
                json = "{\"sessions\":[{\"id\":101,\"track_name\":\"Progress circuit\",\"car_name\":\"Fixture car\",\"session_type\":\"Practice\",\"started_at\":\"2026-01-01T00:00:00Z\",\"total_telemetry\":2,\"total_laps\":1}]}";
            else if (path.EndsWith("/telemetry"))
            {
                if (FailTelemetry) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
                var second = request.RequestUri.Query.Contains("after_id=1", StringComparison.Ordinal);
                if (second && BlockSecondPage)
                {
                    SecondPageEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                json = second
                    ? "{\"telemetry\":[{\"id\":2,\"lap\":1,\"lap_time\":60,\"speed\":30}],\"next_after_id\":2,\"has_more\":false}"
                    : "{\"telemetry\":[{\"id\":1,\"lap\":1,\"lap_time\":1,\"speed\":30}],\"next_after_id\":1,\"has_more\":true}";
            }
            else if (path.EndsWith("/laps")) json = "{\"laps\":[{\"lap_number\":1,\"lap_time\":60,\"valid\":true,\"timestamp\":\"2026-01-01T00:01:00Z\"}]}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
