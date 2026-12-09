using System.Net;
using System.Text;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopSyncTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        using (var cancellation = new CancellationTokenSource())
        {
            var transport = new SyncHttp("lap", cancellation) { Cancel = null };
            await using var host = new LinuxDesktopHost(Path.Combine(fixture, "sync-current"), offline: false,
                apiFactory: () => new PitCrewApiClient(transport));
            await host.Api.LoginAsync("Synthetic", "synthetic");
            int current = host.Store.StartSession("Sync circuit", "Fixture", "Practice");
            var waiting = await host.SynchronizeAsync();
            check("Sync reports a recording session as waiting without uploading it", waiting.CurrentWaits && waiting.UploadedSessions == 0
                && !transport.Paths.Contains("/api/sync/session"), string.Join(",", transport.Paths));
            host.Store.StoreServerSessionId(current, 101);
            host.Store.SaveTelemetry(new TelemetryRecord { Lap = 1, LapTime = 1, Speed = 30 });
            var partial = await host.SynchronizeAsync();
            check("Sync reports a partially uploaded recording session as waiting", partial.CurrentWaits && partial.UploadedSessions == 0, null);
            host.Store.EndSession();
        }
        foreach (string kind in new[] { "lap", "corner" })
        {
            try
            {
                using var cancelled = new CancellationTokenSource();
                var transport = new SyncHttp(kind, cancelled);
                await using var host = new LinuxDesktopHost(Path.Combine(fixture, "sync-ack-" + kind), offline: false,
                    apiFactory: () => new PitCrewApiClient(transport));
                // Direct fake API authentication intentionally avoids the host's online voice connection.
                await host.Api.LoginAsync("Synthetic", "synthetic");
                var store = host.Store;
                int session = store.StartSession("Sync circuit", "Fixture", "Practice");
                if (kind == "lap") store.SaveLapTime(1, 60, 20, 20, 20, true);
                else store.SaveCornerPass(new CornerPassData { LapNumber = 1, CornerNumber = 1, EntryTime = 10, ApexTime = 11,
                    ExitTime = 12, EntrySpeed = 100, ApexSpeed = 70, ExitSpeed = 90, Timestamp = DateTime.UtcNow });
                store.EndSession(); store.MarkSessionSynced(session, 101);
                check($"Upload completion waits for its unsent {kind}", store.GetReadyUploadCompletions().Count == 0, null);
                try { await host.SynchronizeAsync(cancelled.Token); } catch (OperationCanceledException) { }
                bool acknowledged = kind == "lap" ? store.GetUnsyncedLapTimes(session).Count == 0 : store.GetUnsyncedCornerPasses(session, 100).Count == 0;
                check($"A confirmed {kind} receipt is saved despite simultaneous caller cancellation", acknowledged && store.GetReadyUploadCompletions().Count == 1, string.Join(",", transport.Paths));
                transport.Cancel = null;
                await host.SynchronizeAsync();
                string expected = kind == "lap" ? "/api/laptimes" : "/api/telemetry/corner-batch";
                int writes = transport.Paths.Count(path => path == expected);
                check($"Resuming after {kind} receipt never repeats the acknowledged row", writes == 1 && store.GetReadyUploadCompletions().Count == 0, string.Join(",", transport.Paths));
                if (kind == "corner")
                    check("The real host sends corner data before session completion", transport.Paths.IndexOf("/api/telemetry/corner-batch") >= 0
                        && transport.Paths.FindIndex(path => path.EndsWith("/complete")) > transport.Paths.IndexOf("/api/telemetry/corner-batch"), null);
            }
            catch (Exception error) { check("Desktop synchronization receipt boundary: " + kind, false, error.ToString()); }
        }
    }

    private sealed class SyncHttp(string kind, CancellationTokenSource cancellation) : HttpMessageHandler
    {
        public CancellationTokenSource? Cancel = cancellation;
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            string json = path == "/api/login" ? "{\"token\":\"synthetic-sync\",\"username\":\"Synthetic\",\"user_id\":1}"
                : path == "/api/sync/sessions" ? "{\"sessions\":[]}" : "{\"success\":true,\"count\":1}";
            if (path.Contains(kind == "lap" ? "lap" : "corner-batch") && !path.StartsWith("/api/sync/")) Cancel?.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
