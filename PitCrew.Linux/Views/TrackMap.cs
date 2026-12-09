using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PitCrewSharp.LinuxApp.Views;

public sealed class TrackMap : Control
{
    private Point[] _points = [];
    public void SetPoints(IEnumerable<Point> points)
    { _points = points.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y)).ToArray(); InvalidateVisual(); }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(new SolidColorBrush(Color.Parse("#0b1324")), new Rect(Bounds.Size));
        if (_points.Length < 2 || Bounds.Width < 30 || Bounds.Height < 30) return;
        var minX = _points.Min(p => p.X); var minY = _points.Min(p => p.Y);
        var width = Math.Max(1, _points.Max(p => p.X) - minX); var height = Math.Max(1, _points.Max(p => p.Y) - minY);
        var scale = Math.Min((Bounds.Width - 24) / width, (Bounds.Height - 24) / height);
        var ox = (Bounds.Width - width * scale) / 2; var oy = (Bounds.Height - height * scale) / 2;
        Point Screen(Point p) => new(ox + (p.X - minX) * scale, oy + (p.Y - minY) * scale);
        var pen = new Pen(Brushes.LightGray, 3); var stride = Math.Max(1, _points.Length / 2200);
        var last = Screen(_points[0]);
        for (int i = stride; i < _points.Length; i += stride)
        { var next = Screen(_points[i]); context.DrawLine(pen, last, next); last = next; }
        context.DrawEllipse(Brushes.IndianRed, null, Screen(_points[0]), 5, 5);
    }
}
