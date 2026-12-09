using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly ListBox _sessions = new() { MinHeight = 145, MaxHeight = 250 };
    private readonly ListBox _laps = new() { MinHeight = 110, MaxHeight = 220 };
    private readonly ComboBox _referenceLap = new() { MinWidth = 200 };
    private readonly TextBlock _sessionSummary = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _report = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Views.TelemetryPlot _lapPlot = new() { Height = 250 };
    private readonly Views.TrackMap _trackMap = new() { Height = 200 };
    private IReadOnlyList<SessionInfo> _sessionData = [];
    private IReadOnlyList<SyncLapTime> _lapData = [];
    private sealed record JackReferenceLap(int SessionId, SyncLapTime Lap, string Car, DateTime StartedAt);
    private IReadOnlyList<JackReferenceLap> _referenceData = [];
    private int? _selectedSession;
    private long _lapGeneration, _reportGeneration;
    private Control SessionsPage()
    {
        _sessions.Name = "session_list"; _laps.Name = "lap_list";
        _sessions.SelectionChanged += (_, _) =>
        {
            if (!CanEdit || _sessions.SelectedIndex < 0 || _sessions.SelectedIndex >= _sessionData.Count) return;
            _selectedSession = _sessionData[_sessions.SelectedIndex].Id;
            _lapGeneration++;
            var wasRefreshing = _refreshing; _refreshing = true; _referenceLap.SelectedIndex = 0; _refreshing = wasRefreshing;
            ResetWindowsJack();
            _report.Text = ""; _reportGeneration++;
            _lapData = _host.GetLaps(_selectedSession.Value);
            RefreshLapLabels(); _lapPlot.SetSamples([]); _trackMap.SetPoints([]);
            var selected = _selectedSession.Value;
            _ = Guarded(async token =>
            {
                SetStatus(L.Get("ui.sync.open_session"));
                await _host.EnsureSessionTelemetryAsync(selected, token);
                if (!Current(token) || _selectedSession != selected) return;
                _lapData = _host.GetLaps(selected); RefreshLapLabels();
                await RefreshWindowsJackSessionAsync(selected, token); Ready();
            });
        };
        _laps.SelectionChanged += (_, _) => { if (CanEdit) _ = Guarded(LoadLapAsync); };
        _referenceLap.SelectionChanged += (_, _) => { if (CanEdit) _ = Guarded(LoadLapAsync); };
        _profileRefresh.Add(() =>
        {
            _selectedSession = null; _sessionData = []; _lapData = []; _referenceData = []; _sessionSummary.Text = ""; _report.Text = "";
            _sessions.ItemsSource = null; _laps.ItemsSource = null; _referenceLap.ItemsSource = null;
            _lapPlot.SetSamples([]); _trackMap.SetPoints([]); _lapGeneration++; _reportGeneration++;
            ResetWindowsJack();
        });
        return BuildWindowsJackPage();
    }

    private void RefreshSessions()
    {
        _sessionData = SelectedDashboardSessions();
        if (_selectedSession is { } id && !_sessionData.Any(s => s.Id == id))
        { _selectedSession = null; _lapData = []; _referenceData = []; _report.Text = ""; _lapPlot.SetSamples([]); _trackMap.SetPoints([]); _lapGeneration++; _reportGeneration++; ResetWindowsJack(); }
        RefreshSessionLabels();
    }
    private void SelectInitialAnalysisSession()
    {
        if (_selectedSession.HasValue || _sessionData.Count == 0) return;
        var index = 0;
        if (!_host.UseProfile(_profile, h =>
        {
            var saved = _sessionData.ToList().FindIndex(s => h.GetLaps(s.Id).Count > 0);
            if (saved >= 0) index = saved;
        })) return;
        _sessions.SelectedIndex = index;
    }
    private void RefreshSessionLabels()
    {
        var old = _refreshing; _refreshing = true;
        var index = _sessionData.ToList().FindIndex(s => s.Id == _selectedSession);
        _sessions.ItemsSource = _sessionData.Select(s => $"{s.StartedAt.ToString("g", L.Culture)}  ·  {s.Track}  ·  {s.Car}  ·  {s.RecordCount:N0}").ToArray();
        _sessions.SelectedIndex = index;
        _sessionSummary.Text = L.Get("x.sessions") + ": " + _sessionData.Count.ToString(L.Culture);
        RefreshLapLabels(); _refreshing = old;
    }
    private void RefreshLapLabels()
    {
        var old = _refreshing; _refreshing = true;
        var lap = _laps.SelectedIndex;
        var selectedReference = _referenceLap.SelectedIndex > 0 && _referenceLap.SelectedIndex <= _referenceData.Count
            ? _referenceData[_referenceLap.SelectedIndex - 1] : null;
        var labels = _lapData.Select(l => $"{L.Get("x.lap")} {l.LapNumber}  ·  {LapTime(l.LapTime)}  ·  {(l.Valid ? "✓" : "×")}  ·  {LapTime(l.Sector1 ?? 0)} / {LapTime(l.Sector2 ?? 0)} / {LapTime(l.Sector3 ?? 0)}").ToArray();
        _laps.ItemsSource = labels; _laps.SelectedIndex = lap >= 0 && lap < labels.Length ? lap : labels.Length > 0 ? 0 : -1;
        var references = new List<JackReferenceLap>();
        if (_selectedSession is { } session)
        {
            _host.UseProfile(_profile, h =>
            {
                var sessions = h.GetSessions();
                var selected = sessions.FirstOrDefault(s => s.Id == session);
                if (selected == null) return;
                var sameTrack = sessions.Where(s => DashboardTrack.FromSession(s) == DashboardTrack.FromSession(selected))
                    .ToDictionary(s => s.Id);
                references.AddRange(_lapData.Select(l => new JackReferenceLap(session, l, selected.Car, selected.StartedAt)));
                // Other sessions on this track: the laps in this session's car first, each group quickest first (as on Windows)
                var others = new List<JackReferenceLap>();
                foreach (var candidate in h.Store.GetAllLapsForTrack(selected.Track, selected.TrackVariation))
                    if (candidate.SessionId != session && sameTrack.TryGetValue(candidate.SessionId, out var other))
                        others.Add(new JackReferenceLap(candidate.SessionId,
                            new SyncLapTime { LapNumber = candidate.LapNumber, LapTime = candidate.LapTime, Valid = true }, other.Car, other.StartedAt));
                references.AddRange(others
                    .OrderBy(r => string.Equals(r.Car, selected.Car, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(r => r.Lap.LapTime > 0 ? r.Lap.LapTime : float.MaxValue));
            });
        }
        _referenceData = references;
        _referenceLap.ItemsSource = new[] { "—" }.Concat(references.Select(r =>
            $"{L.Get("x.lap")} {r.Lap.LapNumber} · {LapTime(r.Lap.LapTime)} · {r.Car} · {r.StartedAt.ToString("g", L.Culture)}")).ToArray();
        var referenceIndex = selectedReference == null ? -1 : references.FindIndex(r => r.SessionId == selectedReference.SessionId && r.Lap.LapNumber == selectedReference.Lap.LapNumber);
        _referenceLap.SelectedIndex = referenceIndex + 1; _refreshing = old;
        RefreshWindowsJackLapSelectors();
        if (!old) _ = Guarded(LoadLapAsync);
    }
    private async Task LoadLapAsync(CancellationToken token)
    {
        var request = ++_lapGeneration;
        if (_selectedSession is not { } session || _laps.SelectedIndex is < 0 || _laps.SelectedIndex >= _lapData.Count) return;
        var lap = _lapData[_laps.SelectedIndex];
        var reference = _referenceLap.SelectedIndex > 0 && _referenceLap.SelectedIndex <= _referenceData.Count ? _referenceData[_referenceLap.SelectedIndex - 1] : null;
        ClearWindowsJackReference();
        await _host.EnsureSessionTelemetryAsync(session, token);
        if (!Current(token) || request != _lapGeneration || _selectedSession != session) return;
        if (reference != null && reference.SessionId != session) await _host.EnsureSessionTelemetryAsync(reference.SessionId, token);
        if (!Current(token) || request != _lapGeneration || _selectedSession != session) return;
        string? path = null;
        if (!_host.UseProfile(token, h => path = h.Store.GetDatabasePath())) return;
        var plots = await Task.Run(() =>
        {
            using var store = LocalTelemetryStore.OpenForReading(path!);
            var points = store.GetLapPositionsLocal(session, lap.LapNumber, lap.LapTime);
            Views.PlotSample[] Convert(IEnumerable<LocalLapPositionPoint> points) => points
                .Select(p => new Views.PlotSample(p.Dist, p.Speed * 3.6, p.Throttle, p.Brake)).ToArray();
            var referencePoints = reference == null ? [] : store.GetLapPositionsLocal(reference.SessionId, reference.Lap.LapNumber, reference.Lap.LapTime);
            // One run from the line to the line (PitCrew.Core LapPath): a lap number with a garage visit in it held the way
            // in, the way out and whole laps, drawn over each other as filled bands (22 November 2026, as on Windows)
            static List<PitCrewSharp.App.CircuitTopViewRenderer.LapPoint> Clean(List<LocalLapPositionPoint> raw) =>
                PitCrewSharp.Core.Coaching.LapPath.Clean(PitCrewSharp.App.CircuitTopViewRenderer.FromLocalPositions(raw),
                    p => p.Dist, p => (p.X, p.Z), (p, d) => p with { Dist = d });
            var lapPoints = Clean(points);
            var referenceLapPoints = Clean(referencePoints);
            return (Convert(points), Convert(referencePoints), lapPoints.Select(p => new Point(p.X, p.Z)).ToArray(),
                lapPoints, referenceLapPoints);
        }, token);
        if (Current(token) && request == _lapGeneration)
        {
            var compatible = plots.Item4.Count < 10 || plots.Item5.Count < 10 || SameJackLayout(plots.Item4, plots.Item5);
            _lapPlot.SetSamples(plots.Item1, compatible ? plots.Item2 : []); _trackMap.SetPoints(plots.Item3);
            SetWindowsJackLaps(plots.Item4, compatible ? plots.Item5 : [], lap, compatible ? reference?.Lap : null,
                reference != null && reference.SessionId != session ? reference.Car : null);
            JackText("DashJackCircuitStatus", !compatible ? L.Get("ui.circuit.lap2_other_layout") :
                reference != null && plots.Item5.Count < 10 ? L.Get("ui.circuit.insufficient_position_data") : "");
        }
    }
}
