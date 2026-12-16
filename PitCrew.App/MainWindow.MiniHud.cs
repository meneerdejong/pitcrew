using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The mini HUD. It is the HUD's own parts in a tighter order: the block of the mode (delta and fuel, or the drift, wreck or
/// stage numbers), left tyres, the gear, right tyres (a car seen from above, the gear where the driver sits), the pedal trace
/// at the HUD's full height, and the buttons in one column. The gear
/// flashes green when it is time to shift up, as in the full HUD. Drift and destruction are cartoons there: a little car
/// that drifts at your angle with smoke behind it, a multiplier badge that bounces, debris when something breaks, a
/// comic bubble for each trick (CartoonFx).
/// </summary>
public partial class MainWindow
{
    // ─── layout ───────────────────────────────────────────────────────────

    /// <summary>
    /// Width of the mini HUD's mode block (MiniModeBlock); meters and bars fill to it. FitMiniWidth makes it as wide as the
    /// part right of the tyres, so the tyres and the gear sit in the middle with as much on either side.
    /// </summary>
    private double MiniBlockWidth => MiniModeBlock.Width is double w && w > 0 ? w : 124;

    private void ApplyMiniLayout(bool mini)
    {
        MiniModeBlock.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(TyreCanvasLeft, mini ? 5 : 6);
        Grid.SetColumn(HudCol5, mini ? 6 : 5);
        Grid.SetColumn(TyreCanvasRight, mini ? 7 : 8);
        Grid.SetColumn(HudCol7, mini ? 8 : 7);
        HudGrid.Margin = mini ? new Thickness(8, 5, 6, 5) : new Thickness(12, 8, 12, 8);
        ApplyBrakeMeterLayout(mini);
        HudCol5.Padding = mini ? new Thickness(7, 1, 7, 1) : new Thickness(12, 4, 12, 4);
        HudCol5.Margin = mini ? new Thickness(3, 0, 3, 0) : new Thickness(8, 0, 8, 0);
        GearText.FontSize = mini ? 26 : 32;
        GearText.MinWidth = mini ? 18 : 26;
        TyreCanvasLeft.Width = TyreCanvasRight.Width = 38;
        TyreCanvasLeft.Height = TyreCanvasRight.Height = 65;
        TyreCanvasLeft.Margin = TyreCanvasRight.Margin = mini ? new Thickness(1, 0, 1, 0) : new Thickness(4, 0, 4, 0);
        HudCol7.Margin = mini ? new Thickness(8, 0, 4, 0) : new Thickness(0);
        PedalCanvas.Width = mini ? 100 : 140;
        PedalCanvas.Height = mini ? 62 : 50;
        PedalCanvas.Margin = mini ? new Thickness(0) : new Thickness(4, 0, 4, 0);
        // Mode, mini/full, minimise, close: a row above the status dots in the full HUD, one column in the mini HUD,
        // tighter there so the four fit its height.
        HudButtons.Rows = mini ? 0 : 1;
        HudButtons.Columns = mini ? 1 : 0;
        foreach (var child in HudButtons.Children)
            if (child is Button button) button.Padding = mini ? new Thickness(4, 0, 4, 0) : new Thickness(2, 1, 2, 1);
    }

    /// <summary>
    /// The mode block as wide as everything right of the tyres (pedal trace, buttons, margin), then the window as wide as
    /// the mini HUD needs: measured rather than guessed.
    /// </summary>
    private void FitMiniWidth()
    {
        if (!_miniHudMode) return;
        var any = new Size(double.PositiveInfinity, double.PositiveInfinity);
        HudCol7.Measure(any);
        double right = HudCol7.DesiredSize.Width + HudGrid.Margin.Right;
        if (HudButtons.Parent is FrameworkElement controls)
        {
            controls.Measure(any);
            right += controls.DesiredSize.Width;
        }
        double block = Math.Round(right - HudGrid.Margin.Left - MiniModeBlock.Margin.Right);
        if (block >= 100)
        {
            MiniModeBlock.Width = block;
            MiniDriftStatusText.MaxWidth = block + 46;   // may run out over the tyres (MainWindow.xaml)
            MiniTrickText.MaxWidth = block - 12;
        }
        MainHudBorder.Measure(any);
        double width = Math.Ceiling(MainHudBorder.DesiredSize.Width);
        if (width < 150) return;
        MinWidth = width;
        Width = width;
    }

    // ─── gear ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The gear, and the box flashing green when shifting up is right: in a real gear, not already in the top one, and
    /// either high in the revs (just under the maximum: the general rule) or at this gear's own shift point when the car's
    /// engine is measured and is past its best before the limiter (<paramref name="shiftRpm"/>, CoachingEngine.UpshiftRpm).
    /// The flash starts a little before the point: the eye and the hand need a moment. Full and mini HUD share the box.
    /// </summary>
    private void ShowGear(int gear, float rpm, float maxRpm, int numGears, float? shiftRpm = null)
    {
        GearText.Text = gear switch { -1 => "R", 0 => "N", _ => gear.ToString(CultureInfo.InvariantCulture) };
        float rpmFrac = maxRpm > 0 ? rpm / maxRpm : 0f;
        bool shiftNow = (rpmFrac >= ShiftFlashRpmFraction || shiftRpm is { } point && rpm >= point * ShiftFlashLead)
                        && gear >= 1 && (numGears <= 0 || gear < numGears);
        // About four times a second, on the clock, whatever the tick rate.
        HudCol5.Background = shiftNow && (DateTime.Now.Millisecond / 125) % 2 == 0 ? GearBoxShift : GearBoxNormal;
    }

    // ─── drift ────────────────────────────────────────────────────────────

    private static readonly Brush MiniCarIdleBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0xA3, 0xAD));
    private static readonly Brush[] DebrisGrey = { Rgb(0x9A, 0xA3, 0xAD), Rgb(0x5A, 0x5F, 0x66), Rgb(0xFF, 0x8C, 0x42) };
    private static readonly Brush[] DebrisParts = { Rgb(0xFF, 0xD9, 0x3D), Rgb(0xFF, 0x8C, 0x42), Rgb(0x4E, 0xCD, 0xC4) };
    private static readonly Brush[] DebrisWreck = { Rgb(0xFF, 0x8C, 0x42), Rgb(0xFF, 0xD9, 0x3D), Rgb(0x9A, 0xA3, 0xAD), Rgb(0xE6, 0x39, 0x46) };

    private static Brush Rgb(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private float _miniDriftMultiplier = 1f;
    private float _miniDriftLean = float.NaN;
    private string _miniDriftStatus = "";
    private DateTime _miniDriftLastPuff;
    private bool _miniPuffLeft;

    /// <param name="slipDeg">The car's slip angle; the little car turns that far.</param>
    private void ShowMiniDrift(string chain, Brush chainBrush, Brush carBrush, float multiplier, bool drifting, float slipDeg,
                               string total, string best, string angle, string status, Brush statusBrush)
    {
        MiniDriftChainText.Text = chain;
        MiniDriftChainText.Foreground = chainBrush;
        MiniDriftCarBody.Fill = carBrush;
        MiniDriftTotalText.Text = total;
        MiniDriftBestText.Text = best;
        MiniDriftAngleText.Text = angle;

        bool fx = MiniDriftPanel.IsVisible;
        var culture = CultureInfo.CurrentCulture;
        MiniDriftMultiplierBadge.Visibility = multiplier > 1.001f ? Visibility.Visible : Visibility.Collapsed;
        MiniDriftMultiplierText.Text = $"×{multiplier.ToString("0.##", culture)}";
        if (fx && multiplier > _miniDriftMultiplier + 0.01f)
        {
            CartoonFx.Pop(MiniDriftMultiplierBadge, 1.8);
            CartoonFx.Pop(MiniDriftChainText, 1.15);
        }
        _miniDriftMultiplier = multiplier;

        // The car drifts at the angle (no new animation for less than a degree); the chain leans with it, a little.
        float lean = drifting ? Math.Clamp(slipDeg, -80f, 80f) : 0f;
        if (fx && (float.IsNaN(_miniDriftLean) || MathF.Abs(lean - _miniDriftLean) >= 1f))
        {
            CartoonFx.Lean(MiniDriftCar, lean);
            CartoonFx.Lean(MiniDriftChainText, Math.Clamp(-lean / 8f, -6f, 6f));
            _miniDriftLean = lean;
        }

        // Tyre smoke from the rear wheels while sideways, a puff every ~90 ms, left and right in turn.
        if (fx && drifting && MathF.Abs(slipDeg) >= 12f && (DateTime.Now - _miniDriftLastPuff).TotalMilliseconds >= 90)
        {
            _miniDriftLastPuff = DateTime.Now;
            _miniPuffLeft = !_miniPuffLeft;
            var rear = MiniDriftCar.TranslatePoint(new Point(_miniPuffLeft ? 2 : 16, 27), MiniFxLayer);
            var centre = MiniDriftCar.TranslatePoint(new Point(9, 14), MiniFxLayer);
            var back = rear - centre;
            if (back.Length > 0.1) back.Normalize();
            CartoonFx.Puff(MiniFxLayer, rear, back * 11 + new Vector(0, 4));
        }

        // A lost part or a crash: a speech bubble that pops up over the totals.
        if (status.Length > 0)
        {
            MiniDriftStatusText.Text = status;
            MiniDriftStatusBubble.Background = statusBrush;
            MiniDriftStatusBubble.Visibility = Visibility.Visible;
            if (fx && status != _miniDriftStatus)
            {
                CartoonFx.Tilt(MiniDriftStatusBubble, 5);
                CartoonFx.Pop(MiniDriftStatusBubble, 1.6, 0.6);
            }
        }
        else
        {
            MiniDriftStatusBubble.Visibility = Visibility.Hidden;   // keeps its row: the block does not jump
        }
        _miniDriftStatus = status;
    }

    private void ResetMiniDrift()
    {
        _miniDriftMultiplier = 1f;
        _miniDriftLean = float.NaN;
        _miniDriftStatus = "";
        MiniDriftMultiplierBadge.Visibility = Visibility.Collapsed;
        MiniDriftStatusBubble.Visibility = Visibility.Hidden;
        MiniDriftCarBody.Fill = MiniCarIdleBrush;
        CartoonFx.Lean(MiniDriftCar, 0);
        CartoonFx.Lean(MiniDriftChainText, 0);
    }

    /// <summary>The cartoon of a drift event: sparkles for a banked chain, a shake for a lost one, a spin for a 360.</summary>
    private void MiniDriftFx(DriftEventKind kind)
    {
        if (!MiniDriftPanel.IsVisible) return;
        var chainAt = CartoonFx.CentreIn(MiniDriftChainText, MiniFxLayer);
        var carAt = CartoonFx.CentreIn(MiniDriftCar, MiniFxLayer);
        switch (kind)
        {
            case DriftEventKind.ChainBanked:
                CartoonFx.Stretch(MiniDriftChainText);
                CartoonFx.Sparkle(MiniFxLayer, chainAt, DriftChainBrush, 7);
                break;
            case DriftEventKind.NewBestChain:
                CartoonFx.Stretch(MiniDriftChainText, 1.7);
                CartoonFx.Pop(MiniDriftBestText, 1.6);
                CartoonFx.Sparkle(MiniFxLayer, chainAt, DriftLinkingBrush, 12, 34);
                break;
            case DriftEventKind.ChainLostSpin:
                CartoonFx.Shake(MiniDriftChainText, 5);
                CartoonFx.Spin(MiniDriftCar, 0.5);
                CartoonFx.Puff(MiniFxLayer, carAt, new Vector(-8, -6), 10);
                CartoonFx.Puff(MiniFxLayer, carAt, new Vector(8, -6), 10);
                break;
            case DriftEventKind.ChainLostHit:
                CartoonFx.Shake(MiniDriftChainText, 5);
                CartoonFx.Shake(MiniDriftCar, 4);
                CartoonFx.Debris(MiniFxLayer, carAt, DebrisGrey, 5, 22);
                break;
            case DriftEventKind.ChainLostCrash:
                CartoonFx.Shake(MiniDriftChainText, 6);
                CartoonFx.Shake(MiniDriftCar, 6);
                CartoonFx.Debris(MiniFxLayer, carAt, DebrisWreck, 9, 28);
                break;
            case DriftEventKind.NearMiss:
                CartoonFx.Pop(MiniDriftCar, 1.35);
                CartoonFx.Sparkle(MiniFxLayer, carAt, DriftWallBrush, 5, 18);
                break;
            case DriftEventKind.Tandem:
                CartoonFx.Pop(MiniDriftChainText, 1.15);
                break;
            case DriftEventKind.Full360:
                CartoonFx.Spin(MiniDriftCar);
                CartoonFx.Sparkle(MiniFxLayer, carAt, DriftChainBrush, 8, 22);
                break;
            case DriftEventKind.PartLost:
                CartoonFx.Pop(MiniDriftCar, 1.3);
                CartoonFx.Debris(MiniFxLayer, carAt, DebrisParts, 8, 26);
                break;
            case DriftEventKind.Transition:
                CartoonFx.Pop(MiniDriftCar, 1.15, 0.35);
                break;
        }
    }

    // ─── destruction ──────────────────────────────────────────────────────

    private float _miniWreckShown = -1, _miniStyleShown = -1;
    private double _miniMeterTarget = -1;
    private string _miniTrickShown = "";
    private DateTime _miniLastCrunch;

    private void ShowMiniDestruction(float meter, float wreckPoints, float stylePoints, string trick, Brush? trickBrush, bool inAir)
    {
        var culture = CultureInfo.CurrentCulture;
        bool fx = MiniDestructionPanel.IsVisible;
        MiniDestructionScoreText.Text = wreckPoints.ToString("N0", culture);
        MiniStyleScoreText.Text = stylePoints.ToString("N0", culture);

        // The wreck meter springs to its new width, and wobbles when it jumps.
        double target = MiniBlockWidth * Math.Clamp(meter, 0f, 1f);
        if (Math.Abs(target - _miniMeterTarget) >= 1)
        {
            if (fx)
            {
                MiniDestructionMeterFill.BeginAnimation(WidthProperty, new DoubleAnimation(target, new Duration(TimeSpan.FromSeconds(0.35)))
                    { EasingFunction = new BackEase { Amplitude = 0.5, EasingMode = EasingMode.EaseOut } }, HandoffBehavior.SnapshotAndReplace);
                if (_miniMeterTarget >= 0 && target > _miniMeterTarget + 4) CartoonFx.Pop(MiniDestructionMeter, 1.12, 0.4);
            }
            else
            {
                MiniDestructionMeterFill.BeginAnimation(WidthProperty, null);
                MiniDestructionMeterFill.Width = target;
            }
            _miniMeterTarget = target;
        }

        // More wreck points: a crunch, a shake and debris (not more than about seven times a second).
        if (fx && _miniWreckShown >= 0 && wreckPoints > _miniWreckShown && (DateTime.Now - _miniLastCrunch).TotalMilliseconds >= 150)
        {
            _miniLastCrunch = DateTime.Now;
            CartoonFx.Pop(MiniDestructionScore, 1.25, 0.4);
            CartoonFx.Shake(MiniDestructionScore, 3, 0.3);
            int bits = Math.Clamp(3 + (int)((wreckPoints - _miniWreckShown) / 250f), 3, 8);
            CartoonFx.Debris(MiniFxLayer, CartoonFx.CentreIn(MiniDestructionScoreText, MiniFxLayer), DebrisWreck, bits, 24);
        }
        _miniWreckShown = wreckPoints;

        if (fx && _miniStyleShown >= 0 && stylePoints > _miniStyleShown)
        {
            CartoonFx.Pop(MiniStyleScore, 1.3);
            CartoonFx.Sparkle(MiniFxLayer, CartoonFx.CentreIn(MiniStyleScoreText, MiniFxLayer), TrickComboBrush, 5, 18);
        }
        _miniStyleShown = stylePoints;

        // The trick in a comic bubble: pops in at a slant, bobs while the truck is in the air.
        if (trick.Length > 0)
        {
            MiniTrickText.Text = trick;
            MiniTrickBubble.Background = trickBrush ?? TrickBrush;
            MiniTrickBubble.Visibility = Visibility.Visible;
            if (fx && trick != _miniTrickShown)
            {
                CartoonFx.Tilt(MiniTrickBubble, 6);
                CartoonFx.Pop(MiniTrickBubble, 1.7, 0.6);
            }
        }
        else
        {
            MiniTrickBubble.Visibility = Visibility.Hidden;   // keeps its row: the block does not jump
        }
        _miniTrickShown = trick;
        CartoonFx.Bob(MiniTrickBubble, fx && inAir && trick.Length > 0);
    }

    private void ResetMiniDestruction()
    {
        _miniWreckShown = -1;
        _miniStyleShown = -1;
        _miniMeterTarget = 0;
        _miniTrickShown = "";
        MiniDestructionMeterFill.BeginAnimation(WidthProperty, null);
        MiniDestructionMeterFill.Width = 0;
        MiniDestructionScoreText.Text = "0";
        MiniStyleScoreText.Text = "0";
        MiniTrickText.Text = "";
        MiniTrickBubble.Visibility = Visibility.Hidden;
        CartoonFx.Bob(MiniTrickBubble, false);
    }

    /// <summary>The cartoon of a stunt event.</summary>
    private void MiniStuntFx(StuntEventKind kind)
    {
        if (!MiniDestructionPanel.IsVisible) return;
        var bubbleAt = MiniTrickBubble.IsVisible
            ? CartoonFx.CentreIn(MiniTrickBubble, MiniFxLayer)
            : CartoonFx.CentreIn(MiniDestructionMeter, MiniFxLayer);
        var wreckAt = CartoonFx.CentreIn(MiniDestructionScoreText, MiniFxLayer);
        switch (kind)
        {
            case StuntEventKind.ComboBanked:
            case StuntEventKind.NewBestCombo:
                CartoonFx.Stretch(MiniStyleScore, kind == StuntEventKind.NewBestCombo ? 1.7 : 1.5);
                CartoonFx.Sparkle(MiniFxLayer, CartoonFx.CentreIn(MiniStyleScoreText, MiniFxLayer), TrickComboBrush,
                    kind == StuntEventKind.NewBestCombo ? 12 : 8, 28);
                break;
            case StuntEventKind.ComboLost:
            case StuntEventKind.CrashLanding:
                CartoonFx.Shake(MiniStyleScore, 5);
                CartoonFx.Debris(MiniFxLayer, bubbleAt, DebrisGrey, 5, 20);
                break;
            case StuntEventKind.Rollover:
                CartoonFx.Spin(MiniDestructionScore, 0.8);
                break;
            case StuntEventKind.PartLost:
                CartoonFx.Debris(MiniFxLayer, wreckAt, DebrisParts, 8, 28);
                break;
            case StuntEventKind.Crush:
                CartoonFx.Shake(MiniDestructionScore, 5);
                CartoonFx.Debris(MiniFxLayer, wreckAt, DebrisWreck, 6, 24);
                break;
            case StuntEventKind.Wreck:
                CartoonFx.Shake(MiniDestructionScore, 8);
                CartoonFx.Stretch(MiniDestructionScore, 1.6);
                CartoonFx.Debris(MiniFxLayer, wreckAt, DebrisWreck, 12, 32);
                break;
            default:
                CartoonFx.Sparkle(MiniFxLayer, bubbleAt, TrickBrush, 6, 22);
                break;
        }
    }

#if DEBUG
    // ─── demo (Debug builds only) ─────────────────────────────────────────
    // PitCrew.exe --hud-demo [race|drift|destruction|rally]: the mini HUD with made-up values, to look at the layout and the
    // cartoons without a game. Only the HUD's display is driven: no session, no recording, no run is saved or sent.

    private DispatcherTimer? _hudDemoTimer;
    private int _hudDemoStep = -1;

    private void StartHudDemoIfAsked()
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "--hud-demo");
        if (i < 0) return;
        string? only = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1].ToLowerInvariant() : null;
        if (!_miniHudMode) MiniHudToggle_Click(this, new RoutedEventArgs());
        var start = DateTime.Now;
        _hudDemoTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _hudDemoTimer.Tick += (_, _) => HudDemoTick((DateTime.Now - start).TotalSeconds, only);
        _hudDemoTimer.Start();
        LogAction("HudDemo", only ?? "all");
    }

    private void HudDemoTick(double t, string? only)
    {
        const double perMode = 14;
        string[] modes = { "race", "drift", "destruction", "rally" };
        string mode = only ?? modes[(int)(t / perMode) % modes.Length];
        double local = only != null ? t : t % perMode;
        var wanted = mode switch
        {
            "drift" => HudModeSetting.Drift,
            "destruction" => HudModeSetting.Destruction,
            "rally" => HudModeSetting.Rally,
            _ => HudModeSetting.Race,
        };
        if (_hudModeSetting != wanted)
        {
            _hudModeSetting = wanted;
            _hudDemoStep = -1;
            ApplyHudModeVisibility();
            ResetMiniDrift();
            ResetMiniDestruction();
        }

        // Gear and revs: up through six gears, every gear ending in the shift flash.
        double cycle = local % 12;
        int gear = Math.Min(6, 1 + (int)(cycle / 1.8));
        double inGear = (cycle % 1.8) / 1.8;
        ShowGear(gear, (float)(6000 + 2600 * inGear), 8500f, 6);
        UpdatePedalGraph(inGear > 0.9 ? 0.2f : 1f, cycle > 10.8 ? 0.85f : 0f);

        // Tyres: the three zones of each tyre warming and cooling a little out of step, a bit of wear.
        var demo = new TelemetryData();
        for (int w = 0; w < 4; w++)
        {
            double phase = local * 0.8 + w;
            demo.TyreTempLeft[w] = (float)(82 + 12 * Math.Sin(phase));
            demo.TyreTempCenter[w] = (float)(86 + 10 * Math.Sin(phase + 0.7));
            demo.TyreTempRight[w] = (float)(80 + 14 * Math.Sin(phase + 1.4));
            demo.TyreWear[w] = (float)(0.1 + 0.05 * w);
            demo.BrakeTemp[w] = (float)(380 + 220 * Math.Max(0, Math.Sin(local * 1.3 + w)));
        }
        UpdateTyreInfo(demo);

        int step = (int)(local * 2);   // half-second steps for the events
        bool newStep = step != _hudDemoStep;
        _hudDemoStep = step;
        var culture = CultureInfo.CurrentCulture;

        switch (mode)
        {
            case "race":
                double delta = Math.Sin(local * 0.6) * 0.42;
                MiniLapText.Text = (delta >= 0 ? "+" : "") + delta.ToString("0.000", culture);
                MiniLapText.Foreground = delta <= 0 ? DriftChainBrush : DriftLostBrush;
                MiniDeltaModeText.Text = L.Get("ui.delta.tag.optimal");
                MiniGapAheadText.Text = $"{1.2 + 0.3 * Math.Sin(local):F2}s";
                MiniGapBehindText.Text = $"{0.8 + 0.2 * Math.Cos(local):F2}s";
                MiniFuelLapsText.Text = L.Get("ui.hud.laps_remaining", 12);
                MiniFuelTimeText.Text = "24:10";
                break;

            case "drift":
            {
                double c = local % 6;                  // a chain of 4.5 s, then the result
                bool drifting = c < 4.5;
                float slip = drifting ? (float)(35 * Math.Sin(c * 1.6)) : 0f;
                float mult = drifting ? 1f + 0.5f * (int)(c / 1.1) : 1f;
                float points = drifting ? (float)(c * 420 * mult) : 0f;
                int chainNo = (int)(local / 6);
                string status = "";
                if (newStep && Math.Abs(c - 2.5) < 0.26 && chainNo % 3 == 1) MiniDriftFx(DriftEventKind.PartLost);
                if (chainNo % 3 == 1 && c > 2.5 && c < 5.5) status = L.Get("ui.drift.part_lost", L.Get("ui.drift.part"), "1.500");
                if (newStep && Math.Abs(c - 1.6) < 0.26) MiniDriftFx(DriftEventKind.Transition);
                if (newStep && Math.Abs(c - 4.5) < 0.26)
                    MiniDriftFx((chainNo % 4) switch
                    {
                        0 => DriftEventKind.ChainBanked,
                        1 => DriftEventKind.NewBestChain,
                        2 => DriftEventKind.ChainLostSpin,
                        _ => DriftEventKind.ChainLostCrash,
                    });
                if (newStep && Math.Abs(c - 3.2) < 0.26 && chainNo % 2 == 0) MiniDriftFx(DriftEventKind.Full360);
                ShowMiniDrift(points.ToString("N0", culture), drifting ? DriftChainBrush : DriftIdleBrush,
                    drifting ? DriftChainBrush : MiniCarIdleBrush, mult, drifting, slip,
                    (chainNo * 5400).ToString("N0", culture), "8.250", drifting ? $"{Math.Abs(slip):0}°" : "",
                    status, DriftPartBrush);
                break;
            }

            case "destruction":
            {
                double c = local % 10;
                float meter = (float)Math.Min(1, c / 9);
                float wreck = (float)(Math.Floor(c / 0.7) * 320);
                float style = (float)(Math.Floor(c / 2.5) * 900);
                bool inAir = c % 5 > 1.5 && c % 5 < 3.2;
                string trick = "";
                Brush brush = TrickBrush;
                if (c % 5 >= 3.2 && c % 5 < 4.8)
                {
                    trick = (int)(c / 5) % 2 == 0 ? $"{L.Get("ui.stunt.backflip")}  +1.200" : L.Get("ui.stunt.combo_banked", "2.400");
                    brush = (int)(c / 5) % 2 == 0 ? TrickBrush : TrickComboBrush;
                }
                else if (inAir)
                {
                    trick = L.Get("ui.stunt.in_air", (c % 5 - 1.5).ToString("0.0", culture));
                }
                if (newStep && Math.Abs(c % 5 - 3.2) < 0.26) MiniStuntFx((int)(c / 5) % 2 == 0 ? StuntEventKind.Backflip : StuntEventKind.ComboBanked);
                if (newStep && Math.Abs(c - 7.5) < 0.26) MiniStuntFx(StuntEventKind.PartLost);
                ShowMiniDestruction(meter, wreck, style, trick, brush, inAir);
                break;
            }

            case "rally":
            {
                double stage = local % 14 + 60;
                MiniRallyTimeText.Text = $"{(int)(stage / 60)}:{stage % 60:00.0}";
                MiniRallyDeltaText.Text = (Math.Sin(local * 0.5) * 1.8).ToString("+0.0;-0.0", culture);
                MiniRallyProgressFill.Width = MiniBlockWidth * Math.Min(1, (local % 14) / 14);
                MiniRallyDistanceText.Text = $"{(local % 14) * 0.8:0.0} / 11.2 km";
                MiniRallyConditionText.Text = "OK";
                break;
            }
        }
    }
#endif
}
