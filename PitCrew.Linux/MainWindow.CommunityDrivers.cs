using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>Other drivers: the list, a profile with its sessions, a session's report, and a lap to chase as the delta rival.</summary>
public sealed partial class MainWindow
{
    private readonly StackPanel _driversPanel = new() { Spacing = 6, Name = "community_drivers" };
    private readonly TextBox _driverSearch = InputBox();
    private readonly List<(int Id, string Name, string Line)> _drivers = [];
    private long _driversRequest;
    /// <summary>The smoke test's server: path to JSON.</summary>
    private Func<string, JsonElement?>? _driversFixture;

    private static string JsonText(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "", JsonValueKind.Number => value.ToString(), _ => "",
    } : "";
    private static int JsonNumber(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
    private static float JsonFloat(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetSingle() : 0;

    private Control CommunityDriversSection()
    {
        _driverSearch.Name = "community_search"; _driverSearch.PlaceholderText = L.Get("ui.delta.select_player");
        _driverSearch.TextChanged += (_, _) => ShowDrivers();
        var load = AsyncButton("ui.delta.select_player", LoadDriversAsync); load.Name = "community_load";
        _profileRefresh.Add(() => { _drivers.Clear(); _driversPanel.Children.Clear(); });
        return Section("x.community", load, _driverSearch, _driversPanel);
    }

    private async Task<JsonElement?> AskDriversAsync(CancellationToken token, string path, Func<Services.PitCrewApiClient, Task<JsonElement?>> ask)
    {
        if (_driversFixture is { } fixture) return fixture(path);
        Task<JsonElement?>? request = null;
        return _host.UseProfile(token, host => request = ask(host.Api)) ? await request! : null;
    }

    private void DriversMessage(string text) { _driversPanel.Children.Clear(); _driversPanel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }); }

    private async Task LoadDriversAsync(CancellationToken token)
    {
        var request = ++_driversRequest;
        if (_driversFixture == null && (!_host.Api.IsLoggedIn || _host.OfflineMode)) { DriversMessage(L.Get("ui.delta.login_first")); return; }
        DriversMessage(L.Get("ui.delta.loading_players"));
        var reply = await AskDriversAsync(token, "profiles", api => api.GetCommunityProfilesAsync());
        if (!Current(token) || request != _driversRequest) return;
        _drivers.Clear();
        if (reply is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("profiles", out var rows) && rows.ValueKind == JsonValueKind.Array)
            foreach (var row in rows.EnumerateArray())
                _drivers.Add((JsonNumber(row, "id"), JsonText(row, "username"), L.Get("ui.delta.player_line", JsonText(row, "xp_level"), JsonText(row, "safety_rating"), JsonNumber(row, "sessions_completed"))));
        ShowDrivers();
    }

    private void ShowDrivers()
    {
        if (_drivers.Count == 0) { if (_driversPanel.Children.Count > 0) DriversMessage(L.Get("ui.delta.no_players_found")); return; }
        _driversPanel.Children.Clear();
        var filter = _driverSearch.Text?.Trim() ?? "";
        var shown = _drivers.Where(d => filter.Length == 0 || d.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).Take(50).ToList();
        if (shown.Count == 0) { DriversMessage(L.Get("ui.delta.no_players_found")); return; }
        foreach (var driver in shown)
        {
            var open = new Button { Content = $"{driver.Name}  ·  {driver.Line}", Name = "driver_" + driver.Id };
            open.Click += (_, _) => _ = Guarded(token => OpenDriverAsync(token, driver.Id, driver.Name));
            _driversPanel.Children.Add(open);
        }
    }

    private Button DriverBack(string key, Action action) { var back = new Button { Content = L.Get(key), Background = Brushes.Transparent, Foreground = Teal }; back.Click += (_, _) => action(); return back; }

    private async Task OpenDriverAsync(CancellationToken token, int id, string name)
    {
        var request = ++_driversRequest;
        DriversMessage(L.Get("ui.delta.loading_sessions"));
        var profile = await AskDriversAsync(token, $"profile/{id}", api => api.GetCommunityUserProfileAsync(id));
        var sessions = await AskDriversAsync(token, $"profile/{id}/sessions", api => api.GetCommunityUserSessionsAsync(id));
        if (!Current(token) || request != _driversRequest) return;
        _driversPanel.Children.Clear();
        _driversPanel.Children.Add(DriverBack("ui.fred.back_to_drivers", ShowDrivers));
        _driversPanel.Children.Add(new TextBlock { Text = "🏎️ " + name, FontSize = 16, FontWeight = FontWeight.Bold, Foreground = Red });
        if (profile is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("profile", out var card))
        {
            var stats = new WrapPanel();
            void Stat(string label, string value) => stats.Children.Add(new Border { Padding = new Thickness(10, 6), Margin = new Thickness(0, 0, 6, 6), Background = new SolidColorBrush(Color.Parse("#15ffffff")),
                Child = Stack(new TextBlock { Text = label, FontSize = 9 }, new TextBlock { Text = value, FontSize = 14 }) });
            Stat(L.Get("ui.fred.stat_level"), JsonText(card, "xp_level"));
            Stat(L.Get("ui.fred.stat_class"), JsonText(card, "safety_class"));
            Stat("SAFETY RATING", JsonFloat(card, "safety_rating").ToString("F2"));
            Stat(L.Get("ui.fred.stat_total_xp"), JsonNumber(card, "total_xp").ToString());
            Stat(L.Get("ui.fred.stat_sessions"), JsonNumber(card, "sessions_completed").ToString());
            Stat(L.Get("ui.fred.stat_laps"), JsonNumber(card, "total_laps").ToString());
            _driversPanel.Children.Add(stats);
        }
        _driversPanel.Children.Add(new TextBlock { Text = L.Get("ui.fred.sessions_header"), FontSize = 10, FontWeight = FontWeight.Bold });
        var any = false;
        if (sessions is { ValueKind: JsonValueKind.Object } list && list.TryGetProperty("sessions", out var rows) && rows.ValueKind == JsonValueKind.Array)
            foreach (var row in rows.EnumerateArray())
            {
                any = true;
                var session = JsonNumber(row, "id"); var track = JsonText(row, "track_name"); var car = JsonText(row, "car_name"); var best = JsonFloat(row, "best_lap_time");
                var report = new Button { Content = $"{track}  {L.Get("ui.fred.session_laps", car, JsonNumber(row, "total_laps"))}", Name = "session_" + session };
                report.Click += (_, _) => _ = Guarded(t => OpenDriverReportAsync(t, id, name, session, track, car, best));
                _driversPanel.Children.Add(report);
            }
        if (!any) _driversPanel.Children.Add(new TextBlock { Text = L.Get("ui.delta.no_sessions_available") });
    }

    private async Task OpenDriverReportAsync(CancellationToken token, int id, string name, int session, string track, string car, float best)
    {
        var request = ++_driversRequest;
        var reply = await AskDriversAsync(token, $"profile/{id}/session/{session}/report", api => api.GetCommunitySessionReportAsync(id, session));
        if (!Current(token) || request != _driversRequest) return;
        _driversPanel.Children.Clear();
        _driversPanel.Children.Add(DriverBack("ui.fred.back_to_profile", () => _ = Guarded(t => OpenDriverAsync(t, id, name))));
        _driversPanel.Children.Add(new TextBlock { Text = $"🎙 {track} — {car}", FontSize = 14, FontWeight = FontWeight.Bold });
        var lap = best;
        if (reply is { ValueKind: JsonValueKind.Object } report)
        {
            if (lap <= 0 && report.TryGetProperty("laps", out var laps) && laps.ValueKind == JsonValueKind.Array)
                foreach (var row in laps.EnumerateArray()) { var time = JsonFloat(row, "lap_time"); if (time > 0 && (lap <= 0 || time < lap)) lap = time; }
            if (lap <= 0 && report.TryGetProperty("session", out var meta)) lap = JsonFloat(meta, "best_lap_time");
            var advice = JsonText(report, "advice");
            if (advice.Length > 0 && advice != "—")
                foreach (var part in advice.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    var ed = part.TrimStart().StartsWith("Ed:", StringComparison.OrdinalIgnoreCase);
                    _driversPanel.Children.Add(new Border { BorderBrush = new SolidColorBrush(Color.Parse(ed ? "#5BC0EB" : "#FFD93D")), BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(12, 8),
                        Child = new TextBlock { Text = part.Trim(), FontSize = 11, TextWrapping = TextWrapping.Wrap } });
                }
        }
        var choose = new Button { Content = L.Get("ui.delta.select_player"), Name = "driver_choose" };
        var chosen = new TextBlock { TextWrapping = TextWrapping.Wrap, Name = "driver_chosen" };
        choose.Click += (_, _) => _ = Guarded(async t =>
        {
            if (lap <= 0) { chosen.Text = L.Get("ui.delta.no_lap_time", name); return; }
            if (!_host.SetRival(t, new DeltaRival(name, id, session, track, car, lap))) return;
            _host.SetDeltaMode(t, Core.Timing.DeltaMode.OtherPlayer);
            chosen.Text = L.Get("ui.delta.reference_set", name, FormatLap(lap), track, car) + "\n" + L.Get("ui.delta.downloading_reference");
            if (_driversFixture != null) return;
            var load = await _host.LoadRivalTraceAsync(t);
            if (Current(t)) chosen.Text = load switch
            {
                DeltaRivalLoad.Loaded => L.Get("ui.delta.reference_loaded", _host.RivalTracePoints),
                DeltaRivalLoad.OtherTrack => L.Get("ui.delta.other_track", track),
                DeltaRivalLoad.Estimated => L.Get("ui.delta.telemetry_unavailable"),
                _ => chosen.Text,
            };
        });
        _driversPanel.Children.Add(choose); _driversPanel.Children.Add(chosen);
    }

    private static string FormatLap(float seconds) => TimeSpan.FromSeconds(seconds).ToString(@"m\:ss\.fff");

    private async Task SmokeCommunityDriversAsync(Action<string, bool> check)
    {
        async Task Until(Func<bool> condition) { for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(20); }
        void Click(string name) => (FindNamed(_driversPanel, name) as Button)?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        JsonElement Json(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
        var load = (Button)FindNamed(_pages["community"], "community_load")!;
        load.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Until(() => _driversPanel.Children.Count > 0 && load.IsEnabled);
        check("drivers_need_a_login", (_driversPanel.Children[0] as TextBlock)?.Text == L.Get("ui.delta.login_first"));
        _driversFixture = path => path switch
        {
            "profiles" => Json("{\"profiles\":[{\"id\":5,\"username\":\"Rival One\",\"xp_level\":\"Pro\",\"safety_rating\":4.2,\"sessions_completed\":3},{\"id\":6,\"username\":\"Other\"}]}"),
            "profile/5" => Json("{\"profile\":{\"username\":\"Rival One\",\"xp_level\":\"Pro\",\"safety_class\":\"A\",\"safety_rating\":4.2,\"total_xp\":900,\"sessions_completed\":3,\"total_laps\":40}}"),
            "profile/5/sessions" => Json("{\"sessions\":[{\"id\":77,\"track_name\":\"Spa\",\"car_name\":\"GT3\",\"total_laps\":9,\"best_lap_time\":0}]}"),
            "profile/5/session/77/report" => Json("{\"session\":{\"best_lap_time\":0},\"laps\":[{\"lap_time\":121.5},{\"lap_time\":120.25}],\"advice\":\"Fred: Good.\\n\\nEd: Better.\"}"),
            _ => null,
        };
        await LoadDriversAsync(_profile);
        check("drivers_list_shows_the_server_list", FindNamed(_driversPanel, "driver_5") != null && FindNamed(_driversPanel, "driver_6") != null);
        _driverSearch.Text = "rival";
        await Until(() => FindNamed(_driversPanel, "driver_6") == null);
        check("drivers_search_filters", FindNamed(_driversPanel, "driver_5") != null && FindNamed(_driversPanel, "driver_6") == null);
        Click("driver_5");
        await Until(() => FindNamed(_driversPanel, "session_77") != null);
        check("driver_profile_shows_stats_and_sessions", FindNamed(_driversPanel, "session_77") != null);
        Click("session_77");
        await Until(() => FindNamed(_driversPanel, "driver_choose") != null);
        check("driver_report_shows_both_commentators", _driversPanel.Children.OfType<Border>().Count() == 2);
        Click("driver_choose");
        await Until(() => _host.Rival != null);
        check("rival_chosen_from_a_report_uses_its_fastest_lap", _host.Rival is { UserId: 5, SessionId: 77, Track: "Spa" } rival && Math.Abs(rival.BestLap - 120.25f) < .01 && _host.SelectedDeltaMode == Core.Timing.DeltaMode.OtherPlayer);
        _host.SetDeltaMode(_profile, Core.Timing.DeltaMode.SessionBest);
        _driversFixture = null; _driverSearch.Text = ""; _drivers.Clear(); _driversPanel.Children.Clear();
    }
}
