using System.Globalization;
#if PITCREW_AVALONIA_DRAWING
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using Size = Avalonia.Size;
using Vector = Avalonia.Vector;
using Color = Avalonia.Media.Color;
using Colors = Avalonia.Media.Colors;
using FlowDirection = Avalonia.Media.FlowDirection;
using FontStyles = Avalonia.Media.FontStyle;
using FontWeights = Avalonia.Media.FontWeight;
using FontStretches = Avalonia.Media.FontStretch;
using SweepDirection = Avalonia.Media.SweepDirection;
using Brush = PitCrewSharp.LinuxApp.Graphics.DrawingBrush;
using SolidColorBrush = PitCrewSharp.LinuxApp.Graphics.DrawingSolidBrush;
using Brushes = PitCrewSharp.LinuxApp.Graphics.DrawingBrushes;
using Pen = PitCrewSharp.LinuxApp.Graphics.DrawingPen;
using DashStyle = PitCrewSharp.LinuxApp.Graphics.DrawingDashStyle;
using PenLineCap = PitCrewSharp.LinuxApp.Graphics.DrawingLineCap;
using PenLineJoin = PitCrewSharp.LinuxApp.Graphics.DrawingLineJoin;
using StreamGeometry = PitCrewSharp.LinuxApp.Graphics.DrawingStreamGeometry;
using RectangleGeometry = PitCrewSharp.LinuxApp.Graphics.DrawingRectangleGeometry;
using DrawingVisual = PitCrewSharp.LinuxApp.Graphics.DrawingVisual;
using DrawingContext = PitCrewSharp.LinuxApp.Graphics.DrawingContext;
using FormattedText = PitCrewSharp.LinuxApp.Graphics.DrawingText;
using FontFamily = PitCrewSharp.LinuxApp.Graphics.DrawingFontFamily;
using Typeface = PitCrewSharp.LinuxApp.Graphics.DrawingTypeface;
using RotateTransform = PitCrewSharp.LinuxApp.Graphics.DrawingRotation;
using RenderTargetBitmap = PitCrewSharp.LinuxApp.Graphics.DrawingBitmap;
using BitmapSource = PitCrewSharp.LinuxApp.Graphics.DrawingBitmap;
using PixelFormats = PitCrewSharp.LinuxApp.Graphics.DrawingPixelFormats;
#else
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
#endif
using PitCrewSharp.Services.Localization;
using LP = PitCrewSharp.App.CircuitTopViewRenderer.LapPoint;

namespace PitCrewSharp.App;

/// <summary>
/// Configures one channel (data series) within a chart row.
/// </summary>
public class ChartChannel
{
    public string Name { get; set; } = "";
    public Func<LP, double> ValueSelector { get; set; } = _ => 0;
    public Color Lap1Color { get; set; } = Colors.Cyan;
    public Color Lap2Color { get; set; } = Colors.Gold;
    public double LineWidth { get; set; } = 1.2;
    public bool FillBelow { get; set; }
    public byte FillAlpha { get; set; } = 0x18;
    public bool Stepped { get; set; } // staircase for gear
}

/// <summary>
/// Configures one row of the stacked chart.
/// </summary>
public class ChartRowConfig
{
    public string Label { get; set; } = "";
    public ChartChannel[] Channels { get; set; } = Array.Empty<ChartChannel>();
    public double MinY { get; set; }
    public double MaxY { get; set; }       // 0 = auto-compute from data
    public string YUnit { get; set; } = "";
    public int GridLineCount { get; set; } = 4;
}

/// <summary>
/// Renders MoTeC-style stacked telemetry line charts as a BitmapSource.
/// Supports zoom, cursor line synced with playback, hover tooltip, two-lap comparison.
/// </summary>
public class TelemetryChartRenderer
{
    public const int DefaultWidth = 800;
    private const int YAxisWidth = 42;
    private const int ChartRowGap = 2;
    private const int XAxisHeight = 22;
    private const int TopPad = 4;

    // Dark theme colors
    private static readonly Color BgColor = Color.FromRgb(0x0A, 0x0A, 0x18);
    private static readonly Color GridColor = Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF);
    private static readonly Color GridZeroColor = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);
    private static readonly Color LabelColor = Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF);
    private static readonly Color CursorColor = Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF);
    private static readonly Color RowLabelColor = Color.FromArgb(0x50, 0xFF, 0xFF, 0xFF);

    // ── Public state ──
    public List<ChartRowConfig> Rows { get; set; }
    public double ZoomStartDist { get; set; } = -1;
    public double ZoomEndDist { get; set; } = -1;
    public double PlaybackProgress { get; set; } = -1;
    public double HoverProgress { get; set; } = -1;
    public int RowHeight { get; set; } = 80;

    /// <summary>
    /// The corners along the lap (metres from the line, and the name the driver hears: "T3"), drawn as a faint line through
    /// the rows with the number on top, so a trace can be matched to a corner (a request on overtake.gg, 22 November 2026).
    /// </summary>
    public List<(double Dist, string Label)> Corners { get; set; } = new();

    /// <summary>The app's text size (Settings, 1 = normal): the chart's own labels grow with it.</summary>
    public static double TextScale { get; set; } = 1.0;

    // ── Computed (after render) ──
    public double ChartLeftX { get; private set; }
    public double ChartRightX { get; private set; }
    public int LastRenderWidth { get; private set; }
    public int LastRenderHeight { get; private set; }
    public double VisibleStartDist { get; private set; }
    public double VisibleEndDist { get; private set; }

    public TelemetryChartRenderer()
    {
        Rows = CreateDefaultRows();
    }

    // ════════════════════════════════════════════════════════════════
    //  Main render
    // ════════════════════════════════════════════════════════════════

    public BitmapSource? Render(
        List<LP> lap1Points,
        List<LP>? lap2Points = null,
        int width = 0)
    {
        if (lap1Points == null || lap1Points.Count < 10) return null;

        int rw = width > 0 ? width : DefaultWidth;
        int numRows = Rows.Count;
        int totalChartH = numRows * RowHeight + Math.Max(0, numRows - 1) * ChartRowGap;
        int rh = totalChartH + XAxisHeight + TopPad;
        LastRenderWidth = rw;
        LastRenderHeight = rh;

        // Visible distance range
        double maxDist = lap1Points[^1].Dist;
        double distStart = ZoomStartDist >= 0 ? ZoomStartDist : 0;
        double distEnd = ZoomEndDist > distStart ? ZoomEndDist : maxDist;
        if (distEnd <= distStart) distEnd = maxDist;
        VisibleStartDist = distStart;
        VisibleEndDist = distEnd;

        // Chart drawing area
        ChartLeftX = YAxisWidth;
        ChartRightX = rw - 6;
        double chartW = ChartRightX - ChartLeftX;
        if (chartW < 10) return null;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, rw, rh)));

            // Background
            dc.DrawRectangle(new SolidColorBrush(BgColor), null, new Rect(0, 0, rw, rh));

            // Draw each chart row
            double yOff = TopPad;
            for (int ri = 0; ri < Rows.Count; ri++)
            {
                var row = Rows[ri];

                // Auto-compute MaxY if needed
                double maxY = row.MaxY;
                if (maxY <= 0)
                    maxY = AutoMaxY(row, lap1Points, lap2Points, distStart, distEnd);

                double minY = row.MinY;

                // Row background (subtle separator)
                if (ri % 2 == 1)
                    dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x06, 0xFF, 0xFF, 0xFF)),
                        null, new Rect(0, yOff, rw, RowHeight));

                // Grid lines + Y-axis labels
                DrawGridLines(dc, ChartLeftX, yOff, chartW, RowHeight, minY, maxY,
                    row.GridLineCount, row.YUnit);

                // Row label (top-left)
                var lbl = MakeText(row.Label, 8, RowLabelColor, true);
                dc.DrawText(lbl, new Point(ChartLeftX + 3, yOff + 1));

                // Clip to chart area for lines
                dc.PushClip(new RectangleGeometry(
                    new Rect(ChartLeftX, yOff, chartW, RowHeight)));

                // Draw channels
                foreach (var ch in row.Channels)
                {
                    // Lap 2 first (behind)
                    if (lap2Points != null && lap2Points.Count >= 10)
                    {
                        if (ch.FillBelow)
                            DrawChannelFill(dc, ch, lap2Points, ch.Lap2Color, (byte)(ch.FillAlpha / 2),
                                ChartLeftX, yOff, chartW, RowHeight, distStart, distEnd, minY, maxY);
                        DrawChannelLine(dc, ch, lap2Points, ch.Lap2Color,
                            ChartLeftX, yOff, chartW, RowHeight, distStart, distEnd, minY, maxY,
                            ch.Stepped, 0.85);
                    }

                    // Lap 1 on top
                    if (ch.FillBelow)
                        DrawChannelFill(dc, ch, lap1Points, ch.Lap1Color, ch.FillAlpha,
                            ChartLeftX, yOff, chartW, RowHeight, distStart, distEnd, minY, maxY);
                    DrawChannelLine(dc, ch, lap1Points, ch.Lap1Color,
                        ChartLeftX, yOff, chartW, RowHeight, distStart, distEnd, minY, maxY,
                        ch.Stepped, 1.0);
                }

                dc.Pop(); // clip

                yOff += RowHeight + ChartRowGap;
            }

            // Shared X-axis
            DrawXAxis(dc, ChartLeftX, yOff - ChartRowGap, chartW, distStart, distEnd);
            DrawCorners(dc, ChartLeftX, TopPad, chartW, totalChartH, distStart, distEnd);

            // Cursor line (playback position)
            if (PlaybackProgress >= 0 && PlaybackProgress <= 1)
            {
                DrawCursorLine(dc, PlaybackProgress, lap1Points, lap2Points,
                    ChartLeftX, TopPad, chartW, totalChartH, distStart, distEnd);
            }

            // Hover line + tooltip
            if (HoverProgress >= 0 && HoverProgress <= 1)
            {
                DrawHoverLine(dc, HoverProgress, lap1Points,
                    ChartLeftX, TopPad, chartW, totalChartH, distStart, distEnd);
            }

            dc.Pop(); // clip
        }

        var rtb = new RenderTargetBitmap(rw, rh, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    // ════════════════════════════════════════════════════════════════
    //  Drawing helpers
    // ════════════════════════════════════════════════════════════════

    private void DrawChannelLine(DrawingContext dc, ChartChannel ch,
        List<LP> points, Color color,
        double x, double y, double w, double h,
        double distStart, double distEnd, double minY, double maxY,
        bool stepped, double opacity)
    {
        var (si, ei) = FindVisibleRange(points, distStart, distEnd);
        si = Math.Max(0, si - 1);
        ei = Math.Min(points.Count - 1, ei + 1);

        double distRange = distEnd - distStart;
        double yRange = maxY - minY;
        if (distRange <= 0 || yRange <= 0) return;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            bool first = true;
            double prevSy = 0;
            for (int i = si; i <= ei; i++)
            {
                double dist = points[i].Dist;
                double val = ch.ValueSelector(points[i]);
                double sx = x + (dist - distStart) / distRange * w;
                double sy = y + h - (val - minY) / yRange * h;
                sy = Math.Clamp(sy, y, y + h);

                if (first)
                {
                    ctx.BeginFigure(new Point(sx, sy), false, false);
                    first = false;
                }
                else if (stepped)
                {
                    ctx.LineTo(new Point(sx, prevSy), true, false);
                    ctx.LineTo(new Point(sx, sy), true, false);
                }
                else
                {
                    ctx.LineTo(new Point(sx, sy), true, false);
                }
                prevSy = sy;
            }
        }
        geo.Freeze();

        var c = opacity < 1.0 ? Color.FromArgb((byte)(255 * opacity), color.R, color.G, color.B) : color;
        var pen = new Pen(new SolidColorBrush(c), ch.LineWidth)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        dc.DrawGeometry(null, pen, geo);
    }

    private void DrawChannelFill(DrawingContext dc, ChartChannel ch,
        List<LP> points, Color color, byte alpha,
        double x, double y, double w, double h,
        double distStart, double distEnd, double minY, double maxY)
    {
        var (si, ei) = FindVisibleRange(points, distStart, distEnd);
        si = Math.Max(0, si - 1);
        ei = Math.Min(points.Count - 1, ei + 1);

        double distRange = distEnd - distStart;
        double yRange = maxY - minY;
        if (distRange <= 0 || yRange <= 0) return;

        double baselineY = y + h; // bottom of chart = minY

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            // Start at baseline
            double firstSx = x + (points[si].Dist - distStart) / distRange * w;
            ctx.BeginFigure(new Point(firstSx, baselineY), true, true);

            // Top edge (data line)
            for (int i = si; i <= ei; i++)
            {
                double dist = points[i].Dist;
                double val = ch.ValueSelector(points[i]);
                double sx = x + (dist - distStart) / distRange * w;
                double sy = y + h - (val - minY) / yRange * h;
                sy = Math.Clamp(sy, y, y + h);
                ctx.LineTo(new Point(sx, sy), true, false);
            }

            // Back to baseline
            double lastSx = x + (points[ei].Dist - distStart) / distRange * w;
            ctx.LineTo(new Point(lastSx, baselineY), true, false);
        }
        geo.Freeze();

        var fill = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        dc.DrawGeometry(fill, null, geo);
    }

    private void DrawGridLines(DrawingContext dc, double x, double y, double w, double h,
        double minY, double maxY, int count, string unit)
    {
        if (count <= 0) return;

        double yRange = maxY - minY;
        if (yRange <= 0) return;

        var gridPen = new Pen(new SolidColorBrush(GridColor), 0.5);
        var zeroPen = new Pen(new SolidColorBrush(GridZeroColor), 0.8);

        for (int i = 0; i <= count; i++)
        {
            double val = minY + (maxY - minY) * i / count;
            double sy = y + h - (val - minY) / yRange * h;

            // Zero line is brighter
            bool isZero = Math.Abs(val) < yRange * 0.01;
            dc.DrawLine(isZero ? zeroPen : gridPen,
                new Point(x, sy), new Point(x + w, sy));

            // Y-axis label
            string labelStr;
            if (unit == "%")
                labelStr = $"{val * 100:F0}";
            else if (unit == "km/h")
                labelStr = $"{val:F0}";
            else
                labelStr = $"{val:F0}";

            var lbl = MakeText(labelStr, 7, LabelColor);
            dc.DrawText(lbl, new Point(x - lbl.Width - 3, sy - lbl.Height / 2));
        }
    }

    private void DrawXAxis(DrawingContext dc, double x, double y, double w,
        double distStart, double distEnd)
    {
        double range = distEnd - distStart;
        if (range <= 0) return;

        double tickInterval;
        if (range > 5000) tickInterval = 1000;
        else if (range > 2000) tickInterval = 500;
        else if (range > 1000) tickInterval = 200;
        else if (range > 500) tickInterval = 100;
        else if (range > 200) tickInterval = 50;
        else tickInterval = 25;

        double firstTick = Math.Ceiling(distStart / tickInterval) * tickInterval;
        var tickPen = new Pen(new SolidColorBrush(GridColor), 1);

        for (double d = firstTick; d <= distEnd; d += tickInterval)
        {
            double sx = x + (d - distStart) / range * w;
            dc.DrawLine(tickPen, new Point(sx, y), new Point(sx, y + 4));

            var label = MakeText($"{d:F0}m", 7, LabelColor);
            dc.DrawText(label, new Point(sx - label.Width / 2, y + 5));
        }
    }

    private void DrawCorners(DrawingContext dc, double x, double y, double w, double h, double distStart, double distEnd)
    {
        double range = distEnd - distStart;
        if (range <= 0 || Corners.Count == 0) return;
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x38, 0x4E, 0xCD, 0xC4)), 1) { DashStyle = new DashStyle(new double[] { 4, 3 }, 0) };
        double lastRight = double.NegativeInfinity;
        foreach (var (dist, label) in Corners.OrderBy(c => c.Dist))
        {
            if (dist < distStart || dist > distEnd) continue;
            double sx = x + (dist - distStart) / range * w;
            dc.DrawLine(pen, new Point(sx, y), new Point(sx, y + h));
            var text = MakeText(label, 9, Color.FromRgb(0x4E, 0xCD, 0xC4), true);
            double left = sx - text.Width / 2;
            if (left < lastRight + 2) continue;   // two corners close together: the first keeps its label
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0xC0, 0x0A, 0x0A, 0x18)), null,
                new Rect(left - 2, y, text.Width + 4, text.Height));
            dc.DrawText(text, new Point(left, y));
            lastRight = left + text.Width;
        }
    }

    private void DrawCursorLine(DrawingContext dc, double progress,
        List<LP> points, List<LP>? lap2Points,
        double chartX, double chartY, double chartW, double totalH,
        double distStart, double distEnd)
    {
        double maxDist = points[^1].Dist;
        double cursorDist = progress * maxDist;
        if (cursorDist < distStart || cursorDist > distEnd) return;

        double distRange = distEnd - distStart;
        if (distRange <= 0) return;

        double sx = chartX + (cursorDist - distStart) / distRange * chartW;

        // Vertical line
        var pen = new Pen(new SolidColorBrush(CursorColor), 1.0)
        {
            DashStyle = new DashStyle(new double[] { 4, 2 }, 0)
        };
        dc.DrawLine(pen, new Point(sx, chartY), new Point(sx, chartY + totalH));

        // Value readouts at cursor
        var pt = CircuitTopViewRenderer.FindPointAtProgress(points, progress);
        if (pt == null) return;

        double yOff = chartY;
        foreach (var row in Rows)
        {
            // Primary channel value
            double val = row.Channels[0].ValueSelector(pt);
            string valStr = row.YUnit == "%" ? $"{val * 100:F0}%" :
                            row.YUnit == "km/h" ? $"{val:F0}" : $"{val:F1}";
            var txt = MakeText(valStr, 8, CircuitTopViewRenderer.Lap1Color, true);

            // Position: right of cursor if space, otherwise left
            double tx = sx + 4;
            if (tx + txt.Width > chartX + chartW)
                tx = sx - txt.Width - 4;
            dc.DrawText(txt, new Point(tx, yOff + 2));

            yOff += RowHeight + ChartRowGap;
        }
    }

    private void DrawHoverLine(DrawingContext dc, double progress,
        List<LP> points,
        double chartX, double chartY, double chartW, double totalH,
        double distStart, double distEnd)
    {
        double maxDist = points[^1].Dist;
        double hoverDist = progress * maxDist;
        if (hoverDist < distStart || hoverDist > distEnd) return;

        double distRange = distEnd - distStart;
        if (distRange <= 0) return;

        double sx = chartX + (hoverDist - distStart) / distRange * chartW;

        // Thin vertical line
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), 0.5);
        dc.DrawLine(pen, new Point(sx, chartY), new Point(sx, chartY + totalH));

        // Tooltip box
        var pt = CircuitTopViewRenderer.FindPointAtProgress(points, progress);
        if (pt == null) return;

        var lines = new List<string>();
        foreach (var row in Rows)
        {
            double val = row.Channels[0].ValueSelector(pt);
            string valStr = row.YUnit == "%" ? $"{val * 100:F0}%" :
                            row.YUnit == "km/h" ? $"{val:F0}" : $"{val:F1}";
            lines.Add($"{row.Label}: {valStr}");
        }
        lines.Add($"Dist: {hoverDist:F0}m");

        string tooltip = string.Join("\n", lines);
        var ttText = MakeText(tooltip, 8, Colors.White);

        // Position tooltip box
        double boxW = ttText.Width + 8;
        double boxH = ttText.Height + 6;
        double bx = sx + 8;
        if (bx + boxW > chartX + chartW) bx = sx - boxW - 8;
        double by = chartY + 4;

        dc.DrawRoundedRectangle(
            new SolidColorBrush(Color.FromArgb(0xDD, 0x12, 0x12, 0x20)),
            new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), 0.5),
            new Rect(bx, by, boxW, boxH), 3, 3);
        dc.DrawText(ttText, new Point(bx + 4, by + 3));
    }

    // ════════════════════════════════════════════════════════════════
    //  Coordinate conversion (for mouse interaction)
    // ════════════════════════════════════════════════════════════════

    public double ScreenXToProgress(double screenX, double imageActualWidth,
        List<LP> points)
    {
        if (LastRenderWidth <= 0 || imageActualWidth <= 0 || points == null || points.Count < 2)
            return -1;

        double scaleX = LastRenderWidth / imageActualWidth;
        double renderX = screenX * scaleX;
        double chartW = ChartRightX - ChartLeftX;
        if (chartW <= 0) return -1;

        double ratio = Math.Clamp((renderX - ChartLeftX) / chartW, 0, 1);
        double dist = VisibleStartDist + ratio * (VisibleEndDist - VisibleStartDist);
        double maxDist = points[^1].Dist;
        return maxDist > 0 ? Math.Clamp(dist / maxDist, 0, 1) : 0;
    }

    public double ScreenXToDist(double screenX, double imageActualWidth)
    {
        if (LastRenderWidth <= 0 || imageActualWidth <= 0) return -1;

        double scaleX = LastRenderWidth / imageActualWidth;
        double renderX = screenX * scaleX;
        double chartW = ChartRightX - ChartLeftX;
        if (chartW <= 0) return -1;

        double ratio = Math.Clamp((renderX - ChartLeftX) / chartW, 0, 1);
        return VisibleStartDist + ratio * (VisibleEndDist - VisibleStartDist);
    }

    // ════════════════════════════════════════════════════════════════
    //  Auto MaxY
    // ════════════════════════════════════════════════════════════════

    private double AutoMaxY(ChartRowConfig row, List<LP> lap1, List<LP>? lap2,
        double distStart, double distEnd)
    {
        double maxVal = 0;
        var selector = row.Channels[0].ValueSelector;

        var (si, ei) = FindVisibleRange(lap1, distStart, distEnd);
        for (int i = si; i <= ei && i < lap1.Count; i++)
            maxVal = Math.Max(maxVal, selector(lap1[i]));

        if (lap2 != null && lap2.Count >= 10)
        {
            var (s2, e2) = FindVisibleRange(lap2, distStart, distEnd);
            for (int i = s2; i <= e2 && i < lap2.Count; i++)
                maxVal = Math.Max(maxVal, selector(lap2[i]));
        }

        // Round up
        if (row.Label == L.Get("ui.chart.label_gear"))
            return Math.Max(6, Math.Ceiling(maxVal) + 1);

        return Math.Max(50, Math.Ceiling(maxVal / 50) * 50);
    }

    // ════════════════════════════════════════════════════════════════
    //  Utilities
    // ════════════════════════════════════════════════════════════════

    private static (int startIdx, int endIdx) FindVisibleRange(
        List<LP> points, double distStart, double distEnd)
    {
        // Binary search for start
        int lo = 0, hi = points.Count - 1;
        while (lo < hi - 1)
        {
            int mid = (lo + hi) / 2;
            if (points[mid].Dist < distStart) lo = mid;
            else hi = mid;
        }
        int startIdx = lo;

        // Binary search for end
        lo = startIdx;
        hi = points.Count - 1;
        while (lo < hi - 1)
        {
            int mid = (lo + hi) / 2;
            if (points[mid].Dist < distEnd) lo = mid;
            else hi = mid;
        }
        return (startIdx, hi);
    }

    // ════════════════════════════════════════════════════════════════
    //  Default row config
    // ════════════════════════════════════════════════════════════════

    public static List<ChartRowConfig> CreateDefaultRows()
    {
        return new List<ChartRowConfig>
        {
            new()
            {
                Label = L.Get("ui.chart.label_speed"),
                MinY = 0, MaxY = 0, // auto
                YUnit = "km/h",
                GridLineCount = 4,
                Channels = new[]
                {
                    new ChartChannel
                    {
                        Name = L.Get("ui.chart.speed"),
                        ValueSelector = p => p.Speed,
                        Lap1Color = Color.FromRgb(0x00, 0xE5, 0xFF), // cyan
                        Lap2Color = Color.FromRgb(0xFF, 0xD9, 0x3D), // gold
                        LineWidth = 1.5
                    }
                }
            },
            new()
            {
                Label = L.Get("ui.chart.label_throttle"),
                MinY = 0, MaxY = 1,
                YUnit = "%",
                GridLineCount = 4,
                Channels = new[]
                {
                    new ChartChannel
                    {
                        Name = L.Get("ui.chart.throttle"),
                        ValueSelector = p => p.Throttle,
                        Lap1Color = Color.FromRgb(0x4E, 0xCD, 0xC4), // teal
                        Lap2Color = Color.FromRgb(0xA8, 0xE6, 0x7E), // lime green
                        FillBelow = false, FillAlpha = 0x20
                    }
                }
            },
            new()
            {
                Label = L.Get("ui.chart.label_brake"),
                MinY = 0, MaxY = 1,
                YUnit = "%",
                GridLineCount = 4,
                Channels = new[]
                {
                    new ChartChannel
                    {
                        Name = L.Get("ui.chart.brake"),
                        ValueSelector = p => p.Brake,
                        Lap1Color = Color.FromRgb(0xE6, 0x39, 0x46), // red
                        Lap2Color = Color.FromRgb(0xFF, 0x9F, 0x43), // orange
                        FillBelow = false, FillAlpha = 0x20
                    }
                }
            },
            new()
            {
                Label = L.Get("ui.chart.label_steer"),
                MinY = -1, MaxY = 1,
                YUnit = "",
                GridLineCount = 4,
                Channels = new[]
                {
                    new ChartChannel
                    {
                        Name = L.Get("ui.chart.steering"),
                        ValueSelector = p => p.Steering,
                        Lap1Color = Color.FromRgb(0x6C, 0x5C, 0xE7), // purple
                        Lap2Color = Color.FromRgb(0xFD, 0x79, 0xA8), // pink
                    }
                }
            },
            new()
            {
                Label = L.Get("ui.chart.label_gear"),
                MinY = -1, MaxY = 0, // auto
                YUnit = "",
                GridLineCount = 0, // auto for gear
                Channels = new[]
                {
                    new ChartChannel
                    {
                        Name = L.Get("ui.chart.gear"),
                        ValueSelector = p => p.Gear,
                        Lap1Color = Color.FromRgb(0xFF, 0xD9, 0x3D), // gold
                        Lap2Color = Color.FromRgb(0x74, 0xB9, 0xFF), // light blue
                        LineWidth = 1.5,
                        Stepped = true
                    }
                }
            }
        };
    }

    private static FormattedText MakeText(string text, double size, Color color, bool bold = false)
    {
        size *= TextScale;
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            size, new SolidColorBrush(color), 1.0);
    }
}
