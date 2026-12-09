using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.App;
using LP = PitCrewSharp.App.CircuitTopViewRenderer.LapPoint;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Views.WindowsSourceLayout _jackLayout = null!;
    private readonly CircuitTopViewRenderer _windowsCircuit = new();
    private readonly TelemetryPanelRenderer _windowsTelemetry = new();
    private readonly TelemetryChartRenderer _windowsChart = new();
    private readonly DispatcherTimer _jackPlayTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private List<LP> _jackPrimaryPoints = [], _jackReferencePoints = [];
    private bool _jackPickerRefresh, _jackPanning;
    private Point _jackPanStart;
    private double _jackPanX, _jackPanZ;
    private double _jackLapSeconds;
    private sealed record JackSectorRow(string Sector, string Best, string Avg, string Delta, IBrush DeltaColor);
    private ComboBox JackLapOne => (ComboBox)_jackLayout.Named["DashJackLap1Select"];
    private ComboBox JackLapTwo => (ComboBox)_jackLayout.Named["DashJackLap2Select"];
    private Slider JackTimeline => (Slider)_jackLayout.Named["DashJackTimeline"];
    private Image JackImage(string name) => (Image)_jackLayout.Named[name];
    private void JackText(string name, string text) => ((TextBlock)_jackLayout.Named[name]).Text = text;

    private Control BuildWindowsJackPage()
    {
        _jackLayout = new Views.WindowsSourceLayout(action => _translations.Add(action));
        _jackLayout.Clicks["DashJackPlay_Click"] = () =>
        {
            if (_jackPrimaryPoints.Count < 10) return;
            if (_jackPlayTimer.IsEnabled) _jackPlayTimer.Stop();
            else { if (JackTimeline.Value >= 1) JackTimeline.Value = 0; _jackPlayTimer.Start(); }
            ((Button)_jackLayout.Named["DashJackPlayBtn"]).Content = _jackPlayTimer.IsEnabled ? "⏸" : "▶";
        };
        _jackLayout.Clicks["DashJackZoomReset_Click"] = () =>
        {
            _windowsCircuit.Zoom = 1; _windowsCircuit.PanX = _windowsCircuit.PanZ = 0;
            _windowsCircuit.AutoFollowPaused = false; _windowsChart.ZoomStartDist = _windowsChart.ZoomEndDist = -1;
            _windowsChart.HoverProgress = -1; RenderWindowsJack();
        };
        var root = _jackLayout.Build("DashContent1", new Dictionary<string, Control> { ["DashJackAdvice"] = _report });
        InitWindowsJackCorners();
        JackLapOne.SelectionChanged += (_, _) => { if (!_jackPickerRefresh && CanEdit) _laps.SelectedIndex = JackLapOne.SelectedIndex; };
        JackLapTwo.SelectionChanged += (_, _) => { if (!_jackPickerRefresh && CanEdit) _referenceLap.SelectedIndex = JackLapTwo.SelectedIndex; };
        JackTimeline.ValueChanged += (_, _) =>
        {
            if (_jackPickerRefresh) return;
            _windowsCircuit.PlaybackProgress = JackTimeline.Value;
            _windowsChart.PlaybackProgress = JackTimeline.Value;
            RenderWindowsJack();
        };
        _jackPlayTimer.Tick += (_, _) =>
        {
            if (!_dashboardExpanded || _dashboardRoute is not ("jack" or "sessions") || _jackPrimaryPoints.Count < 10) { _jackPlayTimer.Stop(); return; }
            var speedIndex = ((ComboBox)_jackLayout.Named["DashJackSpeedSelect"]).SelectedIndex;
            double speed = new[] { .1, .25, .5, 1, 2, 3, 5 }[Math.Clamp(speedIndex, 0, 6)];
            JackTimeline.Value = Math.Min(1, JackTimeline.Value + speed * .033 / Math.Max(1, _jackLapSeconds));
            if (JackTimeline.Value >= 1) { _jackPlayTimer.Stop(); ((Button)_jackLayout.Named["DashJackPlayBtn"]).Content = "▶"; }
        };
        var map = JackImage("DashJackCircuitImage");
        map.PointerWheelChanged += (_, e) =>
        {
            if (_jackPrimaryPoints.Count < 10) return;
            var p = e.GetPosition(map);
            var render = new Point(p.X * _windowsCircuit.LastRenderWidth / Math.Max(1, map.Bounds.Width), p.Y * _windowsCircuit.LastRenderHeight / Math.Max(1, map.Bounds.Height));
            var before = _windowsCircuit.ScreenToWorld(render);
            _windowsCircuit.Zoom = Math.Clamp(_windowsCircuit.Zoom * (e.Delta.Y > 0 ? 1.15 : 1 / 1.15), 1, 20);
            var after = _windowsCircuit.ScreenToWorld(render);
            _windowsCircuit.PanX += before.X - after.X; _windowsCircuit.PanZ += before.Z - after.Z;
            if (_windowsCircuit.Zoom <= 1.01) _windowsCircuit.PanX = _windowsCircuit.PanZ = 0;
            _windowsCircuit.ClampPan(); RenderWindowsJack(); e.Handled = true;
        };
        map.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(map).Properties.IsRightButtonPressed) return;
            _jackPanning = true; _windowsCircuit.AutoFollowPaused = true; _jackPanStart = e.GetPosition(map);
            _jackPanX = _windowsCircuit.PanX; _jackPanZ = _windowsCircuit.PanZ; e.Pointer.Capture(map); e.Handled = true;
        };
        map.PointerReleased += (_, e) => { if (_jackPanning) { _jackPanning = false; e.Pointer.Capture(null); e.Handled = true; } };
        map.PointerCaptureLost += (_, _) => _jackPanning = false;
        map.PointerMoved += (_, e) =>
        {
            if (!_jackPanning) return;
            var p = e.GetPosition(map); double scale = _windowsCircuit.LastBaseScale * _windowsCircuit.Zoom;
            if (scale <= 0) return;
            _windowsCircuit.PanX = _jackPanX - (p.X - _jackPanStart.X) * _windowsCircuit.LastRenderWidth / Math.Max(1, map.Bounds.Width) / scale;
            _windowsCircuit.PanZ = _jackPanZ + (p.Y - _jackPanStart.Y) * _windowsCircuit.LastRenderHeight / Math.Max(1, map.Bounds.Height) / scale;
            _windowsCircuit.ClampPan(); RenderWindowsJack();
        };
        var chart = JackImage("DashJackChartImage");
        chart.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(chart).Properties.IsLeftButtonPressed && _jackPrimaryPoints.Count >= 10)
                JackTimeline.Value = Math.Clamp(_windowsChart.ScreenXToProgress(e.GetPosition(chart).X, chart.Bounds.Width, _jackPrimaryPoints), 0, 1);
            else if (e.GetCurrentPoint(chart).Properties.IsRightButtonPressed)
            { _windowsChart.ZoomStartDist = _windowsChart.ZoomEndDist = -1; RenderWindowsJack(); }
        };
        chart.PointerWheelChanged += (_, e) =>
        {
            if (_jackPrimaryPoints.Count < 10) return;
            var center = _windowsChart.ScreenXToDist(e.GetPosition(chart).X, chart.Bounds.Width);
            double total = _jackPrimaryPoints[^1].Dist;
            double range = _windowsChart.ZoomEndDist > _windowsChart.ZoomStartDist && _windowsChart.ZoomStartDist >= 0 ? _windowsChart.ZoomEndDist - _windowsChart.ZoomStartDist : total;
            range = Math.Clamp(range * (e.Delta.Y > 0 ? .8 : 1.25), Math.Max(10, total / 100), total);
            _windowsChart.ZoomStartDist = Math.Clamp(center - range / 2, 0, Math.Max(0, total - range));
            _windowsChart.ZoomEndDist = _windowsChart.ZoomStartDist + range; RenderWindowsJack(); e.Handled = true;
        };
        _translations.Add(() => { _windowsChart.Rows = TelemetryChartRenderer.CreateDefaultRows(); RefreshWindowsJackLapSelectors(); RefreshWindowsJackSectors(); RefreshWindowsJackCorners(); if (_jackPrimaryPoints.Count >= 10) RenderWindowsJack(); });
        Closed += (_, _) => { _jackPlayTimer.Stop(); ResetWindowsJack(); };
        return new ScrollViewer { Content = root };
    }
    private void RefreshWindowsJackLapSelectors()
    {
        if (_jackLayout == null) return;
        _jackPickerRefresh = true;
        try
        {
            JackLapOne.ItemsSource = _laps.ItemsSource; JackLapOne.SelectedIndex = _laps.SelectedIndex;
            JackLapTwo.ItemsSource = _referenceLap.ItemsSource; JackLapTwo.SelectedIndex = _referenceLap.SelectedIndex;
        }
        finally { _jackPickerRefresh = false; }
    }
    private void SetWindowsJackLaps(List<LP> primary, List<LP> reference, SyncLapTime lap, SyncLapTime? referenceLap, string? referenceCar = null)
    {
        _jackPlayTimer.Stop(); _jackPrimaryPoints = primary; _jackReferencePoints = reference;
        _jackLapSeconds = lap.LapTime; _windowsCircuit.Lap1Time = lap.LapTime; _windowsCircuit.Lap2Time = referenceLap?.LapTime ?? 0;
        _windowsCircuit.Lap1Label = L.Get("x.lap") + " " + lap.LapNumber;
        _windowsCircuit.Lap2Label = referenceLap == null ? "" : L.Get("x.lap") + " " + referenceLap.LapNumber + (string.IsNullOrEmpty(referenceCar) ? "" : " · " + referenceCar);
        JackTimeline.IsEnabled = primary.Count >= 10; _windowsCircuit.PlaybackProgress = _windowsChart.PlaybackProgress = 0;
        _jackPickerRefresh = true; JackTimeline.Value = 0; _jackPickerRefresh = false;
        _jackLayout.Named["DashJackCircuitPanel"].IsVisible = primary.Count >= 10;
        _jackLayout.Named["DashJackChartBorder"].IsVisible = primary.Count >= 10;
        _jackLayout.Named["DashJackChartLapLegend"].IsVisible = reference.Count >= 10;
        JackText("DashJackChartLap1Label", _windowsCircuit.Lap1Label); JackText("DashJackChartLap2Label", _windowsCircuit.Lap2Label);
        JackText("DashJackMaxSpeed", primary.Count == 0 ? "—" : primary.Max(p => p.Speed).ToString("F0", L.Culture) + " km/h");
        RenderWindowsJack();
    }
    // Use the same overlap check as Windows to reject a different circuit layout under the same track name.
    private static bool SameJackLayout(List<LP> a, List<LP> b)
    {
        static (double MinX, double MaxX, double MinZ, double MaxZ) Box(List<LP> points) =>
            (points.Min(p => p.X), points.Max(p => p.X), points.Min(p => p.Z), points.Max(p => p.Z));
        var (ax0, ax1, az0, az1) = Box(a); var (bx0, bx1, bz0, bz1) = Box(b);
        var intersection = Math.Max(0, Math.Min(ax1, bx1) - Math.Max(ax0, bx0)) * Math.Max(0, Math.Min(az1, bz1) - Math.Max(az0, bz0));
        var union = (ax1 - ax0) * (az1 - az0) + (bx1 - bx0) * (bz1 - bz0) - intersection;
        return union > 0 && intersection / union >= .6;
    }
    private void ClearWindowsJackReference()
    {
        _jackReferencePoints = []; _windowsCircuit.Lap2Label = ""; _windowsCircuit.Lap2Time = 0;
        _jackLayout.Named["DashJackChartLapLegend"].IsVisible = false;
        var image = JackImage("DashJackTelemetryImage2");
        (image.Source as IDisposable)?.Dispose(); image.Source = null; image.Opacity = 0;
        JackText("DashJackCircuitStatus", "");
        RenderWindowsJack();
    }
    private void RenderWindowsJack()
    {
        if (_jackLayout == null || _jackPrimaryPoints.Count < 10) return;
        void Image(string name, Graphics.DrawingBitmap? bitmap)
        {
            if (bitmap == null) return;
            var image = JackImage(name); var previous = image.Source as IDisposable;
            image.Source = bitmap.Native; previous?.Dispose();
        }
        Image("DashJackCircuitImage", _windowsCircuit.Render(_jackPrimaryPoints, null, null, [], _jackReferencePoints.Count >= 10 ? _jackReferencePoints : null, 600, 300));
        Image("DashJackChartImage", _windowsChart.Render(_jackPrimaryPoints, _jackReferencePoints.Count >= 10 ? _jackReferencePoints : null, (int)Math.Max(600, JackImage("DashJackChartImage").Bounds.Width)));
        void Telemetry(string name, List<LP> points, string label, Color accent)
        {
            var p = CircuitTopViewRenderer.FindPointAtProgress(points, Math.Max(0, _windowsCircuit.PlaybackProgress));
            if (p == null) return;
            Image(name, _windowsTelemetry.Render(p.Steering, p.Gear, p.Speed, p.Throttle, p.Brake, p.Clutch, p.SlipAngle, p.TyreTemps, p.BrakeTemps, label, accent));
        }
        JackImage("DashJackTelemetryImage1").IsVisible = true;
        Telemetry("DashJackTelemetryImage1", _jackPrimaryPoints, _windowsCircuit.Lap1Label, CircuitTopViewRenderer.Lap1Color);
        JackImage("DashJackTelemetryImage2").Opacity = _jackReferencePoints.Count >= 10 ? 1 : 0;
        if (_jackReferencePoints.Count >= 10) Telemetry("DashJackTelemetryImage2", _jackReferencePoints, _windowsCircuit.Lap2Label, CircuitTopViewRenderer.Lap2Color);
        static string Time(double seconds) => $"{(int)(Math.Max(0, seconds) / 60)}:{(int)(Math.Max(0, seconds) % 60):D2}";
        JackText("DashJackTimeLabel", Time(_jackLapSeconds * Math.Max(0, _windowsCircuit.PlaybackProgress)) + " / " + Time(_jackLapSeconds));
    }
    private async Task RefreshWindowsJackSessionAsync(int session, CancellationToken token)
    {
        var request = ++_reportGeneration; var valid = _lapData.Where(l => l.Valid && l.LapTime > 0).Select(l => l.LapTime).ToList();
        RefreshWindowsJackSectors();
        JackText("DashJackBestLap", valid.Count == 0 ? "—" : LapTime(valid.Min()));
        JackText("DashJackAvgLap", valid.Count == 0 ? "—" : LapTime(valid.Average(v => (double)v)));
        JackText("DashJackLaps", _lapData.Count.ToString(L.Culture));
        string? path = null; Task<CoachingResult>? report = null;
        if (!_host.UseProfile(token, h => path = h.Store.GetDatabasePath())) return;
        _ = Guarded(_ => LoadWindowsJackCornersAsync(session, token, request, path!));
        var score = await Task.Run(() =>
        {
            using var store = LocalTelemetryStore.OpenForReading(path!);
            if (store.GetSessionTrackInfo(session) is not { Length: > 0 } info || store.LoadCoachTrackMap(info.Game, info.Track, info.Variation) is not { } map)
                return new ControlScore(float.NaN, SkillLadder.LapSpread(valid), float.NaN, 0);
            var runs = CoachReplay.MeasureAll(CoachReplay.Replay(store.ReadCoachSamples(session), info.Length), map, "dashboard:" + session);
            return SkillLadder.Score(runs, map, valid);
        }, token);
        if (!Current(token) || request != _reportGeneration || _selectedSession != session) return;
        if (!_host.UseProfile(token, h => report = h.ReportAsync(session, "Jack"))) return;
        var result = await report!;
        if (!Current(token) || request != _reportGeneration || _selectedSession != session) return;
        _report.Text = result.Text;
        JackText("DashJackBrakeSpread", float.IsNaN(score.BrakePointSpread) ? "—" : score.BrakePointSpread.ToString("F1", L.Culture) + " m");
        JackText("DashJackConsistency", float.IsNaN(score.LapSpread) ? "—" : score.LapSpread.ToString("F3", L.Culture) + "s");
        JackText("DashJackMinSpeed", float.IsNaN(score.MinSpeedDelta) ? "—" : score.MinSpeedDelta.ToString("F1", L.Culture) + " km/h");
        bool known = !float.IsNaN(score.BrakePointSpread) || !float.IsNaN(score.LapSpread) || !float.IsNaN(score.MinSpeedDelta);
        _jackLayout.Named["DashJackWhyPanel"].IsVisible = known;
        if (known)
        {
            var rung = SkillLadder.WeakestRung(score); var principle = SkillLadder.Principle(rung);
            JackText("DashJackWhyTitle", L.Get("ui.jack.why_title", L.Get(SkillLadder.NameKey(rung))));
            JackText("DashJackWhyText", L.Get(principle.TextKey));
        }
    }
    private void RefreshWindowsJackSectors()
    {
        if (_jackLayout == null) return;
        // Match the server's session analysis: only valid laps and positive recorded sector times count.
        var rows = new List<JackSectorRow>();
        foreach (var (number, select) in new (int, Func<SyncLapTime, float?>)[]
                 { (1, l => l.Sector1), (2, l => l.Sector2), (3, l => l.Sector3) })
        {
            var values = _lapData.Where(l => l.Valid && l.LapTime > 0)
                .Select(select).Where(v => v.HasValue && float.IsFinite(v.Value) && v.Value > 0)
                .Select(v => (double)v!.Value).ToArray();
            if (values.Length == 0) continue;
            var best = values.Min(); var average = values.Average(); var delta = average - best;
            var color = delta > .01 ? "#E63946" : delta < -.01 ? "#4ECDC4" : "#888888";
            rows.Add(new JackSectorRow("S" + number, best.ToString("F3", L.Culture), average.ToString("F3", L.Culture),
                (delta > 0 ? "+" : "") + delta.ToString("F3", L.Culture) + "s", new SolidColorBrush(Color.Parse(color))));
        }
        ((ItemsControl)_jackLayout.Named["DashJackSectorDeltas"]).ItemsSource = rows;
        _jackLayout.Named["DashJackSectorPanel"].IsVisible = rows.Count > 0;
    }
    private void ResetWindowsJack()
    {
        _jackPlayTimer.Stop(); _jackPrimaryPoints = []; _jackReferencePoints = [];
        if (_jackLayout == null) return;
        foreach (var name in new[] { "DashJackCircuitImage", "DashJackChartImage", "DashJackTelemetryImage1", "DashJackTelemetryImage2" })
        { var image = JackImage(name); (image.Source as IDisposable)?.Dispose(); image.Source = null; }
        _jackLayout.Named["DashJackCircuitPanel"].IsVisible = _jackLayout.Named["DashJackChartBorder"].IsVisible = false;
        _windowsCircuit.Zoom = 1; _windowsCircuit.PanX = _windowsCircuit.PanZ = 0;
        foreach (var name in new[] { "DashJackBestLap", "DashJackAvgLap", "DashJackMaxSpeed", "DashJackLaps", "DashJackBrakeSpread", "DashJackConsistency", "DashJackMinSpeed", "DashJackOffTrack" }) JackText(name, "—");
        _jackLayout.Named["DashJackWhyPanel"].IsVisible = false;
        ((ItemsControl)_jackLayout.Named["DashJackSectorDeltas"]).ItemsSource = null;
        _jackLayout.Named["DashJackSectorPanel"].IsVisible = false;
        ClearWindowsJackCorners();
        _jackLayout.Named["DashJackChartLapLegend"].IsVisible = false;
        JackText("DashJackCircuitStatus", ""); JackTimeline.IsEnabled = false;
        ((Button)_jackLayout.Named["DashJackPlayBtn"]).Content = "▶";
        _windowsCircuit.PlaybackProgress = _windowsChart.PlaybackProgress = 0;
        _windowsCircuit.AutoFollowPaused = false;
        _windowsChart.ZoomStartDist = _windowsChart.ZoomEndDist = -1;
        _windowsChart.HoverProgress = -1;
    }
}
