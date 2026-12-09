using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Carlo's drawing of the car (15 November 2026): from above the four tyres with their temperature across the tread,
/// pressures, wear and brakes, the brake bias, TC and ABS; from the side the ride height front and rear (on the move and
/// in the setup), the rake, bottoming and the wings. What Carlo would change is drawn in his warning colours with his words
/// beside it; a part without a value is drawn dim, without a number. The old tyre and brake panels went on 13 September
/// 2026 ("only setup advice"); this one shows the setup itself.
/// </summary>
public sealed class CarSetupRenderer
{
    public const int ViewWidth = 500;
    public const int Height = 370;
    private const double Scale = 2;   // drawn at twice the size: the picture is shown scaled to the drawer's width

    private static readonly Color Bg = Color.FromRgb(0x0A, 0x0A, 0x18);
    private static readonly Color Teal = Color.FromRgb(0x4E, 0xCD, 0xC4);
    private static readonly Color Red = Color.FromRgb(0xE6, 0x39, 0x46);
    private static readonly Color Yellow = Color.FromRgb(0xFF, 0xD9, 0x3D);
    private static readonly Color Text = Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF);
    private static readonly Color Dim = Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF);
    private static readonly Color Faint = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);
    private static readonly Color Body = Color.FromRgb(0x1C, 0x22, 0x36);

    private static CultureInfo Culture => L.Culture;

    /// <summary>The views the session has data for, side by side (ACC gives no ride heights or wings: only the view from above).</summary>
    public BitmapSource Render(CarSetupPicture p, CarModelViews? model = null)
    {
        bool top = p.HasTopView, side = p.HasSideView;
        int width = ViewWidth * ((top ? 1 : 0) + (side ? 1 : 0));
        if (width == 0) width = ViewWidth;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(Scale, Scale));
            dc.DrawRoundedRectangle(new SolidColorBrush(Bg), new Pen(new SolidColorBrush(Faint), 1),
                new Rect(0.5, 0.5, width - 1, Height - 1), 8, 8);
            double x = 0;
            if (top)
            {
                DrawTopView(dc, p, new Rect(x, 0, ViewWidth, Height - 50), model);
                x += ViewWidth;
            }
            if (side)
            {
                if (top) dc.DrawLine(new Pen(new SolidColorBrush(Faint), 1), new Point(x, 14), new Point(x, Height - 56));
                DrawSideView(dc, p, new Rect(x, 0, ViewWidth, Height - 50), model);
            }
            DrawLegend(dc, p, width, Height - 44, top, side, model);
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap((int)(width * Scale), (int)(Height * Scale), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    // ─────────────────────────────── From above ───────────────────────────────

    private static void DrawTopView(DrawingContext dc, CarSetupPicture p, Rect area, CarModelViews? m)
    {
        DrawTitle(dc, L.Get("ui.carlo.car.top"), area.X + 14, 10);

        double cx = area.X + area.Width / 2;
        double top = 40, bottom = area.Bottom - 52;
        double frontAxle, rearAxle, track, tyreW, tyreH, textLeft, textRight;
        if (m != null)
        {
            // The car's own model, nose up, as long as the view is high; the wheels where its arches are
            double s = (bottom - top) / m.Length;
            var img = new Rect(cx - m.Width * s / 2, top, m.Width * s, m.Length * s);
            dc.DrawImage(m.Top, img);
            cx = img.X - m.MinX * s;                        // the car's centre line (x = 0)
            frontAxle = top + (m.FrontAxleZ - m.MinZ) * s;
            rearAxle = top + (m.RearAxleZ - m.MinZ) * s;
            track = m.HalfTrack * s;
            tyreW = Math.Max(10, 0.30 * s);
            tyreH = 2 * m.WheelRadius * s;
            textLeft = Math.Min(img.Left, cx - track - tyreW / 2) - 8;
            textRight = Math.Max(img.Right, cx + track + tyreW / 2) + 8;
        }
        else
        {
            // No model of this car in the games on this PC: the wheels and axles only, no made-up body
            frontAxle = top + 50; rearAxle = bottom - 46; track = 74; tyreW = 24; tyreH = 50;
            textLeft = cx - track - tyreW / 2 - 8; textRight = cx + track + tyreW / 2 + 8;
            dc.DrawLine(new Pen(new SolidColorBrush(Faint), 1.5), new Point(cx, frontAxle), new Point(cx, rearAxle));
        }

        // Anti-roll bars across the axles, springs at the wheels: no values from the games, drawn so Carlo's mark has a place
        DrawAxleBar(dc, p.MarkFor("arb_front"), cx, frontAxle, track - tyreW / 2 - 4);
        DrawAxleBar(dc, p.MarkFor("arb_rear"), cx, rearAxle, track - tyreW / 2 - 4);

        var pressureMark = p.MarkFor("tyre_pressure");
        var ductMark = p.MarkFor("brake_duct");
        double[] xs = { cx - track, cx + track, cx - track, cx + track };
        double[] ys = { frontAxle, frontAxle, rearAxle, rearAxle };
        for (int i = 0; i < 4; i++)
        {
            var w = p.Wheels[i];
            bool left = i % 2 == 0;
            double x = xs[i], y = ys[i];
            DrawTyre(dc, w, new Rect(x - tyreW / 2, y - tyreH / 2, tyreW, tyreH), pressureMark);
            DrawSpring(dc, p.MarkFor(i < 2 ? "spring_front" : "spring_rear"), x + (left ? 1 : -1) * (tyreW / 2 + 10), y);

            // Brake disc inside the wheel
            double discX = x + (left ? 1 : -1) * (tyreW / 2 + 22);
            var discColor = CarSetupPicture.Has(w.BrakeTemp) ? BrakeColor(w.BrakeTemp) : Faint;
            dc.DrawEllipse(new SolidColorBrush(discColor),
                new Pen(new SolidColorBrush(ductMark != null ? MarkColor(ductMark) : Faint), ductMark != null ? 2 : 0.8),
                new Point(discX, y), 7, 7);

            DrawWheelText(dc, w, left ? textLeft : textRight, y, left);
        }

        // Brake bias: a bar along the car between the axles, the front share filled from the front
        var biasMark = p.MarkFor("brake_bias");
        double barTop = frontAxle + 22, barH = rearAxle - frontAxle - 70;
        if (CarSetupPicture.Has(p.BrakeBias) || biasMark != null)
        {
            var biasColor = biasMark != null ? MarkColor(biasMark) : Red;
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xC0, 0x0A, 0x0A, 0x18)), null, new Rect(cx - 6, barTop - 2, 12, barH + 4), 4, 4);
            dc.DrawRoundedRectangle(new SolidColorBrush(Faint), null, new Rect(cx - 4, barTop, 8, barH), 3, 3);
            if (CarSetupPicture.Has(p.BrakeBias))
            {
                dc.DrawRoundedRectangle(new SolidColorBrush(biasColor), null, new Rect(cx - 4, barTop, 8, barH * p.BrakeBias / 100), 3, 3);
                var t = MakeText(L.Get("ui.carlo.car.brake_bias", p.BrakeBias.ToString("0.0", Culture)), 10, Text, true);
                DrawPill(dc, t, cx - t.Width / 2, barTop + barH + 6);
            }
        }

        // TC and ABS under the car, and below them what Carlo would change on this side of the car, in his words
        var tcMark = p.MarkFor("traction_control");
        var aids = new List<string>();
        if (p.TractionControl >= 0) aids.Add(L.Get("ui.carlo.car.tc", p.TractionControl));
        if (p.AntiLock >= 0) aids.Add(L.Get("ui.carlo.car.abs", p.AntiLock));
        if (aids.Count > 0)
        {
            var t = MakeText(string.Join("   ", aids), 10, tcMark != null ? MarkColor(tcMark) : Dim, true);
            dc.DrawText(t, new Point(cx - t.Width / 2, bottom + 4));
        }
        var marks = new[] { biasMark, pressureMark, p.MarkFor("arb_front"), p.MarkFor("arb_rear"), p.MarkFor("spring_front"),
                p.MarkFor("spring_rear"), ductMark, tcMark }
            .OfType<CarSetupMark>().DistinctBy(m => m.Label).ToList();
        DrawMarkRow(dc, marks, cx, bottom + 22, area.Width - 28);
    }

    /// <summary>Carlo's marks in one centred row, each in its colour; smaller type when they do not fit.</summary>
    private static void DrawMarkRow(DrawingContext dc, List<CarSetupMark> marks, double cx, double y, double maxWidth)
    {
        if (marks.Count == 0) return;
        for (double size = 10; size >= 7; size -= 0.5)
        {
            var texts = marks.Select(m => MakeText(m.Label, size, MarkColor(m), true)).ToList();
            double gap = size * 1.6;
            double total = texts.Sum(t => t.Width) + gap * (texts.Count - 1);
            if (total > maxWidth && size > 7) continue;
            double x = cx - Math.Min(total, maxWidth) / 2;
            foreach (var t in texts)
            {
                dc.DrawText(t, new Point(x, y));
                x += t.Width + gap;
            }
            return;
        }
    }

    private static void DrawTyre(DrawingContext dc, CarSetupWheel w, Rect r, CarSetupMark? mark)
    {
        if (w.HasTemps)
        {
            double third = r.Width / 3;
            float[] temps = { w.LeftTemp, w.MiddleTemp, w.RightTemp };
            for (int z = 0; z < 3; z++)
                dc.DrawRectangle(new SolidColorBrush(TyreColor(temps[z])), null, new Rect(r.X + z * third, r.Y, third + 0.5, r.Height));
        }
        else
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x33)), null, r);
        dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(mark != null ? MarkColor(mark) : Faint), mark != null ? 2.5 : 1),
            r, 4, 4);
    }

    private static void DrawWheelText(DrawingContext dc, CarSetupWheel w, double x, double y, bool alignRight)
    {
        var lines = new List<FormattedText>();
        if (CarSetupPicture.Has(w.HotPressureBar))
            lines.Add(MakeText(L.Get("ui.carlo.car.pressure", w.HotPressureBar.ToString("0.00", Culture)), 11, Text, true));
        if (CarSetupPicture.Has(w.SetupPressureBar))
            lines.Add(MakeText(L.Get("ui.carlo.car.pressure_set", w.SetupPressureBar.ToString("0.00", Culture)), 9, Dim));
        if (w.HasTemps)
            lines.Add(MakeText($"{w.LeftTemp:0}  {w.MiddleTemp:0}  {w.RightTemp:0} °C", 9, Dim));
        if (CarSetupPicture.Has(w.WearPct))
            lines.Add(MakeText(L.Get("ui.carlo.car.wear", w.WearPct.ToString("0.0", Culture)), 9, Dim));
        if (CarSetupPicture.Has(w.BrakeTemp))
            lines.Add(MakeText(L.Get("ui.carlo.car.brake_temp", w.BrakeTemp.ToString("0", Culture)), 9, BrakeColor(w.BrakeTemp)));

        double total = lines.Sum(l => l.Height);
        double ty = y - total / 2;
        foreach (var l in lines)
        {
            dc.DrawText(l, new Point(alignRight ? x - l.Width : x, ty));
            ty += l.Height;
        }
    }

    private static void DrawAxleBar(DrawingContext dc, CarSetupMark? mark, double cx, double y, double halfWidth)
    {
        var pen = new Pen(new SolidColorBrush(mark != null ? MarkColor(mark) : Faint), mark != null ? 3 : 1.5);
        dc.DrawLine(pen, new Point(cx - halfWidth, y), new Point(cx + halfWidth, y));
    }

    private static void DrawSpring(DrawingContext dc, CarSetupMark? mark, double x, double y)
    {
        var pen = new Pen(new SolidColorBrush(mark != null ? MarkColor(mark) : Faint), mark != null ? 2 : 1);
        for (int k = 0; k < 4; k++)
            dc.DrawLine(pen, new Point(x - 4, y - 10 + k * 5), new Point(x + 4, y - 7.5 + k * 5));
    }

    // ─────────────────────────────── From the side ───────────────────────────────

    private static void DrawSideView(DrawingContext dc, CarSetupPicture p, Rect area, CarModelViews? m)
    {
        DrawTitle(dc, L.Get("ui.carlo.car.side"), area.X + 14, 10);

        double ground = area.Bottom - 70;
        double rearX, frontX, wheelR, noseX, tailX, roofY;
        Func<double, double> floorAt;
        if (m != null)
        {
            // The car's own model, nose to the right, standing on the ground line at its own scale
            double s = Math.Min((area.Width - 70) / m.Length, (ground - 70) / (m.MaxY - m.GroundY));
            double left = area.X + (area.Width - m.Length * s) / 2;
            double X(double z) => left + (m.MaxZ - z) * s;
            double imgTop = ground - (m.MaxY - m.GroundY) * s;
            dc.DrawImage(m.Side, new Rect(left, imgTop, m.Length * s, (m.MaxY - m.MinY) * s));
            rearX = X(m.RearAxleZ); frontX = X(m.FrontAxleZ); wheelR = m.WheelRadius * s;
            noseX = X(m.MinZ); tailX = X(m.MaxZ); roofY = imgTop;
            double underside = ground - (m.MinY - m.GroundY) * s;
            floorAt = _ => underside;
        }
        else
        {
            // No model: the wheels, and the floor as a line between them at the measured heights (enlarged)
            rearX = area.X + 130; frontX = area.Right - 110; wheelR = 30; noseX = frontX + 70; tailX = rearX - 60;
            double frontMm = CarSetupPicture.Has(p.RideFrontMm) ? p.RideFrontMm : p.SetupRideFrontMm;
            double rearMm = CarSetupPicture.Has(p.RideRearMm) ? p.RideRearMm : p.SetupRideRearMm;
            double Px(double mm) => double.IsNaN(mm) ? 12 : Math.Clamp(4 + mm * 0.35, 4, 40);
            double floorFront = ground - Px(frontMm), floorRear = ground - Px(rearMm);
            double nX = noseX, tX = tailX;
            floorAt = x => floorRear + (floorFront - floorRear) * (x - tX) / (nX - tX);
            dc.DrawLine(new Pen(new SolidColorBrush(Faint), 2), new Point(tailX, floorAt(tailX)), new Point(noseX, floorAt(noseX)));
            roofY = ground - 140;
        }
        dc.DrawLine(new Pen(new SolidColorBrush(Dim), 1), new Point(area.X + 20, ground), new Point(area.Right - 20, ground));

        // The wheels over the arches (the models carry no wheels)
        foreach (var x in new[] { rearX, frontX })
        {
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x18)), new Pen(new SolidColorBrush(Dim), 1.2),
                new Point(x, ground - wheelR), wheelR, wheelR);
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x2A, 0x2E, 0x3A)), new Pen(new SolidColorBrush(Faint), 1),
                new Point(x, ground - wheelR), wheelR * 0.62, wheelR * 0.62);
        }

        // Wings: a bracket around the nose's splitter and the tail's wing, in Carlo's colour when he would change it
        var fwMark = p.MarkFor("wing_front");
        var rwMark = p.MarkFor("wing_rear");
        if (CarSetupPicture.Has(p.WingRear) || rwMark != null)
        {
            var c = rwMark != null ? MarkColor(rwMark) : Teal;
            var zone = new Rect(tailX - 6, roofY - 6, Math.Max(40, (rearX - tailX) * 0.9), 34);
            DrawBracket(dc, zone, c);
            DrawValueAndMark(dc, CarSetupPicture.Has(p.WingRear) ? L.Get("ui.carlo.car.wing_rear", Num(p.WingRear)) : null,
                rwMark, zone.Right + 8, zone.Top - 4);
        }
        if (CarSetupPicture.Has(p.WingFront) || fwMark != null)
        {
            var c = fwMark != null ? MarkColor(fwMark) : Teal;
            double w = Math.Max(36, (noseX - frontX) * 0.8);
            var zone = new Rect(noseX - w, ground - 26, w + 6, 24);
            DrawBracket(dc, zone, c);
            var label = CarSetupPicture.Has(p.WingFront) ? L.Get("ui.carlo.car.wing_front", Num(p.WingFront)) : null;
            double tw = label != null ? MakeText(label, 11, Text, true).Width : 0;
            if (fwMark != null) tw = Math.Max(tw, MakeText(fwMark.Label, 10, MarkColor(fwMark), true).Width);
            DrawValueAndMark(dc, label, fwMark, Math.Min(area.Right - 10 - tw, zone.Left), zone.Top - 38);
        }

        // Ride height front and rear, just outside the wheels
        DrawRideHeight(dc, p, true, frontX + wheelR + 14, ground, floorAt(frontX + wheelR + 14), p.MarkFor("ride_height_front", "spring_front"));
        DrawRideHeight(dc, p, false, rearX - wheelR - 14, ground, floorAt(rearX - wheelR - 14), p.MarkFor("ride_height_rear", "spring_rear"));

        // Rake and bottoming between the wheels
        double my = ground + 8;
        if (CarSetupPicture.Has(p.RakeMm))
        {
            var t = MakeText(L.Get("ui.carlo.car.rake", (p.RakeMm >= 0 ? "+" : "") + p.RakeMm.ToString("0", Culture)), 10, Text, true);
            dc.DrawText(t, new Point((rearX + frontX) / 2 - t.Width / 2, my));
            my += t.Height;
        }
        if (CarSetupPicture.Has(p.BottomingPct) && p.BottomingPct >= 0.5f)
        {
            var color = p.BottomingPct >= 2 ? Red : Yellow;
            var t = MakeText(L.Get("ui.carlo.car.bottoming", p.BottomingPct.ToString("0.0", Culture)), 10, color, true);
            dc.DrawText(t, new Point((rearX + frontX) / 2 - t.Width / 2, my));
        }
    }

    private static void DrawRideHeight(DrawingContext dc, CarSetupPicture p, bool front, double x, double ground, double floor,
        CarSetupMark? mark)
    {
        float moving = front ? p.RideFrontMm : p.RideRearMm;
        float lowest = front ? p.RideFrontMinMm : p.RideRearMinMm;
        float setup = front ? p.SetupRideFrontMm : p.SetupRideRearMm;
        if (!CarSetupPicture.Has(moving) && !CarSetupPicture.Has(setup) && mark == null) return;

        var color = mark != null ? MarkColor(mark) : Teal;
        var pen = new Pen(new SolidColorBrush(color), 1.5);
        dc.DrawLine(pen, new Point(x, floor + 1), new Point(x, ground - 1));
        dc.DrawLine(pen, new Point(x - 4, floor + 1), new Point(x + 4, floor + 1));
        dc.DrawLine(pen, new Point(x - 4, ground - 1), new Point(x + 4, ground - 1));

        var lines = new List<FormattedText>();
        if (CarSetupPicture.Has(moving))
            lines.Add(MakeText(L.Get("ui.carlo.car.ride_height", moving.ToString("0", Culture)), 11, Text, true));
        if (CarSetupPicture.Has(lowest))
            lines.Add(MakeText(L.Get("ui.carlo.car.ride_lowest", lowest.ToString("0", Culture)), 9, Dim));
        if (CarSetupPicture.Has(setup))
            lines.Add(MakeText(L.Get("ui.carlo.car.ride_set", setup.ToString("0", Culture)), 9, Dim));
        if (mark != null) lines.Add(MakeText(mark.Label, 10, color, true));

        double ty = ground + 8;
        foreach (var l in lines)
        {
            dc.DrawText(l, new Point(front ? x - l.Width + 8 : x - 8, ty));
            ty += l.Height;
        }
    }

    /// <summary>Corner marks around a part of the car (the wing, the splitter): they point at it without covering the model.</summary>
    private static void DrawBracket(DrawingContext dc, Rect r, Color c)
    {
        var pen = new Pen(new SolidColorBrush(c), 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        double k = Math.Min(10, Math.Min(r.Width, r.Height) / 3);
        foreach (var (x, y, dx, dy) in new[] { (r.Left, r.Top, 1, 1), (r.Right, r.Top, -1, 1), (r.Left, r.Bottom, 1, -1), (r.Right, r.Bottom, -1, -1) })
        {
            dc.DrawLine(pen, new Point(x, y), new Point(x + dx * k, y));
            dc.DrawLine(pen, new Point(x, y), new Point(x, y + dy * k));
        }
    }

    private static void DrawValueAndMark(DrawingContext dc, string? value, CarSetupMark? mark, double x, double y)
    {
        if (value != null)
        {
            var t = MakeText(value, 11, Text, true);
            dc.DrawText(t, new Point(x, y));
            y += t.Height;
        }
        if (mark != null) DrawMarkText(dc, mark, x, y, center: false);
    }

    // ─────────────────────────────── Legend and helpers ───────────────────────────────

    /// <summary>The legend under the views, an item on the next line when it does not fit on this one.</summary>
    private static void DrawLegend(DrawingContext dc, CarSetupPicture p, double width, double y, bool top, bool side, CarModelViews? model)
    {
        double x = 16, right = width - 16;
        void Place(double itemWidth, Action<double, double> draw)
        {
            if (x > 16 && x + itemWidth > right) { x = 16; y += 16; }
            draw(x, y);
            x += itemWidth + 24;
        }

        if (top)
        {
            var t = MakeText(L.Get("ui.carlo.car.legend_tyres"), 9, Dim);
            Place(45 + 6 + t.Width, (lx, ly) =>
            {
                double sx = lx;
                foreach (var temp in new[] { 50.0, 75, 90, 110, 135 })
                {
                    dc.DrawRectangle(new SolidColorBrush(TyreColor(temp)), null, new Rect(sx, ly + 3, 9, 10));
                    sx += 9;
                }
                dc.DrawText(t, new Point(sx + 6, ly + 1));
            });
        }
        if (p.Marks.Count > 0)
        {
            var m = MakeText(L.Get("ui.carlo.car.legend_marks"), 9, Dim);
            Place(28 + m.Width, (lx, ly) =>
            {
                dc.DrawRectangle(new SolidColorBrush(Red), null, new Rect(lx, ly + 3, 10, 10));
                dc.DrawRectangle(new SolidColorBrush(Yellow), null, new Rect(lx + 12, ly + 3, 10, 10));
                dc.DrawText(m, new Point(lx + 28, ly + 1));
            });
        }
        if (model != null)
        {
            // Which model is drawn, and from which game when it is not the session's own
            var s = MakeText(model.SameGame ? L.Get("ui.carlo.car.model", model.ModelName)
                : L.Get("ui.carlo.car.model_from", model.ModelName, model.SourceName), 9, Dim);
            Place(s.Width, (lx, ly) => dc.DrawText(s, new Point(lx, ly + 1)));
        }
        else if (side)
        {
            var s = MakeText(L.Get("ui.carlo.car.legend_scale"), 9, Dim);
            Place(s.Width, (lx, ly) => dc.DrawText(s, new Point(lx, ly + 1)));
        }
    }

    private static void DrawTitle(DrawingContext dc, string text, double x, double y) =>
        dc.DrawText(MakeText(text.ToUpper(Culture), 10, Teal, true), new Point(x, y));

    private static void DrawMarkText(DrawingContext dc, CarSetupMark mark, double x, double y, bool center, bool rightAlign = false)
    {
        var t = MakeText(mark.Label, 10, MarkColor(mark), true);
        double tx = center ? x - t.Width / 2 : rightAlign ? x - t.Width : x;
        dc.DrawText(t, new Point(tx, y));
    }

    private static void DrawPill(DrawingContext dc, FormattedText t, double x, double y)
    {
        dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0x60, 0, 0, 0)), null,
            new Rect(x - 5, y - 1, t.Width + 10, t.Height + 2), 4, 4);
        dc.DrawText(t, new Point(x, y));
    }

    private static string Num(float v) => v == MathF.Round(v) ? v.ToString("0", Culture) : v.ToString("0.0", Culture);

    private static Color MarkColor(CarSetupMark m) => m.Severity == "red" ? Red : Yellow;

    /// <summary>The tyre colours of the telemetry panels (TelemetryPanelRenderer): blue cold, green in the window, red hot.</summary>
    private static Color TyreColor(double temp)
    { var (r, g, b) = PitCrewSharp.Core.Setup.HeatColors.Tyre(temp); return Color.FromRgb(r, g, b); }

    private static Color BrakeColor(double temp)
    { var (r, g, b) = PitCrewSharp.Core.Setup.HeatColors.Brake(temp); return Color.FromRgb(r, g, b); }

    private static Color Lerp(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    private static FormattedText MakeText(string text, double size, Color color, bool bold = false) =>
        new(text, Culture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal,
                FontStretches.Normal),
            size, new SolidColorBrush(color), 1.0);
}
