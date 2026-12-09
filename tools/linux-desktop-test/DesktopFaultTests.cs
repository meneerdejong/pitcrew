using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopFaultTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        await LoginPreparationFault(fixture, check, "settings-directory");
        if (OperatingSystem.IsLinux()) await LoginPreparationFault(fixture, check, "settings-denied");
        await LoginPreparationFault(fixture, check, "pointer-directory");
        await DisposedCallbacks(fixture, check);
        await DisposedWakeBegin(fixture, check);
        await AnonymousAiRestore(fixture, check);
    }

    private static async Task AnonymousAiRestore(string fixture, Action<string, bool, string?> check)
    {
        const string label = "Anonymous startup and return from an account restore their own AI settings and SQLite prompts";
        try
        {
            var root = Path.Combine(fixture, "host-fault-anonymous-ai"); var anonymous = Path.Combine(root, "Anonymous"); Directory.CreateDirectory(anonymous);
            using (var ai = new AiChatService())
            { ai.Configure("openai", "synthetic-anonymous-key", model: "synthetic-anonymous-model"); await ai.SaveSettingsAsync(Path.Combine(anonymous, "ai_settings.json")); }
            var http = new FaultHttp();
            await using var host = new LinuxDesktopHost(root, offline: true, apiFactory: http.Client);
            host.UpdateSettings(s => { s.Language = "en"; s.VoicesEnabled = false; s.TalkBackEnabled = false; s.AutoSync = false; });
            host.SetCoachPrompt("Jack", "Synthetic anonymous prompt");
            await host.StartAsync();
            var startup = host.Ai.Provider == "openai" && host.Ai.HasApiKey && host.Ai.Model == "synthetic-anonymous-model" && host.GetCoachPrompt("Jack") == "Synthetic anonymous prompt";
            await host.LoginAsync("Account", "synthetic");
            await host.UpdateAiSettingsAsync(host.ProfileToken, ai => ai.Configure("anthropic", "synthetic-account-key", model: "synthetic-account-model"));
            host.SetCoachPrompt("Jack", "Synthetic account prompt");
            await host.LogoutAsync();
            check(label, startup && host.ProfileName == "" && host.Ai.Provider == "openai" && host.Ai.HasApiKey && host.Ai.Model == "synthetic-anonymous-model"
                && host.GetCoachPrompt("Jack") == "Synthetic anonymous prompt", $"startup={startup}; profile={host.ProfileName}; provider={host.Ai.Provider}; model={host.Ai.Model}");
        }
        catch (Exception error) { check(label, false, error.ToString()); }
    }

    private static async Task LoginPreparationFault(string fixture, Action<string, bool, string?> check, string fault)
    {
        var label = "A failed " + fault + " login keeps the previous API and SQLite writer usable";
        string? denied = null;
        try
        {
            var root = Path.Combine(fixture, "host-fault-" + fault);
            var http = new FaultHttp();
            await using var host = new LinuxDesktopHost(root, offline: true, apiFactory: http.Client);
            await host.LoginAsync("Previous", "synthetic");
            var previousApi = host.Api; var previousStore = host.Store; var previousVoice = host.Voice;
            var users = Path.Combine(root, "Users");
            var target = Path.Combine(users, UserFolders.FolderName("Candidate", users)); Directory.CreateDirectory(target);
            var settings = Path.Combine(target, "desktop_settings.json");
            if (fault == "settings-directory") Directory.CreateDirectory(settings);
            if (fault == "settings-denied")
            {
                denied = settings; await File.WriteAllTextAsync(settings, "{\"Language\":\"nl\"}");
                if (OperatingSystem.IsLinux()) File.SetUnixFileMode(settings, UnixFileMode.None);
            }
            if (fault == "pointer-directory")
            {
                var pointer = Path.Combine(root, "active-profile.json"); File.Delete(pointer); Directory.CreateDirectory(pointer);
            }
            var failed = false;
            try { failed = !(await host.LoginAsync("Candidate", "synthetic")).Success; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
            var same = host.ProfileName == "Previous" && ReferenceEquals(host.Api, previousApi) && ReferenceEquals(host.Store, previousStore)
                && ReferenceEquals(host.Voice, previousVoice) && previousApi.IsLoggedIn && previousStore.IsInitialized;
            bool usable = false;
            if (same)
            {
                previousStore.SaveCoachSetting("synthetic-fault-proof", fault);
                var answer = await previousApi.PostJsonAsync("/probe", new { synthetic = true });
                usable = previousStore.GetCoachSetting("synthetic-fault-proof") == fault && answer.Ok;
            }
            check(label, failed && same && usable, $"failed={failed}; same={same}; usable={usable}; active={host.ProfileName}");
        }
        catch (Exception error) { check(label, false, error.ToString()); }
        finally
        {
            if (denied != null && OperatingSystem.IsLinux()) File.SetUnixFileMode(denied, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static async Task DisposedCallbacks(string fixture, Action<string, bool, string?> check)
    {
        const string label = "Logout and late authentication callbacks after disposal cannot reopen API, voice or SQLite";
        try
        {
            var http = new FaultHttp();
            var host = new LinuxDesktopHost(Path.Combine(fixture, "host-fault-disposed"), offline: true, apiFactory: http.Client);
            await host.LoginAsync("Previous", "synthetic");
            var api = host.Api; var voice = host.Voice; var store = host.Store;
            var expiry = typeof(PitCrewApiClient).GetField("OnTokenExpired", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(api) as EventHandler;
            var gone = typeof(PitCrewApiClient).GetField("OnAccountGone", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(api) as EventHandler;
            var late = api.PostJsonAsync("/late-expiry", new { synthetic = true });
            await http.LateStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await host.DisposeAsync();
            var clients = http.Clients; bool logoutRejected = false;
            try { await host.LogoutAsync(); } catch (ObjectDisposedException) { logoutRejected = true; }
            http.LateReply.TrySetResult(FaultHttp.Json("{\"error\":\"Token expired\"}", HttpStatusCode.Unauthorized));
            await late.WaitAsync(TimeSpan.FromSeconds(3));
            // Also deliver the captured event explicitly: HttpClient cancellation may otherwise suppress a late response.
            expiry?.Invoke(api, EventArgs.Empty); gone?.Invoke(api, EventArgs.Empty);
            check(label, logoutRejected && http.Clients == clients && ReferenceEquals(api, host.Api) && ReferenceEquals(voice, host.Voice)
                && ReferenceEquals(store, host.Store) && !store.IsInitialized, $"logoutRejected={logoutRejected}; clientsBefore={clients}; clientsAfter={http.Clients}; dbOpen={store.IsInitialized}");
        }
        catch (Exception error) { check(label, false, error.ToString()); }
    }

    private static async Task DisposedWakeBegin(string fixture, Action<string, bool, string?> check)
    {
        const string label = "A wake-word begin blocked in its context cannot create a fed note after disposal";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        try
        {
            var folder = Path.Combine(fixture, "notes-fault-disposed"); var started = 0; var saved = 0;
            using var notes = new VoiceNoteService { OutputFolder = folder, Beeps = false,
                ContextProvider = () => { entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Synthetic context gate"); return new VoiceNoteContext { Game = "Synthetic" }; } };
            notes.OnRecordingChanged += (_, recording) => { if (recording) Interlocked.Increment(ref started); };
            notes.OnSaved += (_, _) => Interlocked.Increment(ref saved);
            var beginning = Task.Run(() => notes.BeginFromWakeWord("Jack", new byte[3200]));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); notes.Dispose(); release.Set();
            var accepted = await beginning.WaitAsync(TimeSpan.FromSeconds(3));
            notes.Feed(new byte[3200], 3200); notes.Finish();
            check(label, !accepted && !notes.IsRecording && started == 0 && saved == 0
                && (!Directory.Exists(folder) || !Directory.EnumerateFiles(folder).Any()), $"accepted={accepted}; started={started}; saved={saved}");
        }
        catch (Exception error) { release.Set(); check(label, false, error.ToString()); }
    }

    private sealed class FaultHttp
    {
        private int _clients;
        public int Clients => Volatile.Read(ref _clients);
        public TaskCompletionSource LateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> LateReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PitCrewApiClient Client() { Interlocked.Increment(ref _clients); return new(new Handler(this)) { BaseUrl = "http://127.0.0.1:9" }; }
        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        private sealed class Handler(FaultHttp owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.AbsolutePath == "/api/login")
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                    var name = body.RootElement.GetProperty("username").GetString();
                    return Json(JsonSerializer.Serialize(new { token = "synthetic-" + name, username = name, user_id = 1 }));
                }
                if (request.RequestUri.AbsolutePath == "/late-expiry") { owner.LateStarted.TrySetResult(); return await owner.LateReply.Task; }
                return Json("{\"success\":true}");
            }
        }
    }
}
