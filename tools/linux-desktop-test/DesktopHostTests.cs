using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopHostTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var transport = new HostHttp();
        var root = Path.Combine(fixture, "desktop-host");
        try
        {
            await using var host = new LinuxDesktopHost(root, offline: true, apiFactory: () => transport.Client());
            host.UpdateSettings(s => { s.VoicesEnabled = false; s.AutoSync = false; s.HudMode = "Race"; });
            var recorder = (SessionRecorder)typeof(LinuxDesktopHost).GetField("_recorder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
            var now = DateTime.UtcNow;
            recorder.UtcNow = () => now; recorder.Now = () => now.ToLocalTime();
            void Feed(int i, bool finish = false, bool menu = false)
            {
                now = now.AddMilliseconds(50);
                host.ProcessFrame(new TelemetryData { Timestamp = now, SequenceNumber = (uint)(i + 1),
                    GameState = menu ? GameState.FrontEnd : GameState.IngamePlaying, SessionState = SessionState.Practice,
                    RaceState = RaceState.Racing, TrackName = "Host circuit", CarName = "Host car", TrackLength = 1000,
                    Speed = 1000f / 30, CurrentLap = finish ? 2 : 1, LapsCompleted = finish ? 1 : 0,
                    LapDistance = finish ? 0 : i * (1000f / 600), CurrentLapTime = finish ? 0 : i * .05f,
                    LastLapTime = finish ? 30 : -1, Sector1Time = 10, Sector2Time = 10, Sector3Time = finish ? 10 : 0,
                    WorldPosition = [i * (1000f / 600), 0, 0], Throttle = .7f, NumParticipants = 1 });
            }
            for (int i = 0; i < 600; i++) Feed(i);
            int firstSession = host.CurrentSessionId;
            Feed(600, finish: true);
            check("The real desktop host records a complete synthetic lap through SessionHost/SessionRecorder", host.RecordedFrames > 200 && host.GetLaps(firstSession).Single().LapTime == 30, null);
            Feed(601, finish: true, menu: true);
            check("The real desktop host ends its recording at the menu boundary", !host.IsRecording && host.GetSessions().Count == 1, null);

            var loggedIn = await host.LoginAsync("A", "synthetic");
            check("A host login adopts its authenticated profile and saves credentials", loggedIn.Success && host.ProfileName == "A" && File.Exists(Path.Combine(host.ProfileDirectory, "credentials.json")), null);
            string profileA = host.ProfileDirectory;
            host.UpdateSettings(s => { s.VoicesEnabled = false; s.AutoSync = false; s.Language = "nl"; s.Volume = .63f; s.PushToTalkKey = "F8"; });
            host.SetCoachPrompt("Jack", "Synthetic profile A prompt");
            host.SetDeltaMode(host.ProfileToken, PitCrewSharp.Core.Timing.DeltaMode.Optimal);
            var engineA = host.Engine;
            var aiA = host.Ai;
            var apiA = host.Api;
            var tokenA = host.ProfileToken;
            var late401 = apiA.PostJsonAsync("/late-expiry", new { synthetic = true });
            await transport.LateStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await host.LoginAsync("B", "synthetic");
            host.UpdateSettings(s => { s.VoicesEnabled = false; s.AutoSync = false; });
            check("Delta mode is isolated between profiles", host.SelectedDeltaMode == PitCrewSharp.Core.Timing.DeltaMode.SessionBest, null);
            check("Switching host profiles cancels old work and replaces coaching/AI state", tokenA.IsCancellationRequested && !ReferenceEquals(engineA, host.Engine) && !ReferenceEquals(aiA, host.Ai) && host.GetSessions().Count == 0 && !host.GetCoachPrompt("Jack").Contains("Synthetic profile A prompt"), null);
            var oldCallback = (EventHandler<(string Message, string Persona)>?)typeof(CoachingEngine).GetField("OnCoachMessage", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engineA);
            oldCallback?.Invoke(engineA, ("Delayed synthetic line from A", "Jack"));
            check("A delayed old-engine coaching event cannot appear in the new profile", host.Messages.All(m => !m.Text.Contains("Delayed synthetic line from A")), null);
            transport.LateReply.TrySetResult(HostHttp.Json("{\"error\":\"Token expired\"}", HttpStatusCode.Unauthorized));
            await late401;
            check("Expiry of an old API cannot expire the current host identity", host.ProfileName == "B" && host.Api.IsLoggedIn, null);

            var slow = host.LoginAsync("Slow", "synthetic");
            await transport.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var newest = host.LoginAsync("C", "synthetic");
            transport.SlowReply.TrySetResult(HostHttp.Json("{\"token\":\"synthetic-Slow\",\"username\":\"Slow\",\"user_id\":3}"));
            try { await slow; } catch (OperationCanceledException) { }
            await newest;
            check("A late concurrent login cannot replace the newest host account", host.ProfileName == "C" && host.Api.AuthToken == "synthetic-C" && !Directory.Exists(Path.Combine(root, "Users", "Slow")), null);

            using var cancelled = new CancellationTokenSource();
            transport.CancelAtSuccess = cancelled;
            try { await host.LoginAsync("Cancel", "synthetic", cancelled.Token); } catch (OperationCanceledException) { }
            transport.CancelAtSuccess = null;
            check("A cancelled successful login response cannot adopt or save a profile", host.ProfileName == "C" && host.Api.AuthToken == "synthetic-C", null);

            await host.LoginAsync("A", "synthetic");
            check("Delta mode survives returning to its original profile", host.SelectedDeltaMode == PitCrewSharp.Core.Timing.DeltaMode.Optimal, null);
            check("Host settings retain compatible coach-setting keys across profile reload", host.Settings.Language == "nl" && Math.Abs(host.Settings.Volume - .63f) < .01 && host.Settings.PushToTalkKey == "F8" && host.Store.GetCoachSetting("ui_ptt_keyboard_key") == "F8" && host.GetCoachPrompt("Jack") == "Synthetic profile A prompt", null);
            for (int i = 0; i < 25; i++) Feed(i);
            int active = host.CurrentSessionId;
            var denied = await host.LoginAsync("B", "synthetic");
            bool logoutDenied = false; try { await host.LogoutAsync(); } catch (InvalidOperationException) { logoutDenied = true; }
            check("Host account changes cannot move an active recording to another profile", !denied.Success && logoutDenied && host.CurrentSessionId == active && host.ProfileDirectory == profileA, null);
            await host.Api.PostJsonAsync("/expired", new { synthetic = true });
            for (int i = 25; i < 50; i++) Feed(i);
            check("Current 401 cancels auth but keeps an ongoing race in its original profile", host.ProfileDirectory == profileA && !host.Api.IsLoggedIn && host.IsRecording && host.RecordedFrames > 10, null);
            Feed(51, menu: true);
            check("After expired race closure the host safely adopts the anonymous profile", host.ProfileName == "" && !host.IsRecording && host.GetSessions().Count == 1 && !File.Exists(Path.Combine(profileA, "credentials.json")), null);
            using (var read = LocalTelemetryStore.OpenForReading(Path.Combine(profileA, "telemetry.db")))
                check("Frames recorded after expiry persist in the original account database", read.ReadCoachSamples(active).Count > 10, null);

            await host.LoginAsync("B", "synthetic");
            var oldToken = host.ProfileToken;
            await host.LogoutAsync();
            check("Host logout clears credentials, cancels work and returns to anonymous storage", host.ProfileName == "" && !host.Api.IsLoggedIn && oldToken.IsCancellationRequested && JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(root, "active-profile.json"))) == "", null);
        }
        catch (Exception error) { check("Desktop host lifecycle integration", false, error.ToString()); }

        await CheckCancelledSave(fixture, check);
        await CheckDispose(fixture, check);
        await CheckStartupRaces(fixture, check);
        await CheckExpiredSessionChange(fixture, check);
        await CheckSilentReader(fixture, check);
    }

    private static async Task CheckCancelledSave(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            var root = Path.Combine(fixture, "host-cancelled-save");
            var network = new HostHttp();
            var savingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? staged = null;
            await using var host = new LinuxDesktopHost(root, offline: true, apiFactory: () => network.Client(),
                saveCredentials: async (api, path) =>
                {
                    await api.SaveCredentialsAsync(path); // Keep the actual credential serializer and filesystem write.
                    if (api.Username != "Save") return;
                    staged = path; savingStarted.TrySetResult(); await releaseSave.Task;
                });
            await host.LoginAsync("Previous", "synthetic");
            using var cancelled = new CancellationTokenSource();
            var saving = Task.Run(() => host.LoginAsync("Save", "synthetic", cancelled.Token));
            await savingStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
            cancelled.Cancel();
            releaseSave.TrySetResult();
            try { await saving.WaitAsync(TimeSpan.FromSeconds(4)); } catch (OperationCanceledException) { }
            check("Cancelling during staged credential persistence preserves the previous identity and deletes only its own temporary file",
                host.ProfileName == "Previous" && host.Api.AuthToken == "synthetic-Previous" && staged != null && !File.Exists(staged)
                && File.Exists(Path.Combine(host.ProfileDirectory, "credentials.json")), null);
        }
        catch (Exception error) { check("Host cancellation during credential persistence", false, error.ToString()); }
    }

    private static async Task CheckDispose(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            var network = new HostHttp();
            var host = new LinuxDesktopHost(Path.Combine(fixture, "host-disposal"), offline: true, apiFactory: () => network.Client());
            host.UpdateSettings(s => { s.VoicesEnabled = false; s.Game = "Auto"; s.TalkBackEnabled = false; });
            await host.StartAsync();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool finished = false;
            typeof(LinuxDesktopHost).GetMethod("QueueWork", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host,
                new object[] { (Func<Task>)(async () => { started.TrySetResult(); await release.Task; finished = true; }) });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var profile = host.ProfileToken;
            var disposing = host.DisposeAsync().AsTask();
            await Task.Delay(50);
            check("Host disposal cancels profile work and waits for in-flight background work", profile.IsCancellationRequested && !disposing.IsCompleted, null);
            release.TrySetResult();
            await disposing.WaitAsync(TimeSpan.FromSeconds(5));
            check("Host disposal awaits its reader loop and work before closing SQLite", finished && !host.Store.IsInitialized, null);
        }
        catch (Exception error) { check("Desktop host asynchronous disposal", false, error.ToString()); }
    }

    private static async Task CheckStartupRaces(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            var network = new HostHttp();
            var root = Path.Combine(fixture, "host-startup-login");
            await using var host = new LinuxDesktopHost(root, offline: true, apiFactory: () => network.Client());
            var users = Path.Combine(root, "Users");
            var folder = Path.Combine(users, UserFolders.FolderName("Restored", users));
            Directory.CreateDirectory(folder);
            string credential = Path.Combine(folder, "credentials.json");
            await MakeFifo(credential);
            await File.WriteAllTextAsync(Path.Combine(root, "active-profile.json"), "\"Restored\"");
            var startup = Task.Run(() => host.StartAsync());
            await network.StartupClient.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var login = host.LoginAsync("New", "synthetic");
            // The restored credential read remains blocked while a fresh login is requested.
            await Task.WhenAny(login, Task.Delay(100));
            using (var pipe = new FileStream(credential, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                // Encrypted as on disk: a plain token is written straight back, and this pipe has no reader for that.
                var json = Encoding.UTF8.GetBytes("{\"base_url\":\"http://127.0.0.1:9\",\"username\":\"Restored\",\"token\":\"" + ApiKeyProtector.Protect("synthetic-Restored") + "\",\"user_id\":1}");
                await pipe.WriteAsync(json);
            }
            try { await startup.WaitAsync(TimeSpan.FromSeconds(8)); } catch (OperationCanceledException) { }
            await login.WaitAsync(TimeSpan.FromSeconds(8));
            check("Delayed startup credential restoration cannot replace a newer requested login", host.ProfileName == "New" && host.Api.AuthToken == "synthetic-New", null);
        }
        catch (Exception error) { check("Host startup/login serialization", false, error.ToString()); }
        try
        {
            var root = Path.Combine(fixture, "host-startup-dispose");
            var host = new LinuxDesktopHost(root, offline: true);
            var pointer = Path.Combine(root, "active-profile.json");
            await MakeFifo(pointer);
            var startup = Task.Run(() => host.StartAsync());
            var clock = Stopwatch.StartNew();
            while (!(bool)typeof(LinuxDesktopHost).GetField("_started", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)! && clock.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(5);
            var dispose = host.DisposeAsync().AsTask();
            await Task.Delay(50);
            bool waited = !dispose.IsCompleted;
            using (var pipe = new FileStream(pointer, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                await pipe.WriteAsync(Encoding.UTF8.GetBytes("\"\""));
            bool cancelled = false;
            try { await startup.WaitAsync(TimeSpan.FromSeconds(8)); } catch (OperationCanceledException) { cancelled = true; }
            catch (ObjectDisposedException) { }
            await dispose.WaitAsync(TimeSpan.FromSeconds(8));
            check("Disposal waits for a blocked startup and prevents late initialization/restart", waited && cancelled && !host.Store.IsInitialized, null);
        }
        catch (Exception error) { check("Host startup/disposal serialization", false, error.ToString()); }
    }

    private static async Task MakeFifo(string path)
    {
        using var process = Process.Start(new ProcessStartInfo("mkfifo") { UseShellExecute = false, ArgumentList = { path } })!;
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("Cannot create the synthetic delayed startup read");
    }

    private static async Task CheckExpiredSessionChange(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            var transport = new HostHttp();
            await using var host = new LinuxDesktopHost(Path.Combine(fixture, "expired-practice-to-race"), offline: true, apiFactory: () => transport.Client());
            await host.LoginAsync("A", "synthetic");
            host.UpdateSettings(s => { s.VoicesEnabled = false; s.AutoSync = false; });
            string account = host.Store.GetDatabasePath();
            var now = DateTime.UtcNow;
            var recorder = (SessionRecorder)typeof(LinuxDesktopHost).GetField("_recorder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
            recorder.UtcNow = () => now; recorder.Now = () => now.ToLocalTime();
            void Feed(int index, SessionState state, GameState game)
            {
                now = now.AddMilliseconds(100);
                host.ProcessFrame(new TelemetryData { Timestamp = now, SequenceNumber = (uint)(index + 1),
                    TrackName = "Transition circuit", CarName = "Car", TrackLength = 1000, CurrentLap = 1,
                    LapDistance = index * 4, Speed = 40, CurrentLapTime = index * .1f, LastLapTime = -1,
                    SessionState = state, GameState = game, RaceState = RaceState.Racing, NumParticipants = 1,
                    WorldPosition = [index * 4, 0, 0] });
            }
            for (int i = 0; i < 5; i++) Feed(i, SessionState.Practice, GameState.IngamePlaying);
            await host.Api.PostJsonAsync("/expired", new { synthetic = true });
            for (int i = 5; i < 40; i++) Feed(i, SessionState.Race, GameState.IngameInMenuTimeTicking);
            for (int i = 40; i < 50; i++) Feed(i, SessionState.Race, GameState.IngamePlaying);
            bool valid = host.Store.IsInitialized && (!host.IsRecording || host.CurrentSessionId > 0);
            check("An expired practice-to-race transition finishes the old recorder stack before replacing its store", valid && host.ProfileName == "", $"profile={host.ProfileName};id={host.CurrentSessionId};recording={host.IsRecording}");
            using var read = LocalTelemetryStore.OpenForReading(account);
            using var connection = read.CreateReadConnection(); connection.Open();
            using var query = connection.CreateCommand(); query.CommandText = "SELECT COUNT(*) FROM sessions";
            var anonymousRace = host.GetSessions().Where(session => session.SessionType == "Race").ToList();
            check("The transition records one real race in the anonymous store and only the original practice in the expired account",
                Convert.ToInt32(query.ExecuteScalar()) == 1 && anonymousRace.Count == 1 && anonymousRace[0].Id > 0
                && host.CurrentSessionId == anonymousRace[0].Id && host.Store.CurrentSessionId == host.CurrentSessionId, null);
            query.CommandText = "SELECT COUNT(*) FROM sessions WHERE session_type='Race'";
            check("The expired account cannot acquire a new race while the anonymous transition is pending", Convert.ToInt32(query.ExecuteScalar()) == 0, null);
        }
        catch (Exception error) { check("Expired host session transition", false, error.ToString()); }
    }

    private static async Task CheckSilentReader(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            await using var host = new LinuxDesktopHost(Path.Combine(fixture, "silent-reader"), offline: true);
            host.UpdateSettings(s => { s.VoicesEnabled = false; s.AutoSync = false; s.TalkBackEnabled = false; s.Game = "Auto"; });
            await host.StartAsync();
            var readers = (Dictionary<string, ITelemetryReader>)typeof(LinuxDesktopHost).GetField("_readers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host)!;
            readers["AMS2"].Dispose(); readers["AMS2"] = new SilentReader();
            host.UpdateSettings(s => s.Game = "AMS2");
            var timer = Stopwatch.StartNew();
            while (host.Frame == null && timer.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10);
            bool received = host.Frame != null;
            timer.Restart();
            while (host.Frame != null && timer.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(10);
            check("A silent native reader clears stale HUD data while preserving a resumable recording", received && host.Frame == null && host.IsRecording, $"silence={timer.ElapsedMilliseconds}ms");
        }
        catch (Exception error) { check("Host stale reader lifecycle", false, error.ToString()); }
    }

    private sealed class SilentReader : ITelemetryReader
    {
        private bool _delivered;
        public string GameName => "Synthetic AMS2";
        public bool IsConnected => true;
        public event EventHandler<bool>? ConnectionChanged { add { } remove { } }
        public bool TryConnect() => true;
        public void Disconnect() { }
        public void Dispose() { }
        public TelemetryData? ReadTelemetry()
        {
            if (_delivered) return null;
            _delivered = true;
            return new TelemetryData { Timestamp = DateTime.UtcNow, SequenceNumber = 1, GameState = GameState.IngamePlaying,
                SessionState = SessionState.Practice, RaceState = RaceState.Racing, TrackName = "Silent circuit", CarName = "Car",
                TrackLength = 1000, Speed = 40, CurrentLap = 1, CurrentLapTime = 1, LastLapTime = -1, NumParticipants = 1 };
        }
    }

    private sealed class HostHttp
    {
        public TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> SlowReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> LateReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource? CancelAtSuccess;
        private int _clients;
        public TaskCompletionSource StartupClient { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PitCrewApiClient Client()
        {
            var api = new PitCrewApiClient(new Handler(this));
            if (Interlocked.Increment(ref _clients) == 2) StartupClient.TrySetResult();
            api.OnLoginStatusChanged += (_, success) => { if (success && api.Username == "Cancel") CancelAtSuccess?.Cancel(); };
            return api;
        }
        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        private sealed class Handler(HostHttp owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                if (request.RequestUri!.AbsolutePath == "/api/login")
                {
                    var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                    string name = body.RootElement.GetProperty("username").GetString()!;
                    if (name == "Slow") { owner.SlowStarted.TrySetResult(); return await owner.SlowReply.Task; }
                    return Json(JsonSerializer.Serialize(new { token = "synthetic-" + name, username = name, user_id = 1 }));
                }
                if (request.RequestUri.AbsolutePath == "/expired") return Json("{\"error\":\"Token expired\"}", HttpStatusCode.Unauthorized);
                if (request.RequestUri.AbsolutePath == "/late-expiry") { owner.LateStarted.TrySetResult(); return await owner.LateReply.Task; }
                return Json("{}");
            }
        }
    }
}
