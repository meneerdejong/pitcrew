using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Destruction;
using PitCrewSharp.LinuxApp.Views;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>The mini HUD's cartoon and the spotter's glow, driven from the HUD update as MainWindow.MiniHud.cs and MainWindow.SpotterGlow.cs do on Windows. The mini HUD also shows the same timed status and trick bubbles as Windows.</summary>
public sealed partial class MainWindow
{
    private static IBrush Rgb(byte r, byte g, byte b) => new SolidColorBrush(Color.FromRgb(r, g, b));
    private static readonly IBrush CarIdle = Rgb(0x9A, 0xA3, 0xAD), ChainBrush = Rgb(0x4E, 0xCD, 0xC4), LinkingBrush = Rgb(0xFF, 0xD9, 0x3D), WallBrush = Rgb(0xFF, 0x8C, 0x42);
    private static readonly IBrush[] DebrisGrey = { Rgb(0x9A, 0xA3, 0xAD), Rgb(0x5A, 0x5F, 0x66), Rgb(0xFF, 0x8C, 0x42) };
    private static readonly IBrush[] DebrisParts = { Rgb(0xFF, 0xD9, 0x3D), Rgb(0xFF, 0x8C, 0x42), Rgb(0x4E, 0xCD, 0xC4) };
    private static readonly IBrush[] DebrisWreck = { Rgb(0xFF, 0x8C, 0x42), Rgb(0xFF, 0xD9, 0x3D), Rgb(0x9A, 0xA3, 0xAD), Rgb(0xE6, 0x39, 0x46) };
    private double _cartoonMultiplier = 1, _cartoonLean = double.NaN, _cartoonMeter, _cartoonWreck = -1, _cartoonStyle = -1;
    private DateTime _cartoonLastPuff, _cartoonLastCrunch;
    private bool _cartoonPuffLeft;
    private string _driftBubble = "", _trickBubble = "", _shownDriftBubble = "", _shownTrickBubble = "";
    private DateTime _driftBubbleUntil, _trickBubbleUntil;
    private IBrush _driftBubbleBrush = LinkingBrush, _trickBubbleBrush = LinkingBrush;
    private DispatcherTimer? _hudBubbleTimer;
    private DateTime _lastCartoonUpdate;

    private const double HudCornerRadius = 12;
    /// <summary>At most this many glows at once, the closest: a pack around you at the start is not a wall of light.</summary>
    private const int MaxMirrorGlows = 6;
    private readonly Canvas _spotterMirror = new() { Name = "SpotterMirror", IsHitTestVisible = false, ClipToBounds = true, ZIndex = 100 };
    private readonly Dictionary<string, SpotterMirrorGlow> _mirrorGlows = new();
    private readonly System.Diagnostics.Stopwatch _glowClock = System.Diagnostics.Stopwatch.StartNew();
    private double _glowLast;

    private Canvas FxLayer => (Canvas)_hudLayout.Named["MiniFxLayer"];
    private Control Hud(string name) => _hudLayout.Named[name];

    private void UpdateCartoon(DesktopModeSnapshot mode)
    {
        foreach (var item in _host.TakeHudEvents())
        {
            if (item is DriftEvent drift) { NoteDriftBubble(drift); DriftCartoon(drift.Kind); }
            else if (item is StuntEvent stunt) { NoteTrickBubble(stunt); StuntCartoon(stunt.Kind); }
        }
        UpdateDriftCartoon(mode);
        UpdateDestructionCartoon(mode);
    }

    private void UpdateDriftCartoon(DesktopModeSnapshot mode)
    {
        var fx = Hud("MiniDriftPanel").IsEffectivelyVisible;
        var status = mode.Mode == DesktopHudMode.Drift && DateTime.Now < _driftBubbleUntil ? _driftBubble : "";
        ShowBubble("MiniDriftStatusBubble", "MiniDriftStatusText", status, _driftBubbleBrush, fx, ref _shownDriftBubble, 5, 1.6);
        var drifting = mode.DriftPhase != DriftScorer.State.Idle;
        var multiplier = drifting ? mode.Multiplier : 1;
        Hud("MiniDriftMultiplierBadge").IsVisible = multiplier > 1.001;
        if (fx && multiplier > _cartoonMultiplier + 0.01)
        {
            CartoonFx.Pop(Hud("MiniDriftMultiplierBadge"), 1.8);
            CartoonFx.Pop(Hud("MiniDriftChainText"), 1.15);
        }
        _cartoonMultiplier = multiplier;
        ((Avalonia.Controls.Shapes.Shape)Hud("MiniDriftCarBody")).Fill = mode.DriftPhase switch { DriftScorer.State.Drifting => ChainBrush, DriftScorer.State.Linking => LinkingBrush, _ => CarIdle };

        // The car drifts at the angle (no new animation for less than a degree); the chain leans with it, a little.
        var lean = drifting ? Math.Clamp(mode.SlipAngle, -80, 80) : 0;
        if (fx && (double.IsNaN(_cartoonLean) || Math.Abs(lean - _cartoonLean) >= 1))
        {
            CartoonFx.Lean(Hud("MiniDriftCar"), lean);
            CartoonFx.Lean(Hud("MiniDriftChainText"), Math.Clamp(-lean / 8, -6, 6));
            _cartoonLean = lean;
        }

        // Tyre smoke from the rear wheels while sideways, a puff every ~90 ms, left and right in turn.
        if (fx && drifting && Math.Abs(mode.SlipAngle) >= 12 && (DateTime.Now - _cartoonLastPuff).TotalMilliseconds >= 90)
        {
            _cartoonLastPuff = DateTime.Now;
            _cartoonPuffLeft = !_cartoonPuffLeft;
            var car = Hud("MiniDriftCar");
            if (car.TranslatePoint(new Point(_cartoonPuffLeft ? 2 : 16, 27), FxLayer) is { } rear && car.TranslatePoint(new Point(9, 14), FxLayer) is { } centre)
            {
                var back = rear - centre;
                var length = Math.Sqrt(back.X * back.X + back.Y * back.Y);
                if (length > 0.1) back /= length;
                CartoonFx.Puff(FxLayer, rear, back * 11 + new Vector(0, 4));
            }
        }
    }

    private void UpdateDestructionCartoon(DesktopModeSnapshot mode)
    {
        var fx = Hud("MiniDestructionPanel").IsEffectivelyVisible;
        var trick = mode.Mode != DesktopHudMode.Destruction ? ""
            : !mode.HasDestructionData ? L.Get("ui.destruction.needs_beamng")
            : DateTime.Now < _trickBubbleUntil ? _trickBubble
            : mode.ComboActive ? L.Get("ui.stunt.combo_running", mode.ComboTricks, mode.ComboSecondsLeft.ToString("0.0", L.Culture))
            : mode.InAir ? L.Get("ui.stunt.in_air", mode.AirTime.ToString("0.0", L.Culture)) : "";
        var brush = !mode.HasDestructionData ? Red : DateTime.Now < _trickBubbleUntil ? _trickBubbleBrush : LinkingBrush;
        ShowBubble("MiniTrickBubble", "MiniTrickText", trick, brush, fx, ref _shownTrickBubble, 6, 1.7);
        CartoonFx.Bob(Hud("MiniTrickBubble"), fx && mode.InAir && trick.Length > 0);
        // The wreck meter springs to its new width, and wobbles when it jumps.
        var target = 124 * (double.IsFinite(mode.DestructionMeter) ? Math.Clamp(mode.DestructionMeter, 0, 1) : 0);
        if (Math.Abs(target - _cartoonMeter) >= 1)
        {
            if (fx)
            {
                CartoonFx.SpringWidth(Hud("MiniDestructionMeterFill"), target);
                if (target > _cartoonMeter + 4) CartoonFx.Pop(Hud("MiniDestructionMeter"), 1.12, 0.4);
            }
            else CartoonFx.SetWidth(Hud("MiniDestructionMeterFill"), target);
            _cartoonMeter = target;
        }

        // More wreck points: a crunch, a shake and debris (not more than about seven times a second).
        if (fx && _cartoonWreck >= 0 && mode.DestructionPoints > _cartoonWreck && (DateTime.Now - _cartoonLastCrunch).TotalMilliseconds >= 150)
        {
            _cartoonLastCrunch = DateTime.Now;
            CartoonFx.Pop(Hud("MiniDestructionScore"), 1.25, 0.4);
            CartoonFx.Shake(Hud("MiniDestructionScore"), 3, 0.3);
            var bits = Math.Clamp(3 + (int)((mode.DestructionPoints - _cartoonWreck) / 250), 3, 8);
            CartoonFx.Debris(FxLayer, CartoonFx.CentreIn(Hud("MiniDestructionScoreText"), FxLayer), DebrisWreck, bits, 24);
        }
        _cartoonWreck = mode.DestructionPoints;

        if (fx && _cartoonStyle >= 0 && mode.StylePoints > _cartoonStyle)
        {
            CartoonFx.Pop(Hud("MiniStyleScore"), 1.3);
            CartoonFx.Sparkle(FxLayer, CartoonFx.CentreIn(Hud("MiniStyleScoreText"), FxLayer), ChainBrush, 5, 18);
        }
        _cartoonStyle = mode.StylePoints;
    }

    private void ShowBubble(string bubbleName, string textName, string text, IBrush brush, bool fx,
        ref string shown, double tilt, double pop)
    {
        var bubble = (Border)Hud(bubbleName);
        // Opacity reserves the original layout row, matching WPF's Visibility.Hidden.
        bubble.IsVisible = true;
        bubble.IsHitTestVisible = false;
        bubble.Opacity = text.Length == 0 ? 0 : 1;
        ((TextBlock)Hud(textName)).Text = text;
        bubble.Background = brush;
        if (fx && text.Length > 0 && text != shown) { CartoonFx.Tilt(bubble, tilt); CartoonFx.Pop(bubble, pop, 0.6); }
        shown = text;
        if (text.Length > 0) StartBubbleExpiryTimer();
    }

    // Telemetry can stop immediately after an event. Hide its bubble even if no more HUD updates arrive.
    private void StartBubbleExpiryTimer()
    {
        if (_hudBubbleTimer == null)
        {
            _hudBubbleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _hudBubbleTimer.Tick += (_, _) =>
            {
                var now = DateTime.Now;
                var stale = (now - _lastCartoonUpdate).TotalSeconds >= 1;
                if (now >= _driftBubbleUntil || stale)
                { Hud("MiniDriftStatusBubble").Opacity = 0; _shownDriftBubble = ""; }
                if (stale)
                {
                    Hud("MiniTrickBubble").Opacity = 0; _shownTrickBubble = "";
                    CartoonFx.Bob(Hud("MiniTrickBubble"), false);
                }
                if (Hud("MiniDriftStatusBubble").Opacity == 0 && Hud("MiniTrickBubble").Opacity == 0)
                    _hudBubbleTimer.Stop();
            };
        }
        if (!_hudBubbleTimer.IsEnabled) _hudBubbleTimer.Start();
    }

    private void NoteDriftBubble(DriftEvent e)
    {
        var text = e.Kind switch
        {
            DriftEventKind.PartLost => L.Get("ui.drift.part_lost", string.IsNullOrEmpty(e.Text) ? L.Get("ui.drift.part") : e.Text,
                (DriftScorer.PartLostPoints * e.Multiplier * e.Value).ToString("N0", L.Culture)),
            DriftEventKind.Contact when e.Value > 0 => L.Get("ui.drift.clean_touch", e.Value.ToString("N0", L.Culture)),
            DriftEventKind.ChainLostCrash => L.Get("ui.drift.crash"),
            _ => ""
        };
        if (text.Length == 0) return;
        _driftBubble = text; _driftBubbleUntil = DateTime.Now.AddSeconds(3);
        _driftBubbleBrush = e.Kind == DriftEventKind.ChainLostCrash ? Red : e.Kind == DriftEventKind.Contact ? ChainBrush : LinkingBrush;
    }

    private void NoteTrickBubble(StuntEvent e)
    {
        var points = e.Points.ToString("N0", L.Culture);
        var name = L.Get("ui.stunt." + e.Kind.ToString().ToLowerInvariant());
        name = e.Kind switch
        {
            StuntEventKind.Backflip or StuntEventKind.Frontflip or StuntEventKind.BarrelRoll or StuntEventKind.AirSpin when e.Value >= 2 => $"{name} ×{e.Value:0}",
            StuntEventKind.Jump or StuntEventKind.BigAir or StuntEventKind.Wheelie or StuntEventKind.NoseWheelie or StuntEventKind.TwoWheels => $"{name} {e.Value.ToString("0.0", L.Culture)} s",
            _ => name
        };
        _trickBubble = e.Kind switch
        {
            StuntEventKind.ComboBanked => L.Get("ui.stunt.combo_banked", points),
            StuntEventKind.NewBestCombo => L.Get("ui.stunt.new_best_combo", points),
            StuntEventKind.ComboLost => L.Get("ui.stunt.combo_lost", points),
            StuntEventKind.CrashLanding => L.Get("ui.stunt.crash_landing"),
            StuntEventKind.Rollover => L.Get("ui.stunt.rollover", points),
            StuntEventKind.PartLost => L.Get("ui.stunt.part_lost", string.IsNullOrEmpty(e.Text) ? L.Get("ui.drift.part") : e.Text, points),
            StuntEventKind.Crush => L.Get("ui.stunt.crush", points),
            StuntEventKind.Wreck => L.Get("ui.stunt.wreck", points),
            _ => $"{name}  +{points}"
        };
        _trickBubbleBrush = e.Kind switch
        {
            StuntEventKind.ComboBanked or StuntEventKind.NewBestCombo => ChainBrush,
            StuntEventKind.ComboLost or StuntEventKind.CrashLanding or StuntEventKind.Wreck => Red,
            StuntEventKind.Rollover or StuntEventKind.PartLost or StuntEventKind.Crush => WallBrush,
            _ => LinkingBrush
        };
        _trickBubbleUntil = DateTime.Now.AddSeconds(2.5);
    }

    /// <summary>The cartoon of a drift event: sparkles for a banked chain, a shake for a lost one, a spin for a 360.</summary>
    private void DriftCartoon(DriftEventKind kind)
    {
        if (!Hud("MiniDriftPanel").IsEffectivelyVisible) return;
        var (chain, car, best) = (Hud("MiniDriftChainText"), Hud("MiniDriftCar"), Hud("MiniDriftBestText"));
        var chainAt = CartoonFx.CentreIn(chain, FxLayer); var carAt = CartoonFx.CentreIn(car, FxLayer);
        switch (kind)
        {
            case DriftEventKind.ChainBanked: CartoonFx.Stretch(chain); CartoonFx.Sparkle(FxLayer, chainAt, ChainBrush, 7); break;
            case DriftEventKind.NewBestChain: CartoonFx.Stretch(chain, 1.7); CartoonFx.Pop(best, 1.6); CartoonFx.Sparkle(FxLayer, chainAt, LinkingBrush, 12, 34); break;
            case DriftEventKind.ChainLostSpin:
                CartoonFx.Shake(chain, 5); CartoonFx.Spin(car, 0.5);
                CartoonFx.Puff(FxLayer, carAt, new Vector(-8, -6), 10); CartoonFx.Puff(FxLayer, carAt, new Vector(8, -6), 10);
                break;
            case DriftEventKind.ChainLostHit: CartoonFx.Shake(chain, 5); CartoonFx.Shake(car, 4); CartoonFx.Debris(FxLayer, carAt, DebrisGrey, 5, 22); break;
            case DriftEventKind.ChainLostCrash: CartoonFx.Shake(chain, 6); CartoonFx.Shake(car, 6); CartoonFx.Debris(FxLayer, carAt, DebrisWreck, 9, 28); break;
            case DriftEventKind.NearMiss: CartoonFx.Pop(car, 1.35); CartoonFx.Sparkle(FxLayer, carAt, WallBrush, 5, 18); break;
            case DriftEventKind.Tandem: CartoonFx.Pop(chain, 1.15); break;
            case DriftEventKind.Full360: CartoonFx.Spin(car); CartoonFx.Sparkle(FxLayer, carAt, ChainBrush, 8, 22); break;
            case DriftEventKind.PartLost: CartoonFx.Pop(car, 1.3); CartoonFx.Debris(FxLayer, carAt, DebrisParts, 8, 26); break;
            case DriftEventKind.Transition: CartoonFx.Pop(car, 1.15, 0.35); break;
        }
    }

    /// <summary>The cartoon of a stunt event.</summary>
    private void StuntCartoon(StuntEventKind kind)
    {
        if (!Hud("MiniDestructionPanel").IsEffectivelyVisible) return;
        var (style, score) = (Hud("MiniStyleScore"), Hud("MiniDestructionScore"));
        var meterAt = CartoonFx.CentreIn(Hud("MiniTrickBubble").Opacity > 0 ? Hud("MiniTrickBubble") : Hud("MiniDestructionMeter"), FxLayer); var wreckAt = CartoonFx.CentreIn(Hud("MiniDestructionScoreText"), FxLayer);
        switch (kind)
        {
            case StuntEventKind.ComboBanked or StuntEventKind.NewBestCombo:
                CartoonFx.Stretch(style, kind == StuntEventKind.NewBestCombo ? 1.7 : 1.5);
                CartoonFx.Sparkle(FxLayer, CartoonFx.CentreIn(Hud("MiniStyleScoreText"), FxLayer), ChainBrush, 8, 26);
                break;
            case StuntEventKind.ComboLost or StuntEventKind.CrashLanding: CartoonFx.Shake(style, 5); CartoonFx.Debris(FxLayer, meterAt, DebrisGrey, 5, 20); break;
            case StuntEventKind.Rollover: CartoonFx.Spin(score, 0.8); break;
            case StuntEventKind.PartLost: CartoonFx.Debris(FxLayer, wreckAt, DebrisParts, 8, 28); break;
            case StuntEventKind.Crush: CartoonFx.Shake(score, 5); CartoonFx.Debris(FxLayer, wreckAt, DebrisWreck, 6, 24); break;
            case StuntEventKind.Wreck: CartoonFx.Shake(score, 8); CartoonFx.Stretch(score, 1.6); CartoonFx.Debris(FxLayer, wreckAt, DebrisWreck, 12, 32); break;
            default: CartoonFx.Sparkle(FxLayer, meterAt, LinkingBrush, 6, 22); break;
        }
    }

    private void UpdateSpotterGlow()
    {
        var seconds = _glowClock.Elapsed.TotalSeconds;
        var dt = (float)Math.Clamp(seconds - _glowLast, 0, 0.25);
        _glowLast = seconds;
        ShowSpotterGlow(_host.SpotterCars, dt);
    }

    private void ShowSpotterGlow(IReadOnlyList<RaceSpotter.MirrorCar> cars, float dt)
    {
        var shown = new HashSet<string>();
        foreach (var car in cars.OrderByDescending(c => c.Strength).Take(MaxMirrorGlows))
        {
            if (!_mirrorGlows.TryGetValue(car.Key, out var glow))
            {
                _mirrorGlows[car.Key] = glow = new SpotterMirrorGlow();
                _spotterMirror.Children.Add(glow.Shape);
            }
            glow.Follow(car.Lon, car.Lat, car.Strength, car.Near, dt);
            shown.Add(car.Key);
        }
        foreach (var (key, glow) in _mirrorGlows.ToList())
        {
            if (!shown.Contains(key)) glow.Follow(glow.Lon, glow.Lat, 0, glow.Near, dt);
            if (!glow.Gone) continue;
            _spotterMirror.Children.Remove(glow.Shape);
            _mirrorGlows.Remove(key);
        }
        var (width, height) = (_spotterMirror.Bounds.Width, _spotterMirror.Bounds.Height);
        if (width < 1 || height < 1) return;
        if (_spotterMirror.Clip is not RectangleGeometry clip || clip.Rect.Width != width || clip.Rect.Height != height)
            _spotterMirror.Clip = new RectangleGeometry(new Rect(0, 0, width, height), HudCornerRadius, HudCornerRadius);
        foreach (var glow in _mirrorGlows.Values)
        {
            var (x, y) = _host.SpotterPoint(glow.Lon, glow.Lat);
            glow.Paint((x + 1) / 2 * width, (1 - y) / 2 * height);
        }
    }
}
