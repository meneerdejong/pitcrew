using System.Globalization;
using System.Linq;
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

namespace PitCrewSharp.App;

/// <summary>
/// Renders a circuit top-view as a BitmapSource using DrawingVisual.
/// Supports heatmap coloring, two-lap comparison, zoom/pan, and playback dot.
/// </summary>
public class CircuitTopViewRenderer
{
    public const int RenderWidth = 600;
    public const int RenderHeight = 250;
    private const double Padding = 30;

    // Colors
    private static readonly Color CorridorStroke = Color.FromArgb(0x20, 0x96, 0xAA, 0xBE);
    private static readonly Color MarkerRed = Color.FromRgb(0xE6, 0x39, 0x46);
    private static readonly Color MarkerYellow = Color.FromRgb(0xFF, 0xD9, 0x3D);
    private static readonly Color MarkerGreen = Color.FromRgb(0x4E, 0xCD, 0xC4);
    private static readonly Color BackgroundColor = Color.FromRgb(0x08, 0x08, 0x14);

    public static readonly Color Lap1Color = Color.FromRgb(0x00, 0xE5, 0xFF);   // Cyan
    public static readonly Color Lap2Color = Color.FromRgb(0xFF, 0xD9, 0x3D);   // Gold

    // Data records
    // tt = tyre temps per corner [FL,FR,RL,RR] each [outer,mid,inner] in °C
    // bt = brake temps per corner [FL,FR,RL,RR] in °C
    public record LapPoint(double X, double Z, double Dist, double Speed, double Throttle, double Brake,
        double Steering = 0, int Gear = 0, double Clutch = 0, double SlipAngle = 0,
        double[][]? TyreTemps = null, double[]? BrakeTemps = null);
    public static List<LapPoint> FromLocalPositions(IEnumerable<PitCrewSharp.Services.LocalLapPositionPoint> points) => points.Select(p =>
        new LapPoint(p.X, p.Z, p.Dist, p.Speed * 3.6, p.Throttle, p.Brake, p.Steering, p.Gear, p.Clutch, 0, p.TyreTemps, p.BrakeTemps)).ToList();
    public record CornerMarker(int CornerNumber, double TimeDelta, double BrakePointDist);

    // State properties (set before calling Render)
    public double Zoom { get; set; } = 1.0;

    /// <summary>The app's text size (Settings, 1 = normal): corner numbers and names grow with it.</summary>
    public static double TextScale { get; set; } = 1.0;

    /// <summary>Labels grow a little as the map is zoomed in, so they stay readable next to the wider track (22 November 2026).</summary>
    private double LabelScale => TextScale * Math.Min(1.8, 1 + (Zoom - 1) * 0.12);
    public double PanX { get; set; }
    public double PanZ { get; set; }
    public double PlaybackProgress { get; set; } = -1;  // 0-1, -1 = no dot
    public bool HeatmapEnabled { get; set; } = true;
    public string Lap1Label { get; set; } = "";
    public string Lap2Label { get; set; } = "";
    public double Lap1Time { get; set; }    // seconds (for timeline display)
    public double Lap2Time { get; set; }    // seconds

    // Auto-follow: camera tracks playback dot when zoomed in
    public bool AutoFollow { get; set; } = true;
    public bool AutoFollowPaused { get; set; }

    /// <summary>Corner screen positions from last render, for click hit-testing.</summary>
    public List<(int CornerNumber, Point ScreenPos)> LastCornerPositions { get; private set; } = new();

    /// <summary>Track shape corners (from server) — used to always show corner numbers.</summary>
    public List<ShapeCorner>? ShapeCorners { get; set; }

    /// <summary>
    /// The corners come from the app's own corner map (lap distances, the circuit's numbers, as Jack says them): they
    /// are placed on the driven lap at their own distance, not along the server's centre line (15 Oct 2026).
    /// </summary>
    public bool CornersAlongLap { get; set; }

    /// <summary>The name of a corner by its number (the circuit's, else its place in the list).</summary>
    private string? ShapeCornerName(int number)
    {
        if (ShapeCorners == null || number <= 0) return null;
        var byNumber = ShapeCorners.FirstOrDefault(c => c.Number == number);
        if (byNumber != null) return byNumber.Name;
        return ShapeCorners.All(c => c.Number == 0) && number <= ShapeCorners.Count ? ShapeCorners[number - 1].Name : null;
    }
    /// <summary>Track centerline coordinates for corner positioning.</summary>
    public List<(double X, double Z)>? ShapeCenterline { get; set; }
    /// <summary>Track length in meters for corner position mapping.</summary>
    public double TrackLengthM { get; set; }

    // World transform info from last render (for mouse → world conversion)
    public double LastCenterX { get; private set; }
    public double LastCenterZ { get; private set; }
    public double LastBaseScale { get; private set; }
    public int LastRenderWidth { get; private set; } = RenderWidth;
    public int LastRenderHeight { get; private set; } = RenderHeight;
    // Track bounds from last render (for pan clamping)
    public double LastMinX { get; private set; }
    public double LastMaxX { get; private set; }
    public double LastMinZ { get; private set; }
    public double LastMaxZ { get; private set; }

    /// <summary>
    /// Renders the circuit to a frozen BitmapSource.
    /// </summary>
    /// <param name="lap1Points">Primary lap data (required, min 10 points).</param>
    /// <param name="corridorLeft">Track corridor left edge (optional).</param>
    /// <param name="corridorRight">Track corridor right edge (optional).</param>
    /// <param name="corners">Corner markers with time deltas (optional).</param>
    /// <param name="lap2Points">Optional second lap for comparison.</param>
    /// <param name="width">Override render width (0 = use RenderWidth).</param>
    /// <param name="height">Override render height (0 = use RenderHeight).</param>
    public BitmapSource? Render(
        List<LapPoint> lap1Points,
        List<(double X, double Z)>? corridorLeft,
        List<(double X, double Z)>? corridorRight,
        List<CornerMarker> corners,
        List<LapPoint>? lap2Points = null,
        int width = 0, int height = 0)
    {
        if (lap1Points == null || lap1Points.Count < 10)
            return null;

        int rw = width > 0 ? width : RenderWidth;
        int rh = height > 0 ? height : RenderHeight;
        LastRenderWidth = rw;
        LastRenderHeight = rh;

        bool hasLap2 = lap2Points != null && lap2Points.Count >= 10;

        // 1. Compute bounds from all lap data
        double minX = double.MaxValue, maxX = double.MinValue;
        double minZ = double.MaxValue, maxZ = double.MinValue;

        void ExpandBounds(IEnumerable<LapPoint> pts)
        {
            foreach (var p in pts)
            {
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Z < minZ) minZ = p.Z;
                if (p.Z > maxZ) maxZ = p.Z;
            }
        }

        ExpandBounds(lap1Points);
        if (hasLap2) ExpandBounds(lap2Points!);

        double rangeX = maxX - minX;
        double rangeZ = maxZ - minZ;
        if (rangeX < 1) rangeX = 1;
        if (rangeZ < 1) rangeZ = 1;

        // Add 5% padding
        minX -= rangeX * 0.05; maxX += rangeX * 0.05;
        minZ -= rangeZ * 0.05; maxZ += rangeZ * 0.05;
        rangeX = maxX - minX;
        rangeZ = maxZ - minZ;

        // 2. Scale with zoom + pan
        double drawW = rw - 2 * Padding;
        double drawH = rh - 2 * Padding;
        double baseScale = Math.Min(drawW / rangeX, drawH / rangeZ);
        double scale = baseScale * Zoom;
        double wcx = (minX + maxX) / 2;
        double wcz = (minZ + maxZ) / 2;

        LastCenterX = wcx;
        LastCenterZ = wcz;
        LastBaseScale = baseScale;
        LastMinX = minX;
        LastMaxX = maxX;
        LastMinZ = minZ;
        LastMaxZ = maxZ;

        Point W2S(double wx, double wz)
        {
            double sx = rw / 2.0 + (wx - wcx - PanX) * scale;
            double sy = rh / 2.0 - (wz - wcz - PanZ) * scale;
            return new Point(sx, sy);
        }

        LastCornerPositions = new List<(int, Point)>();

        // 3. Draw
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, rw, rh)));

            // Background
            dc.DrawRectangle(new SolidColorBrush(BackgroundColor), null,
                new Rect(0, 0, rw, rh));

            // Where the track is: a band along the driven line, and each corner from turn-in to exit a little lighter.
            // Until 22 November 2026 the server's corridor was drawn here, which sat beside the lap on some tracks (another
            // layout's or another game's coordinates); the driven line is always where the track is.
            DrawTrackBand(dc, lap1Points, W2S, scale);

            // Track lines — heatmap only at zoom >= 2 (matching website)
            bool useHeatmap = HeatmapEnabled && Zoom >= 2;
            double lineW = Math.Min(2.2 * Zoom * 0.6, 8); // Dynamic line width

            if (useHeatmap)
            {
                // Faint background outline under heatmap
                if (hasLap2)
                    DrawSolidLine(dc, lap2Points!, W2S, Lap2Color, lineW * 0.5, 0.15);
                DrawSolidLine(dc, lap1Points, W2S, Lap1Color, lineW * 0.5, 0.15);

                // Heatmap lines
                if (hasLap2)
                    DrawHeatmapLine(dc, lap2Points!, W2S, rw, rh, lineW * 0.8, 0.5);
                DrawHeatmapLine(dc, lap1Points, W2S, rw, rh, lineW, 1.0);
            }
            else
            {
                // Solid colored lines at zoom < 2
                if (hasLap2)
                    DrawSolidLine(dc, lap2Points!, W2S, Lap2Color, 2.0, 0.6);
                DrawSolidLine(dc, lap1Points, W2S, Lap1Color, 2.2, 0.9);
            }

            // Start/Finish marker — prominent line across track + checkered dot
            DrawStartFinishMarker(dc, lap1Points, W2S, rw, rh, scale);

            // Corner markers (analysis-based, colored by time delta)
            DrawCornerMarkers(dc, lap1Points, corners, W2S, rw, rh);

            // Shape corner numbers (for corners not covered by analysis markers)
            var analysisNums = corners != null && corners.Count > 0
                ? new HashSet<int>(corners.Select(c => c.CornerNumber))
                : null;
            System.Diagnostics.Debug.WriteLine($"[Circuit] DrawShapeCornerNumbers: ShapeCorners={ShapeCorners?.Count ?? -1}, ShapeCenterline={ShapeCenterline?.Count ?? -1}, TrackLengthM={TrackLengthM:F0}, lapPoints={lap1Points?.Count ?? -1}");
            DrawShapeCornerNumbers(dc, lap1Points, W2S, rw, rh, analysisNums);

            // Playback dots
            if (PlaybackProgress >= 0 && PlaybackProgress <= 1)
            {
                DrawPlaybackDot(dc, lap1Points, PlaybackProgress, W2S, Lap1Color, Lap1Label, rw, rh);
                if (hasLap2)
                    DrawPlaybackDot(dc, lap2Points!, PlaybackProgress, W2S, Lap2Color, Lap2Label, rw, rh);
            }

            // Speed labels removed — corners provide better context

            // Heatmap legend (top-right, matching website)
            if (Zoom >= 2 && HeatmapEnabled)
                DrawHeatmapLegend(dc, rw, rh);

            // Zoom indicator (bottom-right)
            if (Zoom > 1.05)
            {
                var zoomText = MakeText($"{Zoom:F1}x", 11,
                    Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
                dc.DrawText(zoomText, new Point(rw - zoomText.Width - 6, rh - 18));
            }

            // Lap labels (bottom-left, matching website)
            if (!string.IsNullOrEmpty(Lap1Label) || !string.IsNullOrEmpty(Lap2Label))
                DrawLapLabels(dc, rw, rh, hasLap2);

            dc.Pop(); // clip
        }

        // 4. Render to bitmap
        var rtb = new RenderTargetBitmap(rw, rh, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>
    /// Corner name data from pre-stored track shape (CrewChief).
    /// </summary>
    /// <summary>A corner to draw. Number: the circuit's own number (0 = its place in the list).</summary>
    /// <summary>A corner of the track: from turn-in (<paramref name="StartM"/>, the car on the outside) through the apex
    /// (<paramref name="ApexM"/>, on the inside; NaN: halfway) to the exit (<paramref name="EndM"/>, out to the outside).</summary>
    public record ShapeCorner(string Name, float StartM, float EndM, bool IsOvertakingSpot, int Number = 0, float ApexM = float.NaN)
    {
        public float Apex => float.IsNaN(ApexM) ? (StartM + EndM) / 2 : ApexM;
    }

    /// <summary>
    /// Renders only the track shape (centerline outline) without lap data.
    /// Used to show the circuit immediately at session start before any laps are completed.
    /// Gets replaced by the full Render() once telemetry data is available.
    /// </summary>
    /// <param name="centerline">Centerline points as (X, Z) game coordinates.</param>
    /// <param name="corners">Named corners from track shape data (optional).</param>
    /// <param name="trackLengthM">Track length in meters (for corner position mapping).</param>
    /// <param name="width">Override render width.</param>
    /// <param name="height">Override render height.</param>
    public BitmapSource? RenderShapeOnly(
        List<(double X, double Z)> centerline,
        List<ShapeCorner>? corners = null,
        double trackLengthM = 0,
        int width = 0, int height = 0)
    {
        if (centerline == null || centerline.Count < 10)
            return null;

        int rw = width > 0 ? width : RenderWidth;
        int rh = height > 0 ? height : RenderHeight;
        LastRenderWidth = rw;
        LastRenderHeight = rh;

        // 1. Compute bounds
        double minX = double.MaxValue, maxX = double.MinValue;
        double minZ = double.MaxValue, maxZ = double.MinValue;
        foreach (var p in centerline)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Z < minZ) minZ = p.Z;
            if (p.Z > maxZ) maxZ = p.Z;
        }

        double rangeX = maxX - minX;
        double rangeZ = maxZ - minZ;
        if (rangeX < 1) rangeX = 1;
        if (rangeZ < 1) rangeZ = 1;

        minX -= rangeX * 0.05; maxX += rangeX * 0.05;
        minZ -= rangeZ * 0.05; maxZ += rangeZ * 0.05;
        rangeX = maxX - minX;
        rangeZ = maxZ - minZ;

        // 2. Scale
        double drawW = rw - 2 * Padding;
        double drawH = rh - 2 * Padding;
        double baseScale = Math.Min(drawW / rangeX, drawH / rangeZ);
        double scale = baseScale * Zoom;
        double wcx = (minX + maxX) / 2;
        double wcz = (minZ + maxZ) / 2;

        LastCenterX = wcx;
        LastCenterZ = wcz;
        LastBaseScale = baseScale;
        LastMinX = minX;
        LastMaxX = maxX;
        LastMinZ = minZ;
        LastMaxZ = maxZ;

        Point W2S(double wx, double wz)
        {
            double sx = rw / 2.0 + (wx - wcx - PanX) * scale;
            double sy = rh / 2.0 - (wz - wcz - PanZ) * scale;
            return new Point(sx, sy);
        }

        LastCornerPositions = new List<(int, Point)>();

        // 3. Draw
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, rw, rh)));
            dc.DrawRectangle(new SolidColorBrush(BackgroundColor), null, new Rect(0, 0, rw, rh));

            // Track outline — soft gradient-like appearance
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                var first = W2S(centerline[0].X, centerline[0].Z);
                ctx.BeginFigure(first, false, true); // closed = true for loop
                for (int i = 1; i < centerline.Count; i++)
                    ctx.LineTo(W2S(centerline[i].X, centerline[i].Z), true, false);
            }
            geo.Freeze();

            // Track surface (wide, semi-transparent)
            var surfacePen = new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0x64, 0x78, 0x8C)), 12)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawGeometry(null, surfacePen, geo);

            // Track centerline (thin, brighter)
            var centerPen = new Pen(new SolidColorBrush(Color.FromArgb(0xA0, 0x4E, 0xCD, 0xC4)), 2.0)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawGeometry(null, centerPen, geo);

            // S/F marker — prominent line across track + checkered dot
            DrawStartFinishLine(dc, centerline, W2S, rw, rh, scale);

            // Corner name labels (if we have corners + track length to position them)
            if (corners != null && corners.Count > 0 && trackLengthM > 100)
            {
                // Compute cumulative distances along centerline
                var cumDist = new double[centerline.Count];
                cumDist[0] = 0;
                for (int i = 1; i < centerline.Count; i++)
                {
                    double dx = centerline[i].X - centerline[i - 1].X;
                    double dz = centerline[i].Z - centerline[i - 1].Z;
                    cumDist[i] = cumDist[i - 1] + Math.Sqrt(dx * dx + dz * dz);
                }
                double totalDist = cumDist[^1];
                if (totalDist < 1) totalDist = 1;

                int cornerNum = 0;
                foreach (var corner in corners)
                {
                    cornerNum++;
                    // Map corner mid-point (meters) to fraction of track
                    double midM = (corner.StartM + corner.EndM) / 2.0;
                    double frac = midM / trackLengthM;
                    double targetDist = frac * totalDist;

                    // Find position on centerline
                    int idx = 0;
                    for (int i = 1; i < centerline.Count; i++)
                    {
                        if (cumDist[i] >= targetDist) { idx = i; break; }
                    }
                    if (idx == 0 && centerline.Count > 1) idx = 1;

                    var cornerPos = W2S(centerline[idx].X, centerline[idx].Z);
                    if (!IsOnScreen(cornerPos, rw, rh, 30)) continue;

                    LastCornerPositions.Add((cornerNum, cornerPos));

                    // Corner dot with number
                    var dotColor = corner.IsOvertakingSpot
                        ? Color.FromRgb(0xFF, 0xD9, 0x3D)  // Gold for overtaking spots
                        : Color.FromRgb(0x4E, 0xCD, 0xC4); // Teal for normal corners

                    dc.DrawEllipse(
                        new SolidColorBrush(Color.FromArgb(0x40, dotColor.R, dotColor.G, dotColor.B)),
                        null, cornerPos, 7, 7);
                    dc.DrawEllipse(new SolidColorBrush(dotColor),
                        new Pen(Brushes.White, 0.8), cornerPos, 5, 5);

                    // Corner number inside dot
                    var numText = MakeText(cornerNum.ToString(), 8, Colors.White, true);
                    dc.DrawText(numText, new Point(cornerPos.X - numText.Width / 2, cornerPos.Y - numText.Height / 2));

                    // Corner name label above
                    if (!string.IsNullOrEmpty(corner.Name))
                    {
                        var nameText = MakeText(corner.Name, 8, Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
                        dc.DrawText(nameText, new Point(cornerPos.X - nameText.Width / 2, cornerPos.Y - 18));
                    }
                }
            }

            // "Wachten op telemetrie..." label at bottom
            var waitText = MakeText(L.Get("ui.circuit.waiting_lap_data"), 10,
                Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
            dc.DrawText(waitText, new Point(rw / 2.0 - waitText.Width / 2, rh - 20));

            dc.Pop();
        }

        var rtb = new RenderTargetBitmap(rw, rh, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    // ──────────────────────── Heatmap color ────────────────────────

    /// <summary>
    /// Maps throttle/brake to a color. Red=brake, Green=throttle, Yellow=coast.
    /// Matches the website heatmapColor() function exactly.
    /// </summary>
    public static Color GetHeatmapColor(double throttle, double brake)
    {
        if (brake > 0.1)
        {
            double i = Math.Min(1.0, brake);
            return Color.FromRgb(
                (byte)(180 + 75 * i),
                (byte)(40 * (1 - i)),
                (byte)(40 * (1 - i)));
        }
        if (throttle > 0.5)
        {
            double i2 = Math.Min(1.0, (throttle - 0.5) * 2);
            return Color.FromRgb(
                (byte)(100 * (1 - i2)),
                (byte)(180 + 75 * i2),
                (byte)(50 * (1 - i2)));
        }
        double tN = Math.Max(0, throttle) / 0.5;
        return Color.FromRgb(
            (byte)(255 - 60 * tN),
            (byte)(180 + 40 * tN),
            30);
    }

    // ──────────────────────── Drawing helpers ────────────────────────

    private void DrawHeatmapLine(DrawingContext dc, List<LapPoint> points,
        Func<double, double, Point> w2s, int rw, int rh, double lineWidth, double opacity)
    {
        for (int i = 0; i < points.Count - 1; i++)
        {
            var p0 = w2s(points[i].X, points[i].Z);
            var p1 = w2s(points[i + 1].X, points[i + 1].Z);

            // Culling: skip segments fully off-screen
            if ((p0.X < -50 && p1.X < -50) || (p0.X > rw + 50 && p1.X > rw + 50) ||
                (p0.Y < -50 && p1.Y < -50) || (p0.Y > rh + 50 && p1.Y > rh + 50))
                continue;

            double tAvg = (points[i].Throttle + points[i + 1].Throttle) / 2;
            double bAvg = (points[i].Brake + points[i + 1].Brake) / 2;
            var color = GetHeatmapColor(tAvg, bAvg);

            if (opacity < 1.0)
                color = Color.FromArgb((byte)(255 * opacity), color.R, color.G, color.B);

            var pen = new Pen(new SolidColorBrush(color), lineWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawLine(pen, p0, p1);
        }
    }

    private static void DrawSolidLine(DrawingContext dc, List<LapPoint> points,
        Func<double, double, Point> w2s, Color color, double lineWidth, double opacity)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(w2s(points[0].X, points[0].Z), false, false);
            for (int i = 1; i < points.Count; i++)
                ctx.LineTo(w2s(points[i].X, points[i].Z), true, false);
        }
        geo.Freeze();

        var c = opacity < 1.0 ? Color.FromArgb((byte)(255 * opacity), color.R, color.G, color.B) : color;
        var pen = new Pen(new SolidColorBrush(c), lineWidth)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        dc.DrawGeometry(null, pen, geo);
    }

    /// <summary>Half the width of the track band, in metres (a circuit is 10 to 15 m wide).</summary>
    private const double TrackHalfWidthM = 6;

    private double BandHalfPx(double scale) => Math.Max(5, TrackHalfWidthM * scale);

    private void DrawTrackBand(DrawingContext dc, List<LapPoint> lap, Func<double, double, Point> w2s, double scale)
    {
        double width = BandHalfPx(scale) * 2;
        DrawSolidLine(dc, lap, w2s, Color.FromRgb(0x78, 0x8C, 0xA0), width, Zoom >= 2 ? 0.30 : 0.24);
        if (!CornersAlongLap || ShapeCorners == null) return;
        foreach (var c in ShapeCorners)
        {
            if (!(c.EndM > c.StartM + 5)) continue;
            var part = lap.Where(p => p.Dist >= c.StartM && p.Dist <= c.EndM).ToList();
            if (part.Count < 2) continue;
            DrawSolidLine(dc, part, w2s, Color.FromRgb(0x4E, 0xCD, 0xC4), width, 0.30);
        }
    }

    private void DrawCorridor(DrawingContext dc,
        List<(double X, double Z)> left, List<(double X, double Z)> right,
        Func<double, double, Point> w2s)
    {
        double alpha = Zoom >= 2 ? 0.14 : 0.09;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(w2s(left[0].X, left[0].Z), true, true);
            for (int i = 1; i < left.Count; i++)
                ctx.LineTo(w2s(left[i].X, left[i].Z), true, false);
            for (int i = right.Count - 1; i >= 0; i--)
                ctx.LineTo(w2s(right[i].X, right[i].Z), true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(
            new SolidColorBrush(Color.FromArgb((byte)(255 * alpha), 0x64, 0x78, 0x8C)),
            new Pen(new SolidColorBrush(CorridorStroke), 1),
            geo);
    }

    private void DrawCornerMarkers(DrawingContext dc, List<LapPoint> points,
        List<CornerMarker> corners, Func<double, double, Point> w2s, int rw, int rh)
    {
        if (corners == null || corners.Count == 0) return;

        double maxDelta = corners.Max(c => c.TimeDelta);
        if (maxDelta <= 0) maxDelta = 1;

        foreach (var corner in corners)
        {
            var pos = FindPositionByDist(points, corner.BrakePointDist);
            if (pos == null) continue;

            var screenPos = w2s(pos.Value.X, pos.Value.Z);
            if (!IsOnScreen(screenPos, rw, rh, 30)) continue;

            LastCornerPositions.Add((corner.CornerNumber, screenPos));

            double ratio = corner.TimeDelta / maxDelta;
            Color markerColor = ratio > 0.6 ? MarkerRed
                : ratio > 0.25 ? MarkerYellow
                : MarkerGreen;

            double radius = 8 + ratio * 4;

            // Glow
            dc.DrawEllipse(
                new SolidColorBrush(Color.FromArgb(0x40, markerColor.R, markerColor.G, markerColor.B)),
                null, screenPos, radius + 3, radius + 3);

            // Circle
            dc.DrawEllipse(new SolidColorBrush(markerColor),
                new Pen(Brushes.White, 1), screenPos, radius, radius);

            // Corner number
            var numText = MakeText(corner.CornerNumber.ToString(), 10, Colors.White, true);
            dc.DrawText(numText, new Point(screenPos.X - numText.Width / 2, screenPos.Y - numText.Height / 2));

            // Delta label above
            var deltaText = MakeText($"+{corner.TimeDelta:F2}s", 8, markerColor);
            dc.DrawText(deltaText, new Point(screenPos.X - deltaText.Width / 2, screenPos.Y - radius - 14));

            // Corner name from knowledge base (above delta)
            if (ShapeCornerName(corner.CornerNumber) is { } shapeName)
            {
                if (!string.IsNullOrEmpty(shapeName))
                {
                    var nameText = MakeText(shapeName, 8, Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
                    dc.DrawText(nameText, new Point(screenPos.X - nameText.Width / 2, screenPos.Y - radius - 26));
                }
            }
        }
    }

    /// <summary>
    /// Draws corner numbers from track shape data on the full render.
    /// Called when shape corners are available, to always show corner numbers
    /// even when no analysis data exists.
    /// Uses server centerline if available, otherwise falls back to lap telemetry points.
    /// </summary>
    private void DrawShapeCornerNumbers(DrawingContext dc, List<LapPoint> lapPoints,
        Func<double, double, Point> w2s, int rw, int rh,
        HashSet<int>? analysisCornerNumbers = null)
    {
        if (ShapeCorners == null || ShapeCorners.Count == 0)
        {
            System.Diagnostics.Debug.WriteLine("[Circuit] DrawShapeCornerNumbers: BAIL - no ShapeCorners");
            return;
        }

        // Determine positioning source: server centerline or lap telemetry
        bool useServerCenterline = !CornersAlongLap && ShapeCenterline != null && ShapeCenterline.Count >= 10;
        bool useLapPoints = !useServerCenterline && lapPoints != null && lapPoints.Count >= 10;

        System.Diagnostics.Debug.WriteLine($"[Circuit] DrawShapeCornerNumbers: useServer={useServerCenterline}, useLap={useLapPoints}");

        if (!useServerCenterline && !useLapPoints)
        {
            System.Diagnostics.Debug.WriteLine("[Circuit] DrawShapeCornerNumbers: BAIL - no positioning source");
            return;
        }

        // Determine track length: prefer server value, fallback to max lap distance
        double trackLen = TrackLengthM;
        if (trackLen < 100 && useLapPoints)
            trackLen = lapPoints![^1].Dist;
        if (trackLen < 100)
        {
            System.Diagnostics.Debug.WriteLine($"[Circuit] DrawShapeCornerNumbers: BAIL - trackLen={trackLen:F0} too small");
            return;
        }
        // The stored shape falls back to the track's default layout: corners of a layout of another length are not drawn.
        double lapLen = lapPoints is { Count: >= 10 } ? lapPoints[^1].Dist : 0;
        if (!CornersAlongLap && TrackLengthM >= 100 && lapLen >= 100 && Math.Abs(lapLen / TrackLengthM - 1) > 0.06)
        {
            System.Diagnostics.Debug.WriteLine($"[Circuit] DrawShapeCornerNumbers: BAIL - shape {TrackLengthM:F0} m, lap {lapLen:F0} m");
            return;
        }
        System.Diagnostics.Debug.WriteLine($"[Circuit] DrawShapeCornerNumbers: DRAWING {ShapeCorners.Count} corners, trackLen={trackLen:F0}");

        // Build cumulative distance array and position lookup
        double[] cumDist;
        int pointCount;
        Func<int, (double X, double Z)> getPoint;

        if (useServerCenterline)
        {
            pointCount = ShapeCenterline!.Count;
            cumDist = new double[pointCount];
            cumDist[0] = 0;
            for (int i = 1; i < pointCount; i++)
            {
                double dx = ShapeCenterline[i].X - ShapeCenterline[i - 1].X;
                double dz = ShapeCenterline[i].Z - ShapeCenterline[i - 1].Z;
                cumDist[i] = cumDist[i - 1] + Math.Sqrt(dx * dx + dz * dz);
            }
            getPoint = idx => (ShapeCenterline[idx].X, ShapeCenterline[idx].Z);
        }
        else
        {
            // Use lap telemetry points — Dist is meters along track
            pointCount = lapPoints!.Count;
            cumDist = new double[pointCount];
            for (int i = 0; i < pointCount; i++)
                cumDist[i] = lapPoints[i].Dist;
            getPoint = idx => (lapPoints[idx].X, lapPoints[idx].Z);
        }

        double totalDist = cumDist[^1];
        if (totalDist < 1) totalDist = 1;

        int IndexAt(double d)
        {
            for (int i = 1; i < pointCount; i++)
                if (cumDist[i] >= d) return i;
            return pointCount - 1;
        }
        double toLine = CornersAlongLap ? 1 : totalDist / trackLen;   // metres of the corner list to metres of this line
        double bandHalf = BandHalfPx(LastBaseScale * Zoom);
        var placed = new List<Rect>();

        int place = 0;
        foreach (var corner in ShapeCorners)
        {
            place++;
            int cornerNum = corner.Number > 0 ? corner.Number : place;

            // Skip if this corner is already drawn by analysis markers
            if (analysisCornerNumbers != null && analysisCornerNumbers.Contains(cornerNum))
                continue;

            // At the apex (on the driven lap a corner of the app's map sits at its own distance)
            double targetDist = Math.Min(corner.Apex * toLine, totalDist);
            int idx = IndexAt(targetDist);
            var pos = getPoint(idx);
            var cornerPos = w2s(pos.X, pos.Z);
            if (!IsOnScreen(cornerPos, rw, rh, 30)) continue;

            LastCornerPositions.Add((cornerNum, cornerPos));

            // The outside of the bend: away from the middle of the chord from before the apex to after it (the inside of a
            // bend is where that chord runs). On a near-straight piece: to the right of the direction of travel.
            double reach = Math.Max(40, (corner.EndM - corner.StartM) * toLine / 2);
            var before = getPoint(IndexAt(Math.Max(0, targetDist - reach)));
            var after = getPoint(IndexAt(Math.Min(totalDist, targetDist + reach)));
            Point pb = w2s(before.X, before.Z), pa = w2s(after.X, after.Z);
            // (plain numbers: the Linux build draws this with Avalonia's Point, which has no vector arithmetic)
            double ox = cornerPos.X - (pb.X + pa.X) / 2, oy = cornerPos.Y - (pb.Y + pa.Y) / 2;
            if (Math.Sqrt(ox * ox + oy * oy) < 3)
            {
                double ax = pa.X - pb.X, ay = pa.Y - pb.Y;
                (ox, oy) = Math.Sqrt(ax * ax + ay * ay) > 0.1 ? (-ay, ax) : (0, -1);
            }
            double olen = Math.Sqrt(ox * ox + oy * oy);
            ox /= olen; oy /= olen;

            // Teal dot with corner number (gold for overtaking spots)
            var dotColor = corner.IsOvertakingSpot
                ? Color.FromRgb(0xFF, 0xD9, 0x3D)
                : Color.FromRgb(0x4E, 0xCD, 0xC4);
            // "T3" in a pill, with the name under it, beside the track on the outside of the bend and a thin line to the
            // apex (22 November 2026: the pill sat on the line and hid it)
            double s = LabelScale;
            var numText = MakeText($"T{cornerNum}", 10 * s, Color.FromRgb(0x0A, 0x0A, 0x18), true);
            double pw = numText.Width + 8 * s, ph = numText.Height + 2 * s;
            var nameText = string.IsNullOrEmpty(corner.Name) ? null : MakeText(corner.Name, 9.5 * s, Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF));
            double bw = Math.Max(pw, (nameText?.Width ?? 0) + 4), bh = ph + (nameText != null ? nameText.Height + 1 : 0);
            // Far enough out that the block's nearest edge clears the band, then moved further out past a label already drawn
            double gap = bandHalf + 6 * s + Math.Abs(ox) * bw / 2 + Math.Abs(oy) * bh / 2;
            Rect block = default, first = default;
            double sx = -oy, sy = ox;
            bool free = false;
            for (int step = 0; step < 6 && !free; step++, gap += 10 * s)
                foreach (int shift in new[] { 0, 1, -1 })
                {
                    double across = shift * (Math.Abs(sx) * bw + Math.Abs(sy) * bh + 4);
                    double cx = cornerPos.X + ox * gap + sx * across, cy = cornerPos.Y + oy * gap + sy * across;
                    // inside the picture: a label cut off at the edge cannot be read
                    block = new Rect(Math.Clamp(cx - bw / 2, 2, Math.Max(2, rw - bw - 2)),
                                     Math.Clamp(cy - bh / 2, 2, Math.Max(2, rh - bh - 2)), bw, bh);
                    if (step == 0 && shift == 0) first = block;
                    var b = block;
                    if (!placed.Any(r => r.X < b.X + b.Width && b.X < r.X + r.Width && r.Y < b.Y + b.Height && b.Y < r.Y + r.Height))
                    { free = true; break; }
                }
            if (!free) block = first;
            placed.Add(block);

            var leader = new Pen(new SolidColorBrush(Color.FromArgb(0x90, dotColor.R, dotColor.G, dotColor.B)), 1);
            var edge = new Point(Math.Clamp(cornerPos.X, block.X, block.X + block.Width), Math.Clamp(cornerPos.Y, block.Y, block.Y + block.Height));
            double lead = Math.Min(bandHalf, 4);
            dc.DrawLine(leader, new Point(cornerPos.X + ox * lead, cornerPos.Y + oy * lead), edge);
            dc.DrawEllipse(new SolidColorBrush(dotColor), null, cornerPos, 2.2, 2.2);

            var pill = new Rect(block.X + (bw - pw) / 2, block.Top, pw, ph);
            dc.DrawRoundedRectangle(new SolidColorBrush(dotColor), new Pen(Brushes.White, 0.8), pill, ph / 2, ph / 2);
            dc.DrawText(numText, new Point(pill.X + (pw - numText.Width) / 2, pill.Y + (ph - numText.Height) / 2));
            if (nameText != null)
            {
                var at = new Point(block.X + (bw - nameText.Width) / 2, pill.Bottom + 1);
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x90, 0x0A, 0x0A, 0x18)), null,
                    new Rect(at.X - 2, at.Y, nameText.Width + 4, nameText.Height));
                dc.DrawText(nameText, at);
            }
        }
    }

    private void DrawPlaybackDot(DrawingContext dc, List<LapPoint> points, double progress,
        Func<double, double, Point> w2s, Color dotColor, string label, int rw, int rh)
    {
        if (points.Count < 2) return;

        double maxDist = points[^1].Dist;
        if (maxDist <= 0) return;

        var pt = FindPointAtProgress(points, progress);
        if (pt == null) return;

        var sp = w2s(pt.X, pt.Z);
        if (!IsOnScreen(sp, rw, rh, 30)) return;

        // Dot radius scales with zoom
        double dotR = Zoom >= 2 ? Math.Min(6 * Zoom * 0.4, 12) : 6;

        // Dot color: use heatmap color at high zoom, lap color otherwise
        Color actualColor = (Zoom >= 2 && HeatmapEnabled)
            ? GetHeatmapColor(pt.Throttle, pt.Brake) : dotColor;

        // Glow
        dc.DrawEllipse(
            new SolidColorBrush(Color.FromArgb(0x50, actualColor.R, actualColor.G, actualColor.B)),
            null, sp, dotR + 4, dotR + 4);

        // Dot
        dc.DrawEllipse(new SolidColorBrush(actualColor),
            new Pen(Brushes.White, 1.5), sp, dotR, dotR);

        // Speed readout above
        var speedText = MakeText($"{pt.Speed:F0} km/h", 9,
            Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        dc.DrawText(speedText, new Point(sp.X - speedText.Width / 2, sp.Y - dotR - 14));

        // Label below dot
        if (!string.IsNullOrEmpty(label))
        {
            var txt = MakeText(label, 8, dotColor);
            dc.DrawText(txt, new Point(sp.X - txt.Width / 2, sp.Y + dotR + 3));
        }
    }

    private static void DrawHeatmapLegend(DrawingContext dc, int rw, int rh)
    {
        // Top-right position (matching website)
        double lw = 120, lh = 10;
        double lx = rw - lw - 8, ly = 6;

        // Dark background
        dc.DrawRoundedRectangle(
            new SolidColorBrush(Color.FromArgb(0x80, 0x08, 0x08, 0x14)),
            null, new Rect(lx - 4, ly - 2, lw + 8, lh + 18), 3, 3);

        // Gradient bar: Red → Yellow → Green
        int steps = 50;
        double stepW = lw / steps;
        for (int i = 0; i < steps; i++)
        {
            double t = (double)i / steps;
            Color c;
            if (t < 0.33)
                c = GetHeatmapColor(0, 1.0 - t * 3);
            else if (t < 0.66)
                c = GetHeatmapColor((t - 0.33) * 3 * 0.5, 0);
            else
                c = GetHeatmapColor(0.5 + (t - 0.66) * 3 * 0.5, 0);

            dc.DrawRectangle(new SolidColorBrush(c), null,
                new Rect(lx + i * stepW, ly, stepW + 0.5, lh));
        }

        // Labels
        var brakeLabel = MakeText(L.Get("ui.chart.brake"), 9, Color.FromArgb(0xAA, 0xFF, 0x66, 0x66));
        dc.DrawText(brakeLabel, new Point(lx, ly + lh + 1));
        var gasLabel = MakeText(L.Get("ui.chart.throttle"), 9, Color.FromArgb(0xAA, 0x66, 0xFF, 0x66));
        dc.DrawText(gasLabel, new Point(lx + lw - gasLabel.Width, ly + lh + 1));
    }

    private void DrawLapLabels(DrawingContext dc, int rw, int rh, bool hasLap2)
    {
        // Bottom-left position (matching website)
        double x = 8, y = rh - 30;

        if (hasLap2 && !string.IsNullOrEmpty(Lap2Label))
        {
            string timeStr2 = Lap2Time > 0 ? $" ({FormatLapTime(Lap2Time)})" : "";
            var t2 = MakeText($"\u25CF {Lap2Label}{timeStr2}", 10, Lap2Color, true);
            dc.DrawText(t2, new Point(x, y));
            y -= 14;
        }
        if (!string.IsNullOrEmpty(Lap1Label))
        {
            string timeStr1 = Lap1Time > 0 ? $" ({FormatLapTime(Lap1Time)})" : "";
            var t1 = MakeText($"\u25CF {Lap1Label}{timeStr1}", 10, Lap1Color, true);
            dc.DrawText(t1, new Point(x, y));
        }
    }

    private static string FormatLapTime(double seconds)
    {
        if (seconds <= 0) return "";
        int mins = (int)(seconds / 60);
        double secs = seconds - mins * 60;
        return $"{mins}:{secs:00.000}";
    }

    // ──────────────────────── Utility ────────────────────────

    /// <summary>
    /// Finds interpolated X,Z position on track at the given lap distance.
    /// Uses binary search for O(log n) performance.
    /// </summary>
    public static (double X, double Z)? FindPositionByDist(List<LapPoint> points, double targetDist)
    {
        if (points.Count == 0 || targetDist <= 0) return null;

        int lo = 0, hi = points.Count - 1;
        while (lo < hi - 1)
        {
            int mid = (lo + hi) / 2;
            if (points[mid].Dist < targetDist) lo = mid;
            else hi = mid;
        }

        var pLo = points[lo];
        var pHi = points[hi];
        double dRange = pHi.Dist - pLo.Dist;
        if (dRange <= 0) return (pLo.X, pLo.Z);
        double t = Math.Clamp((targetDist - pLo.Dist) / dRange, 0, 1);
        return (pLo.X + (pHi.X - pLo.X) * t, pLo.Z + (pHi.Z - pLo.Z) * t);
    }

    /// <summary>
    /// Finds the interpolated data point at the given progress (0-1) along the lap.
    /// Returns a full LapPoint with interpolated speed, throttle, brake, steering, etc.
    /// </summary>
    public static LapPoint? FindPointAtProgress(List<LapPoint> points, double progress)
    {
        if (points == null || points.Count < 2 || progress < 0) return null;

        double maxDist = points[^1].Dist;
        if (maxDist <= 0) return null;
        double targetDist = Math.Clamp(progress, 0, 1) * maxDist;

        int lo = 0, hi = points.Count - 1;
        while (lo < hi - 1)
        {
            int mid = (lo + hi) / 2;
            if (points[mid].Dist < targetDist) lo = mid;
            else hi = mid;
        }

        var a = points[lo];
        var b = points[hi];
        double dRange = b.Dist - a.Dist;
        if (dRange <= 0) return a;
        double t = Math.Clamp((targetDist - a.Dist) / dRange, 0, 1);

        // Interpolate tyre temps (4 corners × 3 zones)
        double[][]? interpTt = null;
        if (a.TyreTemps != null && b.TyreTemps != null &&
            a.TyreTemps.Length == 4 && b.TyreTemps.Length == 4)
        {
            interpTt = new double[4][];
            for (int i = 0; i < 4; i++)
            {
                if (a.TyreTemps[i]?.Length == 3 && b.TyreTemps[i]?.Length == 3)
                    interpTt[i] = new[] {
                        a.TyreTemps[i][0] + (b.TyreTemps[i][0] - a.TyreTemps[i][0]) * t,
                        a.TyreTemps[i][1] + (b.TyreTemps[i][1] - a.TyreTemps[i][1]) * t,
                        a.TyreTemps[i][2] + (b.TyreTemps[i][2] - a.TyreTemps[i][2]) * t
                    };
                else
                    interpTt[i] = a.TyreTemps[i] ?? new[] { 0.0, 0.0, 0.0 };
            }
        }
        else interpTt = a.TyreTemps ?? b.TyreTemps;

        // Interpolate brake temps (4 corners)
        double[]? interpBt = null;
        if (a.BrakeTemps != null && b.BrakeTemps != null &&
            a.BrakeTemps.Length == 4 && b.BrakeTemps.Length == 4)
            interpBt = new[] {
                a.BrakeTemps[0] + (b.BrakeTemps[0] - a.BrakeTemps[0]) * t,
                a.BrakeTemps[1] + (b.BrakeTemps[1] - a.BrakeTemps[1]) * t,
                a.BrakeTemps[2] + (b.BrakeTemps[2] - a.BrakeTemps[2]) * t,
                a.BrakeTemps[3] + (b.BrakeTemps[3] - a.BrakeTemps[3]) * t
            };
        else interpBt = a.BrakeTemps ?? b.BrakeTemps;

        return new LapPoint(
            a.X + (b.X - a.X) * t,
            a.Z + (b.Z - a.Z) * t,
            targetDist,
            a.Speed + (b.Speed - a.Speed) * t,
            a.Throttle + (b.Throttle - a.Throttle) * t,
            a.Brake + (b.Brake - a.Brake) * t,
            a.Steering + (b.Steering - a.Steering) * t,
            t < 0.5 ? a.Gear : b.Gear,
            a.Clutch + (b.Clutch - a.Clutch) * t,
            a.SlipAngle + (b.SlipAngle - a.SlipAngle) * t,
            interpTt, interpBt);
    }

    /// <summary>
    /// Converts screen coordinates back to world coordinates (for mouse pan/zoom).
    /// </summary>
    public (double X, double Z) ScreenToWorld(Point screenPos, int renderW = 0, int renderH = 0)
    {
        int rw = renderW > 0 ? renderW : LastRenderWidth;
        int rh = renderH > 0 ? renderH : LastRenderHeight;
        double scale = LastBaseScale * Zoom;
        if (scale <= 0) return (0, 0);

        double wx = (screenPos.X - rw / 2.0) / scale + LastCenterX + PanX;
        double wz = -(screenPos.Y - rh / 2.0) / scale + LastCenterZ + PanZ;
        return (wx, wz);
    }

    private static bool IsOnScreen(Point p, int rw, int rh, double margin)
    {
        return p.X >= -margin && p.X <= rw + margin &&
               p.Y >= -margin && p.Y <= rh + margin;
    }

    /// <summary>
    /// Clamps pan so the view stays near the track. maxPan = half of the largest track dimension.
    /// Matches the website's clampPan() function.
    /// </summary>
    public void ClampPan()
    {
        double rangeX = LastMaxX - LastMinX;
        double rangeZ = LastMaxZ - LastMinZ;
        if (rangeX <= 0 && rangeZ <= 0) return;
        double maxPan = Math.Max(rangeX, rangeZ) / 2;
        PanX = Math.Clamp(PanX, -maxPan, maxPan);
        PanZ = Math.Clamp(PanZ, -maxPan, maxPan);
    }

    /// <summary>
    /// Centers the view on the current playback dot position.
    /// Called during playback when AutoFollow is enabled and not paused, and Zoom > 1.
    /// Matches the website's updateAutoFollowPan() function.
    /// </summary>
    public void UpdateAutoFollowPan(List<LapPoint>? lap1Points)
    {
        if (!AutoFollow || AutoFollowPaused || Zoom <= 1) return;
        if (lap1Points == null || lap1Points.Count < 2 || PlaybackProgress < 0) return;

        var pt = FindPointAtProgress(lap1Points, PlaybackProgress);
        if (pt == null) return;

        // Center pan on the interpolated world position
        PanX = pt.X - LastCenterX;
        PanZ = pt.Z - LastCenterZ;
    }

    /// <summary>
    /// Draws a prominent S/F marker on the full render (lap data available).
    /// Uses first two lap points to determine track direction and draws a perpendicular line.
    /// </summary>
    private static void DrawStartFinishMarker(DrawingContext dc, List<LapPoint> lapPoints,
        Func<double, double, Point> w2s, int rw, int rh, double scale)
    {
        if (lapPoints.Count < 3) return;
        var sf = w2s(lapPoints[0].X, lapPoints[0].Z);
        if (!IsOnScreen(sf, rw, rh, 30)) return;

        // Get track direction at S/F from first few points
        var p2 = w2s(lapPoints[Math.Min(5, lapPoints.Count - 1)].X,
                      lapPoints[Math.Min(5, lapPoints.Count - 1)].Z);
        double dx = p2.X - sf.X;
        double dy = p2.Y - sf.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1) return;

        // Perpendicular direction (for the line across the track)
        double px = -dy / len;
        double py = dx / len;
        double halfLine = Math.Max(8, Math.Min(16, 5 * scale * 0.01));

        // Draw checkered-style S/F line (white/black alternating dashes)
        var sfLineStart = new Point(sf.X + px * halfLine, sf.Y + py * halfLine);
        var sfLineEnd = new Point(sf.X - px * halfLine, sf.Y - py * halfLine);

        // White line across track
        var sfPen = new Pen(Brushes.White, 2.5)
        {
            DashStyle = new DashStyle(new double[] { 2, 2 }, 0),
            StartLineCap = PenLineCap.Flat,
            EndLineCap = PenLineCap.Flat
        };
        dc.DrawLine(sfPen, sfLineStart, sfLineEnd);

        // Bright dot at center
        dc.DrawEllipse(Brushes.White, new Pen(new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)), 1), sf, 5, 5);

        // Label
        var sfText = MakeText("S/F", 10, Colors.White, true);
        dc.DrawText(sfText, new Point(sf.X + 8, sf.Y - 6));
    }

    /// <summary>
    /// Draws a prominent S/F marker on the shape-only preview (centerline data).
    /// </summary>
    private static void DrawStartFinishLine(DrawingContext dc, List<(double X, double Z)> centerline,
        Func<double, double, Point> w2s, int rw, int rh, double scale)
    {
        if (centerline.Count < 3) return;
        var sf = w2s(centerline[0].X, centerline[0].Z);
        if (!IsOnScreen(sf, rw, rh, 30)) return;

        var p2 = w2s(centerline[Math.Min(5, centerline.Count - 1)].X,
                      centerline[Math.Min(5, centerline.Count - 1)].Z);
        double dx = p2.X - sf.X;
        double dy = p2.Y - sf.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1) return;

        double px = -dy / len;
        double py = dx / len;
        double halfLine = Math.Max(8, Math.Min(16, 5 * scale * 0.01));

        var sfLineStart = new Point(sf.X + px * halfLine, sf.Y + py * halfLine);
        var sfLineEnd = new Point(sf.X - px * halfLine, sf.Y - py * halfLine);

        var sfPen = new Pen(Brushes.White, 2.5)
        {
            DashStyle = new DashStyle(new double[] { 2, 2 }, 0),
            StartLineCap = PenLineCap.Flat,
            EndLineCap = PenLineCap.Flat
        };
        dc.DrawLine(sfPen, sfLineStart, sfLineEnd);

        dc.DrawEllipse(Brushes.White, new Pen(new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)), 1), sf, 5, 5);

        var sfText = MakeText("S/F", 10, Colors.White, true);
        dc.DrawText(sfText, new Point(sf.X + 8, sf.Y - 6));
    }

    private static FormattedText MakeText(string text, double size, Color color, bool bold = false)
    {
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            size, new SolidColorBrush(color), 1.0);
    }
}
