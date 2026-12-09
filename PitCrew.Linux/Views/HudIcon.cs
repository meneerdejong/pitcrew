using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PitCrewSharp.LinuxApp.Views;

/// <summary>HUD symbols use native paths so their shape does not depend on an installed emoji font.</summary>
public sealed class HudIcon(string symbol) : Control
{
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        using var scale = dc.PushTransform(Matrix.CreateScale(Bounds.Width / 16, Bounds.Height / 16));
        var white = new SolidColorBrush(Color.Parse("#b8b8c1")); var red = new SolidColorBrush(Color.Parse("#e63946"));
        var pen = new Pen(white, 1.4);
        switch (symbol)
        {
            case "×": dc.DrawLine(pen, new Point(4, 4), new Point(12, 12)); dc.DrawLine(pen, new Point(12, 4), new Point(4, 12)); break;
            case "−": dc.DrawLine(pen, new Point(3, 8), new Point(13, 8)); break;
            case "▬": dc.DrawRectangle(null, pen, new Rect(2, 5, 12, 6), 1, 1); dc.DrawLine(new Pen(red, 2), new Point(4, 8), new Point(12, 8)); break;
            case "▦":
                dc.DrawRectangle(null, pen, new Rect(2, 2, 12, 12), 1, 1);
                for (var i = 0; i < 3; i++) dc.FillRectangle(i == 2 ? red : white, new Rect(4 + i * 3, 9 - i * 2, 2, 3 + i * 2));
                break;
            case "▧":
                dc.DrawLine(pen, new Point(3, 2), new Point(3, 14));
                for (var y = 0; y < 3; y++) for (var x = 0; x < 4; x++)
                    dc.FillRectangle((x + y) % 2 == 0 ? white : new SolidColorBrush(Color.Parse("#303038")), new Rect(4 + x * 2, 3 + y * 2, 2, 2));
                break;
            default:
                dc.DrawEllipse(null, pen, new Point(8, 8), 4, 4); dc.DrawEllipse(null, pen, new Point(8, 8), 1.5, 1.5);
                for (var i = 0; i < 8; i++)
                {
                    var a = i * Math.PI / 4;
                    dc.DrawLine(new Pen(white, 2), new Point(8 + Math.Cos(a) * 4, 8 + Math.Sin(a) * 4), new Point(8 + Math.Cos(a) * 6.5, 8 + Math.Sin(a) * 6.5));
                }
                break;
        }
    }
}
