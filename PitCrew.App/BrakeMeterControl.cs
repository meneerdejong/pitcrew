using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The brake trainer's meter on top of the HUD (13 December 2026, <see cref="BrakeTrainer"/>): left the word "Brake", then a
/// horizontal bar of the brake pedal (0 to 100 percent) with the green zone to keep it in, a white line at the target and a
/// small arrow where the target is going (the bleed-off), on the right the pedal in percent. The bar is green in the zone,
/// yellow under it, red over it. Before the brake point the zone of the peak to come is an outline; after the release the
/// bar says how much of the braking zone was in the green. Drawn in code, so a tool can render it to a picture
/// (tools/brake-trainer-test).
/// </summary>
public sealed class BrakeMeterControl : FrameworkElement
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(BrakeMeterState), typeof(BrakeMeterControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>What to show; null draws the empty bar.</summary>
    public BrakeMeterState? State
    {
        get => (BrakeMeterState?)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    private static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Brush brush, double width, DashStyle? dash = null)
    {
        var pen = new Pen(brush, width) { DashStyle = dash ?? DashStyles.Solid };
        pen.Freeze();
        return pen;
    }

    // House colours: the HUD's green (shift light), yellow and racing red
    private static readonly Brush Track = Frozen(0x30, 0xFF, 0xFF, 0xFF);
    private static readonly Brush Tick = Frozen(0x30, 0xFF, 0xFF, 0xFF);
    private static readonly Brush ZoneFill = Frozen(0x70, 0x39, 0xE6, 0x4E);
    private static readonly Brush Green = Frozen(0xFF, 0x39, 0xE6, 0x4E);
    private static readonly Brush Yellow = Frozen(0xFF, 0xFF, 0xD9, 0x3D);
    private static readonly Brush Red = Frozen(0xFF, 0xE6, 0x39, 0x46);
    private static readonly Brush BarGreen = Frozen(0xC0, 0x39, 0xE6, 0x4E);
    private static readonly Brush BarYellow = Frozen(0xC0, 0xFF, 0xD9, 0x3D);
    private static readonly Brush BarRed = Frozen(0xC0, 0xE6, 0x39, 0x46);
    private static readonly Brush Label = Frozen(0x80, 0xFF, 0xFF, 0xFF);
    private static readonly Brush White = Frozen(0xFF, 0xFF, 0xFF, 0xFF);
    private static readonly Pen ZonePen = FrozenPen(Green, 1);
    private static readonly Pen ZoneOutline = FrozenPen(Frozen(0xC0, 0x39, 0xE6, 0x4E), 1, DashStyles.Dash);
    private static readonly Pen TargetPen = FrozenPen(White, 2);
    private static readonly Pen TickPen = FrozenPen(Tick, 1);
    private static readonly Typeface Face = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private FormattedText Text(string text, double size, Brush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 60 || h < 6) return;
        var state = State;

        // Left: the word, right: the pedal in percent (room for "100%" always, so the bar does not move)
        // "Brake", or "Brake (ref)" while the target is the reference lap's (no pass of the driver's own yet); room for both
        var own = Text(L.Get("ui.hud.brake_trainer_label"), 9, Label);
        var reference = Text(L.Get("ui.hud.brake_trainer_label_ref"), 9, Label);
        var label = state?.Source == BrakeTraceSource.Reference ? reference : own;
        double left = Math.Ceiling(Math.Max(own.Width, reference.Width)) + 6;
        dc.DrawText(label, new Point(0, (h - label.Height) / 2));
        double right = Math.Ceiling(Text("100%", 10, White).Width) + 6;
        double x0 = left, x1 = w - right, barW = x1 - x0;
        if (barW < 20) return;
        double y0 = 2, barH = h - 4;
        double X(float p) => x0 + Math.Clamp(p, 0f, 1f) * barW;

        dc.DrawRoundedRectangle(Track, null, new Rect(x0, y0, barW, barH), 3, 3);
        foreach (float q in new[] { 0.25f, 0.5f, 0.75f })
            dc.DrawLine(TickPen, new Point(X(q), y0 + 1), new Point(X(q), y0 + barH - 1));
        if (state == null) return;

        if (state.Phase == BrakeMeterPhase.Result)
        {
            float score = float.IsNaN(state.Score) ? 0f : state.Score;
            var brush = score >= 0.7f ? Green : score >= 0.4f ? Yellow : Red;
            var scoreBar = score >= 0.7f ? BarGreen : score >= 0.4f ? BarYellow : BarRed;
            dc.PushOpacity(0.45);
            dc.DrawRoundedRectangle(scoreBar, null, new Rect(x0, y0, Math.Max(0, X(score) - x0), barH), 3, 3);
            dc.Pop();
            var result = Text(L.Get("ui.hud.brake_trainer_score", (int)MathF.Round(score * 100f)), 10, White);
            dc.DrawText(result, new Point(x0 + (barW - result.Width) / 2, (h - result.Height) / 2));
            return;
        }

        // The green zone: solid in the braking zone, an outline of the peak to come before it
        var zone = new Rect(X(state.Low), y0, Math.Max(2, X(state.High) - X(state.Low)), barH);
        if (state.Phase == BrakeMeterPhase.Braking) dc.DrawRoundedRectangle(ZoneFill, ZonePen, zone, 2, 2);
        else dc.DrawRoundedRectangle(null, ZoneOutline, zone, 2, 2);

        // The pedal: a bar a little thinner than the track, in the colour of the verdict
        var bar = state.Verdict switch { 0 => BarGreen, < 0 => BarYellow, _ => BarRed };
        if (state.Phase == BrakeMeterPhase.Approach && state.Verdict == 0) bar = BarGreen;
        double inset = Math.Max(2, barH * 0.22);
        if (state.Pressure > 0.005f)
            dc.DrawRoundedRectangle(bar, null, new Rect(x0, y0 + inset, Math.Max(2, X(state.Pressure) - x0), barH - 2 * inset), 2, 2);

        if (state.Phase == BrakeMeterPhase.Braking)
        {
            // The target, and an arrow toward where it goes next (left while bleeding off)
            dc.DrawLine(TargetPen, new Point(X(state.Target), y0 - 1), new Point(X(state.Target), y0 + barH + 1));
            float move = state.Next - state.Target;
            if (MathF.Abs(move) >= 0.02f)
            {
                double ax = X(state.Next), dir = move < 0 ? -1 : 1, s = Math.Min(5, barH * 0.45);
                var arrow = new StreamGeometry();
                using (var g = arrow.Open())
                {
                    g.BeginFigure(new Point(ax + dir * s, y0 + barH / 2), true, true);
                    g.LineTo(new Point(ax, y0 + barH / 2 - s), true, false);
                    g.LineTo(new Point(ax, y0 + barH / 2 + s), true, false);
                }
                arrow.Freeze();
                dc.DrawGeometry(White, null, arrow);
            }
        }

        var value = Text($"{(int)MathF.Round(state.Pressure * 100f)}%", 10,
            state.Verdict == 0 ? Green : state.Verdict < 0 && state.Phase == BrakeMeterPhase.Braking ? Yellow : state.Verdict > 0 ? Red : White);
        dc.DrawText(value, new Point(w - value.Width, (h - value.Height) / 2));
    }
}
