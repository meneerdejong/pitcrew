using System.Net;
using System.Data.Common;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Experiments;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopExperimentTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            var root = Path.Combine(fixture, "experiment-unsupported"); var wire = new Wire { Capability = false };
            await using (var host = Host(root, wire))
            {
                await Prepare(host);
                Finish(host, 2.5f);
                await host.FlushExperimentAsync(host.ProfileToken, "en");
                check("Experiment never posts without the exact safe-server capability", wire.Posts.Count == 0 && host.ExperimentSnapshot.Pending, wire.Detail);
            }
            wire.Capability = true;
            await using (var restored = Host(root, wire))
            {
                await Adopt(restored); Bind(restored);
                await restored.ReloadExperimentAsync(restored.ProfileToken, "en");
                check("Experiment result survives restart and goes only to the ordered route", wire.Posts.Count == 1
                    && wire.Posts.Single().Path == "/api/experiment/result-ordered" && restored.ExperimentSnapshot.Shared
                    && !restored.ExperimentSnapshot.Pending, wire.Detail);
            }
        }
        catch (Exception error) { check("Experiment capability and restart", false, error.ToString()); }

        try
        {
            var wire = new Wire { Capability = true, LoseFirst = true };
            await using var host = Host(Path.Combine(fixture, "experiment-lost"), wire);
            await Prepare(host); Finish(host, 3);
            await Until(() => wire.PostCount >= 1 && !host.ExperimentSnapshot.Sending);
            check("Experiment keeps the result after a lost answer", host.ExperimentSnapshot.Pending && !host.ExperimentSnapshot.Shared, wire.Detail);
            await host.FlushExperimentAsync(host.ProfileToken, "en");
            check("Experiment shows an equal-time conflict rather than claiming it was shared", host.ExperimentSnapshot.Conflict
                && host.ExperimentSnapshot.Pending && !host.ExperimentSnapshot.Shared && wire.PostCount == 2, wire.Detail);
        }
        catch (Exception error) { check("Experiment lost answer and conflict", false, error.ToString()); }

        try
        {
            var wire = new Wire { Capability = true };
            await using var host = Host(Path.Combine(fixture, "experiment-private"), wire);
            await Prepare(host);
            host.SetExperimentChoice(host.ProfileToken, joined: true, share: false); Finish(host, 3);
            await host.FlushExperimentAsync(host.ProfileToken, "en");
            host.SetExperimentChoice(host.ProfileToken, joined: true, share: true);
            await host.FlushExperimentAsync(host.ProfileToken, "en");
            check("Experiment never uploads a result completed without sharing consent", wire.PostCount == 0
                && host.ExperimentSnapshot.Outcome != null && !host.ExperimentSnapshot.Pending && !host.ExperimentSnapshot.Shared, wire.Detail);
        }
        catch (Exception error) { check("Experiment privacy choice", false, error.ToString()); }

        try
        {
            var root = Path.Combine(fixture, "experiment-choice-atomic"); var wire = new Wire { Capability = false };
            await using (var host = Host(root, wire))
            {
                await Prepare(host); Finish(host, 3); await host.FlushExperimentAsync(host.ProfileToken, "en");
                var field = typeof(LocalTelemetryStore).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var connection = (DbConnection)field.GetValue(host.Store)!;
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "CREATE TEMP TRIGGER fail_experiment_share BEFORE INSERT ON coach_settings " +
                        "WHEN NEW.setting_key = 'ui_experiment_share' BEGIN SELECT RAISE(FAIL, 'injected'); END";
                    cmd.ExecuteNonQuery();
                }
                var changed = host.SetExperimentChoice(host.ProfileToken, joined: false, share: false);
                check("Experiment failed privacy save keeps all previous values and stops uploads", !changed
                    && !host.ExperimentSnapshot.StorageAvailable && host.ExperimentSnapshot.Joined
                    && host.ExperimentSnapshot.Share && host.ExperimentSnapshot.Pending && wire.PostCount == 0, wire.Detail);
                using (var cmd = connection.CreateCommand()) { cmd.CommandText = "DROP TRIGGER fail_experiment_share"; cmd.ExecuteNonQuery(); }
            }
            await using (var reopened = Host(root, wire))
            {
                await Adopt(reopened); Bind(reopened);
                check("Experiment privacy transaction rolls back after restart", reopened.ExperimentSnapshot.Joined
                    && reopened.ExperimentSnapshot.Share && reopened.ExperimentSnapshot.Pending, wire.Detail);
            }
        }
        catch (Exception error) { check("Experiment atomic privacy failure", false, error.ToString()); }

        try
        {
            var root = Path.Combine(fixture, "experiment-ack-save"); var wire = new Wire { Capability = true, Pause = true };
            await using (var host = Host(root, wire))
            {
                await Prepare(host); Finish(host, 3);
                await wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var field = typeof(LocalTelemetryStore).GetField("_connection", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var connection = (DbConnection)field.GetValue(host.Store)!;
                using (var cmd = connection.CreateCommand()) { cmd.CommandText = "PRAGMA query_only=ON"; cmd.ExecuteNonQuery(); }
                wire.Release.TrySetResult();
                await Until(() => !host.ExperimentSnapshot.Sending);
                check("Experiment failed ACK storage retains pending state", !host.ExperimentSnapshot.StorageAvailable
                    && host.ExperimentSnapshot.Pending && !host.ExperimentSnapshot.Shared, wire.Detail);
                using (var cmd = connection.CreateCommand()) { cmd.CommandText = "PRAGMA query_only=OFF"; cmd.ExecuteNonQuery(); }
            }
            await using (var recovered = Host(root, wire))
            {
                await Adopt(recovered); Bind(recovered);
                check("Experiment pending result survives failed ACK storage and restart", recovered.ExperimentSnapshot.Pending
                    && !recovered.ExperimentSnapshot.Shared && recovered.ExperimentSnapshot.StorageAvailable, wire.Detail);
            }
        }
        catch (Exception error) { check("Experiment ACK storage failure", false, error.ToString()); }

        try
        {
            var wire = new Wire { Capability = true, Pause = true };
            await using var host = Host(Path.Combine(fixture, "experiment-profile"), wire);
            await Prepare(host); var old = host.ProfileToken; Finish(host, 4);
            await wire.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await host.LogoutAsync(); wire.Release.TrySetResult();
            await Task.Delay(100);
            check("Experiment late answer cannot change the next profile", old.IsCancellationRequested
                && host.ExperimentSnapshot.Outcome == null && !host.ExperimentSnapshot.Shared, wire.Detail);
        }
        catch (Exception error) { check("Experiment profile boundary", false, error.ToString()); }

        try
        {
            var wire = new Wire { Capability = true };
            await using var host = Host(Path.Combine(fixture, "experiment-expired-session"), wire);
            await Prepare(host);
            host.UpdateSettings(s => s.VoicesEnabled = false);
            host.ProcessFrame(new TelemetryData { Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying,
                SessionState = SessionState.Practice, RaceState = RaceState.Racing, TrackName = "Fixture track", CarName = "Fixture car",
                TrackLength = 3000, CurrentLap = 1, LapDistance = 100, CurrentLapTime = 5, Speed = 30, NumParticipants = 1 }, "AMS2");
            if (!host.IsRecording) throw new InvalidOperationException("Fixture session did not start");
            var old = host.ProfileToken; Invoke(host, "OnExpired", host.Api); Finish(host, 5);
            var stored = host.Store.GetCoachSetting("ui_linux_experiment_results_v1") ?? "";
            check("Experiment after session expiry is saved locally without sending", old.IsCancellationRequested
                && stored.Contains("same-brake-point") && wire.PostCount == 0, wire.Detail);
        }
        catch (Exception error) { check("Experiment deferred sign-out", false, error.ToString()); }

        try
        {
            var root = Path.Combine(fixture, "experiment-malformed-week"); var wire = new Wire { Capability = false };
            await using (var host = Host(root, wire))
            {
                await Prepare(host);
                var original = host.ExperimentSnapshot.Week;
                wire.WeekOverride = "{\"success\":true,\"week\":{\"week_start\":42,\"experiment\":{}}}";
                await host.ReloadExperimentAsync(host.ProfileToken, "en");
                check("Experiment malformed network week leaves the current week intact", original != null
                    && host.ExperimentSnapshot.Week?.WeekStart == original.WeekStart && host.ExperimentSnapshot.StorageAvailable, wire.Detail);
                host.Store.SaveCoachSetting("ui_experiment_week", "{\"week_start\":42,\"experiment\":{}}");
            }
            await using (var reopened = Host(root, wire))
            {
                await Adopt(reopened); Bind(reopened);
                check("Experiment malformed cached week cannot break profile startup", reopened.ExperimentSnapshot.Week == null
                    && reopened.ExperimentSnapshot.StorageAvailable, wire.Detail);
            }
        }
        catch (Exception error) { check("Experiment malformed week handling", false, error.ToString()); }
    }

    private static LinuxDesktopHost Host(string root, Wire wire) => new(root, offline: false,
        apiFactory: () => new PitCrewApiClient(new Handler(wire)));
    private static void Invoke(LinuxDesktopHost host, string method, params object[] args) =>
        typeof(LinuxDesktopHost).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host, args);
    private static void Bind(LinuxDesktopHost host) => Invoke(host, "InitializeExperiment", host.Engine);
    private static async Task Adopt(LinuxDesktopHost host)
    {
        await host.Api.LoginAsync("Synthetic", "synthetic");
        typeof(LinuxDesktopHost).GetMethod("Adopt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(host, new object?[] { host.Api, "Synthetic", null });
    }
    private static async Task Prepare(LinuxDesktopHost host)
    {
        await Adopt(host); Bind(host);
        await host.ReloadExperimentAsync(host.ProfileToken, "en");
        if (!host.SetExperimentChoice(host.ProfileToken, joined: true, share: true)) throw new InvalidOperationException("Fixture could not join experiment");
        Invoke(host, "PrepareExperimentSession");
        host.Engine.TtsEnabled = false;
        host.Engine.OnSessionStart(new TelemetryData { GameState = GameState.IngamePlaying, SessionState = SessionState.Practice,
            TrackName = "Fixture track", CarName = "Fixture car", TrackLength = 3000 }, "AMS2");
        if (host.Engine.Experiment == null) throw new InvalidOperationException("Coach did not start the experiment");
    }
    private static void Finish(LinuxDesktopHost host, float score)
    {
        var field = typeof(CoachingEngine).GetField("OnExperimentDone", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var callback = (EventHandler<ExperimentOutcome>)field.GetValue(host.Engine)!;
        callback(host.Engine, new ExperimentOutcome { Slug = "same-brake-point", PassesA = 6, Score = score,
            TargetMet = true, Corners = 4, CornersUnder = 3, DrivenAtUtc = DateTime.UtcNow });
    }
    private static async Task Until(Func<bool> predicate)
    {
        for (var i = 0; i < 100 && !predicate(); i++) await Task.Delay(50);
        if (!predicate()) throw new TimeoutException("Fixture did not finish");
    }
    private sealed class Wire
    {
        public bool Capability, LoseFirst, Pause;
        public string? WeekOverride;
        public readonly List<(string Path, string Body)> Posts = [];
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PostCount { get { lock (Posts) return Posts.Count; } }
        public string Detail => $"ordered posts: {PostCount}";
        public string Week()
        {
            var now = DateTime.UtcNow; var start = now.Date.AddDays(-((int)now.DayOfWeek + 6) % 7);
            return JsonSerializer.Serialize(new { success = true, result_ordering = Capability ? "strict-driven-at-seconds-v1" : "legacy",
                week = new { week_start = start.ToString("yyyy-MM-dd"), starts_at = start.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ends_at = start.AddDays(7).ToString("yyyy-MM-ddTHH:mm:ssZ"), experiment = new { slug = "same-brake-point",
                        detector = "brake_point_spread", variants = Array.Empty<string>(), measures = new[] { "brake_point_spread" }, min_passes_each = 6 },
                    texts = new { title = "Fixture", question = "Question", steps = "Steps", why = "Why" } } });
        }
    }
    private sealed class Handler(Wire wire) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/login") return Reply(HttpStatusCode.OK, "{\"token\":\"synthetic\",\"username\":\"Synthetic\",\"user_id\":1}");
            if (path == "/api/experiment/current") return Reply(HttpStatusCode.OK, wire.WeekOverride ?? wire.Week());
            if (path != "/api/experiment/result-ordered") return Reply(HttpStatusCode.NotFound, "{}");
            var payload = await request.Content!.ReadAsStringAsync(token);
            int count; lock (wire.Posts) { wire.Posts.Add((path, payload)); count = wire.Posts.Count; }
            wire.Entered.TrySetResult(); if (wire.Pause) await wire.Release.Task;
            if (wire.LoseFirst) return count == 1 ? Reply(HttpStatusCode.ServiceUnavailable, "{}")
                : Reply(HttpStatusCode.Conflict, "{\"success\":false,\"error\":\"same\",\"reason\":\"same_time\"}");
            return Reply(HttpStatusCode.OK, "{\"success\":true,\"accepted\":true,\"summary\":{\"games\":[]}}");
        }
        private static HttpResponseMessage Reply(HttpStatusCode status, string body) => new(status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
