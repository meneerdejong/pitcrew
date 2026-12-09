using System.Net;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Integrations.BeamNG;

/// <summary>The small parity items, each proven on its own.</summary>
internal static class DesktopSmallItemsTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        AlwaysOnTop(fixture, check);
        WaitHints(check);
        await Welcome(fixture, check);
        GameLinks(fixture, check);
        await AccountName(fixture, check);
        foreach (var language in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
        {
            LocalizationService.Instance.SetLanguage(language);
            check($"The Linux ducking text exists in {language}, and is its own", L.Get("ui.linux.duck_game_tip") is { Length: > 40 } tip && !tip.StartsWith("ui.", StringComparison.Ordinal) && !tip.Contains("Windows", StringComparison.Ordinal)
                && (language == "en" || tip != LocalizedEnglish), null);
        }
        LocalizationService.Instance.SetLanguage("en");
        await Task.CompletedTask;
    }

    private const string LocalizedEnglish = "PitCrew smoothly turns the game's own sound stream down in PipeWire while Jack, Carlo or Fred speaks, and back up afterwards. Other programs stay as they are.";

    private sealed class FakeReader(string name, bool connected = false) : ITelemetryReader
    {
        public string GameName => name;
        public bool IsConnected => connected;
#pragma warning disable CS0067
        public event EventHandler<bool>? ConnectionChanged;
#pragma warning restore CS0067
        public bool TryConnect() => connected;
        public TelemetryData? ReadTelemetry() => null;
        public void Disconnect() { }
        public void Dispose() { }
    }

    private static void WaitHints(Action<string, bool, string?> check)
    {
        LocalizationService.Instance.SetLanguage("en");
        var now = new DateTime(2026, 11, 5, 12, 0, 0, DateTimeKind.Utc);
        var logs = new List<string>();
        var hints = new GameWaitHints(logs.Add, () => now);
        var lmu = new LMUSharedMemoryReader();
        check("A first look says nothing", hints.Check("LMU", lmu, false) == null, null);
        now = now.AddSeconds(19);
        check("LMU gets 20 seconds", hints.Check("LMU", lmu, false) == null, null);
        now = now.AddSeconds(1);
        check("Then it says why the HUD stays empty", hints.Check("LMU", lmu, false) == L.Get("ui.game.lmu_no_telemetry") && logs.Count == 1, null);
        now = now.AddSeconds(60);
        check("Once", hints.Check("LMU", lmu, false) == null, null);

        var fresh = new GameWaitHints(_ => { }, () => now);
        var bng = new FakeReader("BeamNG"); var connected = new FakeReader("BeamNG", connected: true);
        fresh.Check("LMU", new FakeReader("LMU"), false);
        now = now.AddSeconds(25);
        check("A connection ends the wait", fresh.Check("LMU", new FakeReader("LMU", connected: true), false) == null && fresh.Check("LMU", new FakeReader("LMU"), false) == null, null);
        now = now.AddSeconds(25);
        check("So the wait starts over", fresh.Check("LMU", new FakeReader("LMU"), false) is { Length: > 0 }, null);

        var games = new GameWaitHints(_ => { }, () => now);
        games.Check("BNG", bng, false); now = now.AddSeconds(29);
        check("BeamNG gets 30 seconds", games.Check("BNG", bng, false) == null, null);
        now = now.AddSeconds(1);
        check("Then it names what to look at", games.Check("BNG", bng, false) is { Length: > 0 } text && !text.StartsWith("ui.", StringComparison.Ordinal), null);
        games.Check("AC", new FakeReader("AC"), false);
        now = now.AddSeconds(90);
        check("A game without this kind of link gets no hint", games.Check("AC", new FakeReader("AC"), false) == null, null);
        check("No game, no hint", games.Check("", null, false) == null, null);

        var rally = new GameWaitHints(_ => { }, () => now);
        var rbr = new RbrUdpReader(0);
        rally.Check("RBR", rbr, true); now = now.AddSeconds(40);
        check("Watching a replay in RBR is not a missing link", rally.Check("RBR", rbr, true) == null, null);
        rally.Check("DR2", new FakeReader("DR2"), false); now = now.AddSeconds(31);
        check("A rally game gets its hint", rally.Check("DR2", new FakeReader("DR2"), false) is { Length: > 0 } hint && !hint.StartsWith("ui.", StringComparison.Ordinal), null);
    }

    private static async Task Welcome(string fixture, Action<string, bool, string?> check)
    {
        LocalizationService.Instance.SetLanguage("en");
        var root = Path.Combine(fixture, "welcome");
        static bool Jack(LinuxDesktopHost host) => host.Messages.Any(line => line.Coach == "Jack");
        static async Task<bool> Until(Func<bool> condition) { for (int i = 0; i < 400 && !condition(); i++) await Task.Delay(25); return condition(); }
        await using (var first = new LinuxDesktopHost(root, offline: true, retentionDelay: TimeSpan.FromHours(1)))
        {
            check("Not before the app starts", !Jack(first), null);
            await first.StartAsync();
            check("A first start gets Jack's greeting", await Until(() => Jack(first)), string.Join(" | ", first.Messages.Select(line => line.Coach)));
            var greetings = first.Messages.Count(line => line.Coach == "Jack");
            first.ProcessFrame(new TelemetryData { Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying, SessionState = SessionState.Practice, RaceState = RaceState.Racing,
                TrackName = "Spa", CarName = "Car", TrackLength = 1000, Speed = 40, PlayerName = "  Game Driver " }, "AMS2");
            check("The game's driver name is kept for the next welcome, without its spaces", first.Store.GetCoachSetting(LocalTelemetryStore.GameDriverNameSetting) == "Game Driver", null);
            check("Once", greetings == 1, greetings.ToString());
        }
        await using var again = new LinuxDesktopHost(root, offline: true, retentionDelay: TimeSpan.FromHours(1));
        check("The name is still there at the next start", again.Store.GetCoachSetting(LocalTelemetryStore.GameDriverNameSetting) == "Game Driver", null);
        await again.StartAsync();
        check("A returning player is welcomed", await Until(() => Jack(again)), null);
    }

    private static void GameLinks(string fixture, Action<string, bool, string?> check)
    {
        var logs = new List<string>();
        bool outdated = false, running = false, installed = false; int installs = 0;
        var link = new GameLinkAutoUpdate("Test", () => outdated, () => running, () => { installs++; return (installed, "detail"); }, "done.key", logs.Add);
        check("An up-to-date or uninstalled link is left alone", link.Check() == null && installs == 0, null);
        outdated = running = true;
        check("A running game holds the file", link.Check() == null && installs == 0, null);
        running = false; installed = true;
        check("Closed, it updates and says so", link.Check() == "done.key" && installs == 1 && logs.Single() == "TestAutoUpdate: detail", null);
        check("Once per start", link.Check() == null && installs == 1, null);
        var failing = new GameLinkAutoUpdate("Test", () => true, () => false, () => { installs++; return (false, "refused"); }, "done.key", logs.Add);
        check("A failed update is logged, not announced, and not hammered", failing.Check() == null && failing.Check() == null && installs == 2 && logs[^1] == "TestAutoUpdateError: refused", null);

        var user = Path.Combine(fixture, "beamng-user", "current");
        var mods = Path.Combine(user, "mods");
        Directory.CreateDirectory(mods);
        var zip = Path.Combine(mods, BeamNGIntegration.ModFileName);
        BeamNGIntegration.SelectedUserFolder = user;
        try
        {
            check("Without our zip it is the player's choice", BeamNGIntegration.GetState() == BeamNGIntegration.InstallState.NotInstalled, BeamNGIntegration.GetState().ToString());
            using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create)) archive.CreateEntry("old.txt");
            check("An old zip counts as outdated", BeamNGIntegration.GetState() == BeamNGIntegration.InstallState.Outdated, BeamNGIntegration.GetState().ToString());
            var real = new GameLinkAutoUpdate("BeamNG", () => BeamNGIntegration.GetState() == BeamNGIntegration.InstallState.Outdated, () => false,
                () => { var r = BeamNGIntegration.Install(); return (r.Success, r.Error ?? ""); }, "ui.beamng.auto_updated", logs.Add);
            check("The real install brings it up to date", real.Check() == "ui.beamng.auto_updated" && BeamNGIntegration.GetState() == BeamNGIntegration.InstallState.Installed, BeamNGIntegration.GetState().ToString());
        }
        finally { BeamNGIntegration.SelectedUserFolder = null; }
    }

    private sealed class RenameServer : HttpMessageHandler
    {
        public string Name = "racer@example.test";
        public HttpStatusCode Answer = HttpStatusCode.OK;
        public string Refusal = "";
        public int Renames;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            if (path.EndsWith("/login", StringComparison.Ordinal)) return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { token = "synthetic-token", username = Name, user_id = 7 }));
            if (path == "/api/profile/username")
            {
                Renames++;
                if (Answer != HttpStatusCode.OK) return Json(Answer, Refusal);
                Name = JsonDocument.Parse(body).RootElement.GetProperty("username").GetString()!;
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { token = "synthetic-renamed", username = Name }));
            }
            return Json(HttpStatusCode.OK, "{}");
        }
    }

    private static async Task AccountName(string fixture, Action<string, bool, string?> check)
    {
        LocalizationService.Instance.SetLanguage("en");
        var root = Path.Combine(fixture, "rename");
        var server = new RenameServer();
        LinuxDesktopHost Host() => new(root, offline: true, apiFactory: () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1));
        var host = Host();
        check("An account without a login is not asked", !host.AccountNameIsEmail, null);
        await host.LoginAsync("racer@example.test", "password");
        var folder = host.ProfileDirectory;
        File.WriteAllText(Path.Combine(folder, "mine.txt"), "stays");
        check("A name that is an address is asked for another", host.AccountNameIsEmail, null);
        check("An address is refused here, without asking the server", await host.RenameAccountAsync("other@example.test") == L.Get("ui.account.err.username_email") && server.Renames == 0, null);
        server.Answer = HttpStatusCode.Conflict; server.Refusal = "{\"code\":\"username_taken\"}";
        check("A taken name is said and nothing changes", await host.RenameAccountAsync("Taken") == L.Get("ui.account.err.username_taken") && host.AccountNameIsEmail, null);
        server.Answer = HttpStatusCode.ServiceUnavailable; server.Refusal = "{}";
        check("Without an answer it says to try later", await host.RenameAccountAsync("Later") == L.Get("ui.account.rename_offline") && host.AccountNameIsEmail, null);
        server.Answer = HttpStatusCode.OK;
        check("A free name is taken over", await host.RenameAccountAsync("Racer") == null && !host.AccountNameIsEmail && host.Api.Username == "Racer" && host.ProfileName == "Racer", null);
        check("And said", host.Messages.Any(line => line.Text == L.Get("ui.account.rename_done", "Racer")), null);
        check("The folder stays the account's", host.ProfileDirectory == folder && File.Exists(Path.Combine(folder, "mine.txt")), null);
        check("The stored login carries the new token", File.ReadAllText(Path.Combine(folder, "credentials.json")).Contains("Racer", StringComparison.Ordinal), null);
        check("The new start finds this profile", File.ReadAllText(Path.Combine(root, "active-profile.json")).Contains("Racer", StringComparison.Ordinal), null);
        await host.DisposeAsync();
        host = Host();
        await host.StartAsync();
        for (int i = 0; i < 200 && host.ProfileName != "Racer"; i++) await Task.Delay(20);
        check("A restart comes back in the same folder under the new name", host.ProfileDirectory == folder && host.ProfileName == "Racer" && host.Api.IsLoggedIn, host.ProfileDirectory);
        await host.LogoutAsync();
        await host.LoginAsync("Racer", "password");
        check("Logging in under the new name finds the same data", host.ProfileDirectory == folder, host.ProfileDirectory);
        await host.DisposeAsync();
    }

    private static void AlwaysOnTop(string fixture, Action<string, bool, string?> check)
    {
        check("A new profile keeps PitCrew on top, as Windows", new LinuxDesktopSettings().AlwaysOnTop, null);
        check("A stored choice stays", JsonSerializer.Deserialize<LinuxDesktopSettings>("{\"AlwaysOnTop\":false}")?.AlwaysOnTop == false, null);
    }
}
