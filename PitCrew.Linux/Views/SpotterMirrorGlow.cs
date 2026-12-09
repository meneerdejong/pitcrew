using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace PitCrewSharp.LinuxApp.Views;

/// <summary>One car's glow in the spotter's mirror, as SpotterMirrorGlow in PitCrew.App: its strength and place as shown, eased towards the spotter's, and its shape on the HUD.</summary>
internal sealed class SpotterMirrorGlow
{
    private static readonly Color GlowYellow = Color.FromRgb(0xFF, 0xD9, 0x3D);
    private static readonly Color GlowRed = Color.FromRgb(0xE6, 0x39, 0x46);
    /// <summary>Time constants (s): the glow comes up quickly, goes slowly, and slides with its car in between.</summary>
    private const float Rise = 0.15f, Fall = 0.4f, Slide = 0.12f;
    private float _strength, _target, _near, _nearTarget;
    private readonly RadialGradientBrush _brush = new();

    public float Lon { get; private set; }
    public float Lat { get; private set; }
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
            var k = Ease(dt, Slide);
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
        var t = _strength;
        if (t < 0.01f) { Shape.IsVisible = false; return; }
        // Small while the car is some way off, growing as it closes: wider than deep, as the HUD is.
        var radius = 14 + 66 * (double)_near;
        Shape.Width = radius * 3;
        Shape.Height = radius * 2;
        Canvas.SetLeft(Shape, x - radius * 1.5);
        Canvas.SetTop(Shape, y - radius);
        var colour = Colour(t);
        var alpha = (byte)(230 * Smooth(Math.Clamp(t / 0.3f, 0f, 1f)));
        _brush.GradientStops[0].Color = Color.FromArgb(alpha, colour.R, colour.G, colour.B);
        _brush.GradientStops[1].Color = Color.FromArgb((byte)(alpha * 0.45), colour.R, colour.G, colour.B);
        _brush.GradientStops[2].Color = Color.FromArgb(0, colour.R, colour.G, colour.B);
        Shape.IsVisible = true;
    }

    public Color Inner => _brush.GradientStops[0].Color;

    /// <summary>Black while the car is still some way off, yellow as it comes close, red at a hand's breadth.</summary>
    public static Color Colour(float t) => t < 0.4f ? Mix(Colors.Black, GlowYellow, Smooth(t / 0.4f)) : Mix(GlowYellow, GlowRed, Smooth((t - 0.4f) / 0.6f));

    private static float Smooth(float x) => x * x * (3 - 2 * x);

    private static Color Mix(Color a, Color b, float k) => Color.FromRgb((byte)(a.R + (b.R - a.R) * k), (byte)(a.G + (b.G - a.G) * k), (byte)(a.B + (b.B - a.B) * k));
}
