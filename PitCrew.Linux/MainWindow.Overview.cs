using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, TextBlock> _overviewStats = new();
    private readonly StackPanel _overviewRecent = new();
    private Views.WindowsSourceLayout _overviewLayout = null!;
    private JsonElement? _overviewServerStats, _overviewServerProfile;
    private IReadOnlyList<(float Safety, int Xp)>? _overviewServerHistory;
    private IReadOnlyList<(float Safety, int Xp)> _overviewHistory = [];
    private DriverRatings? _overviewRatings;
    private DateTime _overviewRefreshedAt;
    private bool _overviewRequestPending;
    private long _overviewGeneration;

    private Control OverviewPage()
    {
        var replacements = new Dictionary<string, Control> { ["DashSessionList"] = _overviewRecent };
        foreach (var (id, name) in new[] { ("sessions", "DashStatSessions"), ("laps", "DashStatLaps"), ("telemetry", "DashStatTelemetry"), ("member", "DashStatMemberSince") })
            replacements[name] = _overviewStats[id] = new TextBlock();
        _overviewLayout = new Views.WindowsSourceLayout(action => _translations.Add(action));
        var layout = _overviewLayout.Build("DashContent0", replacements);
        InitializeExperimentCard();
        InitializeFirstRideCard();
        if (_overviewLayout.Named.TryGetValue("DashSessionsShowAll", out var more))
            more.PointerPressed += (_, _) => { _overviewShowAll = !_overviewShowAll; RefreshOverview(); };
        ((Canvas)_overviewLayout.Named["OverviewRatingCanvas"]).SizeChanged += (_, _) => DrawOverviewRatingChart();
        _profileRefresh.Add(() =>
        {
            _overviewGeneration++; _overviewServerStats = _overviewServerProfile = null; _overviewServerHistory = null; _overviewRatings = null;
            _overviewHistory = []; DrawOverviewRatingChart();
            _overviewRefreshedAt = default; _overviewRequestPending = false; RefreshOverview();
        });
        _translations.Add(RefreshOverview);
        return new ScrollViewer { Content = layout };
    }
    private TextBlock OverviewText(string name) => (TextBlock)_overviewLayout.Named[name];
    private bool _overviewShowAll;
    private Func<string, string, Task<bool>>? _sessionDeleteConfirmFixture;   // smoke: answers the question

    /// <summary>The ✕ on a row of the session list: asks, then deletes the session here and on the server (as on Windows).</summary>
    private async Task DeleteOverviewSessionAsync(SessionInfo session, CancellationToken token)
    {
        var title = L.Get("ui.session_delete.title");
        var text = L.Get("ui.session_delete.confirm", session.Track, session.Car, session.StartedAt.ToString("g", L.Culture));
        if (!await (_sessionDeleteConfirmFixture ?? AskAsync)(title, text) || !Current(token)) return;
        PitCrewApiClient? api = null;
        if (!_host.UseProfile(token, h => api = h.Api)) return;
        var result = await SessionDeletion.DeleteAsync(api!, use =>
        {
            object? answer = null;
            if (!_host.UseProfile(token, h => answer = use(h.Store))) throw new OperationCanceledException(token);
            return answer;
        }, session.Id, 0, token);
        if (!Current(token)) return;
        SetStatus(result.Message);
        if (!result.Success) return;
        if (_selectedSession == session.Id) { _selectedSession = null; _lapData = []; _report.Text = ""; ResetWindowsJack(); }
        RefreshSessions(); RefreshOverview();
    }
    private void RefreshOverview()
    {
        if (_overviewLayout == null || _overviewStats.Count == 0) return;
        IReadOnlyList<SessionInfo> sessions = [];
        IReadOnlyList<(float Safety, int Xp)> localHistory = [];
        LocalDriverRatings? localRatings = null;
        if (!_host.UseProfile(_profile, h =>
        {
            sessions = h.GetSessions();
            var calculator = new LocalRatingCalculator(h.Store);
            localHistory = calculator.GetRatingHistory().Select(item => (item.SafetyRating, item.TotalXp)).ToArray();
            localRatings = calculator.GetCurrentRatings();
        })) return;
        _overviewHistory = _overviewServerHistory is { Count: > 0 } ? _overviewServerHistory : localHistory;
        DrawOverviewRatingChart();
        _overviewStats["sessions"].Text = sessions.Count.ToString("N0", L.Culture);
        _overviewStats["laps"].Text = "—"; // The Windows card is kilometres, never a lap count relabelled as kilometres.
        _overviewStats["telemetry"].Text = OverviewNumber(sessions.Sum(s => (long)s.RecordCount));
        _overviewStats["member"].Text = "—";
        OverviewText("DashWelcomeText").Text = _host.Api.IsLoggedIn ? L.Get("ui.dashboard.welcome", _host.Api.Username ?? "") : L.Get("x.welcome_to_pitcrew");
        OverviewText("DashSubText").Text = L.Get("x.select_a_session_to_view_your_data");
        if (_overviewServerStats is { } stats)
        {
            string Number(string key) => stats.TryGetProperty(key, out var v) && v.TryGetInt64(out var n) ? n.ToString("N0", L.Culture) : "—";
            _overviewStats["sessions"].Text = Number("total_sessions");
            _overviewStats["laps"].Text = Number("total_distance_km");
            if (stats.TryGetProperty("total_telemetry_points", out var count) && count.TryGetInt64(out var records)) _overviewStats["telemetry"].Text = OverviewNumber(records);
        }
        if (_overviewServerProfile is { } account && account.TryGetProperty("member_since", out var since)
            && DateTime.TryParse(since.GetString(), out var date)) _overviewStats["member"].Text = date.ToString("MMM yyyy", L.Culture);
        var safety = _overviewRatings?.SafetyRating ?? (localRatings is { SessionsCompleted: > 0 } ? (decimal)localRatings.SafetyRating : (decimal?)null);
        var xp = _overviewRatings?.TotalXp ?? (localRatings is { SessionsCompleted: > 0 } ? localRatings.TotalXp : (int?)null);
        OverviewText("DashSafetyBadge").Text = L.Get("x.safety") + (safety is { } value ? ": " + value.ToString("F1", L.Culture) : "");
        OverviewText("DashXpBadge").Text = "XP: " + (xp?.ToString(L.Culture) ?? "—");
        UpdateHudRating(_overviewRatings?.SafetyClass ?? (localRatings is { SessionsCompleted: > 0 } ? localRatings.SafetyClass : null), xp);
        _overviewRecent.Children.Clear();
        var profile = _profile;
        foreach (var session in _overviewShowAll ? sessions : sessions.Take(10))
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
            var values = new[] { session.Track, session.Car, session.SessionType, session.StartedAt.ToString("g", L.Culture) };
            for (int i = 0; i < values.Length; i++)
            {
                var text = new TextBlock { Text = values[i], FontSize = i == 0 ? 11 : 10,
                    Foreground = i switch { 0 => Brushes.White, 1 => new SolidColorBrush(Color.Parse("#80ffffff")), 2 => Teal, _ => new SolidColorBrush(Color.Parse("#60ffffff")) },
                    FontWeight = i == 0 ? FontWeight.SemiBold : FontWeight.Normal,
                    Margin = i is 1 or 2 ? new Thickness(12, 0) : default };
                Grid.SetColumn(text, i); row.Children.Add(text);
            }
            var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 6),
                Margin = new Thickness(0, 0, 0, 3), CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.Parse("#10ffffff")), BorderThickness = new Thickness(0) };
            button.Name = "overview_session_" + session.Id;
            button.Click += (_, _) =>
            {
                if (!Current(profile) || profile != _profile) return;
                _selectedTrack = session.Track; _selectedTrackVariation = session.TrackVariation ?? "";
                _selectedTrackGame = session.Game ?? ""; _selectedCar = session.Car;
                RefreshDashboardSelection(); RefreshSessions();
                _sessions.SelectedIndex = _sessionData.ToList().FindIndex(s => s.Id == session.Id);
                Navigate("jack");
            };
            // Delete this session, here and on the server (SessionDeletion); not the one being recorded
            var delete = new Button { Content = "✕", FontSize = 10, Padding = new Thickness(6, 0), Margin = new Thickness(6, 0, 0, 3),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = new SolidColorBrush(Color.Parse("#60ffffff")),
                VerticalAlignment = VerticalAlignment.Center, Name = "overview_session_delete_" + session.Id };
            ToolTip.SetTip(delete, L.Get("ui.session_delete.tooltip"));
            delete.Click += (_, _) => _ = Guarded(token => DeleteOverviewSessionAsync(session, token));
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(delete, 1); line.Children.Add(button); line.Children.Add(delete);
            _overviewRecent.Children.Add(line);
        }
        if (_overviewLayout.Named.TryGetValue("DashSessionsShowAll", out var more) && more is TextBlock showAll)
        {
            showAll.IsVisible = sessions.Count > 10;
            showAll.Text = _overviewShowAll ? L.Get("ui.session_delete.show_fewer") : L.Get("ui.session_delete.show_all", sessions.Count);
        }
        if (_host.Api.IsLoggedIn && !_host.OfflineMode && !_overviewRequestPending && DateTime.UtcNow - _overviewRefreshedAt > TimeSpan.FromMinutes(1))
            _ = Guarded(LoadOverviewRemoteAsync);
    }
    private async Task LoadOverviewRemoteAsync(CancellationToken token)
    {
        var request = ++_overviewGeneration; _overviewRequestPending = true; _overviewRefreshedAt = DateTime.UtcNow;
        PitCrewApiClient? api = null;
        if (!_host.UseProfile(token, h => api = h.Api)) return;
        try
        {
            var stats = await api!.GetStatsAsync();
            if (!Current(token) || request != _overviewGeneration) return;
            var account = await api.GetProfileAsync();
            if (!Current(token) || request != _overviewGeneration) return;
            var ratings = await api.GetRatingsAsync();
            if (!Current(token) || request != _overviewGeneration) return;
            var history = await api.GetRatingHistoryAsync();
            if (!Current(token) || request != _overviewGeneration) return;
            _overviewServerStats = stats; _overviewServerProfile = account; _overviewRatings = ratings;
            _overviewServerHistory = ParseOverviewHistory(history);
        }
        finally
        {
            if (Current(token) && request == _overviewGeneration) { _overviewRequestPending = false; RefreshOverview(); }
        }
    }
    private static string OverviewNumber(long number) => number >= 1_000_000 ? (number / 1_000_000.0).ToString("F1", L.Culture) + "M"
        : number >= 1_000 ? (number / 1_000.0).ToString("F1", L.Culture) + "K" : number.ToString(L.Culture);

    private static IReadOnlyList<(float Safety, int Xp)>? ParseOverviewHistory(JsonElement? response)
    {
        if (response is not { ValueKind: JsonValueKind.Object } body || !body.TryGetProperty("history", out var entries)
            || entries.ValueKind != JsonValueKind.Array) return null;
        var result = new List<(float, int)>();
        foreach (var item in entries.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("safety_rating", out var sr)
                && sr.ValueKind == JsonValueKind.Number && sr.TryGetSingle(out var value) && float.IsFinite(value)
                && item.TryGetProperty("total_xp", out var xp) && xp.ValueKind == JsonValueKind.Number
                && xp.TryGetInt32(out var total)) result.Add((value, total));
        return result;
    }
    private void DrawOverviewRatingChart()
    {
        if (_overviewLayout == null) return;
        var canvas = (Canvas)_overviewLayout.Named["OverviewRatingCanvas"];
        var panel = _overviewLayout.Named["OverviewRatingChartPanel"];
        canvas.Children.Clear(); panel.IsVisible = _overviewHistory.Count > 1;
        if (!panel.IsVisible) return;
        var width = canvas.Bounds.Width > 70 ? canvas.Bounds.Width : 600;
        const double height = 160, left = 50, right = 20, top = 20, bottom = 30;
        var plotWidth = width - left - right; var plotHeight = height - top - bottom;
        var min = _overviewHistory.Min(h => h.Safety); var max = _overviewHistory.Max(h => h.Safety);
        if (max - min < .1f) { min -= 1; max += 1; }
        var maxXp = Math.Max(100, _overviewHistory.Max(h => h.Xp));
        for (var i = 0; i <= 4; i++)
        {
            var y = top + i / 4d * plotHeight;
            canvas.Children.Add(new Line { StartPoint = new Point(left, y), EndPoint = new Point(width - right, y),
                Stroke = Brush.Parse("#15ffffff"), StrokeThickness = 1 });
        }
        var safetyLine = new Polyline { Stroke = Brush.Parse("#4ecdc4"), StrokeThickness = 2 };
        var xpLine = new Polyline { Stroke = Brush.Parse("#a29bfe"), StrokeThickness = 1.5, StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 } };
        for (var i = 0; i < _overviewHistory.Count; i++)
        {
            var x = left + i / (double)(_overviewHistory.Count - 1) * plotWidth;
            safetyLine.Points.Add(new Point(x, top + plotHeight - (_overviewHistory[i].Safety - min) / (max - min) * plotHeight));
            xpLine.Points.Add(new Point(x, top + plotHeight - _overviewHistory[i].Xp / (double)maxXp * plotHeight));
        }
        canvas.Children.Add(safetyLine); canvas.Children.Add(xpLine);
        void Legend(string text, double x, string color)
        {
            var label = new TextBlock { Text = text, FontSize = 9, Foreground = Brush.Parse(color) };
            Canvas.SetLeft(label, x); Canvas.SetTop(label, height - 14); canvas.Children.Add(label);
        }
        Legend($"{L.Get("x.safety_rating")} ({min.ToString("F1", L.Culture)} — {max.ToString("F1", L.Culture)})", left, "#4ecdc4");
        Legend($"XP (0 — {maxXp.ToString(L.Culture)})", left + 200, "#a29bfe");
    }
}
