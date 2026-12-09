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

namespace PitCrewSharp.App;

/// <summary>
/// Renders telemetry panel visualizations matching the website dashboard.
/// 4 zones: steering wheel, gear/speed, pedal bars, car body with
/// tyre temps (3-zone at panel edges), brake discs, and understeer/oversteer glow.
/// </summary>
public class TelemetryPanelRenderer
{
    public const int PanelWidth = 180;
    public const int PanelHeight = 420;

    private static readonly Color BgColor = Color.FromRgb(0x0A, 0x0A, 0x18);
    private static readonly Color ThrottleColor = Color.FromRgb(0x4E, 0xCD, 0xC4);
    private static readonly Color BrakeColor = Color.FromRgb(0xE6, 0x39, 0x46);
    private static readonly Color ClutchColor = Color.FromRgb(0x6C, 0x5C, 0xE7);
    private static readonly Color TealColor = Color.FromRgb(0x4E, 0xCD, 0xC4);
    private static readonly Color DimColor = Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF);

    /// <summary>
    /// Renders a full telemetry panel with all 4 zones.
    /// </summary>
    public BitmapSource Render(
        double steering,        // -1 to 1
        int gear,               // 0=N, -1=R, 1+=forward
        double speed,           // km/h
        double throttle,        // 0-1
        double brake,           // 0-1
        double clutch,          // 0-1
        double slipAngle,       // degrees
        double[][]? tyreTemps,  // [4][3] = [FL,FR,RL,RR][outer,mid,inner] in °C
        double[]? brakeTemps,   // [4] = [FL,FR,RL,RR] in °C
        string label = "",
        Color? accentColor = null)
    {
        var accent = accentColor ?? TealColor;

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            // Background
            dc.DrawRoundedRectangle(new SolidColorBrush(BgColor),
                new Pen(new SolidColorBrush(Color.FromArgb(0x25, accent.R, accent.G, accent.B)), 1),
                new Rect(0, 0, PanelWidth, PanelHeight), 6, 6);

            double pad = 8;
            double usableH = PanelHeight - 2 * pad;
            double cx = PanelWidth / 2.0;

            // Zone heights (24% / 13% / 20% / 43%)
            double z1h = usableH * 0.24;
            double z2h = usableH * 0.13;
            double z3h = usableH * 0.20;
            double z4h = usableH * 0.43;
            double y1 = pad;
            double y2 = y1 + z1h;
            double y3 = y2 + z2h;
            double y4 = y3 + z3h;

            // Label
            if (!string.IsNullOrEmpty(label))
            {
                var lbl = MakeText(label, 9, accent, true);
                dc.DrawText(lbl, new Point(cx - lbl.Width / 2, 1));
                y1 += 12;
            }

            // Zone 1: Steering wheel (detailed)
            double wheelR = Math.Min(z1h - 14, PanelWidth - 2 * pad) / 2 - 4;
            DrawSteeringWheel(dc, cx, y1 + (z1h - 12) / 2, wheelR, steering);

            // Zone 2: Gear + Speed
            DrawGearSpeed(dc, cx, y2, z2h, gear, speed);

            // Zone 3: Pedal bars
            DrawPedals(dc, pad + 6, y3 + 2, PanelWidth - 2 * pad - 12, z3h - 8,
                throttle, brake, clutch);

            // Zone 4: Car body (center) + tyre blocks (panel edges) + brake discs (between)
            DrawZone4(dc, cx, y4, PanelWidth, z4h,
                slipAngle, steering, tyreTemps, brakeTemps);
        }

        var rtb = new RenderTargetBitmap(PanelWidth, PanelHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    // ──────────────────────── Zone 1: Steering Wheel ────────────────────────

    private static void DrawSteeringWheel(DrawingContext dc, double cx, double cy,
        double r, double steerInput)
    {
        double angle = steerInput * 135; // max ±135°
        dc.PushTransform(new RotateTransform(angle, cx, cy));

        // Thick rim
        double rimW = r * 0.20;
        dc.DrawEllipse(null,
            new Pen(new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)), rimW),
            new Point(cx, cy), r, r);

        // Rim highlight (inner/outer edges)
        dc.DrawEllipse(null,
            new Pen(new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)), 1),
            new Point(cx, cy), r + rimW / 2 - 1, r + rimW / 2 - 1);
        dc.DrawEllipse(null,
            new Pen(new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)), 1),
            new Point(cx, cy), r - rimW / 2 + 1, r - rimW / 2 + 1);

        // Hub (center circle)
        double hubR = r * 0.30;
        dc.DrawEllipse(
            new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A)),
            new Pen(new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)), 1),
            new Point(cx, cy), hubR, hubR);

        // Hub bolt holes (6)
        double boltR = r * 0.20;
        for (int i = 0; i < 6; i++)
        {
            double a = i * 60 * Math.PI / 180;
            double bx = cx + Math.Cos(a) * boltR;
            double by = cy + Math.Sin(a) * boltR;
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
                null, new Point(bx, by), 1.5, 1.5);
        }

        // 3 spokes (left, right, bottom)
        var spokeBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44));
        double spokeW = r * 0.14;
        double spokeInner = hubR - 1;
        double spokeOuter = r - rimW / 2 + 1;

        // Left spoke (9 o'clock)
        dc.DrawRectangle(spokeBrush, null,
            new Rect(cx - spokeOuter, cy - spokeW / 2, spokeOuter - spokeInner, spokeW));
        // Right spoke (3 o'clock)
        dc.DrawRectangle(spokeBrush, null,
            new Rect(cx + spokeInner, cy - spokeW / 2, spokeOuter - spokeInner, spokeW));
        // Bottom spoke (6 o'clock)
        dc.DrawRectangle(spokeBrush, null,
            new Rect(cx - spokeW / 2, cy + spokeInner, spokeW, spokeOuter - spokeInner));

        // 12 o'clock marker (teal arc indicator)
        double markerAngle = 15 * Math.PI / 180;
        var markerGeo = new StreamGeometry();
        using (var ctx = markerGeo.Open())
        {
            double markerR = r;
            double x1 = cx + Math.Sin(-markerAngle) * markerR;
            double y1b = cy - Math.Cos(-markerAngle) * markerR;
            double x2 = cx + Math.Sin(markerAngle) * markerR;
            double y2b = cy - Math.Cos(markerAngle) * markerR;
            ctx.BeginFigure(new Point(x1, y1b), false, false);
            ctx.ArcTo(new Point(x2, y2b), new Size(markerR, markerR), 0, false,
                SweepDirection.Clockwise, true, false);
        }
        markerGeo.Freeze();
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(TealColor), 3), markerGeo);

        // Steering percentage label
        var pctText = MakeText($"{Math.Abs(steerInput * 100):F0}%", 8, DimColor);
        dc.DrawText(pctText, new Point(cx - pctText.Width / 2, cy + r + rimW / 2 + 2));

        dc.Pop(); // RotateTransform
    }

    // ──────────────────────── Zone 2: Gear + Speed ────────────────────────

    private static void DrawGearSpeed(DrawingContext dc, double cx, double y, double h,
        int gear, double speed)
    {
        string gearStr = gear switch { -1 => "R", 0 => "N", _ => gear.ToString() };

        // Gear color: N=yellow, R=red, forward=white
        Color gearColor = gear switch
        {
            0 => Color.FromRgb(0xFF, 0xD9, 0x3D),
            -1 => Color.FromRgb(0xE6, 0x39, 0x46),
            _ => Colors.White
        };

        var gearText = MakeText(gearStr, 26, gearColor, true);
        dc.DrawText(gearText, new Point(cx - gearText.Width / 2, y));

        var speedText = MakeText($"{speed:F0}", 13, TealColor);
        var unitText = MakeText("km/h", 7, DimColor);
        double speedY = y + gearText.Height - 2;
        double totalW = speedText.Width + unitText.Width + 3;
        dc.DrawText(speedText, new Point(cx - totalW / 2, speedY));
        dc.DrawText(unitText, new Point(cx - totalW / 2 + speedText.Width + 3,
            speedY + speedText.Height - unitText.Height));
    }

    // ──────────────────────── Zone 3: Pedal Bars ────────────────────────

    private static void DrawPedals(DrawingContext dc, double x, double y, double w, double h,
        double throttle, double brake, double clutch)
    {
        double barW = (w - 12) / 3;
        double gap = 6;

        DrawPedalBar(dc, x, y, barW, h, throttle, ThrottleColor, "T");
        DrawPedalBar(dc, x + barW + gap, y, barW, h, brake, BrakeColor, "B");
        DrawPedalBar(dc, x + 2 * (barW + gap), y, barW, h, clutch, ClutchColor, "C");
    }

    private static void DrawPedalBar(DrawingContext dc, double x, double y, double w, double h,
        double value, Color color, string label)
    {
        // Background track
        dc.DrawRoundedRectangle(
            new SolidColorBrush(Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF)),
            null, new Rect(x, y, w, h), 3, 3);

        // Filled portion (grows from bottom up)
        double fillH = h * Math.Clamp(value, 0, 1);
        if (fillH > 1)
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(color),
                null, new Rect(x, y + h - fillH, w, fillH), 3, 3);
        }

        // Label below
        var lbl = MakeText(label, 7, DimColor, true);
        dc.DrawText(lbl, new Point(x + w / 2 - lbl.Width / 2, y + h + 1));

        // Percentage above
        var pct = MakeText($"{value * 100:F0}%", 7, color);
        dc.DrawText(pct, new Point(x + w / 2 - pct.Width / 2, y - 10));
    }

    // ──────────────────────── Zone 4: Car (center) + Tyres (edges) + Brakes ────────────────────────

    /// <summary>
    /// Draws Zone 4 matching the website: car body centered, tyre temp blocks at panel edges,
    /// brake discs between tyres and car, slip angle rotation on car only.
    /// </summary>
    private static void DrawZone4(DrawingContext dc, double panelCx, double zoneY,
        double panelW, double zoneH,
        double slipAngle, double steering,
        double[][]? tyreTemps, double[]? brakeTemps)
    {
        double cy = zoneY + zoneH / 2;

        // ── Car body dimensions (centered in zone) ──
        double carW = panelW * 0.22;
        double carH = zoneH * 0.65;

        // ── Tyre temp block dimensions (at panel edges) ──
        double tyreZoneW = 7;   // width per temp zone
        double tyreZoneGap = 1; // gap between zones
        double tyreGroupW = tyreZoneW * 3 + tyreZoneGap * 2; // ~23px total
        double tyreBlockH = 40;
        double tyreMargin = 8;  // margin from panel edge

        // Tyre Y positions relative to center
        double frontTyreY = cy - carH * 0.32;
        double rearTyreY = cy + carH * 0.38;

        // Tyre X positions (far left/right of panel)
        double leftTyreX = tyreMargin;
        double rightTyreX = panelW - tyreMargin - tyreGroupW;

        // Default temps
        double[][] defaultTt = { new[] { 0.0, 0, 0 }, new[] { 0.0, 0, 0 },
                                 new[] { 0.0, 0, 0 }, new[] { 0.0, 0, 0 } };
        double[] defaultBt = { 0, 0, 0, 0 };
        var tt = tyreTemps ?? defaultTt;
        var bt = brakeTemps ?? defaultBt;

        // ── Draw tyre temp blocks (NOT rotated, at panel edges) ──
        // FL (front-left) — normal zone order [outer, mid, inner]
        DrawTyreBlock(dc, leftTyreX, frontTyreY - tyreBlockH / 2,
            tyreZoneW, tyreBlockH, tyreZoneGap,
            tt.Length > 0 ? tt[0] : defaultTt[0], false);
        // FR (front-right) — reversed zone order [inner, mid, outer]
        DrawTyreBlock(dc, rightTyreX, frontTyreY - tyreBlockH / 2,
            tyreZoneW, tyreBlockH, tyreZoneGap,
            tt.Length > 1 ? tt[1] : defaultTt[1], true);
        // RL (rear-left) — normal order
        DrawTyreBlock(dc, leftTyreX, rearTyreY - tyreBlockH / 2,
            tyreZoneW, tyreBlockH, tyreZoneGap,
            tt.Length > 2 ? tt[2] : defaultTt[2], false);
        // RR (rear-right) — reversed order
        DrawTyreBlock(dc, rightTyreX, rearTyreY - tyreBlockH / 2,
            tyreZoneW, tyreBlockH, tyreZoneGap,
            tt.Length > 3 ? tt[3] : defaultTt[3], true);

        // ── Tyre temp labels (avg temp above front, below rear) ──
        DrawTyreTempLabel(dc, leftTyreX + tyreGroupW / 2, frontTyreY - tyreBlockH / 2 - 11,
            tt.Length > 0 ? tt[0] : null);
        DrawTyreTempLabel(dc, rightTyreX + tyreGroupW / 2, frontTyreY - tyreBlockH / 2 - 11,
            tt.Length > 1 ? tt[1] : null);
        DrawTyreTempLabel(dc, leftTyreX + tyreGroupW / 2, rearTyreY + tyreBlockH / 2 + 2,
            tt.Length > 2 ? tt[2] : null);
        DrawTyreTempLabel(dc, rightTyreX + tyreGroupW / 2, rearTyreY + tyreBlockH / 2 + 2,
            tt.Length > 3 ? tt[3] : null);

        // ── Brake discs (between tyres and car body) ──
        double discR = 4;
        double leftDiscX = leftTyreX + tyreGroupW + (panelCx - carW / 2 - leftTyreX - tyreGroupW) / 2;
        double rightDiscX = panelCx + carW / 2 + (rightTyreX - panelCx - carW / 2) / 2;

        DrawBrakeDisc(dc, leftDiscX, frontTyreY, discR, bt.Length > 0 ? bt[0] : 0);
        DrawBrakeDisc(dc, rightDiscX, frontTyreY, discR, bt.Length > 1 ? bt[1] : 0);
        DrawBrakeDisc(dc, leftDiscX, rearTyreY, discR, bt.Length > 2 ? bt[2] : 0);
        DrawBrakeDisc(dc, rightDiscX, rearTyreY, discR, bt.Length > 3 ? bt[3] : 0);

        // ── Car body (centered, rotated by slip angle) ──
        double absSlip = Math.Abs(slipAngle);
        double absSteering = Math.Abs(steering);
        double expectedSlip = absSteering * 12;
        bool isUndersteer = absSlip < expectedSlip * 0.4 && absSteering > 0.15 && absSlip > 1;
        bool isOversteer = absSlip > expectedSlip * 2.5 && absSlip > 3;

        dc.PushTransform(new RotateTransform(-slipAngle, panelCx, cy));

        // Understeer glow (red at front)
        if (isUndersteer)
        {
            double intensity = Math.Min(1.0, (absSteering - 0.15) / 0.4 * (1 - absSlip / (expectedSlip + 0.001)));
            double glowAlpha = 0.7 * intensity;
            var glowColor = Color.FromArgb((byte)(255 * Math.Min(0.5, glowAlpha)), 0xE6, 0x39, 0x46);
            dc.DrawRoundedRectangle(
                new SolidColorBrush(glowColor), null,
                new Rect(panelCx - carW / 2 - 4, cy - carH / 2 - 6, carW + 8, carH * 0.4),
                8, 8);
        }

        // Oversteer glow (red at rear)
        if (isOversteer)
        {
            double intensity = Math.Min(1.0, (absSlip - 3) / 5);
            double glowAlpha = 0.7 * intensity;
            var glowColor = Color.FromArgb((byte)(255 * Math.Min(0.5, glowAlpha)), 0xE6, 0x39, 0x46);
            dc.DrawRoundedRectangle(
                new SolidColorBrush(glowColor), null,
                new Rect(panelCx - carW / 2 - 4, cy + carH * 0.1, carW + 8, carH * 0.4 + 6),
                8, 8);
        }

        // Car body outline
        double cornerR = carW * 0.3;
        dc.DrawRoundedRectangle(
            new SolidColorBrush(Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF)),
            new Pen(new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66)), 1.2),
            new Rect(panelCx - carW / 2, cy - carH / 2, carW, carH), cornerR, cornerR);

        // Small wheel rectangles ON the car body (decorative, like website)
        var wheelBrush = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));
        double whlW = 5, whlH = 12;
        double whlOffX = carW / 2 - 1;  // at car edges
        double whlFrontY = cy - carH * 0.30;
        double whlRearY = cy + carH * 0.26;

        // Front wheels turn with steering
        double frontAngle = steering * 20;
        dc.PushTransform(new RotateTransform(frontAngle, panelCx - whlOffX, whlFrontY));
        dc.DrawRoundedRectangle(wheelBrush, null,
            new Rect(panelCx - whlOffX - whlW / 2, whlFrontY - whlH / 2, whlW, whlH), 1, 1);
        dc.Pop();
        dc.PushTransform(new RotateTransform(frontAngle, panelCx + whlOffX, whlFrontY));
        dc.DrawRoundedRectangle(wheelBrush, null,
            new Rect(panelCx + whlOffX - whlW / 2, whlFrontY - whlH / 2, whlW, whlH), 1, 1);
        dc.Pop();
        // Rear wheels (no steering)
        dc.DrawRoundedRectangle(wheelBrush, null,
            new Rect(panelCx - whlOffX - whlW / 2, whlRearY - whlH / 2, whlW, whlH), 1, 1);
        dc.DrawRoundedRectangle(wheelBrush, null,
            new Rect(panelCx + whlOffX - whlW / 2, whlRearY - whlH / 2, whlW, whlH), 1, 1);

        // Direction arrow (dashed teal, always points forward from car)
        var dashPen = new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0x4E, 0xCD, 0xC4)), 1)
        {
            DashStyle = new DashStyle(new double[] { 4, 3 }, 0)
        };
        dc.DrawLine(dashPen,
            new Point(panelCx, cy + carH * 0.3), new Point(panelCx, cy - carH * 0.38));
        // Arrowhead
        var arrowPen = new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0x4E, 0xCD, 0xC4)), 1);
        dc.DrawLine(arrowPen,
            new Point(panelCx - 4, cy - carH * 0.28), new Point(panelCx, cy - carH * 0.38));
        dc.DrawLine(arrowPen,
            new Point(panelCx + 4, cy - carH * 0.28), new Point(panelCx, cy - carH * 0.38));

        // Front indicator dot
        Color dotColor = isUndersteer ? Color.FromRgb(0xE6, 0x39, 0x46) : TealColor;
        dc.DrawEllipse(new SolidColorBrush(dotColor), null,
            new Point(panelCx, cy - carH * 0.38 - 3), 2.5, 2.5);

        dc.Pop(); // RotateTransform (slip angle)

        // ── Slip angle text (below car, NOT rotated) ──
        if (absSlip > 0.5)
        {
            string dir = isOversteer ? "overstuur" :
                         isUndersteer ? "onderstuur" :
                         (slipAngle > 0 ? "→" : "←");
            Color saColor = absSlip > 8 ? Color.FromRgb(0xE6, 0x39, 0x46) :
                            absSlip > 3 ? Color.FromRgb(0xFF, 0xD9, 0x3D) :
                            Color.FromArgb(0x80, 0x4E, 0xCD, 0xC4);
            var saText = MakeText($"Slip {absSlip:F1}° {dir}", 7, saColor);
            dc.DrawText(saText, new Point(panelCx - saText.Width / 2, cy + carH / 2 + 12));
        }
    }

    // ──────────────────────── Tyre Temp Block (3 zones) ────────────────────────

    /// <summary>
    /// Draws a 3-zone tyre temperature block at the panel edge.
    /// Each zone is a vertical colored rectangle.
    /// </summary>
    private static void DrawTyreBlock(DrawingContext dc, double x, double y,
        double zoneW, double blockH, double gap, double[]? temps, bool reversed)
    {
        if (temps == null || temps.Length < 3)
        {
            // Empty placeholder
            dc.DrawRoundedRectangle(
                new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)), null,
                new Rect(x, y, zoneW * 3 + gap * 2, blockH), 2, 2);
            return;
        }

        // Zone indices: normal [0,1,2] or reversed [2,1,0] for right-side tyres
        int[] idx = reversed ? new[] { 2, 1, 0 } : new[] { 0, 1, 2 };

        for (int i = 0; i < 3; i++)
        {
            double zx = x + i * (zoneW + gap);
            var color = TyreColor(temps[idx[i]]);

            if (i == 0)
            {
                // Left edge: rounded left corners
                dc.DrawRoundedRectangle(new SolidColorBrush(color), null,
                    new Rect(zx, y, zoneW, blockH), 2, 2);
            }
            else if (i == 2)
            {
                // Right edge: rounded right corners
                dc.DrawRoundedRectangle(new SolidColorBrush(color), null,
                    new Rect(zx, y, zoneW, blockH), 2, 2);
            }
            else
            {
                // Middle zone: no rounding
                dc.DrawRectangle(new SolidColorBrush(color), null,
                    new Rect(zx, y, zoneW, blockH));
            }
        }

        // Subtle border around the whole group
        dc.DrawRoundedRectangle(null,
            new Pen(new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)), 0.5),
            new Rect(x, y, zoneW * 3 + gap * 2, blockH), 2, 2);
    }

    // ──────────────────────── Tyre Temp Label ────────────────────────

    private static void DrawTyreTempLabel(DrawingContext dc, double cx, double y, double[]? temps)
    {
        if (temps != null && temps.Length >= 3)
        {
            double avg = (temps[0] + temps[1] + temps[2]) / 3;
            if (avg > 0)
            {
                var color = TyreColor(avg);
                var text = MakeText($"{avg:F0}°", 7, color);
                dc.DrawText(text, new Point(cx - text.Width / 2, y));
            }
        }
    }

    // ──────────────────────── Brake Disc ────────────────────────

    private static void DrawBrakeDisc(DrawingContext dc, double cx, double cy,
        double r, double temp)
    {
        var color = BrakeDiscColor(temp);
        dc.DrawEllipse(new SolidColorBrush(color),
            new Pen(new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)), 0.5),
            new Point(cx, cy), r, r);
    }

    // ──────────────────────── Temperature color functions ────────────────────────

    /// <summary>
    /// Tyre temperature colour against the car's window (HeatColors): blue cold, green working, orange hot, red too hot
    /// </summary>
    private static Color TyreColor(double temp)
    { var (r, g, b) = PitCrewSharp.Core.Setup.HeatColors.Tyre(temp); return Color.FromRgb(r, g, b); }

    /// <summary>
    /// Brake disc colour against the car's brake window (HeatColors): blue cold, green working, orange fading, red too hot
    /// </summary>
    private static Color BrakeDiscColor(double temp)
    { var (r, g, b) = PitCrewSharp.Core.Setup.HeatColors.Brake(temp); return Color.FromRgb(r, g, b); }

    // ──────────────────────── Utility ────────────────────────

    private static FormattedText MakeText(string text, double size, Color color, bool bold = false)
    {
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            size, new SolidColorBrush(color), 1.0);
    }
}
