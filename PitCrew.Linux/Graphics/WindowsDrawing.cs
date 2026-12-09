using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using NativeContext = Avalonia.Media.DrawingContext;

namespace PitCrewSharp.LinuxApp.Graphics;

// The Windows renderers below are linked unchanged. Only their drawing surface is adapted to Avalonia.
internal class DrawingBrush(IBrush native) { public IBrush Native { get; } = native; public void Freeze() { } }
internal sealed class DrawingSolidBrush(Color color) : DrawingBrush(new SolidColorBrush(color));
internal static class DrawingBrushes { public static DrawingBrush White { get; } = new(Brushes.White); }
internal sealed class DrawingDashStyle(IEnumerable<double> dashes, double offset)
{ public DashStyle Native { get; } = new(dashes, offset); }
internal enum DrawingLineCap { Flat, Square, Round, Triangle }
internal enum DrawingLineJoin { Miter, Bevel, Round }
internal sealed class DrawingPen(DrawingBrush brush, double thickness)
{
    public DrawingDashStyle? DashStyle { get; set; }
    public DrawingLineCap StartLineCap { get; set; }
    public DrawingLineCap EndLineCap { get; set; }
    public DrawingLineJoin LineJoin { get; set; }
    public Pen Native => new(brush.Native, thickness, DashStyle?.Native, StartLineCap == DrawingLineCap.Round ? PenLineCap.Round : StartLineCap == DrawingLineCap.Square ? PenLineCap.Square : PenLineCap.Flat, (PenLineJoin)(int)LineJoin);
    public void Freeze() { }
}
internal abstract class DrawingGeometry { public abstract Geometry Native { get; } public void Freeze() { } }
internal sealed class DrawingStreamGeometry : DrawingGeometry
{
    private readonly StreamGeometry _native = new();
    public override Geometry Native => _native;
    public DrawingGeometryContext Open() => new(_native.Open());
}
internal sealed class DrawingRectangleGeometry(Rect rect) : DrawingGeometry
{ public override Geometry Native { get; } = new RectangleGeometry(rect); }
internal sealed class DrawingGeometryContext(StreamGeometryContext context) : IDisposable
{
    private bool _active, _closed;
    public void BeginFigure(Point p, bool filled, bool closed)
    { if (_active) context.EndFigure(_closed); context.BeginFigure(p, filled); _active = true; _closed = closed; }
    public void LineTo(Point p, bool stroked, bool smooth) => context.LineTo(p);
    public void ArcTo(Point p, Size size, double rotation, bool large, SweepDirection direction, bool stroked, bool smooth) => context.ArcTo(p, size, rotation, large, direction);
    public void Dispose() { if (_active) context.EndFigure(_closed); context.Dispose(); }
}
internal sealed class DrawingFontFamily(string name)
{
    public FontFamily Native { get; } = new(name == "Segoe UI" ? "avares://PitCrew.Linux/Assets/Fonts/Selawik#Selawik" : name == "Consolas" ? "Consolas,DejaVu Sans Mono" : name);
}
internal sealed class DrawingTypeface(DrawingFontFamily family, FontStyle style, FontWeight weight, FontStretch stretch)
{ public Typeface Native { get; } = new(family.Native, style, weight, stretch); }
internal sealed class DrawingText(string text, CultureInfo culture, FlowDirection direction, DrawingTypeface face, double size, DrawingBrush brush, double pixelsPerDip)
{
    public double PixelsPerDip { get; } = pixelsPerDip;
    public FormattedText Native { get; } = new(text, culture, direction, face.Native, size, brush.Native);
    public double Width => Native.Width;
    public double WidthIncludingTrailingWhitespace => Native.WidthIncludingTrailingWhitespace;
    public double Height => Native.Height;
}
internal sealed class DrawingRotation(double angle, double centerX, double centerY)
{ public Matrix Matrix { get; } = Matrix.CreateTranslation(-centerX, -centerY) * Matrix.CreateRotation(angle * Math.PI / 180) * Matrix.CreateTranslation(centerX, centerY); }
internal sealed class DrawingVisual : Control
{
    public DrawingGroup Drawing { get; } = new();
    public DrawingContext RenderOpen() => new(Drawing.Open());
    public override void Render(NativeContext context) => Drawing.Draw(context);
}
internal sealed class DrawingContext(NativeContext context) : IDisposable
{
    private readonly Stack<IDisposable> _states = new();
    public void DrawLine(DrawingPen pen, Point start, Point end) => context.DrawLine(pen.Native, start, end);
    public void DrawRectangle(DrawingBrush? brush, DrawingPen? pen, Rect rect) => context.DrawRectangle(brush?.Native, pen?.Native, rect);
    public void DrawRoundedRectangle(DrawingBrush? brush, DrawingPen? pen, Rect rect, double rx, double ry) => context.DrawRectangle(brush?.Native, pen?.Native, rect, rx, ry);
    public void DrawEllipse(DrawingBrush? brush, DrawingPen? pen, Point point, double rx, double ry) => context.DrawEllipse(brush?.Native, pen?.Native, point, rx, ry);
    public void DrawGeometry(DrawingBrush? brush, DrawingPen? pen, DrawingGeometry geometry) => context.DrawGeometry(brush?.Native, pen?.Native, geometry.Native);
    public void DrawText(DrawingText text, Point point) => context.DrawText(text.Native, point);
    public void PushClip(DrawingGeometry geometry) => _states.Push(context.PushGeometryClip(geometry.Native));
    public void PushTransform(DrawingRotation rotation) => _states.Push(context.PushTransform(rotation.Matrix));
    public void Pop() => _states.Pop().Dispose();
    public void Dispose() { while (_states.Count > 0) Pop(); context.Dispose(); }
}
internal static class DrawingPixelFormats { public const int Pbgra32 = 0; }
public sealed class DrawingBitmap(int width, int height, double dpiX, double dpiY, int format) : IDisposable
{
    public int Format { get; } = format;
    public RenderTargetBitmap Native { get; } = new(new PixelSize(width, height), new Vector(dpiX, dpiY));
    internal void Render(DrawingVisual visual) { visual.Measure(new Size(width, height)); visual.Arrange(new Rect(0, 0, width, height)); Native.Render(visual); }
    public void Freeze() { }
    public void Dispose() => Native.Dispose();
}
