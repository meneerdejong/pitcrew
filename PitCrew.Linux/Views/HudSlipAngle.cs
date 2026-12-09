using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.LinuxApp.Views;

public sealed class HudSlipAngle : Control
{
    private double _angle;
    public HudSlipAngle() { Width = 44; Height = 66; }
    public void Update(TelemetryData? frame)
    {
        var x = frame?.LocalVelocity.ElementAtOrDefault(0) ?? 0;
        var z = frame?.LocalVelocity.ElementAtOrDefault(2) ?? 0;
        _angle = double.IsFinite(x) && double.IsFinite(z) && Math.Abs(z) > 1 ? Math.Clamp(Math.Atan2(x, Math.Abs(z)) * 180 / Math.PI, -90, 90) : 0;
        InvalidateVisual();
    }
    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        var pen = new Pen(new SolidColorBrush(Color.Parse("#504ecdc4")), 1);
        dc.DrawLine(pen, new Point(22, 34), new Point(22, 8));
        dc.DrawLine(pen, new Point(22, 8), new Point(19, 13)); dc.DrawLine(pen, new Point(22, 8), new Point(25, 13));
        using (dc.PushTransform(Matrix.CreateRotation(_angle * Math.PI / 180, new Point(22, 28))))
        {
            dc.DrawRectangle(new SolidColorBrush(Color.Parse("#15ffffff")), new Pen(Brushes.Gray, 1), new Rect(9, 4, 26, 46), 7, 7);
            dc.FillRectangle(new SolidColorBrush(Color.Parse("#555560")), new Rect(12, 12, 20, 8), 2);
            dc.FillRectangle(new SolidColorBrush(Color.Parse("#555560")), new Rect(12, 37, 20, 5), 2);
            dc.FillRectangle(Brushes.LightGray, new Rect(5, 11, 4, 10), 1); dc.FillRectangle(Brushes.LightGray, new Rect(35, 11, 4, 10), 1);
            dc.FillRectangle(Brushes.LightGray, new Rect(5, 33, 4, 10), 1); dc.FillRectangle(Brushes.LightGray, new Rect(35, 33, 4, 10), 1);
        }
        HudTyres.Text(dc, Math.Abs(_angle).ToString("0") + "°", 14, 53, 9, Brushes.Gray);
    }
}
