using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Rally;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Timing;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, TextBlock> _compactHud = new();
    private readonly Views.HudMeter _rpmMeter = new() { Width = 12, Height = 50 };
    private readonly Views.HudTyres _leftTyres = new(), _rightTyres = new() { RightSide = true };
    private readonly Views.HudSlipAngle _slipAngle = new();
    private readonly Views.TelemetryPlot _hudPedals = new() { Height = 50, Width = 140, Live = true, PedalsOnly = true };
    private readonly TextBlock _compactCoach = new() { FontSize = 9, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.Parse("#90909b")) };
    private readonly Border _gameDot = StatusDot(), _accountDot = StatusDot(), _recordingDot = StatusDot();
    private static readonly IBrush Teal = new SolidColorBrush(Color.Parse("#4ecdc4"));
    private readonly List<Control> _fullHudOnly = new();
    private Grid _hudInstruments = null!;
    private bool _miniHudMode;
    private Border _gearContainer = null!;
    private Control _timingContainer = null!;
    private UniformGrid _hudButtons = null!;
    private StackPanel _hudStatuses = null!;
    private double _fullHudWidth = 1060;

    private static Border StatusDot() => new() { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Brushes.Gray, Margin = new Thickness(3, 0) };
    private Views.WindowsSourceLayout _hudLayout = null!;
    private readonly Views.BrakeMeter _brakeMeter = new();
    /// <summary>The brake meter's row on top of the HUD: there while the meter is on, so the HUD does not jump at a corner.</summary>
    private const double BrakeMeterRow = 18;
    private bool _brakeMeterRow;

    /// <summary>The meter switched on or off (its setting, another profile): the HUD gets or loses its row.</summary>
    private void ApplyBrakeMeter()
    {
        bool on = _host.Settings.BrakeMeter;
        _brakeMeter.IsVisible = on;
        _brakeMeter.State = null;
        _brakeMeter.Opacity = 0;
        if (on == _brakeMeterRow) return;
        double before = HudHeight;
        _brakeMeterRow = on;
        MinHeight = HudHeight;
        Height = Math.Max(HudHeight, Height + HudHeight - before);
        if (_settingsFitHeight > 0) _settingsFitHeight += HudHeight - before;
    }

    private void ShowBrakeMeter()
    {
        if (!_brakeMeterRow) return;
        var state = _host.BrakeMeterNow;
#if DEBUG
        if (_hudDemoTimer is not null) state = HudDemoBrake();
#endif
        _brakeMeter.State = state;
        _brakeMeter.Opacity = state != null ? 1 : 0;   // hidden between braking zones, its row stays
    }
    private ScrollViewer _hudMessageScroll = null!;
    private Control BuildHudInstruments()
    {
        _hudLayout = new Views.WindowsSourceLayout(action => _translations.Add(action));
        _dashboardToggle = ShellButton("▦", "x.dashboard", () => ToggleDrawer(false), "dashboard_toggle");
        _settingsToggle = ShellButton("⚙", "x.settings", () => ToggleDrawer(true), "settings_toggle");
        _hudButtons = new UniformGrid { Rows = 1 };
        foreach (var button in new[] {
            ShellButton("▧", "x.mode", CycleHudMode, "hud_mode"),
            ShellButton("▬", "x.mini_hud_tyres_pedals_timer", ToggleMiniHud, "hud_mini"),
            ShellButton("−", "ui.window.minimize", () => WindowState = WindowState.Minimized, "window_minimize"),
            ShellButton("×", "ui.window.close", Close, "window_close") })
        { button.MinWidth = 20; button.MinHeight = 18; button.Padding = new Thickness(2, 1); _hudButtons.Children.Add(button); }
        var replacements = new Dictionary<string, Control>
        {
            ["DashboardToggle"] = _dashboardToggle, ["SettingsToggle"] = _settingsToggle,
            ["TyreCanvasLeft"] = _leftTyres, ["TyreCanvasRight"] = _rightTyres,
            ["PedalCanvas"] = _hudPedals, ["SlipAngleCanvas"] = _slipAngle,
            ["InfoScrollText"] = _status, ["HudButtons"] = _hudButtons,
            ["BrakeMeter"] = _brakeMeter,
            ["Ams2Dot"] = _gameDot, ["ServerDot"] = _accountDot, ["DataDot"] = _recordingDot
        };
        var root = _hudLayout.Build("MainHudBorder", replacements);
        foreach (var (id, name) in new[] { ("speed", "SpeedText"), ("gear", "GearText"), ("rpm", "RpmText"),
            ("track", "TrackText"), ("car", "CarText"), ("session", "SessionText"), ("position", "PositionText"),
            ("fuel", "FuelText"), ("fuelLaps", "FuelLapsText"), ("fuelTime", "FuelTimeText"), ("current", "CurrentLapText"),
            ("delta", "DeltaText"), ("ahead", "GapAheadText"), ("behind", "GapBehindText"), ("mode", "DeltaModeText"),
            ("game", "GameLabel"), ("recording", "DataCountText") })
            _compactHud[id] = (TextBlock)_hudLayout.Named[name];
        _gearContainer = (Border)_hudLayout.Named["HudCol5"];
        _timingContainer = _hudLayout.Named["HudCol9"];
        _hudInstruments = (Grid)_hudLayout.Named["HudGrid"];
        _hudStatuses = (StackPanel)_hudLayout.Named["HudStatusPanel"];
        _hudMessageScroll = (ScrollViewer)_hudLayout.Named["InfoScrollViewer"];
        _profileRefresh.Add(ApplyBrakeMeter);
        _profileRefresh.Add(() => { _hudInfoHistory.Clear(); _latestStatus = ""; _status.Text = ""; });
        _hudMessageScroll.PointerEntered += (_, _) => { _hudInfoHover = true; _hudHoverGeneration++; };
        _hudMessageScroll.PointerExited += async (_, _) =>
        {
            var profile = _profile;
            var generation = ++_hudHoverGeneration;
            try { await Task.Delay(10_000, profile); }
            catch (OperationCanceledException) { return; }
            if (!Current(profile) || generation != _hudHoverGeneration) return;
            _hudInfoHover = false; _hudMessageScroll.ScrollToEnd();
        };
        foreach (var name in new[] { "HudCol0", "HudCol1", "HudCol2", "HudCol3", "HudCol4", "HudCol11", "SlipAnglePanel" }) _fullHudOnly.Add(_hudLayout.Named[name]);
        _hudInstruments.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(_hudInstruments).Properties.IsLeftButtonPressed && e.Source is Control c
                && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<Button>(c) == null && c is not Avalonia.Controls.Button
                && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<ScrollViewer>(c) == null)
            { BeginMoveDrag(e); e.Handled = true; }
        };
        // Over the HUD only, as on Windows, and never in the way of the mouse.
        var stack = new Panel(); stack.Children.Add(root); stack.Children.Add(_spotterMirror);
        Closed += (_, _) => { _hudBubbleTimer?.Stop(); Views.CartoonFx.Bob(Hud("MiniTrickBubble"), false); };
#if DEBUG
        Opened += (_, _) => StartHudDemoIfAsked();
#endif
        return stack;
    }
    private void CycleHudMode()
    {
        var modes = new[] { "Auto", "Race", "Drift", "Destruction", "Rally" };
        var next = modes[(Array.IndexOf(modes, _host.Settings.HudMode) + 1) % modes.Length];
        UpdatePreferences(s => s.HudMode = next); UpdateCompactHud(_host.Frame);
    }
    private async void ToggleMiniHud()
    {
        _miniHudMode = !_miniHudMode;
        if (_miniHudMode)
        {
            await Guarded(_ => FlushEditsAsync());
            _fullHudWidth = Width; _dashboardExpanded = _settingsExpanded = false; UpdateDrawerLayout();
        }
        foreach (var control in _fullHudOnly) control.IsVisible = !_miniHudMode;
        for (int i = 0; i < _hudInstruments.ColumnDefinitions.Count; i++)
            _hudInstruments.ColumnDefinitions[i].Width = i == 11 && !_miniHudMode ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        _hudLayout.Named["MiniModeBlock"].IsVisible = _miniHudMode;
        Grid.SetColumn(_leftTyres, _miniHudMode ? 5 : 6); Grid.SetColumn(_gearContainer, _miniHudMode ? 6 : 5);
        Grid.SetColumn(_rightTyres, _miniHudMode ? 7 : 8); Grid.SetColumn(_hudLayout.Named["HudCol7"], _miniHudMode ? 8 : 7);
        _brakeMeter.Margin = _miniHudMode ? new Thickness(8, 4, 6, -3) : new Thickness(12, 6, 12, -4);
        _brakeMeter.Height = _miniHudMode ? 14 : 16;
        _hudInstruments.Margin = _miniHudMode ? new Thickness(8, 5, 6, 5) : new Thickness(12, 8);
        _gearContainer.Padding = _miniHudMode ? new Thickness(7, 1) : new Thickness(12, 4);
        _gearContainer.Margin = _miniHudMode ? new Thickness(3, 0) : new Thickness(8, 0);
        _compactHud["gear"].FontSize = _miniHudMode ? 26 : 32; _compactHud["gear"].MinWidth = _miniHudMode ? 18 : 26;
        _leftTyres.Margin = _rightTyres.Margin = _miniHudMode ? new Thickness(1, 0) : new Thickness(4, 0);
        _hudPedals.Width = _miniHudMode ? 100 : 140; _hudPedals.Height = _miniHudMode ? 62 : 50;
        _hudPedals.Margin = _miniHudMode ? default : new Thickness(4, 0);
        _hudButtons.Rows = _miniHudMode ? 0 : 1; _hudButtons.Columns = _miniHudMode ? 1 : 0;
        _hudStatuses.IsVisible = !_miniHudMode;
        foreach (var child in _hudButtons.Children.OfType<Button>()) child.Padding = _miniHudMode ? new Thickness(4, 0) : new Thickness(2, 1);
        UpdateCompactHud(_host.Frame);
        if (_miniHudMode)
        {
            _hudLayout.Named["MiniModeBlock"].Width = 124;
            MinWidth = 400; Width = 440; ClientSize = new Size(440, HudHeight);
        }
        else { MinWidth = 900; Width = Math.Max(1060, _fullHudWidth); ClientSize = new Size(Width, HudHeight); }
        InvalidateVrLayout();
    }
    private void UpdateCompactHud(TelemetryData? frame)
    {
        if (_compactHud.Count == 0) return;
#if DEBUG
        if (_hudDemoTimer is not null) frame = HudDemoFrame();
#endif
        void Set(string key, string value) => _compactHud[key].Text = value;
        Set("speed", frame?.SpeedKph.ToString("0", L.Culture) ?? "0");
        Set("gear", frame == null ? "N" : frame.Gear switch { -1 => "R", 0 => "N", _ => frame.Gear.ToString(L.Culture) });
        Set("rpm", frame?.RPM.ToString("0", L.Culture) ?? "0");
        _rpmMeter.Value = frame is { MaxRPM: > 0 } ? Percent(frame.RPM / frame.MaxRPM) : 0;
        _rpmMeter.Foreground = _rpmMeter.Value > 92 ? Red : Teal;
        var rpmBar = (Border)_hudLayout.Named["RpmBar"]; rpmBar.Height = _rpmMeter.Value / 2; rpmBar.Background = _rpmMeter.Foreground;
        _gearContainer.Background = _rpmMeter.Value > 95 ? new SolidColorBrush(Color.Parse("#38a85b")) : Red;
        Set("game", _host.CurrentGame.Length == 0 ? "—" : _host.CurrentGame);
        Set("track", frame?.TrackName is { Length: > 0 } track ? track : UiLabel("ui.hud.no_track"));
        Set("car", frame?.CarName is { Length: > 0 } car ? car : UiLabel("ui.hud.no_car"));
        Set("session", frame == null ? "—" : L.Get(frame.SessionState switch { SessionState.Practice => "ui.session.practice", SessionState.Qualify => "ui.session.qualify", _ => "ui.session.race" }));
        Set("position", frame == null ? "-/-" : $"{frame.Position}/{frame.NumParticipants}  ·  " + L.Get("ui.hud.lap_n", frame.CurrentLap));
        Set("fuel", frame == null ? "--L" : frame.FuelLiters.ToString("0.0", L.Culture) + " L");
        Set("fuelLaps", _host.FuelLaps is { } laps ? L.Get("ui.hud.laps_remaining", laps) : L.Get("ui.hud.laps_none"));
        Set("fuelTime", _host.FuelLaps is { } remaining && frame?.LastLapTime > 0 ? LapTime(remaining * frame.LastLapTime) : "--:--");
        // Windows leaves the live delta empty until a reference exists.
        var delta = frame == null ? null : _host.DeltaSeconds;
#if DEBUG
        if (_hudDemoTimer is not null) delta = (float)(Math.Sin(HudDemoLocal * 0.6) * 0.42);
#endif
        var deltaText = delta is float d ? (d >= 0 ? "+" : "") + d.ToString("F2", L.Culture) : "";
        Set("current", deltaText); _compactHud["current"].Foreground = delta > 0 ? Red : Teal;
        Set("delta", ""); _compactHud["delta"].IsVisible = false;
        Set("ahead", frame == null ? "—" : frame.SplitTimeAhead.ToString("0.00", L.Culture));
        Set("behind", frame == null ? "—" : frame.SplitTimeBehind.ToString("0.00", L.Culture));
        var mode = _host.ModeSnapshot;
        // A status notification can arrive after telemetry disappears. Do not revive a stale airborne/combo state.
        if (frame == null) mode = mode with { InAir = false, ComboActive = false, AirTime = 0 };
        else _lastCartoonUpdate = DateTime.Now;
#if DEBUG
        if (_hudDemoTimer is not null) mode = HudDemoMode(mode);
#endif
        Set("mode", L.Get(_host.EffectiveDeltaMode switch
        {
            DeltaMode.PersonalBest => "ui.delta.tag.personal_best", DeltaMode.LastLap => "ui.delta.tag.last_lap",
            DeltaMode.Optimal => "ui.delta.tag.optimal", DeltaMode.OtherPlayer => "ui.delta.tag.other_player", _ => "ui.delta.tag.session_best"
        }));
        UpdateHudModePanels(mode);
        UpdateSpotterGlow();
        ShowBrakeMeter();
        ((TextBlock)_hudLayout.Named["MiniDeltaModeText"]).Text = _compactHud["mode"].Text;
        var miniLap = (TextBlock)_hudLayout.Named["MiniLapText"];
        miniLap.Text = deltaText; miniLap.Foreground = _compactHud["current"].Foreground;
        ((TextBlock)_hudLayout.Named["MiniGapAheadText"]).Text = _compactHud["ahead"].Text;
        ((TextBlock)_hudLayout.Named["MiniGapBehindText"]).Text = _compactHud["behind"].Text;
        ((TextBlock)_hudLayout.Named["MiniFuelLapsText"]).Text = _compactHud["fuelLaps"].Text;
        ((TextBlock)_hudLayout.Named["MiniFuelTimeText"]).Text = _compactHud["fuelTime"].Text;
#if DEBUG
        if (_hudDemoTimer is not null)
            _hudPedals.SetSamples(Enumerable.Range(0, 50).Select(i =>
            {
                var cycle = Math.Max(0, HudDemoLocal - (49 - i) * 0.1) % 12;
                return new Views.PlotSample(i, 0, cycle % 1.8 > 1.62 ? 0.2f : 1, cycle > 10.8 ? 0.85f : 0);
            }).ToArray());
        else
#endif
            _hudPedals.SetSamples(_liveSamples.Select((s, i) => new Views.PlotSample(i, s.Speed, s.Throttle, s.Brake)).ToArray());
        _leftTyres.Update(frame); _rightTyres.Update(frame); _slipAngle.Update(frame);
        _gameDot.Background = frame == null ? new SolidColorBrush(Color.Parse("#ff6b6b")) : Teal; _accountDot.Background = _host.Api.IsLoggedIn ? Teal : new SolidColorBrush(Color.Parse("#ff6b6b"));
        _recordingDot.Background = _host.IsRecording ? Teal : Brushes.Gray;
        Set("recording", _host.IsRecording ? _host.RecordedFrames.ToString("N0", L.Culture) : "");
        _compactCoach.Text = string.Join("\n\n", _host.Messages.TakeLast(12).Select(l => l.Coach + ": " + l.Text));
    }
    private void UpdateHudModePanels(DesktopModeSnapshot mode)
    {
        foreach (var (name, active) in new[] { ("HudCol9", mode.Mode == DesktopHudMode.Race), ("DriftPanel", mode.Mode == DesktopHudMode.Drift),
            ("DestructionPanel", mode.Mode == DesktopHudMode.Destruction), ("RallyPanel", mode.Mode == DesktopHudMode.Rally) })
            _hudLayout.Named[name].IsVisible = active && !_miniHudMode;
        foreach (var (name, active) in new[] { ("MiniTimerPanel", mode.Mode == DesktopHudMode.Race), ("MiniDriftPanel", mode.Mode == DesktopHudMode.Drift),
            ("MiniDestructionPanel", mode.Mode == DesktopHudMode.Destruction), ("MiniRallyPanel", mode.Mode == DesktopHudMode.Rally) }) _hudLayout.Named[name].IsVisible = active && _miniHudMode;
        void Text(string name, string value) => ((TextBlock)_hudLayout.Named[name]).Text = value;
        void Both(string full, string mini, string value) { Text(full, value); Text(mini, value); }
        var drifting = mode.DriftPhase != DriftScorer.State.Idle;
        Both("DriftChainText", "MiniDriftChainText", drifting ? mode.ChainPoints.ToString("N0", L.Culture) : "0");
        var chainColor = mode.DriftPhase switch { DriftScorer.State.Drifting => Teal,
            DriftScorer.State.Linking => new SolidColorBrush(Color.Parse("#ffd93d")),
            _ => new SolidColorBrush(Color.Parse("#80ffffff")) };
        ((TextBlock)_hudLayout.Named["DriftChainText"]).Foreground = chainColor;
        ((TextBlock)_hudLayout.Named["MiniDriftChainText"]).Foreground = chainColor;
        Both("DriftMultiplierText", "MiniDriftMultiplierText", drifting && mode.Multiplier > 1
            ? "×" + mode.Multiplier.ToString("0.##", L.Culture) : "");
        Both("DriftTotalText", "MiniDriftTotalText", mode.DriftPoints.ToString("N0", L.Culture));
        Both("DriftBestText", "MiniDriftBestText", mode.DriftBest.ToString("N0", L.Culture));
        var angle = Math.Abs(mode.SlipAngle);
        Both("DriftAngleText", "MiniDriftAngleText", angle >= DriftScorer.EndAngleDeg ? angle.ToString("0", L.Culture) + "°" : "");
        Text("DriftWallText", mode.WallDistance is double wall && wall < DriftScorer.WallBonusDistance ? "▐" + wall.ToString("0.0", L.Culture) : "");
        Text("DriftTandemText", mode.OtherDistance is double other && other <= DriftScorer.TandemMaxGap ? "»" + other.ToString("0.0", L.Culture) : "");
        Both("DestructionScoreText", "MiniDestructionScoreText", mode.DestructionPoints.ToString("N0", L.Culture));
        Both("StyleScoreText", "MiniStyleScoreText", mode.StylePoints.ToString("N0", L.Culture));
        var seconds = double.IsFinite(mode.RallyTime) ? Math.Max(0, mode.RallyTime) : 0;
        Both("RallyTimeText", "MiniRallyTimeText", $"{(int)(seconds / 60)}:{(seconds % 60).ToString("00.0", System.Globalization.CultureInfo.InvariantCulture)}");
        string Km(double metres) => (metres / 1000).ToString("0.0", L.Culture);
        var distance = mode.RallyPhase == RallyStageTracker.State.Waiting && mode.RallyDistance <= 0 ? L.Get("ui.rally.waiting")
            : mode.RallyLength is double length && double.IsFinite(length)
                ? L.Get("ui.rally.distance_of", Km(mode.RallyDistance), Km(length))
                : L.Get("ui.rally.distance", Km(mode.RallyDistance));
        Both("RallyDistanceText", "MiniRallyDistanceText", distance);
        var delta = mode.RallyDelta is double value && double.IsFinite(value) ? value : (double?)null;
        Both("RallyDeltaText", "MiniRallyDeltaText", delta.HasValue
            ? (delta.Value >= 0 ? "+" : "−") + Math.Abs(delta.Value).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "");
        var deltaColor = delta <= 0 ? Teal : Red;
        ((TextBlock)_hudLayout.Named["RallyDeltaText"]).Foreground = deltaColor;
        ((TextBlock)_hudLayout.Named["MiniRallyDeltaText"]).Foreground = deltaColor;
        var timeColor = mode.RallyPhase switch
        {
            RallyStageTracker.State.Running => Brushes.White,
            RallyStageTracker.State.Finished => delta.HasValue ? deltaColor : Brushes.White,
            _ => new SolidColorBrush(Color.Parse("#80ffffff"))
        };
        ((TextBlock)_hudLayout.Named["RallyTimeText"]).Foreground = timeColor;
        ((TextBlock)_hudLayout.Named["MiniRallyTimeText"]).Foreground = timeColor;
        var split = mode.RallySplitDelta is double s && double.IsFinite(s)
            ? (s >= 0 ? "+" : "−") + Math.Abs(s).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "";
        Text("RallySplitText", mode.RallySplits > 0 && split.Length > 0 ? L.Get("ui.rally.split_short", mode.RallySplits, split) : "");
        var condition = mode.Condition is { } c && mode.ConditionArea is { } area
            ? c == CarCondition.Good ? L.Get("ui.rally.condition_ok")
                : L.Get(c == CarCondition.Critical ? "ui.rally.condition_critical" : "ui.rally.condition_damaged",
                    L.Get("ui.rally.area_" + area.ToString().ToLowerInvariant())) : "";
        Both("RallyConditionText", "MiniRallyConditionText", condition);
        var conditionColor = mode.Condition switch { CarCondition.Critical => Red,
            CarCondition.Damaged => new SolidColorBrush(Color.Parse("#ff8c42")), _ => Teal };
        ((TextBlock)_hudLayout.Named["RallyConditionText"]).Foreground = conditionColor;
        ((TextBlock)_hudLayout.Named["MiniRallyConditionText"]).Foreground = conditionColor;
        var progress = mode.RallyProgress is double p && double.IsFinite(p) ? Math.Clamp(p, 0, 1) : 0;
        _hudLayout.Named["RallyProgressFill"].Width = 130 * progress;
        _hudLayout.Named["MiniRallyProgressFill"].Width = 124 * progress;
        var meter = double.IsFinite(mode.DestructionMeter) ? Math.Clamp(mode.DestructionMeter, 0, 1) : 0;
        _hudLayout.Named["DestructionMeterFill"].Width = 130 * meter;
        Text("DestructionMeterText", L.Get("ui.destruction.meter", (meter * 100).ToString("0", L.Culture)));
        UpdateCartoon(mode);
    }
    private readonly Queue<string> _hudInfoHistory = new();
    private bool _hudInfoHover;
    private int _hudHoverGeneration;
    private string _latestStatus = "";
    private void AppendHudMessage(string message)
    {
        if (message.Length == 0 || _hudInfoHistory.LastOrDefault() == message) return;
        _hudInfoHistory.Enqueue(message); while (_hudInfoHistory.Count > 80) _hudInfoHistory.Dequeue();
        _status.Text = string.Join("\n", _hudInfoHistory);
        if (!_hudInfoHover) _hudMessageScroll?.ScrollToEnd();
    }
    private static double Percent(double value) => double.IsFinite(value) ? Math.Clamp(value * 100, 0, 100) : 0;
    private void UpdateHudRating(string? safetyClass, int? xp)
    {
        var badge = _hudLayout.Named["HudRatingBadge"];
        badge.IsVisible = safetyClass != null && xp.HasValue;
        if (!badge.IsVisible) return;
        var safety = (TextBlock)_hudLayout.Named["HudSafetyBadge"];
        safety.Text = "🛡" + safetyClass;
        safety.Foreground = new SolidColorBrush(Color.Parse(safetyClass switch
        { "S" => "#ffd700", "A" => "#4ecdc4", "B" => "#ffffff", "C" => "#ffd93d", "D" => "#ff6b6b", _ => "#ffffff" }));
        var value = xp!.Value;
        var formatted = value >= 10_000 ? (value / 1000).ToString(L.Culture) + "K"
            : value >= 1000 ? (value / 1000d).ToString("F1", L.Culture) + "K" : value.ToString(L.Culture);
        ((TextBlock)_hudLayout.Named["HudXpBadge"]).Text = "⭐" + formatted;
    }
}
