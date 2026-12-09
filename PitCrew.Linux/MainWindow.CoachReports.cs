using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, Action> _refreshCoachReports = new();

    private Control CoachReportPage(string coach)
    {
        var layout = new Views.WindowsSourceLayout(action => _translations.Add(action));
        var activeRaceTab = false;
        int? selectedSession = null;
        string? selectedRaceId = null;
        var lastLanguage = L.Lang;
        long generation = 0;
        bool changingSeries = false;
        var raceSeries = new (string Id, string Name, int From)[]
        {
            ("f1", "🏎️ Formula 1", 2005), ("motogp", "🏍️ MotoGP", 2024),
            ("formula_e", "⚡ Formula E", 2024), ("indycar", "🇺🇸 IndyCar", 2024),
            ("wec", "🏁 WEC", 2024), ("nascar", "🦅 NASCAR", 2024)
        };
        T Get<T>(string name) where T : Control => (T)layout.Named[name];
        void ShowTab(bool races)
        {
            activeRaceTab = races;
            Get<Control>("FredReportsPanel").IsVisible = !races;
            Get<Control>("FredRealRacesPanel").IsVisible = races;
            foreach (var (name, selected) in new[] { ("FredSubTabReports", !races), ("FredSubTabRaces", races) })
            {
                var button = Get<Button>(name);
                button.Background = selected ? Brush.Parse("#30e63946") : Brushes.Transparent;
                button.Foreground = selected ? Brushes.White : Brush.Parse("#80ffffff");
                button.FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }
        layout.Clicks["FredSubTab_Click"] = () => { };
        layout.Clicks["FredReportBack_Click"] = () =>
        {
            generation++; selectedSession = null;
            Get<Control>("FredSessionsListView").IsVisible = true;
            Get<Control>("FredReportDetailView").IsVisible = false;
        };
        var page = layout.Build("DashContent3");
        var reportsTab = Get<Button>("FredSubTabReports");
        var racesTab = Get<Button>("FredSubTabRaces");
        var list = Get<StackPanel>("FredSessionsListPanel");
        var raceList = Get<StackPanel>("FredRacesList");
        var raceDetail = Get<StackPanel>("FredRaceDetailPanel");
        var series = Get<ComboBox>("FredRaceSeriesCombo");
        var season = Get<ComboBox>("FredRaceSeasonCombo");
        TextBlock Text(string name) => Get<TextBlock>(name);
        void Set(string name, string value) => Text(name).Text = value;
        static string JsonText(JsonElement value, string key)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out var item)) return "";
            return item.ValueKind switch { JsonValueKind.String => item.GetString() ?? "", JsonValueKind.Number => item.ToString(), _ => "" };
        }
        TextBlock Styled(string text, double size, string color, FontWeight? weight = null) => new()
        { Text = text, FontSize = size, Foreground = Brush.Parse(color), FontWeight = weight ?? FontWeight.Normal, TextWrapping = TextWrapping.Wrap };
        Button Back(string label, Action action)
        {
            var button = new Button { Content = L.Get(label), Background = Brushes.Transparent, Foreground = Brush.Parse("#4ecdc4"),
                BorderThickness = new Thickness(0), Padding = new Thickness(0, 0, 0, 8), FontSize = 11 };
            button.Click += (_, _) => action(); return button;
        }
        async Task LoadRaceList(CancellationToken token)
        {
            var request = ++generation;
            selectedRaceId = null;
            raceList.Children.Clear(); raceDetail.Children.Clear(); raceDetail.IsVisible = false;
            var item = series.SelectedIndex >= 0 ? raceSeries[series.SelectedIndex] : raceSeries[0];
            if (season.SelectedItem is not int year || _host.OfflineMode)
            { raceList.Children.Add(Styled(L.Get("ui.races.no_races"), 11, "#80ffffff")); return; }
            Task<JsonElement?>? pending = null;
            if (!_host.UseProfile(token, h => pending = h.Api.GetRealRacesAsync(item.Id, year))) return;
            var response = await pending!;
            if (!Current(token) || request != generation || !activeRaceTab) return;
            if (response is not { } result || result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("races", out var races) || races.ValueKind != JsonValueKind.Array || races.GetArrayLength() == 0)
            { raceList.Children.Add(Styled(L.Get("ui.races.no_races"), 11, "#80ffffff")); return; }
            foreach (var race in races.EnumerateArray())
            {
                var id = JsonText(race, "race_id");
                var name = JsonText(race, "race_name"); var winner = JsonText(race, "winner");
                var header = new StackPanel { Orientation = Orientation.Horizontal };
                header.Children.Add(Styled(name, 12, "#ffffff", FontWeight.SemiBold));
                if (winner.Length > 0 && winner != "—") header.Children.Add(Styled("  🏆 " + winner, 10, "#ffd93d"));
                var body = new StackPanel(); body.Children.Add(header);
                body.Children.Add(Styled(JsonText(race, "circuit_name") + " — " + JsonText(race, "date"), 9, "#80ffffff"));
                var upcoming = JsonText(race, "status") == "upcoming";
                var button = new Button { Content = body, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = Brush.Parse("#10ffffff"), BorderBrush = Brush.Parse("#4ecdc4"), BorderThickness = upcoming ? new Thickness(2, 0, 0, 0) : new Thickness(0),
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8), Margin = new Thickness(0, 0, 0, 4) };
                button.Click += (_, _) => _ = Guarded(t => OpenRace(t, id));
                raceList.Children.Add(button);
            }
        }
        async Task OpenRace(CancellationToken token, string id)
        {
            var request = ++generation;
            selectedRaceId = id;
            raceList.Children.Clear(); raceDetail.Children.Clear(); raceDetail.IsVisible = true;
            raceDetail.Children.Add(Styled(L.Get("ui.dashboard.loading"), 11, "#80ffffff"));
            Task<JsonElement?>? pending = null;
            if (!_host.UseProfile(token, h => pending = h.Api.GetRealRaceReportAsync(id, L.Lang))) return;
            var response = await pending!;
            if (!Current(token) || request != generation || !activeRaceTab) return;
            if (response is not { } result)
            {
                raceDetail.Children.Clear();
                raceDetail.Children.Add(Back("ui.races.back_to_races", () => _ = Guarded(LoadRaceList)));
                raceDetail.Children.Add(Styled(L.Get("ui.races.no_races"), 11, "#80ffffff"));
                return;
            }
            var report = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("report", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : result;
            raceList.Children.Clear(); raceDetail.Children.Clear(); raceDetail.IsVisible = true;
            raceDetail.Children.Add(Back("ui.races.back_to_races", () => _ = Guarded(LoadRaceList)));
            bool upcoming = JsonText(report, "status") == "upcoming";
            raceDetail.Children.Add(Styled((upcoming ? "📅 " : "🏁 ") + JsonText(report, "race_name"), 16, upcoming ? "#4ecdc4" : "#ffd93d", FontWeight.Bold));
            raceDetail.Children.Add(Styled(JsonText(report, "circuit_name"), 11, "#80ffffff"));
            if (!upcoming && report.ValueKind == JsonValueKind.Object && report.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                raceDetail.Children.Add(Styled(L.Get("ui.races.results_header"), 10, "#a8dadc", FontWeight.Bold));
                void ResultRow(string[] cells, bool header, bool first = false)
                {
                    var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("35,150,120,80"), Margin = new Thickness(0, 1) };
                    for (var i = 0; i < cells.Length; i++)
                    {
                        var text = Styled(cells[i], header ? 9 : 10, header ? "#60ffffff" : first ? "#ffd93d" : i == 2 ? "#80ffffff" : "#ffffff", header || first ? FontWeight.Bold : FontWeight.Normal);
                        Grid.SetColumn(text, i); grid.Children.Add(text);
                    }
                    raceDetail.Children.Add(grid);
                }
                ResultRow([L.Get("ui.races.col_pos"), L.Get("ui.races.col_driver"), L.Get("ui.races.col_team"), L.Get("ui.races.col_points")], true);
                foreach (var row in results.EnumerateArray())
                {
                    var pos = JsonText(row, "position"); var points = JsonText(row, "points");
                    ResultRow([pos, JsonText(row, "driver"), JsonText(row, "constructor"), points == "0" ? "" : points], false, pos == "1");
                }
            }
            var commentary = JsonText(report, "fred_commentary");
            if (commentary.Length > 0 && commentary != "—")
            {
                var heading = Styled(L.Get(upcoming ? "ui.races.preview_header" : "ui.races.commentary_header"), 10, "#ffd93d", FontWeight.Bold);
                heading.Margin = new Thickness(0, 12, 0, 6); raceDetail.Children.Add(heading);
                foreach (var paragraph in commentary.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var ed = paragraph.StartsWith("Ed:", StringComparison.OrdinalIgnoreCase);
                    raceDetail.Children.Add(new Border { Background = Brush.Parse(ed ? "#0f5bc0eb" : "#0fffd93d"), BorderBrush = Brush.Parse(ed ? "#5bc0eb" : "#ffd93d"),
                        BorderThickness = new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(0, 6, 6, 0), Padding = new Thickness(12, 8), Margin = new Thickness(0, 0, 0, 6),
                        Child = Styled(paragraph, 11, "#dddddd") });
                }
            }
            var disclaimer = Styled(L.Get("ui.races.ai_disclaimer"), 9, "#60ffffff"); disclaimer.FontStyle = FontStyle.Italic;
            disclaimer.Margin = new Thickness(0, 8, 0, 0); raceDetail.Children.Add(disclaimer);
        }
        async Task OpenSession(CancellationToken token, SessionInfo session)
        {
            selectedSession = session.Id; var request = ++generation;
            Get<Control>("FredSessionsListView").IsVisible = false; Get<Control>("FredReportDetailView").IsVisible = true;
            foreach (var name in new[] { "DashFredSafety", "DashFredClass", "DashFredXp", "DashFredLevel", "DashFredCrashes", "DashFredLaps", "DashFredBestLap" }) Set(name, "—");
            Get<ItemsControl>("FredLapTimesList").ItemsSource = null;
            Set("DashFredCircuit", session.Track); Set("DashFredCar", session.Car);
            Set("DashFredDuration", session.EndedAt is { } end ? FredDuration(end - session.StartedAt) : "—");
            Set("DashFredAdvice", L.Get("ui.dashboard.loading"));
            Get<Control>("FredLapTimesPanel").IsVisible = false;
            await _host.EnsureSessionTelemetryAsync(session.Id, token);
            if (!Current(token) || request != generation || selectedSession != session.Id) return;
            IReadOnlyList<SyncLapTime> laps = []; Task<CoachingResult>? report = null; Task<DriverRatings?>? ratings = null;
            Task<JsonElement?>? advice = null, analysis = null;
            if (!_host.UseProfile(token, h =>
            {
                laps = h.GetLaps(session.Id); report = h.ReportAsync(session.Id, coach, useAi: false);
                if (!h.OfflineMode && h.Api.IsLoggedIn)
                {
                    ratings = h.Api.GetRatingsAsync();
                    var serverId = h.Store.GetServerSessionId(session.Id);
                    if (serverId > 0) { advice = h.Api.GetCoachAdviceAsync("Fred", serverId); analysis = h.Api.GetAnalysisAsync(serverId); }
                }
            })) return;
            var best = laps.Where(l => l.Valid && l.LapTime > 0).Select(l => l.LapTime).DefaultIfEmpty().Min();
            Set("DashFredLaps", laps.Count.ToString(L.Culture)); Set("DashFredBestLap", LapTime(best));
            var lapList = Get<ItemsControl>("FredLapTimesList");
            lapList.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<FredLapRow>((row, _) =>
            {
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("50,110,55,90"), Margin = new Thickness(0, 1) };
                if (row == null) return grid;
                var color = row.IsBest ? "#4ecdc4" : row.Valid ? "#ffffff" : "#888888";
                var texts = new[] { row.LapNumber, row.Time, row.Valid ? "✓" : "✗", row.Delta };
                for (int i = 0; i < texts.Length; i++)
                {
                    var text = Styled(texts[i], 10, i == 2 ? row.Valid ? "#4ecdc4" : "#e63946" : i == 3 && row.Delta.StartsWith('+') ? "#e63946" : color,
                        row.IsBest && i < 2 ? FontWeight.Bold : FontWeight.Normal);
                    if (i == 1 && !row.Valid) text.TextDecorations = TextDecorations.Strikethrough;
                    Grid.SetColumn(text, i); grid.Children.Add(text);
                }
                return grid;
            });
            lapList.ItemsSource = FredLapRows(laps, best);
            Get<Control>("FredLapTimesPanel").IsVisible = laps.Count > 0;
            var result = await report!;
            if (!Current(token) || request != generation || selectedSession != session.Id) return;
            Set("DashFredAdvice", result.Text);
            if (advice != null && await advice is { } serverAdvice && Current(token) && request == generation)
            {
                var commentary = JsonText(serverAdvice, "advice");
                if (commentary.Length > 0 && commentary != "—") Set("DashFredAdvice", commentary);
            }
            if (analysis != null && await analysis is { } serverAnalysis && Current(token) && request == generation
                && serverAnalysis.ValueKind == JsonValueKind.Object && serverAnalysis.TryGetProperty("analysis", out var wrapper) && wrapper.ValueKind == JsonValueKind.Object)
            {
                var details = wrapper.TryGetProperty("analysis_json", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : wrapper;
                var crashes = details.TryGetProperty("safety_metrics", out var safety) && safety.ValueKind == JsonValueKind.Object ? JsonText(safety, "crash_count") : JsonText(details, "crash_count");
                if (crashes.Length > 0) Set("DashFredCrashes", crashes);
            }
            if (ratings != null && await ratings is { } driver && Current(token) && request == generation)
            {
                Set("DashFredSafety", driver.SafetyRating.ToString("F1", L.Culture)); Set("DashFredClass", driver.SafetyClass);
                Set("DashFredXp", driver.TotalXp.ToString("N0", L.Culture)); Set("DashFredLevel", driver.XpLevel);
            }
        }
        IReadOnlyList<SessionInfo> FredSessions()
        {
            IReadOnlyList<SessionInfo> sessions = [];
            _host.UseProfile(_profile, h => sessions = FredSessionsForTrack(h.GetSessions(), CurrentDashboardTrack));
            return sessions;
        }
        void Refresh()
        {
            var sessions = FredSessions();
            if (selectedSession is { } id && !sessions.Any(s => s.Id == id))
            { generation++; selectedSession = null; Get<Control>("FredSessionsListView").IsVisible = true; Get<Control>("FredReportDetailView").IsVisible = false; }
            list.Children.Clear();
            Set("FredSessionsListHint", sessions.Count == 0 ? L.Get("ui.fred.no_sessions") : _selectedTrack.Length == 0 ? L.Get("ui.fred.all_sessions") : L.Get("ui.fred.sessions_for_track", _selectedTrack));
            foreach (var session in sessions.OrderByDescending(s => s.StartedAt).Take(20))
            {
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
                var values = new[] { session.Track, session.Car, session.SessionType, session.StartedAt.ToString("dd MMM HH:mm", L.Culture) };
                var colors = new[] { "#ffffff", "#80ffffff", "#4ecdc4", "#60ffffff" };
                for (int i = 0; i < values.Length; i++) { var t = Styled(values[i], i == 0 ? 11 : 10, colors[i], i == 0 ? FontWeight.SemiBold : FontWeight.Normal); if (i > 0) t.Margin = new Thickness(12, 0, 0, 0); Grid.SetColumn(t, i); grid.Children.Add(t); }
                var button = new Button { Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = Brush.Parse("#10ffffff"), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8), Margin = new Thickness(0, 0, 0, 4) };
                button.Name = "fred_session_" + session.Id;
                button.Click += (_, _) => _ = Guarded(token => OpenSession(token, session)); list.Children.Add(button);
            }
        }
        reportsTab.Click += (_, _) =>
        {
            if (!activeRaceTab) return;
            ShowTab(false); Refresh();
            if (selectedSession is { } id && FredSessions().FirstOrDefault(s => s.Id == id) is { } session)
                _ = Guarded(token => OpenSession(token, session));
        };
        racesTab.Click += (_, _) => { if (!activeRaceTab) { ShowTab(true); _ = Guarded(LoadRaceList); } };
        series.ItemsSource = raceSeries.Select(s => s.Name).ToArray();
        series.SelectionChanged += (_, _) =>
        {
            if (series.SelectedIndex < 0) return;
            changingSeries = true;
            var currentYear = Math.Max(DateTime.UtcNow.Year, raceSeries[series.SelectedIndex].From);
            season.ItemsSource = Enumerable.Range(raceSeries[series.SelectedIndex].From, currentYear - raceSeries[series.SelectedIndex].From + 1).Reverse().ToArray();
            season.SelectedIndex = 0; changingSeries = false;
            if (activeRaceTab && CanEdit) _ = Guarded(LoadRaceList);
        };
        season.SelectionChanged += (_, _) => { if (!changingSeries && activeRaceTab && CanEdit) _ = Guarded(LoadRaceList); };
        series.SelectedIndex = 0;
        _refreshCoachReports[coach] = Refresh;
        _translations.Add(() =>
        {
            Refresh();
            if (lastLanguage == L.Lang) return;
            lastLanguage = L.Lang;
            generation++;
            if (activeRaceTab)
            {
                if (selectedRaceId is { } id) _ = Guarded(token => OpenRace(token, id));
                else _ = Guarded(LoadRaceList);
            }
            else if (selectedSession is { } id && FredSessions().FirstOrDefault(s => s.Id == id) is { } session)
                _ = Guarded(token => OpenSession(token, session));
        });
        _profileRefresh.Add(() =>
        {
            generation++; selectedSession = null; selectedRaceId = null; raceList.Children.Clear(); raceDetail.Children.Clear();
            Get<Control>("FredSessionsListView").IsVisible = true; Get<Control>("FredReportDetailView").IsVisible = false;
            ShowTab(false); Refresh();
        });
        return new ScrollViewer { Content = page };
    }

    private async Task SmokeFredAsync(Action<string, bool> check)
    {
        var fixture = new[] { new SessionInfo { Track = "Spa", TrackVariation = "GP", Game = "AMS2", Car = "A" },
            new SessionInfo { Track = "Spa", TrackVariation = "GP", Game = "AMS2", Car = "B" },
            new SessionInfo { Track = "Spa", TrackVariation = "Short", Game = "AMS2", Car = "C" } };
        check("fred_track_includes_all_cars", FredSessionsForTrack(fixture, new DashboardTrack("Spa", "GP", "AMS2")).Count == 2);
        var lapFixture = FredLapRows([new SyncLapTime { LapNumber = 1, LapTime = 80, Valid = false },
            new SyncLapTime { LapNumber = 2, LapTime = 90, Valid = true }, new SyncLapTime { LapNumber = 3, LapTime = 91, Valid = true }], 90);
        check("fred_lap_validity_and_delta", !lapFixture[0].IsBest && lapFixture[0].Delta == "—" && lapFixture[1].IsBest && lapFixture[2].Delta.StartsWith('+'));
        check("fred_duration_below_minute_and_over_day", FredDuration(TimeSpan.FromSeconds(42)) == "0m 42s" && FredDuration(TimeSpan.FromHours(25)) == "25h 0m");
        Navigate("fred");
        var page = _pages["fred"];
        var reports = (Control)FindNamed(page, "FredReportsPanel")!;
        var races = (Control)FindNamed(page, "FredRealRacesPanel")!;
        var list = (StackPanel)FindNamed(page, "FredSessionsListPanel")!;
        var detail = (Control)FindNamed(page, "FredReportDetailView")!;
        check("fred_windows_session_list", reports.IsVisible && !races.IsVisible && list.Children.OfType<Button>().Any());
        if (list.Children.OfType<Button>().FirstOrDefault() is { } session)
        {
            var lapsText = (TextBlock)FindNamed(page, "DashFredLaps")!;
            var bestText = (TextBlock)FindNamed(page, "DashFredBestLap")!;
            lapsText.Text = bestText.Text = "old session";
            session.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("fred_session_clears_old_stats_immediately", lapsText.Text != "old session" && bestText.Text != "old session");
            await Task.Delay(100);
            check("fred_session_opens_windows_detail", detail.IsVisible && ((TextBlock)FindNamed(page, "DashFredCircuit")!).Text?.Length > 0);
            ((Button)FindNamed(page, "FredSubTabRaces")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            ((Button)FindNamed(page, "FredSubTabReports")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(150);
            check("fred_switching_tabs_reloads_report", detail.IsVisible && ((TextBlock)FindNamed(page, "DashFredAdvice")!).Text != L.Get("ui.dashboard.loading"));
            _host.UpdateSettings(s => s.Language = "nl");
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            await Task.Delay(150);
            check("fred_language_change_reloads_report", detail.IsVisible && ((TextBlock)FindNamed(page, "DashFredAdvice")!).Text != L.Get("ui.dashboard.loading"));
            ((Button)FindNamed(page, "FredReportBackBtn")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("fred_back_to_session_list", !detail.IsVisible && ((Control)FindNamed(page, "FredSessionsListView")!).IsVisible);
        }
        ((Button)FindNamed(page, "FredSubTabRaces")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        var series = (ComboBox)FindNamed(page, "FredRaceSeriesCombo")!;
        var season = (ComboBox)FindNamed(page, "FredRaceSeasonCombo")!;
        check("fred_real_races_tab_and_series", races.IsVisible && !reports.IsVisible && series.ItemCount == 6 && season.SelectedItem is int current && current == DateTime.UtcNow.Year);
        series.SelectedIndex = 1;
        check("fred_real_races_seasons_change_with_series", season.ItemCount == Math.Max(1, DateTime.UtcNow.Year - 2024 + 1));
        _host.UpdateSettings(s => s.Language = "en");
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        var raceList = (StackPanel)FindNamed(page, "FredRacesList")!;
        check("fred_language_change_refreshes_race_list", raceList.Children.OfType<TextBlock>().Any(t => t.Text == L.Get("ui.races.no_races")));
        RefreshProfile();
        check("fred_profile_refresh_clears_race_detail", reports.IsVisible && !races.IsVisible && !detail.IsVisible && ((StackPanel)FindNamed(page, "FredRaceDetailPanel")!).Children.Count == 0);
        Navigate("dashboard");
    }

    private static IReadOnlyList<SessionInfo> FredSessionsForTrack(IEnumerable<SessionInfo> sessions, DashboardTrack track)
    {
        var all = sessions.ToArray();
        var matching = all.Where(track.Matches).ToArray();
        return matching.Length == 0 && track.Track.Length > 0 ? all.Where(s => s.Track == track.Track).ToArray() : matching;
    }

    private static string FredDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero) return "—";
        return duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}h {duration.Minutes}m" : $"{duration.Minutes}m {duration.Seconds}s";
    }

    private static FredLapRow[] FredLapRows(IEnumerable<SyncLapTime> laps, float best) => laps.Select(l =>
    {
        bool isBest = l.Valid && best > 0 && l.LapTime > 0 && Math.Abs(l.LapTime - best) < .001f;
        var delta = isBest ? L.Get("ui.circuit.best_marker") : best > 0 && l.LapTime > best ? $"+{l.LapTime - best:F3}" : "—";
        return new FredLapRow(l.LapNumber.ToString(), LapTime(l.LapTime), l.Valid, delta, isBest);
    }).ToArray();

    private sealed record FredLapRow(string LapNumber, string Time, bool Valid, string Delta, bool IsBest);
}
