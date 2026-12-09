using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, TextBlock> _hud = new();
    private readonly TextBlock _coachFeed = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Queue<DesktopCoachLine> _lines = new();
    private readonly Views.TelemetryPlot _livePlot = new() { Height = 170, Live = true };
    private readonly Queue<LocalTelemetrySample> _liveSamples = new();
    private Control DashboardPage()
    {
        _profileRefresh.Add(() => { _lines.Clear(); _liveSamples.Clear(); _livePlot.SetSamples([]); });
        var cells = new UniformGrid { Columns = 4, Rows = 2 };
        foreach (var (id, key) in new[] { ("speed", "x.speed"), ("gear", "x.gear"), ("rpm", "ui.linux.rpm"), ("lap", "x.lap"),
                     ("current", "x.current"), ("best", "x.best_lap"), ("fuel", "x.fuel"), ("position", "ui.linux.position") })
        {
            var value = new TextBlock { Text = "—", FontSize = 31, FontWeight = FontWeight.Bold, Foreground = Brushes.White };
            _hud[id] = value;
            cells.Children.Add(new Border { Padding = new Thickness(14), Child = Stack(Label(key), value) });
        }
        foreach (var id in new[] { "track", "car", "game", "recording", "mode", "detail", "tyres", "pedals" })
            _hud[id] = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = id == "detail" ? 22 : 14 };
        var mini = Button("x.mini_hud_tyres_pedals_timer", () =>
        {
            if (_mini == null)
            {
                _mini = new MiniHudWindow(); _mini.Closed += (_, _) => _mini = null;
                _mini.Show(); _mini.Update(_host.Frame, _host.ModeSnapshot);
            }
            else _mini.Activate();
        });
        mini.Name = "open_mini_hud";
        var live = Scroll(Stack(Section("x.dashboard", Row(_hud["game"], _hud["recording"], mini),
                _hud["track"], _hud["car"], cells, Row(_hud["mode"], _hud["detail"]), _hud["tyres"], _hud["pedals"]),
            Section("x.telemetry", _livePlot, Row(Label("x.speed"), Label("x.throttle"), Label("x.brake"))),
            Section("x.coach_advice", _coachFeed)));
        return OverviewPage();
    }
    private void UpdateHud(TelemetryData? frame)
    {
        UpdateCompactHud(frame);
        if (_hud.Count == 0) return;
        _hud["game"].Text = L.Get("x.game_connection") + ": " + (_host.CurrentGame.Length > 0 ? _host.CurrentGame : "—");
        _hud["recording"].Text = L.Get("x.data_recording") + ": " + _host.RecordedFrames.ToString(L.Culture);
        _hud["track"].Text = L.Get("ui.dashboard.track_label") + " " + (frame?.TrackName ?? "—");
        _hud["car"].Text = L.Get("ui.dashboard.car_label") + " " + (frame?.CarName ?? "—");
        _hud["speed"].Text = frame == null ? "—" : frame.SpeedKph.ToString("0", L.Culture) + " km/h";
        _hud["gear"].Text = frame == null ? "—" : frame.Gear switch { -1 => "R", 0 => "N", _ => frame.Gear.ToString(L.Culture) };
        _hud["rpm"].Text = frame?.RPM.ToString("0", L.Culture) ?? "—";
        _hud["lap"].Text = frame?.CurrentLap.ToString(L.Culture) ?? "—";
        _hud["current"].Text = LapTime(frame?.CurrentLapTime ?? 0);
        _hud["best"].Text = LapTime(frame?.BestLapTime ?? 0);
        _hud["fuel"].Text = frame == null ? "—" : frame.FuelLiters.ToString("0.0", L.Culture) + " L";
        _hud["position"].Text = frame == null ? "—" : $"{frame.Position}/{frame.NumParticipants}";
        _hud["tyres"].Text = UiLabel("x.tyres") + ": " + (frame == null ? "—" : string.Join(" / ", frame.TyreTemp.Select(t => t.ToString("0", L.Culture) + " °C")));
        _hud["pedals"].Text = frame == null ? "—" : $"{L.Get("x.throttle")} {frame.Throttle:P0}  ·  {L.Get("x.brake")} {frame.Brake:P0}  ·  {L.Get("x.steering")} {frame.Steering:P0}";
        var mode = _host.ModeSnapshot;
        _hud["mode"].Text = L.Get("ui.drift.mode_" + mode.Mode.ToString().ToLowerInvariant());
        _hud["detail"].Text = mode.Mode switch
        {
            DesktopHudMode.Drift => $"{mode.DriftPoints:0}  ·  ×{mode.Multiplier:0.0}  ·  {mode.SlipAngle:0.0}°",
            DesktopHudMode.Destruction => $"{mode.DestructionPoints:0}  ·  {mode.StylePoints:0}  ·  {mode.AirTime:0.0} s",
            DesktopHudMode.Rally => $"{LapTime(mode.RallyTime)}  ·  {mode.RallyDistance:0} m  ·  {mode.Pacenote}",
            _ => frame == null ? "—" : $"Δ {frame.SplitTime:+0.000;-0.000;0.000} s"
        };
        _mini?.Update(frame, mode);
        if (_route is "engineering" or "jack" or "sessions") UpdateEngineeringHud();
        if (frame != null && (_liveSamples.Count == 0 || _liveSamples.Last().Time != frame.Timestamp))
        {
            _liveSamples.Enqueue(new(frame.Timestamp, frame.SpeedKph, frame.Throttle, frame.Brake));
            while (_liveSamples.Count > 200) _liveSamples.Dequeue();
            _livePlot.SetSamples(_liveSamples.Select((s, i) => new Views.PlotSample(i, s.Speed, s.Throttle, s.Brake)).ToArray());
        }
    }
    private void AddCoachLine(DesktopCoachLine line)
    {
        AppendHudMessage(line.Coach + ": " + line.Text);
        _lines.Enqueue(line); while (_lines.Count > 80) _lines.Dequeue(); RefreshCoachFeed(); UpdateCompactHud(_host.Frame);
    }
    private void RefreshCoachFeed()
    {
        if (_lines.Count == 0) foreach (var line in _host.Messages.TakeLast(80)) _lines.Enqueue(line);
        _coachFeed.Text = _lines.Count == 0 ? L.Get("x.waiting_for_coaching")
            : string.Join("\n\n", _lines.Reverse().Select(l => $"{l.At.ToString("t", L.Culture)}  {l.Coach}\n{l.Text}"));
    }
    private sealed record LocalTelemetrySample(DateTime Time, double Speed, double Throttle, double Brake);
}
