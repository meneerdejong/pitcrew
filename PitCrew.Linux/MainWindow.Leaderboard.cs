using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _leaderboardOpen;

    private sealed record BoardFilter(string Label, string Track = "", string Variation = "", string Game = "", string Id = "")
    {
        public override string ToString() => Label;
    }

    private Control LeaderboardPage()
    {
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        source.Clicks["LeaderboardSubTab_Click"] = () => { };
        var page = source.Build("DashContent5");
        T Get<T>(string name) where T : Control => (T)source.Named[name];
        var tabs = new[] { "LbSubTabXp", "LbSubTabSafety", "LbSubTabTrack", "LbSubTabQuiz", "LbSubTabDrift", "LbSubTabDestruction", "LbSubTabRally", "LbSubTabServer" }
            .Select(Get<Button>).ToArray();
        var contents = new[] { "LbContentXp", "LbContentSafety", "LbContentTrack", "LbContentQuiz", "LbContentModes" }
            .Select(Get<Control>).ToArray();
        var panels = new[] { "LeaderboardXpPanel", "LeaderboardSafetyPanel", "LeaderboardTrackPanel", "LeaderboardQuizPanel", "LeaderboardModesPanel" }
            .Select(Get<StackPanel>).ToArray();
        var trackCombo = Get<ComboBox>("TrackLeaderboardCombo");
        var classCombo = Get<ComboBox>("TrackLeaderboardClassCombo");
        var carCombo = Get<ComboBox>("TrackLeaderboardCarCombo");
        var modeCombo = Get<ComboBox>("LbModesCombo");
        int active = 0;
        long generation = 0;
        bool filling = false;
        var lastLanguage = L.Lang;
        var names = new[] { "", "", "", "", "drift", "destruction", "rally", "server" };
        StackPanel Panel() => panels[Math.Min(active, 4)];
        bool Valid(CancellationToken token, long request, int tab) => Current(token) && request == generation && active == tab;
        void Line(StackPanel panel, string text, int rank = 0)
        {
            panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                Foreground = Brush.Parse(rank is >= 1 and <= 3 ? "#ffffff" : "#b0ffffff"),
                FontSize = rank is >= 1 and <= 3 ? 13 : 11,
                FontWeight = rank is >= 1 and <= 3 ? FontWeight.Bold : FontWeight.Normal,
                Margin = new Thickness(0, 2) });
        }
        void Message(StackPanel panel, string key) { panel.Children.Clear(); Line(panel, L.Get(key)); }
        void SelectTab(int index)
        {
            active = index;
            for (var i = 0; i < tabs.Length; i++)
            {
                tabs[i].Background = i == index ? Brush.Parse("#30e63946") : Brushes.Transparent;
                tabs[i].Foreground = i == index ? Brushes.White : Brush.Parse("#80ffffff");
                tabs[i].FontWeight = i == index ? FontWeight.SemiBold : FontWeight.Normal;
            }
            for (var i = 0; i < contents.Length; i++) contents[i].IsVisible = i == Math.Min(index, 4);
            if (index >= 4) Get<TextBlock>("LbModesTitle").Text = L.Get(index switch
            { 4 => "x.lb_drift", 5 => "x.lb_destruction", 6 => "x.lb_rally", _ => "x.lb_server" });
        }
        async Task<JsonElement?> Fetch(CancellationToken token, Func<PitCrewApiClient, Task<JsonElement?>> call)
        {
            Task<JsonElement?>? pending = null;
            return _host.UseProfile(token, h => pending = call(h.Api)) ? await pending! : null;
        }
        async Task LoadTrackData(CancellationToken token, bool refreshClasses, bool refreshCars)
        {
            if (trackCombo.SelectedItem is not BoardFilter track) return;
            var request = ++generation; var tab = active;
            Message(panels[2], "ui.leaderboard.loading");
            if (refreshClasses)
            {
                var raw = await Fetch(token, api => api.GetJsonAsync(BoardTrackPath(track)));
                if (!Valid(token, request, tab)) return;
                if (raw == null) { Message(panels[2], "ui.leaderboard.no_data"); return; }
                var classes = new List<BoardFilter> { new(L.Get("ui.leaderboard.all_classes")) };
                foreach (var row in BoardArray(raw, "classes"))
                {
                    var cls = BoardText(row, "car_class");
                    if (cls.Length > 0) classes.Add(new BoardFilter(L.Get("ui.leaderboard.name_laps", cls.Replace('_', ' '), (int)BoardNumber(row, "laps")), Id: cls));
                }
                filling = true;
                try { classCombo.ItemsSource = classes; classCombo.SelectedIndex = classes.Count > 1 ? 1 : 0; classCombo.IsEnabled = classes.Count > 1; }
                finally { filling = false; }
            }
            var selectedClass = (classCombo.SelectedItem as BoardFilter)?.Id ?? "";
            var selectedCar = refreshCars ? "" : (carCombo.SelectedItem as BoardFilter)?.Id ?? "";
            var response = await Fetch(token, api => api.GetJsonAsync(BoardTrackPath(track, selectedCar, selectedClass)));
            if (!Valid(token, request, tab)) return;
            if (refreshCars)
            {
                var cars = new List<BoardFilter> { new(L.Get("ui.leaderboard.all_cars")) };
                foreach (var row in BoardArray(response, "cars"))
                {
                    var car = BoardText(row, "car_name");
                    if (car.Length > 0) cars.Add(new BoardFilter(L.Get("ui.leaderboard.name_laps", car, (int)BoardNumber(row, "laps")), Id: car));
                }
                filling = true;
                try { carCombo.ItemsSource = cars; carCombo.SelectedIndex = 0; carCombo.IsEnabled = cars.Count > 1; }
                finally { filling = false; }
            }
            panels[2].Children.Clear();
            var board = BoardArray(response, "leaderboard");
            var rank = 0;
            foreach (var row in board)
            {
                rank++; var car = BoardText(row, "car_name"); var cls = BoardText(row, "car_class");
                if (selectedClass.Length == 0 && cls.Length > 0) car += " (" + cls.Replace('_', ' ') + ")";
                Line(panels[2], L.Get("ui.leaderboard.row", BoardMedal(rank), BoardText(row, "username"), car,
                    BoardText(row, "formatted"), (int)BoardNumber(row, "laps")), rank);
            }
            if (rank == 0) Line(panels[2], L.Get("ui.leaderboard.no_lap_times"));
        }
        async Task LoadTrackList(CancellationToken token, long request)
        {
            var response = await Fetch(token, api => api.GetAllTracksAsync());
            if (!Valid(token, request, 2)) return;
            if (response == null) { Message(panels[2], "ui.leaderboard.no_data"); return; }
            var tracks = BoardArray(response, "tracks").Select(row =>
            {
                var track = BoardText(row, "track_name"); var variation = BoardText(row, "track_variation"); var game = BoardText(row, "game_name");
                var label = string.Join(" ", new[] { track, variation.Length > 0 ? "(" + variation + ")" : "", game.Length > 0 ? "[" + game + "]" : "" }.Where(v => v.Length > 0));
                return (Filter: new BoardFilter(L.Get("ui.leaderboard.name_laps", label, (int)BoardNumber(row, "total_laps")), track, variation, game), Laps: BoardNumber(row, "total_laps"));
            }).Where(item => item.Filter.Track.Length > 0 && item.Laps > 0).OrderBy(item => item.Filter.Label, StringComparer.CurrentCultureIgnoreCase).Select(item => item.Filter).ToArray();
            filling = true;
            try
            {
                trackCombo.ItemsSource = tracks;
                var current = Array.FindIndex(tracks, t => t.Track == _selectedTrack && t.Variation == _selectedTrackVariation && (t.Game == _selectedTrackGame || _selectedTrackGame.Length == 0));
                trackCombo.SelectedIndex = current >= 0 ? current : tracks.Length > 0 ? 0 : -1;
            }
            finally { filling = false; }
            if (tracks.Length == 0) Message(panels[2], "ui.leaderboard.no_circuits");
            else await LoadTrackData(token, true, true);
        }
        async Task LoadModeData(CancellationToken token)
        {
            var request = ++generation; var tab = active; var mode = names[tab];
            var filter = modeCombo.SelectedItem as BoardFilter;
            Message(panels[4], "ui.leaderboard.loading");
            if (filter == null && mode is "rally" or "server") { Message(panels[4], mode == "server" ? "ui.leaderboard.server_no_data" : "ui.leaderboard.no_data"); return; }
            string path = mode == "server" ? "/api/ams2/leaderboard" + (string.IsNullOrEmpty(filter?.Id) ? "" : "?track_id=" + Uri.EscapeDataString(filter.Id))
                : "/api/leaderboard/" + mode + BoardModeQuery(filter);
            var response = await Fetch(token, api => api.GetJsonAsync(path));
            if (!Valid(token, request, tab)) return;
            panels[4].Children.Clear();
            if (mode == "server") Line(panels[4], L.Get("ui.leaderboard.server_intro"));
            var rank = 0; double best = 0;
            foreach (var row in BoardArray(response, "leaderboard"))
            {
                rank++; var medal = BoardMedal(rank); string line;
                if (mode == "server")
                {
                    var name = BoardText(row, "name"); var alias = BoardText(row, "pitcrew_name");
                    if (alias.Length > 0 && alias != name) name += " · " + alias;
                    var ms = BoardNumber(row, "best_ms"); if (rank == 1) best = ms;
                    var gap = rank > 1 && best > 0 ? $" (+{(ms - best) / 1000:0.000})" : "";
                    line = $"{medal} {name} — {LapTime(ms / 1000)}{gap}  · {L.Get("ui.leaderboard.name_laps", BoardText(row, "vehicle_name"), (int)BoardNumber(row, "laps"))}";
                }
                else
                {
                    var value = BoardNumber(row, mode == "rally" ? "stage_time" : "total_points");
                    if (rank == 1) best = value;
                    var formatted = mode == "rally" ? BoardStageTime(value, rank == 1 ? 0 : value - best) : value.ToString("N0", L.Culture);
                    var where = filter == null || filter.Track.Length == 0 ? " · " + BoardText(row, "track_name") : "";
                    line = $"{medal} {BoardText(row, "username")} — {formatted}  ({BoardText(row, "car_name")}{where})";
                }
                Line(panels[4], line, rank);
            }
            if (rank == 0) Line(panels[4], L.Get(mode == "server" ? "ui.leaderboard.no_lap_times" : "ui.leaderboard.no_data"));
            if (mode != "server") return;
            var races = await Fetch(token, api => api.GetJsonAsync("/api/ams2/races"));
            if (!Valid(token, request, tab)) return;
            var recent = BoardArray(races, "races").Take(10).ToArray();
            if (recent.Length > 0) Line(panels[4], L.Get("ui.leaderboard.server_recent"));
            foreach (var race in recent)
            {
                var date = DateTime.TryParse(BoardText(race, "started_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var at) ? at.ToLocalTime().ToString("g", L.Culture) : "";
                var winner = PitCrewSharp.Core.Coaching.DriverNames.Clean(BoardText(race, "winner"));
                Line(panels[4], L.Get("ui.leaderboard.server_race", date, BoardText(race, "track_name").Replace('_', ' '), winner.Length > 0 ? winner : "-", (int)BoardNumber(race, "cars")));
            }
        }
        async Task LoadModeFilter(CancellationToken token, long request, int tab)
        {
            var mode = names[tab];
            var path = mode switch { "drift" => "/api/leaderboard/drift/tracks", "destruction" => "/api/leaderboard/destruction/tracks", "rally" => "/api/leaderboard/rally/stages", _ => "/api/ams2/leaderboard" };
            var response = await Fetch(token, api => api.GetJsonAsync(path));
            if (!Valid(token, request, tab)) return;
            if (response == null) { Message(panels[4], "ui.leaderboard.no_data"); return; }
            var choices = new List<BoardFilter>();
            if (mode is "drift" or "destruction") choices.Add(new BoardFilter(L.Get("ui.ai.all_tracks")));
            var rows = BoardArray(response, mode == "rally" ? "stages" : "tracks");
            foreach (var row in rows)
            {
                var track = BoardText(row, "track_name"); var game = BoardText(row, "game_name");
                if (mode == "server")
                    choices.Add(new BoardFilter($"{track.Replace('_', ' ')} ({L.Get("ui.leaderboard.sessions_count", (int)BoardNumber(row, "sessions"))})", Id: BoardText(row, "track_id")));
                else if (track.Length > 0)
                    choices.Add(new BoardFilter($"{track.Replace('_', ' ')} · {game} ({(int)BoardNumber(row, "drivers")})", track, Game: game));
            }
            filling = true;
            try { modeCombo.ItemsSource = choices; modeCombo.SelectedIndex = choices.Count > 0 ? 0 : -1; }
            finally { filling = false; }
            await LoadModeData(token);
        }
        async Task LoadActive(CancellationToken token)
        {
            var tab = active; var request = ++generation; var panel = Panel();
            if (_host.OfflineMode || !_host.Api.IsLoggedIn) { Message(panel, "ui.leaderboard.login_prompt"); return; }
            Message(panel, "ui.leaderboard.loading");
            if (tab == 2) { await LoadTrackList(token, request); return; }
            if (tab >= 4) { await LoadModeFilter(token, request, tab); return; }
            var response = await Fetch(token, api => tab switch
            { 0 => api.GetLeaderboardXpAsync(), 1 => api.GetLeaderboardSafetyAsync(), _ => api.GetQuizLeaderboardAsync() });
            if (!Valid(token, request, tab)) return;
            panel.Children.Clear(); var rank = 0;
            foreach (var row in BoardArray(response, "leaderboard"))
            {
                rank++; var medal = BoardMedal(rank); var name = BoardText(row, "username");
                string line = tab switch
                {
                    0 => $"{medal} {name} — {BoardNumber(row, "total_xp", "xp").ToString("N0", L.Culture)} XP" + (BoardText(row, "xp_level") is { Length: > 0 } level ? $" ({level})" : ""),
                    1 => $"{medal} {name} — {BoardNumber(row, "safety_rating").ToString("F2", L.Culture)} SR ({BoardText(row, "safety_class")})",
                    _ => $"{medal} {name} — " + L.Get("ui.leaderboard.quiz_score", (int)BoardNumber(row, "best_score", "total_score"), BoardNumber(row, "average_score").ToString("F0", L.Culture), (int)BoardNumber(row, "countries_played")),
                };
                Line(panel, line, rank);
            }
            if (rank == 0) Line(panel, L.Get(tab == 3 ? "ui.leaderboard.no_quiz_scores" : "ui.leaderboard.no_data"));
        }
        for (var i = 0; i < tabs.Length; i++)
        {
            int tab = i;
            tabs[i].Click += (_, _) => { if (active == tab) return; SelectTab(tab); _ = Guarded(LoadActive); };
        }
        trackCombo.SelectionChanged += (_, _) => { if (!filling && CanEdit && active == 2) _ = Guarded(token => LoadTrackData(token, true, true)); };
        classCombo.SelectionChanged += (_, _) => { if (!filling && CanEdit && active == 2) _ = Guarded(token => LoadTrackData(token, false, true)); };
        carCombo.SelectionChanged += (_, _) => { if (!filling && CanEdit && active == 2) _ = Guarded(token => LoadTrackData(token, false, false)); };
        modeCombo.SelectionChanged += (_, _) => { if (!filling && CanEdit && active >= 4) _ = Guarded(LoadModeData); };
        _leaderboardOpen = () => _ = Guarded(LoadActive);
        _translations.Add(() =>
        {
            if (lastLanguage == L.Lang) return;
            lastLanguage = L.Lang; generation++;
            SelectTab(active);
            if (_route == "leaderboard") _ = Guarded(LoadActive);
        });
        _profileRefresh.Add(() =>
        {
            generation++;
            foreach (var panel in panels) panel.Children.Clear();
            filling = true;
            try { trackCombo.ItemsSource = classCombo.ItemsSource = carCombo.ItemsSource = modeCombo.ItemsSource = null; }
            finally { filling = false; }
            SelectTab(0);
            if (_route == "leaderboard") _ = Guarded(LoadActive);
        });
        return new ScrollViewer { Content = page };
    }

    private static JsonElement[] BoardArray(JsonElement? root, string name) => root is { ValueKind: JsonValueKind.Object } value
        && value.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? array.EnumerateArray().ToArray() : [];
    private static string BoardText(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field)
        ? field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : field.ValueKind == JsonValueKind.Number ? field.ToString() : "" : "";
    private static double BoardNumber(JsonElement value, string name, string? fallback = null)
    {
        if (value.ValueKind != JsonValueKind.Object) return 0;
        if (!value.TryGetProperty(name, out var field) && (fallback == null || !value.TryGetProperty(fallback, out field))) return 0;
        return field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out var number) ? number
            : field.ValueKind == JsonValueKind.String && double.TryParse(field.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) ? number : 0;
    }
    private static string BoardMedal(int rank) => rank <= 3 && rank > 0 ? new[] { "🥇", "🥈", "🥉" }[rank - 1] : "#" + rank;
    private static string BoardStageTime(double seconds, double gap) => seconds <= 0 ? "—"
        : $"{(int)(seconds / 60)}:{seconds % 60:00.0}" + (gap > 0 ? $" (+{gap:0.0})" : "");
    private static string BoardModeQuery(BoardFilter? filter) => filter == null || filter.Track.Length == 0 ? ""
        : "?track=" + Uri.EscapeDataString(filter.Track) + "&game=" + Uri.EscapeDataString(filter.Game);
    private static string BoardTrackPath(BoardFilter track, string car = "", string carClass = "")
    {
        // An empty variation is a real layout: the server distinguishes `variation=` from an omitted filter.
        var query = "?variation=" + Uri.EscapeDataString(track.Variation);
        if (track.Game.Length > 0) query += "&game=" + Uri.EscapeDataString(track.Game);
        if (carClass.Length > 0) query += "&class=" + Uri.EscapeDataString(carClass);
        if (car.Length > 0) query += "&car=" + Uri.EscapeDataString(car);
        return "/api/leaderboard/track/" + Uri.EscapeDataString(track.Track) + query;
    }

    private async Task SmokeLeaderboardAsync(Action<string, bool> check)
    {
        using var fixture = JsonDocument.Parse("{\"leaderboard\":[{\"username\":\"Test\",\"total_xp\":1234},{\"xp\":5}],\"tracks\":[{\"track_name\":\"Spa\"}]}");
        var rows = BoardArray(fixture.RootElement, "leaderboard");
        check("leaderboard_json_fixture", rows.Length == 2 && BoardText(rows[0], "username") == "Test" && BoardNumber(rows[0], "total_xp", "xp") == 1234 && BoardNumber(rows[1], "total_xp", "xp") == 5);
        check("leaderboard_invalid_json_safe", BoardArray(fixture.RootElement, "missing").Length == 0 && BoardNumber(default, "missing") == 0);
        check("leaderboard_filter_is_escaped", BoardModeQuery(new BoardFilter("", "A & B", Game: "BeamNG/drive")) == "?track=A%20%26%20B&game=BeamNG%2Fdrive");
        check("leaderboard_track_includes_game_and_empty_variation", BoardTrackPath(new BoardFilter("", "Spa", "", "AC"), "GT 3", "GT/3") == "/api/leaderboard/track/Spa?variation=&game=AC&class=GT%2F3&car=GT%203");
        Navigate("leaderboard");
        var page = _pages["leaderboard"];
        foreach (var (name, panelName) in new[] { ("LbSubTabXp", "LeaderboardXpPanel"), ("LbSubTabSafety", "LeaderboardSafetyPanel"),
            ("LbSubTabTrack", "LeaderboardTrackPanel"), ("LbSubTabQuiz", "LeaderboardQuizPanel"), ("LbSubTabDrift", "LeaderboardModesPanel"),
            ("LbSubTabDestruction", "LeaderboardModesPanel"), ("LbSubTabRally", "LeaderboardModesPanel"), ("LbSubTabServer", "LeaderboardModesPanel") })
        {
            ((Button)FindNamed(page, name)!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Yield();
            var panel = (StackPanel)FindNamed(page, panelName)!;
            check("leaderboard_offline_" + name, panel.Children.OfType<TextBlock>().Any(t => t.Text == L.Get("ui.leaderboard.login_prompt")));
        }
        RefreshProfile();
        check("leaderboard_profile_clears_old_data", ((StackPanel)FindNamed(page, "LeaderboardModesPanel")!).Children.Count == 0);
        Navigate("dashboard");
    }
}
