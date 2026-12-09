using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.LinuxApp.Views;

/// <summary>The Windows HUD's two wheels per side: three temperature zones and an inner brake disc.</summary>
public sealed class HudTyres : Control
{
    public bool RightSide { get; init; }
    private TelemetryData? _frame;
    public HudTyres() { Width = 38; Height = 65; ClipToBounds = true; }
    public void Update(TelemetryData? frame) { _frame = frame; InvalidateVisual(); }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        for (var row = 0; row < 2; row++)
        {
            var index = row * 2 + (RightSide ? 1 : 0);
            var y = row == 0 ? 10d : 44d;
            var wheelX = RightSide ? 17d : 0d;
            var brakeX = RightSide ? 7d : 30d;
            var temp = _frame?.TyreTemp.ElementAtOrDefault(index) ?? 0;
            var brush = _frame == null ? new SolidColorBrush(Color.Parse("#333333")) : Temperature(temp);
            for (var zone = 0; zone < 3; zone++)
            {
                var values = zone == 0 ? _frame?.TyreTempLeft : zone == 1 ? _frame?.TyreTempCenter : _frame?.TyreTempRight;
                var value = values?.ElementAtOrDefault(index) ?? 0;
                dc.FillRectangle(value > 0 ? Temperature(value) : brush, new Rect(wheelX + zone * 7, y, 6, 17), 1);
            }
            Text(dc, _frame == null ? "—" : temp.ToString("0", PitCrewSharp.Services.Localization.L.Culture) + "°", wheelX, y - 10, 9, brush);
            var brake = _frame?.BrakeTemp.ElementAtOrDefault(index) ?? 0;
            dc.DrawEllipse(_frame == null ? brush : Temperature(brake / 5), new Pen(Brushes.Gray, .5), new Point(brakeX, y + 8.5), 4, 4);
        }
    }
    private static IBrush Temperature(double value) => new SolidColorBrush(Color.Parse(value < 50 ? "#4ca6df" : value < 75 ? "#4ecdc4" : value < 100 ? "#79d36b" : value < 115 ? "#ffd166" : "#e63946"));
    internal static void Text(DrawingContext dc, string value, double x, double y, double size, IBrush brush)
        => dc.DrawText(new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, size, brush), new Point(x, y));
}
