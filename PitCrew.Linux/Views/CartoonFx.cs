using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Threading;

namespace PitCrewSharp.LinuxApp.Views;

/// <summary>
/// The Windows CartoonFx on Avalonia: a pop that springs back, squash and stretch, a shake, a lean, a spin, smoke puffs, flying debris and
/// sparkles. Avalonia has no per-property BeginAnimation, so one clock drives every tween; it stops when the last one ends, nothing runs in
/// between, and the particles remove themselves.
/// </summary>
internal static class CartoonFx
{
    private static readonly Random Rng = new();
    private static readonly IBrush Outline = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(0x10, 0x10, 0x14));
    private static readonly IBrush Smoke = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromArgb(0xB0, 0xE8, 0xE8, 0xEE));
    private static readonly Geometry Star = Geometry.Parse("M 0,-4.5 L 1.2,-1.2 4.5,0 1.2,1.2 0,4.5 -1.2,1.2 -4.5,0 -1.2,-1.2 Z");

    /// <summary>At most this many particles at once on a layer: a burst during a burst does not pile up.</summary>
    public const int MaxParticles = 40;

    private sealed record Tween(double Seconds, Action<double> Apply, Action? Done) { public double Elapsed; }

    // Keyed on the thing moved, so a new effect replaces the running one on that property.
    private static readonly Dictionary<(object Target, string Property), Tween> Tweens = new();
    // At the priority of rendering: at the default, layout work on a busy machine left it a tick in 200 ms.
    private static readonly DispatcherTimer Clock = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private static DateTime _last;
    private static bool _hooked;

    /// <summary>Tweens running now; 0 once every effect has ended.</summary>
    public static int Running => Tweens.Count;

    private static void Start(object target, string property, double seconds, Action<double> apply, Action? done = null)
    {
        Tweens[(target, property)] = new Tween(seconds, apply, done);
        apply(0);
        if (!_hooked) { _hooked = true; Clock.Tick += (_, _) => Advance(); }
        if (!Clock.IsEnabled) { _last = DateTime.UtcNow; Clock.Start(); }
    }

    private static void Advance()
    {
        var now = DateTime.UtcNow; var dt = (now - _last).TotalSeconds; _last = now;
        foreach (var (key, tween) in Tweens.ToArray())
        {
            tween.Elapsed += dt;
            var t = Math.Min(1, tween.Elapsed / tween.Seconds);
            tween.Apply(t);
            if (t < 1) continue;
            Tweens.Remove(key);
            tween.Done?.Invoke();
        }
        if (Tweens.Count == 0) Clock.Stop();
    }

    // WPF's easing formulas, so a pop has the same spring as on Windows.
    public static double ElasticOut(double t, int oscillations, double springiness)
    {
        var u = 1 - t;
        var expo = (Math.Exp(springiness * u) - 1) / (Math.Exp(springiness) - 1);
        return 1 - expo * Math.Sin((2 * Math.PI * oscillations + Math.PI / 2) * u);
    }
    public static double BackOut(double t, double amplitude)
    {
        var u = 1 - t;
        return 1 - (u * u * u - u * amplitude * Math.Sin(Math.PI * u));
    }
    public static double QuadOut(double t) => 1 - (1 - t) * (1 - t);

    /// <summary>The element's scale, rotation and shift, made once (around its centre) and reused by every effect.</summary>
    private static (ScaleTransform Scale, RotateTransform Rotate, TranslateTransform Shift) Parts(Control e)
    {
        if (e.RenderTransform is TransformGroup { Children.Count: 3 } g
            && g.Children[0] is ScaleTransform s && g.Children[1] is RotateTransform r && g.Children[2] is TranslateTransform t)
            return (s, r, t);
        s = new ScaleTransform(1, 1); r = new RotateTransform(0); t = new TranslateTransform();
        var group = new TransformGroup(); group.Children.Add(s); group.Children.Add(r); group.Children.Add(t);
        e.RenderTransform = group;
        e.RenderTransformOrigin = RelativePoint.Center;
        return (s, r, t);
    }

    private static void Scale(Control e, double fromX, double fromY, double seconds, Func<double, double> ease)
    {
        var (scale, _, _) = Parts(e);
        Start(scale, "scale", seconds, t => { var k = ease(t); scale.ScaleX = fromX + (1 - fromX) * k; scale.ScaleY = fromY + (1 - fromY) * k; });
    }

    /// <summary>Grows to <paramref name="size"/> and springs back.</summary>
    public static void Pop(Control e, double size = 1.35, double seconds = 0.5) => Scale(e, size, size, seconds, t => ElasticOut(t, 2, 5));

    /// <summary>Squash and stretch: wide and flat, then it springs back (a banked chain, a combo).</summary>
    public static void Stretch(Control e, double wide = 1.5, double seconds = 0.6) => Scale(e, wide, 1 / wide, seconds, t => ElasticOut(t, 3, 4));

    /// <summary>A quick left-right shake that dies out (a lost chain, a crash, a crunch).</summary>
    public static void Shake(Control e, double pixels = 4, double seconds = 0.4)
    {
        var (_, _, shift) = Parts(e);
        const int steps = 7;
        Start(shift, "x", seconds, t =>
        {
            var at = t * (steps + 1); var step = (int)at;
            double Peak(int i) => i >= steps ? 0 : (i % 2 == 0 ? 1 : -1) * pixels * (1 - i / (double)steps);
            var from = step == 0 ? 0 : Peak(step - 1);
            shift.X = t >= 1 ? 0 : from + (Peak(step) - from) * (at - step);
        });
    }

    /// <summary>Turns the element smoothly towards an angle (the drifting car, the lean of the chain).</summary>
    public static void Lean(Control e, double degrees, double seconds = 0.12)
    {
        var (_, rotate, _) = Parts(e);
        var from = rotate.Angle;
        Start(rotate, "angle", seconds, t => rotate.Angle = from + (degrees - from) * QuadOut(t));
    }

    /// <summary>Leaves a bubble at a slight alternating angle.</summary>
    public static void Tilt(Control e, double maxDegrees = 6)
    {
        var (_, rotate, _) = Parts(e);
        var target = (Rng.Next(2) == 0 ? 1 : -1) * maxDegrees;
        Start(rotate, "angle", 0.25, t => rotate.Angle = target * QuadOut(t));
    }

    /// <summary>Gently bobs an airborne trick bubble, and stops when it lands.</summary>
    public static void Bob(Control e, bool on)
    {
        var (_, _, shift) = Parts(e);
        var key = ((object)shift, "bob");
        if (!on) { Tweens.Remove(key); shift.Y = 0; return; }
        if (Tweens.ContainsKey(key)) return;
        void Cycle() => Start(shift, "bob", 1, t => shift.Y = -3 * Math.Sin(t * 2 * Math.PI), Cycle);
        Cycle();
    }

    /// <summary>One full turn, ending where it started (a 360).</summary>
    public static void Spin(Control e, double seconds = 0.7)
    {
        var (_, rotate, _) = Parts(e);
        var now = rotate.Angle;
        Start(rotate, "angle", seconds, t => rotate.Angle = now - 360 + 360 * BackOut(t, 0.4));
    }

    /// <summary>A width that springs to its new value (the wreck meter).</summary>
    public static void SpringWidth(Control e, double target, double seconds = 0.35)
    {
        var from = double.IsNaN(e.Width) ? 0 : e.Width;
        Start(e, "width", seconds, t => e.Width = Math.Max(0, from + (target - from) * BackOut(t, 0.5)));
    }

    /// <summary>A width set at once, also over a spring that is still running.</summary>
    public static void SetWidth(Control e, double width) { Tweens.Remove((e, "width")); e.Width = width; }

    /// <summary>A puff of tyre smoke at a point of the layer: it grows, drifts away and fades.</summary>
    public static void Puff(Canvas layer, Point at, Vector drift, double size = 7)
    {
        if (layer.Children.Count >= MaxParticles) return;
        var puff = new Ellipse { Width = size, Height = size, Fill = Smoke, IsHitTestVisible = false };
        Canvas.SetLeft(puff, at.X - size / 2); Canvas.SetTop(puff, at.Y - size / 2);
        var (scale, _, shift) = Parts(puff);
        layer.Children.Add(puff);
        Start(puff, "life", 0.75, t =>
        {
            scale.ScaleX = scale.ScaleY = 0.5 + 1.8 * QuadOut(t);
            shift.X = drift.X * QuadOut(t); shift.Y = drift.Y * QuadOut(t);
            puff.Opacity = 0.8 * (1 - t);
        }, () => layer.Children.Remove(puff));
    }

    /// <summary>Debris flying up and falling down with a spin (a crunch, a part torn off): little outlined chunks in the given colours.</summary>
    public static void Debris(Canvas layer, Point at, IBrush[] colours, int count = 7, double reach = 30)
    {
        for (var i = 0; i < count && layer.Children.Count < MaxParticles; i++)
        {
            var size = 3 + Rng.NextDouble() * 3;
            var chunk = new Rectangle { Width = size, Height = size * (0.6 + Rng.NextDouble() * 0.8), Fill = colours[Rng.Next(colours.Length)], Stroke = Outline, StrokeThickness = 0.6, IsHitTestVisible = false };
            Canvas.SetLeft(chunk, at.X - size / 2); Canvas.SetTop(chunk, at.Y - size / 2);
            var (_, rotate, shift) = Parts(chunk);
            layer.Children.Add(chunk);
            var seconds = 0.6 + Rng.NextDouble() * 0.35;
            var angle = (-160 + Rng.NextDouble() * 140) * Math.PI / 180;   // upwards, a fan from left to right
            var distance = reach * (0.5 + Rng.NextDouble() * 0.6);
            var dx = Math.Cos(angle) * distance; var peak = Math.Sin(angle) * distance;
            var turn = (Rng.Next(2) == 0 ? -1 : 1) * (200 + Rng.Next(300));
            Start(chunk, "life", seconds, t =>
            {
                shift.X = dx * t;
                shift.Y = t < 0.4 ? peak * QuadOut(t / 0.4) : peak + reach * 0.9 * QuadOut((t - 0.4) / 0.6);
                rotate.Angle = turn * t;
                chunk.Opacity = t < 0.5 ? 1 : 2 * (1 - t);
            }, () => layer.Children.Remove(chunk));
        }
    }

    /// <summary>Little four-pointed stars flying out in every direction and fading (a banked chain, a best, a combo).</summary>
    public static void Sparkle(Canvas layer, Point at, IBrush colour, int count = 8, double reach = 26)
    {
        for (var i = 0; i < count && layer.Children.Count < MaxParticles; i++)
        {
            var star = new Avalonia.Controls.Shapes.Path { Data = Star, Fill = colour, Stroke = Outline, StrokeThickness = 0.5, IsHitTestVisible = false };
            Canvas.SetLeft(star, at.X); Canvas.SetTop(star, at.Y);
            var (scale, rotate, shift) = Parts(star);
            star.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Absolute);
            layer.Children.Add(star);
            var seconds = 0.5 + Rng.NextDouble() * 0.3;
            var angle = (i + Rng.NextDouble() * 0.6) / count * 2 * Math.PI;
            var distance = reach * (0.6 + Rng.NextDouble() * 0.5);
            Start(star, "life", seconds, t =>
            {
                shift.X = Math.Cos(angle) * distance * QuadOut(t); shift.Y = Math.Sin(angle) * distance * QuadOut(t);
                scale.ScaleX = scale.ScaleY = 0.4 + 0.9 * BackOut(t, 1);
                rotate.Angle = 180 * t;
                star.Opacity = t < 0.45 ? 1 : (1 - t) / 0.55;
            }, () => layer.Children.Remove(star));
        }
    }

    /// <summary>The centre of an element in the layer's coordinates (with the element's own transforms).</summary>
    public static Point CentreIn(Control e, Visual layer) =>
        e.IsEffectivelyVisible && e.TranslatePoint(new Point(e.Bounds.Width / 2, e.Bounds.Height / 2), layer) is { } at ? at : new Point(0, 0);
}
