using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>The same compact native canvas is previewed on the desktop and rendered into the headset.</summary>
internal sealed class VrHudView : Control
{
    internal const int SurfaceWidth = 640, SurfaceHeight = 224;
    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#ec0b1324"));
    private static readonly IBrush RedBrush = new SolidColorBrush(Color.Parse("#e63946"));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#b7c5db"));
    private string _speed = "—", _gear = "—", _lap = "—", _time = "—", _fuel = "—", _delta = "—";
    private string _tyres = "—", _mode = "", _coach = "";
    private double _throttle, _brake;
    private bool _connected;
    private readonly record struct HudSignature(bool Connected, string Speed, string Gear, string Lap, string Time,
        string Fuel, string Delta, string Tyres, string Mode, string Coach, double Throttle, double Brake, string Language);
    private HudSignature _signature;
    internal long Revision { get; private set; } = 1;

    internal VrHudView() { Width = SurfaceWidth; Height = SurfaceHeight; }

    internal void Update(TelemetryData? frame, DesktopModeSnapshot mode, string coach)
    {
        _connected = frame != null;
        _speed = frame?.SpeedKph.ToString("0", L.Culture) ?? "—";
        _gear = frame == null ? "—" : frame.Gear switch { -1 => "R", 0 => "N", _ => frame.Gear.ToString(L.Culture) };
        _lap = frame?.CurrentLap.ToString(L.Culture) ?? "—";
        _time = frame?.CurrentLapTime is > 0 and < 86400
            ? TimeSpan.FromSeconds(frame.CurrentLapTime).ToString(@"m\:ss\.fff", L.Culture) : "—";
        _fuel = frame?.FuelLiters.ToString("0.0", L.Culture) ?? "—";
        _delta = frame != null && float.IsFinite(frame.SplitTime) ? frame.SplitTime.ToString("+0.00;-0.00;0.00", L.Culture) : "—";
        _tyres = frame == null ? "—" : string.Join(" / ", frame.TyreTemp.Take(4).Select(x => x.ToString("0", L.Culture)));
        _throttle = frame != null && float.IsFinite(frame.Throttle) ? Math.Clamp(frame.Throttle, 0, 1) : 0;
        _brake = frame != null && float.IsFinite(frame.Brake) ? Math.Clamp(frame.Brake, 0, 1) : 0;
        _mode = L.Get("ui.drift.mode_" + mode.Mode.ToString().ToLowerInvariant());
        _coach = coach.Length > 160 ? coach[..160] : coach;
        var signature = new HudSignature(_connected, _speed, _gear, _lap, _time, _fuel, _delta, _tyres,
            _mode, _coach, _throttle, _brake, L.Lang);
        if (signature == _signature) return;
        _signature = signature; Revision++;
        InvalidateVisual();
    }

    internal void Clear()
    {
        _connected = false; _speed = _gear = _lap = _time = _fuel = _delta = _tyres = "—";
        _coach = _mode = ""; _throttle = _brake = 0; _signature = default; Revision++; InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        using (context.PushClip(new RoundedRect(new Rect(0, 0, SurfaceWidth, SurfaceHeight), 12)))
        {
            context.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, SurfaceWidth, SurfaceHeight));
            context.DrawRectangle(RedBrush, null, new Rect(0, 0, 6, SurfaceHeight));
        }
        Text(context, "PITCREW", 17, 12, 18, RedBrush, FontWeight.Bold);
        Text(context, _mode, 200, 14, 15, MutedBrush);
        Text(context, _speed, 18, 37, 48, Brushes.White, FontWeight.Bold);
        Text(context, "km/h", 20, 94, 13, MutedBrush);
        Cell(context, "x.gear", _gear, 160); Cell(context, "x.lap", _lap, 267);
        Cell(context, "x.time", _time, 366); Cell(context, "x.fuel", _connected ? _fuel + " L" : "—", 518);
        Text(context, "Δ " + _delta + " s", 160, 99, 16, Brushes.White);
        Text(context, MainWindow.UiLabel("x.tyres") + "  " + _tyres + " °C", 18, 125, 14, MutedBrush);
        Pedal(context, "x.throttle", _throttle, 18, new SolidColorBrush(Color.Parse("#56d68b")));
        Pedal(context, "x.brake", _brake, 330, RedBrush);
        Text(context, _connected ? _coach : L.Get("ui.dashboard.offline_sub"), 18, 192, 13, MutedBrush, maximumWidth: 606);
    }

    private static void Cell(DrawingContext context, string key, string value, double x)
    { Text(context, MainWindow.UiLabel(key), x, 43, 12, MutedBrush); Text(context, value, x, 63, 24, Brushes.White, FontWeight.SemiBold); }
    private static void Pedal(DrawingContext context, string key, double value, double x, IBrush brush)
    {
        Text(context, MainWindow.UiLabel(key), x, 151, 11, MutedBrush);
        context.DrawRectangle(new SolidColorBrush(Color.Parse("#33425a")), null, new Rect(x, 172, 290, 8), 3, 3);
        if (value > 0) context.DrawRectangle(brush, null, new Rect(x, 172, 290 * value, 8), 3, 3);
    }
    private static void Text(DrawingContext context, string text, double x, double y, double size, IBrush brush,
        FontWeight weight = default, double maximumWidth = 1000)
    {
        var formatted = new FormattedText(text, L.Culture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, weight == default ? FontWeight.Normal : weight), size, brush)
            { MaxTextWidth = maximumWidth, MaxTextHeight = size * 1.5, Trimming = TextTrimming.CharacterEllipsis };
        context.DrawText(formatted, new Point(x, y));
    }
}
