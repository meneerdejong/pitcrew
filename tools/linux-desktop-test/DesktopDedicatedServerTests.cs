using System.Net;
using System.Text;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

/// <summary>The dedicated server panel's logic against a fake server, with the install in a Steam library under this test's own HOME.</summary>
internal static class DesktopDedicatedServerTests
{
    private sealed class Server : HttpMessageHandler
    {
        public readonly List<string> Asked = [];
        public string? Authorization;
        public string State = "Running";
        public HttpStatusCode Ping = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.PathAndQuery;
            Asked.Add(request.RequestUri.Host + ":" + request.RequestUri.Port + path);
            Authorization = request.Headers.Authorization?.ToString();
            var body = path switch
            {
                "/api/session/status" => "{\"response\":{\"state\":\"" + State + "\"}}",
                "/api/list/tracks" => """{"response":{"list":[{"name":"Spa","value":11}]}}""",
                "/api/list/vehicle_classes" => """{"response":{"list":[{"name":"GT3","value":22}]}}""",
                _ => "{}"
            };
            var status = path == "/api/version" ? Ping : HttpStatusCode.OK;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    public static async Task Run(string root, Action<string, bool, string?> report)
    {
        void check(string name, bool okay, string? detail = null) => report(name, okay, detail);
        LocalizationService.Instance.SetLanguage("en");
        var server = new Server();
        var dedicated = new DesktopDedicatedServer(new HttpClient(server));

        dedicated.Configure("10.0.0.5:9100", " admin ", "secret");
        check("dedicated_address_parsed", dedicated.Address == "10.0.0.5:9100");
        check("dedicated_ping_reports_found", await dedicated.TestAsync() == L.Get("ui.ded.found"));
        check("dedicated_ping_goes_to_the_address", server.Asked.Last() == "10.0.0.5:9100/api/version");
        check("dedicated_ping_sends_admin_login", server.Authorization == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:secret")));
        server.Ping = HttpStatusCode.Forbidden;
        check("dedicated_ping_says_status", await dedicated.TestAsync() == L.Get("ui.ded.status", 403));
        dedicated.Configure("", "", "");
        check("dedicated_empty_address_is_local_default", dedicated.Address == "127.0.0.1:9000");
        dedicated.Configure("host:nonsense", null, null);
        check("dedicated_bad_port_is_default", dedicated.Address == "host:9000");

        var calendar = new List<SeasonRound> { new() { RoundNumber = 1, TrackKey = "Spa", Laps = 12 } };
        check("dedicated_needs_a_class", await dedicated.PrepareAsync(null, calendar, null, 10, 5) == L.Get("ui.champ.pick_class_first"));
        check("dedicated_needs_a_calendar", await dedicated.PrepareAsync(null, [], "GT3", 10, 5) == L.Get("ui.champ.calendar_empty"));
        check("dedicated_needs_a_circuit", await dedicated.PrepareAsync(null, [new SeasonRound { RoundNumber = 1 }], "GT3", 10, 5) == L.Get("ui.champ.round_no_circuit", 1));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        check("dedicated_test_home_is_private", home.Contains("pitcrew-claude") || home.Contains("pitcrew-"), home);
        check("dedicated_no_install_is_said", await dedicated.PrepareAsync(null, calendar, "GT3", 10, 5) == L.Get("ui.ded.not_installed"));

        var install = Path.Combine(home, ".local/share/Steam/steamapps/common/Automobilista 2 - Dedicated Server");
        Directory.CreateDirectory(install);
        await File.WriteAllTextAsync(Path.Combine(install, "DedicatedServerCmd.exe"), "");
        var config = Path.Combine(install, "server.cfg");
        const string original = "name : \"x\"\nsessionAttributes : {\n    \"TrackId\" : 1,\n    \"VehicleClassId\" : 2,\n    \"RaceLength\" : 3\n}\n";
        await File.WriteAllTextAsync(config, original);
        check("dedicated_install_found_in_steam_library", Ams2DedicatedServer.FindInstallPath() == install, Ams2DedicatedServer.FindInstallPath());

        var message = await dedicated.PrepareAsync(null, calendar, "GT3", 10, 5);
        check("dedicated_running_session_applies_round", message == L.Get("ui.champ.round_ready", 1, calendar[0].TrackDisplay, VehicleClasses.FindByFileName("GT3")?.DisplayName ?? "GT3"), message);
        var cfg = await File.ReadAllTextAsync(config);
        check("dedicated_server_cfg_gets_the_round", cfg.Contains("11") && cfg.Contains("22") && cfg.Contains("12"), cfg);
        check("dedicated_next_session_was_sent", server.Asked.Any(a => a.Contains("/api/session/set_next_attributes?") && a.Contains("session_TrackId=11") && a.Contains("session_VehicleClassId=22")), string.Join(" ", server.Asked.TakeLast(4)));

        server.State = "Idle";
        message = await dedicated.PrepareAsync(null, calendar, "GT3", 10, 5);
        check("dedicated_idle_server_asks_for_a_restart", message == L.Get("ui.ded.restart_yourself"), message);

        await File.WriteAllTextAsync(config, "no block here");
        check("dedicated_broken_cfg_is_said", await dedicated.PrepareAsync(null, calendar, "GT3", 10, 5) == L.Get("ui.ded.no_attr_block"));
        check("dedicated_unknown_track_is_said", await dedicated.PrepareAsync(null, [new SeasonRound { RoundNumber = 1, TrackKey = "Nowhere" }], "GT3", 10, 5) == L.Get("ui.ded.unknown_track", "Nowhere"));

        var season = new SeasonState { CurrentRound = 2, Calendar = [new SeasonRound { RoundNumber = 1, TrackKey = "Spa" }, new SeasonRound { RoundNumber = 2 }] };
        check("dedicated_uses_the_current_round", await dedicated.PrepareAsync(season, calendar, "GT3", 10, 5) == L.Get("ui.champ.round_no_circuit", 2));

        foreach (var language in new[] { "de", "en", "es", "fr", "it", "ko", "nl", "pl", "pt", "ru" })
        {
            LocalizationService.Instance.SetLanguage(language);
            check("dedicated_restart_text_" + language, L.Get("ui.ded.restart_yourself") != "ui.ded.restart_yourself");
        }
        LocalizationService.Instance.SetLanguage("en");
    }
}
