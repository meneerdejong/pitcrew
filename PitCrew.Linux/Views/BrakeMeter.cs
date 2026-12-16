using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp.Views;

/// <summary>
/// The brake trainer's meter on top of the HUD, drawn as BrakeMeterControl.cs does on Windows (same colours, same places):
/// the pedal as a bar, the green zone to keep it in, a white line at the target and an arrow where it is going.
/// </summary>
public sealed class BrakeMeter : Control
{
    private BrakeMeterState? _state;

    /// <summary>What to show; null draws the empty bar.</summary>
    public BrakeMeterState? State
    {
        get => _state;
        set { if (_state == value) return; _state = value; InvalidateVisual(); }
    }

    private static IBrush Colour(string hex) => new SolidColorBrush(Color.Parse(hex)).ToImmutable();
    private static readonly IBrush Track = Colour("#30FFFFFF"), ZoneFill = Colour("#7039E64E"),
        Green = Colour("#39E64E"), Yellow = Colour("#FFD93D"), Red = Colour("#E63946"),
        BarGreen = Colour("#C039E64E"), BarYellow = Colour("#C0FFD93D"), BarRed = Colour("#C0E63946"),
        Label = Colour("#80FFFFFF"), White = Brushes.White;
    private static readonly IPen ZonePen = new Pen(Green, 1), ZoneOutline = new Pen(BarGreen, 1, DashStyle.Dash),
        TargetPen = new Pen(White, 2), TickPen = new Pen(Track, 1);
    private static readonly Typeface Face = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);

    private static FormattedText Text(string text, double size, IBrush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, brush);

    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 60 || h < 6) return;
        var state = _state;

        // Left the word, with room for "(ref)" too; right the pedal in percent, always with room for 100%
        var own = Text(L.Get("ui.hud.brake_trainer_label"), 9, Label);
        var reference = Text(L.Get("ui.hud.brake_trainer_label_ref"), 9, Label);
        var label = state?.Source == BrakeTraceSource.Reference ? reference : own;
        double x0 = Math.Ceiling(Math.Max(own.Width, reference.Width)) + 6;
        dc.DrawText(label, new Point(0, (h - label.Height) / 2));
        double x1 = w - (Math.Ceiling(Text("100%", 10, White).Width) + 6), barW = x1 - x0;
        if (barW < 20) return;
        double y0 = 2, barH = h - 4;
        double X(float p) => x0 + Math.Clamp(p, 0f, 1f) * barW;

        dc.DrawRectangle(Track, null, new Rect(x0, y0, barW, barH), 3, 3);
        foreach (float q in new[] { 0.25f, 0.5f, 0.75f }) dc.DrawLine(TickPen, new Point(X(q), y0 + 1), new Point(X(q), y0 + barH - 1));
        if (state == null) return;

        if (state.Phase == BrakeMeterPhase.Result)
        {
            float score = float.IsNaN(state.Score) ? 0f : state.Score;
            var scoreBar = score >= 0.7f ? BarGreen : score >= 0.4f ? BarYellow : BarRed;
            using (dc.PushOpacity(0.45)) dc.DrawRectangle(scoreBar, null, new Rect(x0, y0, Math.Max(0, X(score) - x0), barH), 3, 3);
            var result = Text(L.Get("ui.hud.brake_trainer_score", (int)MathF.Round(score * 100f)), 10, White);
            dc.DrawText(result, new Point(x0 + (barW - result.Width) / 2, (h - result.Height) / 2));
            return;
        }

        bool braking = state.Phase == BrakeMeterPhase.Braking;
        var zone = new Rect(X(state.Low), y0, Math.Max(2, X(state.High) - X(state.Low)), barH);
        dc.DrawRectangle(braking ? ZoneFill : null, braking ? ZonePen : ZoneOutline, zone, 2, 2);

        double inset = Math.Max(2, barH * 0.22);
        if (state.Pressure > 0.005f)
            dc.DrawRectangle(state.Verdict switch { 0 => BarGreen, < 0 => BarYellow, _ => BarRed }, null,
                new Rect(x0, y0 + inset, Math.Max(2, X(state.Pressure) - x0), barH - 2 * inset), 2, 2);

        if (braking)
        {
            dc.DrawLine(TargetPen, new Point(X(state.Target), y0 - 1), new Point(X(state.Target), y0 + barH + 1));
            float move = state.Next - state.Target;
            if (MathF.Abs(move) >= 0.02f)
            {
                double ax = X(state.Next), dir = move < 0 ? -1 : 1, s = Math.Min(5, barH * 0.45);
                var arrow = new StreamGeometry();
                using (var g = arrow.Open())
                {
                    g.BeginFigure(new Point(ax + dir * s, y0 + barH / 2), true);
                    g.LineTo(new Point(ax, y0 + barH / 2 - s));
                    g.LineTo(new Point(ax, y0 + barH / 2 + s));
                    g.EndFigure(true);
                }
                dc.DrawGeometry(White, null, arrow);
            }
        }

        var value = Text($"{(int)MathF.Round(state.Pressure * 100f)}%", 10,
            state.Verdict == 0 ? Green : state.Verdict < 0 && braking ? Yellow : state.Verdict > 0 ? Red : White);
        dc.DrawText(value, new Point(w - value.Width, (h - value.Height) / 2));
    }
}
