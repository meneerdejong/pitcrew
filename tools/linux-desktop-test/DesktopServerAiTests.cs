using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

/// <summary>Server AI into a fixture folder through the real host and a fake server, and everything around the Assetto Corsa grid export.</summary>
internal static class DesktopServerAiTests
{
    private sealed class Server : HttpMessageHandler
    {
        public string Roster = "{}";
        public int RosterGets;
        public string? Posted;
        public int PostStatus = 200;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/ams2/ai-roster") { RosterGets++; return Reply(HttpStatusCode.OK, Roster); }
            if (path == "/api/championship/roster") { Posted = await request.Content!.ReadAsStringAsync(token); return Reply((HttpStatusCode)PostStatus, "{\"success\":true}"); }
            return Reply(HttpStatusCode.OK, "{\"success\":true,\"token\":\"synthetic\",\"username\":\"Driver\",\"user_id\":1}");
        }
        private static HttpResponseMessage Reply(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private const string Roster = """{"updated_at":"2026-11-06","classes":{"GT3":[{"name":"Ann","country":"NL","livery_name":"#1","skills":{"race_skill":0.8,"bad":"x"}},{"name":"No livery","livery_name":""}],"Empty":"nonsense"}}""";

    public static async Task Run(string root, Action<string, bool, string?> report)
    {
        void check(string name, bool okay, string? detail = null) => report(name, okay, detail);
        LocalizationService.Instance.SetLanguage("en");
        var parsed = LinuxDesktopHost.ParseServerAi(JsonDocument.Parse(Roster).RootElement);
        check("server_ai_parse_keeps_only_entries_with_a_livery", parsed is { } p && p.Classes["GT3"].Count == 1 && p.Classes["GT3"][0].Skills.Count == 1 && p.Stamp == "2026-11-06" && p.Classes["Empty"].Count == 0);
        check("server_ai_parse_refuses_other_shapes", LinuxDesktopHost.ParseServerAi(JsonDocument.Parse("""{"classes":[]}""").RootElement) == null && LinuxDesktopHost.ParseServerAi(null) == null);

        var dir = Path.Combine(root, "server-ai-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(dir, "CustomAIDrivers"); Directory.CreateDirectory(folder);
        var own = Path.Combine(folder, "Mine.xml"); await File.WriteAllTextAsync(own, "<custom_ai_drivers/>");
        var server = new Server { Roster = Roster };
        await using (var offline = new LinuxDesktopHost(Path.Combine(dir, "off"), offline: true, apiFactory: () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false))
        {
            check("server_ai_offline_does_nothing", await offline.SyncServerAiAsync(offline.ProfileToken, folder) == null && server.RosterGets == 0);
        }
        var host = new LinuxDesktopHost(Path.Combine(dir, "on"), offline: false, apiFactory: () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        try
        {
            check("server_ai_logged_out_does_nothing", await host.SyncServerAiAsync(host.ProfileToken, folder) == null && server.RosterGets == 0);
            await host.LoginAsync("Driver", "synthetic");
            var first = await host.SyncServerAiAsync(host.ProfileToken, folder);
            var file = Path.Combine(folder, "GT3.xml");
            check("server_ai_writes_the_class_file", first?.Written.Contains("GT3") == true && File.ReadAllText(file).Contains(ServerAiFiles.Marker) && File.ReadAllText(file).Contains("Ann"), first?.Written.Count.ToString());
            check("server_ai_leaves_an_own_file", File.ReadAllText(own) == "<custom_ai_drivers/>");
            var second = await host.SyncServerAiAsync(host.ProfileToken, folder);
            check("server_ai_second_run_changes_nothing", second is { Written.Count: 0 } && second.Unchanged.Contains("GT3"));
            await File.WriteAllTextAsync(file, "<custom_ai_drivers/>");
            var kept = await host.SyncServerAiAsync(host.ProfileToken, folder);
            check("server_ai_keeps_a_file_it_did_not_write", kept?.KeptOwn.Contains("GT3") == true && File.ReadAllText(file) == "<custom_ai_drivers/>");
            server.Roster = "not json";
            check("server_ai_bad_answer_touches_nothing", await host.SyncServerAiAsync(host.ProfileToken, folder) == null && File.Exists(file));
            server.Roster = Roster;
            check("server_ai_old_profile_is_refused", await host.SyncServerAiAsync(new CancellationToken(true), folder) == null);

            check("roster_is_pushed", await host.PushRosterAsync("nl") && server.Posted?.Contains("title_role") == true && server.Posted.Contains("backstory"));
            server.PostStatus = 500;
            check("roster_refusal_is_reported", !await host.PushRosterAsync("nl"));

            var season = host.Championship;
            var fresh = season.ExportField(7, 5, "nl");
            check("ac_ai_field_without_season_is_new", fresh.Drivers.Count == 7 && fresh.Language == "nl");
            season.Generate("GT3", 5, 5, [new SeasonRound { RoundNumber = 1, Laps = 10 }], "de", "Driver");
            var running = season.ExportField(7, 5, "nl");
            check("ac_ai_field_is_the_running_season", running.Drivers.Count == season.Snapshot.Season!.Drivers.Count && running.Language == SeedData.LanguageOfCountry(season.Snapshot.Season.Drivers[0].Country));
        }
        finally { await host.DisposeAsync(); }

        var data = Path.Combine(dir, "choice"); Directory.CreateDirectory(data);
        check("ac_ai_no_choice_is_empty", DesktopAcAiGrid.LoadChoice(data) == "");
        DesktopAcAiGrid.SaveChoice(data, "ks_car");
        check("ac_ai_choice_is_remembered", DesktopAcAiGrid.LoadChoice(data) == "ks_car");
        await File.WriteAllTextAsync(DesktopAcAiGrid.ChoicePath(data), "{broken");
        check("ac_ai_broken_choice_is_empty", DesktopAcAiGrid.LoadChoice(data) == "");
        check("ac_ai_preset_name", DesktopAcAiGrid.PresetName("nl", "ks_car") == "PitCrew-nl-ks_car.cmpreset");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        check("ac_ai_without_prefix_uses_the_named_folder", DesktopAcAiGrid.PresetDirectory() == AssettoCorsaGrid.DefaultPresetDirectory, DesktopAcAiGrid.PresetDirectory());
        var cm = Path.Combine(home, ".local/share/Steam/steamapps/compatdata/244210/pfx/drive_c/users/steamuser/AppData/Local/AcTools Content Manager");
        Directory.CreateDirectory(cm);
        check("ac_ai_finds_content_manager_in_the_prefix", DesktopAcAiGrid.PresetDirectory() == Path.Combine(cm, "Presets", "Race Grids", "PitCrew"), DesktopAcAiGrid.PresetDirectory());
        Directory.Delete(dir, true);
    }
}
