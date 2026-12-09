using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace PitCrewSharp.LinuxApp.Views;

public sealed record PlotSample(double Distance, double Speed, double Throttle, double Brake);

/// <summary>Native retained control: no browser or JavaScript, bounded point count and finite coordinates.</summary>
public sealed class TelemetryPlot : Control
{
    private IReadOnlyList<PlotSample> _samples = [];
    private IReadOnlyList<PlotSample> _reference = [];
    private double _zoom = 1, _center = .5;
    public bool Live { get; set; }
    public bool PedalsOnly { get; set; }
    public int SampleCount => _samples.Count;
    public TelemetryPlot()
    {
        ClipToBounds = true;
        PointerWheelChanged += (_, e) =>
        {
            if (Live) return;
            _center = Math.Clamp(e.GetPosition(this).X / Math.Max(1, Bounds.Width), 0, 1);
            _zoom = Math.Clamp(_zoom * (e.Delta.Y > 0 ? 1.4 : 1 / 1.4), 1, 30); InvalidateVisual(); e.Handled = true;
        };
        PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed) { _zoom = 1; _center = .5; InvalidateVisual(); } };
    }
    public void SetSamples(IReadOnlyList<PlotSample> samples, IReadOnlyList<PlotSample>? reference = null)
    { _samples = samples; _reference = reference ?? []; InvalidateVisual(); }
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var rect = new Rect(Bounds.Size).Deflate(PedalsOnly ? 1 : 8);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        context.FillRectangle(new SolidColorBrush(Color.Parse(PedalsOnly ? "#15ffffff" : "#0b1324")), new Rect(Bounds.Size));
        var gridPen = new Pen(new SolidColorBrush(Color.Parse("#304059")), 1);
        for (int i = 1; i < 5; i++) context.DrawLine(gridPen, new Point(rect.Left, rect.Top + rect.Height * i / 5), new Point(rect.Right, rect.Top + rect.Height * i / 5));
        if (_samples.Count < 2) return;
        double maxX = Math.Max(1, _samples.Max(s => s.Distance));
        double maxSpeed = Math.Max(100, _samples.Concat(_reference).Max(s => double.IsFinite(s.Speed) ? s.Speed : 0));
        if (!PedalsOnly)
        {
            Draw(_reference, s => s.Speed / maxSpeed, new Pen(Brushes.Gray, 2));
            Draw(_samples, s => s.Speed / maxSpeed, new Pen(Brushes.DeepSkyBlue, 2));
        }
        Draw(_samples, s => s.Throttle, new Pen(Brushes.LimeGreen, 1.5));
        Draw(_samples, s => s.Brake, new Pen(Brushes.IndianRed, 1.5));
        void Draw(IReadOnlyList<PlotSample> samples, Func<PlotSample, double> value, Pen pen)
        {
            Point? last = null;
            var stride = Math.Max(1, samples.Count / 2500);
            for (int i = 0; i < samples.Count; i += stride)
            {
                var sample = samples[i]; var y = value(sample);
                if (!double.IsFinite(sample.Distance) || !double.IsFinite(y)) { last = null; continue; }
                var x = (sample.Distance / maxX - _center) * _zoom + .5;
                var point = new Point(rect.Left + x * rect.Width, rect.Bottom - Math.Clamp(y, 0, 1) * rect.Height);
                if (last is { } previous && x is > -.1 and < 1.1) context.DrawLine(pen, previous, point);
                last = point;
            }
        }
    }
}
