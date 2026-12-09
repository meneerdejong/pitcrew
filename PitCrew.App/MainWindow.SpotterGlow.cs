using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.App;

/// <summary>
/// The spotter's glow (23 October 2026, the owner: the app should "glow up from yellow to red depending on how close the other
/// car is and on what side"). It works whether or not Jack says the calls (Sound: the spotter's own switches), and the VR
/// overlay shows it too (it shows the window).
///
/// Since 26 October the glow followed the other car along the edge, small and dark while it was some way off, growing and
/// turning yellow, then red, as it closed (the owner: "start with black, then yellow, then red"); since 27 October over the
/// HUD only, not the see-through window below it.
///
/// Since 28 October a mirror (the owner after RaceRoom: still some flickering, "it sometimes looks like there are two glow
/// effects going on at the same time", and "I want to be able to use the spotter glow as a mirror that shows traffic around
/// me"): until then each of the four edges showed the one car nearest to it, so a car behind and to the side lit two edges, and
/// a car coming alongside went out at the bottom and came up on the side. Now every car around you (RaceSpotter.Mirror) is one
/// glow of its own at its place round the HUD's edge (RaceSpotter.MirrorPoint): a car coming up behind in the next lane shows
/// at the bottom on its side, slides round the corner and up the side edge as it comes alongside, and over the top as it goes
/// by. Each glow's strength and place follow its car over a fraction of a second of real time, not per frame: rising over
/// about 0.15 s, fading over about 0.4 s, so jumpy car positions do not make it blink.
///
/// Since 28 October (the owner: "the spotter glow needs to get bigger as the car gets closer") the size follows the distance
/// alone (RaceSpotter.MirrorNear) and the colour the strength: fast traffic far back is a small yellow glow, a car at your door
/// a big red one.
/// </summary>
public partial class MainWindow
{
    private bool _spotterGlowOn = true;
    private readonly Dictionary<string, SpotterMirrorGlow> _mirrorGlows = new();
    private readonly Stopwatch _glowClock = Stopwatch.StartNew();
    private double _glowLastSeconds;
    /// <summary>At most this many glows at once, the closest: a pack around you at the start is not a wall of light.</summary>
    private const int MaxMirrorGlows = 6;
    /// <summary>The HUD's own rounding (its border's CornerRadius).</summary>
    private const double HudCornerRadius = 12;

    /// <summary>Every frame from the game, on the UI thread (SessionHost.IHooks.Show), after the spotter has seen it.</summary>
    private void UpdateSpotterGlow()
    {
        var cars = _spotterGlowOn ? _coachingEngine.SpotterMirror : Array.Empty<RaceSpotter.MirrorCar>();
        double seconds = _glowClock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(seconds - _glowLastSeconds, 0, 0.25);
        _glowLastSeconds = seconds;

        var shown = new HashSet<string>();
        foreach (var car in cars.OrderByDescending(c => c.Strength).Take(MaxMirrorGlows))
        {
            if (!_mirrorGlows.TryGetValue(car.Key, out var glow))
            {
                _mirrorGlows[car.Key] = glow = new SpotterMirrorGlow();
                SpotterMirror.Children.Add(glow.Shape);
            }
            glow.Follow(car.Lon, car.Lat, car.Strength, car.Near, dt);
            shown.Add(car.Key);
        }
        // A car that went (or dropped out of the closest few) fades out where it was last
        foreach (var (key, glow) in _mirrorGlows.ToList())
        {
            if (!shown.Contains(key)) glow.Follow(glow.Lon, glow.Lat, 0, glow.Near, dt);
            if (glow.Gone)
            {
                SpotterMirror.Children.Remove(glow.Shape);
                _mirrorGlows.Remove(key);
            }
        }

        double width = SpotterMirror.ActualWidth, height = SpotterMirror.ActualHeight;
        if (width < 1 || height < 1) return;
        if (SpotterMirror.Clip is not RectangleGeometry clip || clip.Rect.Width != width || clip.Rect.Height != height)
            SpotterMirror.Clip = new RectangleGeometry(new Rect(0, 0, width, height), HudCornerRadius, HudCornerRadius);
        foreach (var glow in _mirrorGlows.Values)
        {
            var (x, y) = _coachingEngine.SpotterMirrorPoint(glow.Lon, glow.Lat);
            glow.Paint((x + 1) / 2 * width, (1 - y) / 2 * height);
        }
    }

    /// <summary>The spotter or his glow switched off, or nothing to spot: every glow dark at once.</summary>
    private void HideSpotterGlow()
    {
        _mirrorGlows.Clear();
        SpotterMirror.Children.Clear();
    }
}

/// <summary>One car's glow in the spotter's mirror: its strength and place as shown, eased towards the spotter's, and its
/// shape on the HUD (public for tools/layout-test, which renders a few).</summary>
public sealed class SpotterMirrorGlow
{
    private static readonly Color GlowYellow = Color.FromRgb(0xFF, 0xD9, 0x3D);
    private static readonly Color GlowRed = Color.FromRgb(0xE6, 0x39, 0x46);
    /// <summary>Time constants (s): the glow comes up quickly, goes slowly, and slides with its car in between.</summary>
    private const float Rise = 0.15f, Fall = 0.4f, Slide = 0.12f;
    private float _strength, _target, _near, _nearTarget;
    private readonly RadialGradientBrush _brush = new() { MappingMode = BrushMappingMode.RelativeToBoundingBox };

    public float Lon { get; private set; }
    public float Lat { get; private set; }
    /// <summary>How near its car is (0..1, by distance), as last given.</summary>
    public float Near => _nearTarget;
    public Ellipse Shape { get; }
    /// <summary>Faded out: the glow can go.</summary>
    public bool Gone => _strength < 0.01f && _target <= 0;

    public SpotterMirrorGlow()
    {
        _brush.GradientStops.Add(new GradientStop(Colors.Transparent, 0));
        _brush.GradientStops.Add(new GradientStop(Colors.Transparent, 0.55));
        _brush.GradientStops.Add(new GradientStop(Colors.Transparent, 1));
        Shape = new Ellipse { Fill = _brush, IsHitTestVisible = false };
    }

    public void Follow(float lon, float lat, float strength, float near, float dt)
    {
        _target = Math.Clamp(strength, 0f, 1f);
        _nearTarget = Math.Clamp(near, 0f, 1f);
        // A new glow starts where its car is; after that it slides with it
        if (_strength < 0.02f) { Lon = lon; Lat = lat; _near = _nearTarget; }
        else
        {
            float k = Ease(dt, Slide);
            Lon += (lon - Lon) * k;
            Lat += (lat - Lat) * k;
        }
        _strength += (_target - _strength) * Ease(dt, _target >= _strength ? Rise : Fall);
        _near += (_nearTarget - _near) * Ease(dt, Slide);
    }

    private static float Ease(float dt, float tau) => tau <= 0 ? 1 : 1 - MathF.Exp(-dt / tau);

    /// <summary>Centred on its point of the HUD's edge (pixels); the HUD clips it to the half or quarter inside.</summary>
    public void Paint(double x, double y)
    {
        float t = _strength;
        if (t < 0.01f)
        {
            if (Shape.Visibility != Visibility.Collapsed) Shape.Visibility = Visibility.Collapsed;
            return;
        }
        // Small while the car is some way off, growing as it closes (by distance, not by how fast it comes): wider than deep,
        // as the HUD is. At the door it reaches past the middle of the HUD's height.
        double radius = 14 + 66 * _near;
        Shape.Width = radius * 3;
        Shape.Height = radius * 2;
        Canvas.SetLeft(Shape, x - radius * 1.5);
        Canvas.SetTop(Shape, y - radius);
        var colour = Colour(t);
        byte alpha = (byte)(230 * Smooth(Math.Clamp(t / 0.3f, 0f, 1f)));
        _brush.GradientStops[0].Color = Color.FromArgb(alpha, colour.R, colour.G, colour.B);
        _brush.GradientStops[1].Color = Color.FromArgb((byte)(alpha * 0.45), colour.R, colour.G, colour.B);
        _brush.GradientStops[2].Color = Color.FromArgb(0, colour.R, colour.G, colour.B);
        if (Shape.Visibility != Visibility.Visible) Shape.Visibility = Visibility.Visible;
    }

    /// <summary>Black while the car is still some way off, yellow as it comes close, red at a hand's breadth.</summary>
    private static Color Colour(float t)
    {
        if (t < 0.4f) return Mix(Colors.Black, GlowYellow, Smooth(t / 0.4f));
        return Mix(GlowYellow, GlowRed, Smooth((t - 0.4f) / 0.6f));
    }

    private static float Smooth(float x) => x * x * (3 - 2 * x);

    private static Color Mix(Color a, Color b, float k) => Color.FromRgb(
        (byte)(a.R + (b.R - a.R) * k), (byte)(a.G + (b.G - a.G) * k), (byte)(a.B + (b.B - a.B) * k));
}
