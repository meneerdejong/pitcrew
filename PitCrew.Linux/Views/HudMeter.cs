using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PitCrewSharp.LinuxApp.Views;

/// <summary>Vertical instrument with fixed native geometry, independent of desktop theme templates.</summary>
public sealed class HudMeter : Control
{
    private double _value;
    private IBrush _foreground = Brushes.Teal;
    public double Value
    {
        get => _value;
        set { _value = double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0; InvalidateVisual(); }
    }
    public IBrush Foreground
    {
        get => _foreground;
        set { _foreground = value; InvalidateVisual(); }
    }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var rect = new Rect(Bounds.Size);
        context.FillRectangle(new SolidColorBrush(Color.Parse("#303037")), rect, 3);
        var height = rect.Height * Value / 100;
        if (height > 0) context.FillRectangle(Foreground, new Rect(0, rect.Height - height, rect.Width, height), 3);
    }
}
