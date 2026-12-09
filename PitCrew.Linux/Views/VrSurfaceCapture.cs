using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace PitCrewSharp.LinuxApp;

/// <summary>UI-thread owned reusable, bounded straight-alpha RGBA surfaces for OpenVR.</summary>
internal sealed class VrSurfaceCapture : IDisposable
{
    private RenderTargetBitmap? _render;
    private WriteableBitmap? _readback;
    private byte[] _rgba = [];
    private PixelSize _size;
    private double _scale;

    internal byte[] Capture(Visual visual, int maximumWidth, int maximumHeight, out PixelSize size)
    {
        var bounds = visual.Bounds;
        if (bounds.Width < 1 || bounds.Height < 1 || !double.IsFinite(bounds.Width + bounds.Height))
            throw new InvalidOperationException("The VR surface has not been arranged.");
        var scale = Math.Min(1, Math.Min(maximumWidth / bounds.Width, maximumHeight / bounds.Height));
        size = new PixelSize(Math.Max(1, (int)Math.Ceiling(bounds.Width * scale)),
            Math.Max(1, (int)Math.Ceiling(bounds.Height * scale)));
        Prepare(size, scale);
        _render!.Render(visual);
        return ReadPixels();
    }

    internal byte[] CaptureHud(VrHudView hud, out PixelSize size)
    {
        size = new PixelSize(VrHudView.SurfaceWidth, VrHudView.SurfaceHeight);
        return CaptureDrawing(hud.Render, size);
    }

    internal byte[] CaptureDrawing(Action<Avalonia.Media.DrawingContext> draw, PixelSize size)
    {
        Prepare(size, 1);
        using (var context = _render!.CreateDrawingContext(true)) draw(context);
        return ReadPixels();
    }

    private void Prepare(PixelSize size, double scale)
    {
        if (_render != null && size == _size && Math.Abs(scale - _scale) < .000001) return;
        DisposeSurfaces(); _size = size; _scale = scale;
        if (size.Width is < 1 or > 1600 || size.Height is < 1 or > 1200)
            throw new ArgumentOutOfRangeException(nameof(size));
        _render = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        _readback = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        _rgba = new byte[checked(size.Width * size.Height * 4)];
    }

    private byte[] ReadPixels()
    {
        using var pixels = _readback!.Lock();
        _render!.CopyPixels(pixels);
        var stride = checked(_size.Width * 4);
        for (var row = 0; row < _size.Height; row++)
            Marshal.Copy(IntPtr.Add(pixels.Address, row * pixels.RowBytes), _rgba, row * stride, stride);
        return _rgba;
    }

    internal void Clear() => DisposeSurfaces();
    private void DisposeSurfaces()
    { _render?.Dispose(); _readback?.Dispose(); _render = null; _readback = null; Array.Clear(_rgba); _rgba = []; }
    public void Dispose() => DisposeSurfaces();
}
