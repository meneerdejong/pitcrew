using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace PitCrewSharp.App;

/// <summary>
/// Cartoon effects for the mini HUD's drift and destruction blocks: a pop that springs back, squash and stretch, a shake,
/// a lean, a spin, smoke puffs, flying debris and sparkles. Each is a short WPF animation started by an event or a change;
/// nothing runs in between, and the particles remove themselves. The HUD window is layered (transparent), so every
/// effect is kept small: a few shapes, under a second.
/// </summary>
internal static class CartoonFx
{
    private static readonly Random Rng = new();
    private static readonly Brush Outline = Frozen(Color.FromRgb(0x10, 0x10, 0x14));
    private static readonly Brush Smoke = Frozen(Color.FromArgb(0xB0, 0xE8, 0xE8, 0xEE));

    /// <summary>At most this many particles at once on a layer: a burst during a burst does not pile up.</summary>
    private const int MaxParticles = 40;

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Duration Secs(double s) => new(TimeSpan.FromSeconds(s));

    /// <summary>The element's scale, rotation and shift, made once (around its centre) and reused by every effect.</summary>
    private static (ScaleTransform Scale, RotateTransform Rotate, TranslateTransform Shift) Parts(UIElement e)
    {
        if (e.RenderTransform is TransformGroup { Children.Count: 3 } g
            && g.Children[0] is ScaleTransform s && g.Children[1] is RotateTransform r && g.Children[2] is TranslateTransform t)
            return (s, r, t);
        s = new ScaleTransform(1, 1);
        r = new RotateTransform(0);
        t = new TranslateTransform();
        e.RenderTransform = new TransformGroup { Children = { s, r, t } };
        e.RenderTransformOrigin = new Point(0.5, 0.5);
        return (s, r, t);
    }

    /// <summary>Grows to <paramref name="size"/> and springs back.</summary>
    public static void Pop(UIElement e, double size = 1.35, double seconds = 0.5)
    {
        var (scale, _, _) = Parts(e);
        var ease = new ElasticEase { Oscillations = 2, Springiness = 5, EasingMode = EasingMode.EaseOut };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(size, 1, Secs(seconds)) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(size, 1, Secs(seconds)) { EasingFunction = ease });
    }

    /// <summary>Squash and stretch: wide and flat, then it springs back (a banked chain, a combo).</summary>
    public static void Stretch(UIElement e, double wide = 1.5, double seconds = 0.6)
    {
        var (scale, _, _) = Parts(e);
        var ease = new ElasticEase { Oscillations = 3, Springiness = 4, EasingMode = EasingMode.EaseOut };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(wide, 1, Secs(seconds)) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1 / wide, 1, Secs(seconds)) { EasingFunction = ease });
    }

    /// <summary>A quick left-right shake that dies out (a lost chain, a crash, a crunch).</summary>
    public static void Shake(UIElement e, double pixels = 4, double seconds = 0.4)
    {
        var (_, _, shift) = Parts(e);
        var a = new DoubleAnimationUsingKeyFrames { Duration = Secs(seconds) };
        const int steps = 7;
        for (int i = 0; i < steps; i++)
            a.KeyFrames.Add(new LinearDoubleKeyFrame((i % 2 == 0 ? 1 : -1) * pixels * (1 - i / (double)steps),
                KeyTime.FromPercent((i + 1) / (double)(steps + 1))));
        a.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
        shift.BeginAnimation(TranslateTransform.XProperty, a);
    }

    /// <summary>Turns the element smoothly towards an angle (the drifting car, the lean of the chain).</summary>
    public static void Lean(UIElement e, double degrees, double seconds = 0.12)
    {
        var (_, rotate, _) = Parts(e);
        rotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(degrees, Secs(seconds)) { EasingFunction = new QuadraticEase() }, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>One full turn, ending where it started (a 360).</summary>
    public static void Spin(UIElement e, double seconds = 0.7)
    {
        var (_, rotate, _) = Parts(e);
        double now = rotate.Angle;
        rotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(now - 360, now, Secs(seconds)) { EasingFunction = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut } });
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, object> Bobbing = new();

    /// <summary>A slow bob up and down until stopped (the trick bubble while the truck is in the air).</summary>
    public static void Bob(UIElement e, bool on)
    {
        var (_, _, shift) = Parts(e);
        if (!on)
        {
            if (Bobbing.Remove(e)) shift.BeginAnimation(TranslateTransform.YProperty, null);
            return;
        }
        if (Bobbing.TryGetValue(e, out _)) return;
        Bobbing.Add(e, new object());
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-2, 2, Secs(0.35))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        });
    }

    /// <summary>Tilts the element to a random comic angle, a few degrees either way.</summary>
    public static void Tilt(UIElement e, double maxDegrees = 6)
    {
        var (_, rotate, _) = Parts(e);
        rotate.BeginAnimation(RotateTransform.AngleProperty, null);
        rotate.Angle = (Rng.NextDouble() * 2 - 1) * maxDegrees;
    }

    /// <summary>A puff of tyre smoke at a point of the layer: it grows, drifts away and fades.</summary>
    public static void Puff(Canvas layer, Point at, Vector drift, double size = 7)
    {
        if (layer.Children.Count >= MaxParticles) return;
        var puff = new Ellipse { Width = size, Height = size, Fill = Smoke, IsHitTestVisible = false };
        Canvas.SetLeft(puff, at.X - size / 2);
        Canvas.SetTop(puff, at.Y - size / 2);
        var (scale, _, shift) = Parts(puff);
        layer.Children.Add(puff);

        var d = Secs(0.75);
        var grow = new DoubleAnimation(0.5, 2.3, d) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, drift.X, d) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, drift.Y, d) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        var fade = new DoubleAnimation(0.8, 0, d);
        fade.Completed += (_, _) => layer.Children.Remove(puff);
        puff.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    /// <summary>
    /// Debris flying up and falling down with a spin (a crunch, a part torn off): little outlined chunks in the given colours.
    /// </summary>
    public static void Debris(Canvas layer, Point at, Brush[] colours, int count = 7, double reach = 30)
    {
        for (int i = 0; i < count && layer.Children.Count < MaxParticles; i++)
        {
            double size = 3 + Rng.NextDouble() * 3;
            var chunk = new Rectangle
            {
                Width = size, Height = size * (0.6 + Rng.NextDouble() * 0.8),
                Fill = colours[Rng.Next(colours.Length)], Stroke = Outline, StrokeThickness = 0.6, IsHitTestVisible = false,
            };
            Canvas.SetLeft(chunk, at.X - size / 2);
            Canvas.SetTop(chunk, at.Y - size / 2);
            var (_, rotate, shift) = Parts(chunk);
            layer.Children.Add(chunk);

            double seconds = 0.6 + Rng.NextDouble() * 0.35;
            double angle = (-160 + Rng.NextDouble() * 140) * Math.PI / 180;   // upwards, a fan from left to right
            double distance = reach * (0.5 + Rng.NextDouble() * 0.6);
            double dx = Math.Cos(angle) * distance, peak = Math.Sin(angle) * distance;
            shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, dx, Secs(seconds)));
            var y = new DoubleAnimationUsingKeyFrames { Duration = Secs(seconds) };
            y.KeyFrames.Add(new EasingDoubleKeyFrame(peak, KeyTime.FromPercent(0.4), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            y.KeyFrames.Add(new EasingDoubleKeyFrame(peak + reach * 0.9, KeyTime.FromPercent(1), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
            shift.BeginAnimation(TranslateTransform.YProperty, y);
            rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, (Rng.Next(2) == 0 ? -1 : 1) * (200 + Rng.Next(300)), Secs(seconds)));
            var fade = new DoubleAnimation(1, 0, Secs(seconds)) { BeginTime = TimeSpan.FromSeconds(seconds * 0.5) };
            fade.Completed += (_, _) => layer.Children.Remove(chunk);
            chunk.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }

    /// <summary>Little four-pointed stars flying out in every direction and fading (a banked chain, a best, a combo).</summary>
    public static void Sparkle(Canvas layer, Point at, Brush colour, int count = 8, double reach = 26)
    {
        for (int i = 0; i < count && layer.Children.Count < MaxParticles; i++)
        {
            var star = new Path
            {
                Data = StarGeometry, Fill = colour, Stroke = Outline, StrokeThickness = 0.5, IsHitTestVisible = false,
            };
            Canvas.SetLeft(star, at.X);
            Canvas.SetTop(star, at.Y);
            var (scale, rotate, shift) = Parts(star);
            star.RenderTransformOrigin = new Point(0, 0);
            layer.Children.Add(star);

            double seconds = 0.5 + Rng.NextDouble() * 0.3;
            double angle = (i + Rng.NextDouble() * 0.6) / count * 2 * Math.PI;
            double distance = reach * (0.6 + Rng.NextDouble() * 0.5);
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, Math.Cos(angle) * distance, Secs(seconds)) { EasingFunction = ease });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Math.Sin(angle) * distance, Secs(seconds)) { EasingFunction = ease });
            var size = new DoubleAnimation(0.4, 1.3, Secs(seconds)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut } };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, size);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, size);
            rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 180, Secs(seconds)));
            var fade = new DoubleAnimation(1, 0, Secs(seconds)) { BeginTime = TimeSpan.FromSeconds(seconds * 0.45) };
            fade.Completed += (_, _) => layer.Children.Remove(star);
            star.BeginAnimation(UIElement.OpacityProperty, fade);
        }
    }

    private static readonly Geometry StarGeometry = MakeStar();

    private static Geometry MakeStar()
    {
        var g = Geometry.Parse("M 0,-4.5 L 1.2,-1.2 4.5,0 1.2,1.2 0,4.5 -1.2,1.2 -4.5,0 -1.2,-1.2 Z");
        g.Freeze();
        return g;
    }

    /// <summary>The centre of an element in the layer's coordinates (with the element's own transforms).</summary>
    public static Point CentreIn(FrameworkElement e, Visual layer) =>
        e.IsVisible ? e.TranslatePoint(new Point(e.ActualWidth / 2, e.ActualHeight / 2), (UIElement)layer) : new Point(0, 0);
}
