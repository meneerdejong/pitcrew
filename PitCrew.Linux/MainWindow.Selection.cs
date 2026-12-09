using Avalonia;
using Avalonia.Controls;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly ComboBox _dashboardTrack = new() { MinWidth = 240 }, _dashboardCar = new() { MinWidth = 220 };
    private string _selectedTrack = "", _selectedTrackVariation = "", _selectedTrackGame = "", _selectedCar = "";
    private Control _dashboardSelectionBar = null!;
    private TextBlock _dashboardSelectionInfo = null!;

    private Control DashboardSelectionBar()
    {
        _dashboardTrack.Name = "dashboard_track"; _dashboardCar.Name = "dashboard_car";
        _dashboardTrack.SelectionChanged += (_, _) =>
        {
            if (!CanEdit || _dashboardTrack.SelectedItem is not Choice track) return;
            var selected = DashboardTrack.FromId(track.Id);
            _selectedTrack = selected.Track; _selectedTrackVariation = selected.Variation; _selectedTrackGame = selected.Game;
            _selectedCar = ""; RefreshDashboardSelection(); RefreshSelectedDashboardData();
        };
        _dashboardCar.SelectionChanged += (_, _) =>
        {
            if (!CanEdit || _dashboardCar.SelectedItem is not Choice car) return;
            _selectedCar = car.Id; RefreshSelectedDashboardData();
        };
        _profileRefresh.Add(() => { _selectedTrack = _selectedTrackVariation = _selectedTrackGame = _selectedCar = ""; RefreshDashboardSelection(); });
        _translations.Add(RefreshDashboardSelection);
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        var bar = source.Build("DashSelectionBar", new Dictionary<string, Control> { ["DashTrackSelector"] = _dashboardTrack, ["DashCarSelector"] = _dashboardCar });
        _dashboardSelectionInfo = (TextBlock)source.Named["DashSelectionInfo"];
        _dashboardSelectionBar = bar;
        ((Border)bar).Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#18ffffff"));
        return bar;
    }
    private readonly record struct DashboardTrack(string Track, string Variation, string Game)
    {
        public string Id => Track.Length == 0 ? "" : System.Text.Json.JsonSerializer.Serialize(new[] { Track, Variation, Game });
        public string Caption => string.Join(" ", new[] { Track, string.IsNullOrEmpty(Variation) ? "" : $"({Variation})", string.IsNullOrEmpty(Game) ? "" : $"[{Game}]" }.Where(s => s.Length > 0));
        public static DashboardTrack FromSession(SessionInfo s) => new(s.Track, s.TrackVariation ?? "", s.Game ?? "");
        public static DashboardTrack FromId(string id)
        {
            if (id.Length == 0) return new("", "", "");
            var parts = System.Text.Json.JsonSerializer.Deserialize<string[]>(id)!;
            return new(parts[0], parts[1], parts[2]);
        }
        public bool Matches(SessionInfo s) => Track.Length == 0 || FromSession(s) == this;
    }
    private DashboardTrack CurrentDashboardTrack => new(_selectedTrack, _selectedTrackVariation, _selectedTrackGame);
    private void RefreshDashboardSelection()
    {
        IReadOnlyList<SessionInfo> sessions = [];
        if (!_host.UseProfile(_profile, h => sessions = h.GetSessions())) return;
        var tracks = sessions.Where(s => s.Track.Length > 0).Select(DashboardTrack.FromSession).Distinct().OrderBy(t => t.Caption).ToArray();
        if (_selectedTrack.Length > 0 && !tracks.Contains(CurrentDashboardTrack)) _selectedTrack = _selectedTrackVariation = _selectedTrackGame = "";
        var cars = sessions.Where(CurrentDashboardTrack.Matches).Select(s => s.Car).Where(s => s.Length > 0).Distinct().OrderBy(s => s).ToArray();
        if (_selectedCar.Length > 0 && !cars.Contains(_selectedCar)) _selectedCar = "";
        var old = _refreshing; _refreshing = true;
        try
        {
            _dashboardTrack.ItemsSource = new[] { new Choice("", () => L.Get("ui.dashboard.all_tracks")) }.Concat(tracks.Select(t => new Choice(t.Id, () => t.Caption))).ToArray();
            _dashboardCar.ItemsSource = new[] { new Choice("", () => L.Get("ui.dashboard.all_cars")) }.Concat(cars.Select(c => new Choice(c, () => c))).ToArray();
            Select(_dashboardTrack, CurrentDashboardTrack.Id); Select(_dashboardCar, _selectedCar);
        }
        finally { _refreshing = old; }
    }
    private IReadOnlyList<SessionInfo> SelectedDashboardSessions()
    {
        IReadOnlyList<SessionInfo> sessions = [];
        _host.UseProfile(_profile, h => sessions = h.GetSessions()
            .Where(s => CurrentDashboardTrack.Matches(s) && (_selectedCar.Length == 0 || s.Car == _selectedCar)).ToArray());
        return sessions;
    }
    private void RefreshSelectedDashboardData()
    {
        InvalidateVrLayout();
        RefreshSessions();
        if (_route == "jack") SelectInitialAnalysisSession();
        if (_route == "engineering") _ = Guarded(LoadWindowsCarloSessionAsync);
        foreach (var refresh in _refreshCoachReports.Values) refresh();
        var sessions = SelectedDashboardSessions();
        _dashboardSelectionInfo.Text = _selectedCar.Length == 0 ? L.Get("ui.dashboard.no_car") : L.Get("ui.dashboard.selection_info", sessions.Count, sessions.Sum(s => _host.GetLaps(s.Id).Count));
        RefreshOverview();
    }
}
