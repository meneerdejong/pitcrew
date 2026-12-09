using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PitCrewSharp.App;

/// <summary>
/// The PitCrew window in VR, used with the desktop mouse (sim drivers play AMS2 with the mouse, not with VR controllers):
/// the HUD overlay shows the whole window (the HUD strip and the drawers above and below it), the mouse pointer is drawn
/// in it when it is over the window, and while VR runs the window does not take the focus when clicked, so the game
/// keeps it (8 October: a click on PitCrew took the focus from AMS2 and its mouse pointer disappeared in the headset).
/// </summary>
public partial class MainWindow
{
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_NOACTIVATE = 0x08000000, WS_EX_APPWINDOW = 0x00040000;
    private bool _vrNoActivate;
    private double _vrFullStripWidth = 1200;   // the full HUD's width on screen (its MinWidth until seen)

    /// <summary>While VR runs, a click on PitCrew leaves the focus with the game (typing in PitCrew waits until after VR).</summary>
    private void SetVrNoActivate(bool on)
    {
        if (on == _vrNoActivate) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            style = on ? style | WS_EX_NOACTIVATE | WS_EX_APPWINDOW : style & ~WS_EX_NOACTIVATE;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
            _vrNoActivate = on;
            VrLog($"Window {(on ? "no longer takes" : "takes")} the focus on a click");
        }
        catch (Exception ex)
        {
            VrLog($"SetVrNoActivate error: {ex.Message}");
        }
    }

    /// <summary>
    /// Render the whole window (with the mouse pointer) to the HUD overlay and keep the HUD strip where it was.
    /// Returns the image size, or null when there is nothing to show.
    /// </summary>
    private (int, int)? CaptureVrWindow()
    {
        if (_vrOverlay == null) return null;
        var grid = MainLayoutGrid;
        double hw = MainHudBorder.ActualWidth, hh = MainHudBorder.ActualHeight;
        if (hw < 100 || hh < 20 || grid.ActualWidth < 100) return null;

        int w = (int)Math.Ceiling(grid.ActualWidth), h = (int)Math.Ceiling(grid.ActualHeight);
        int bufSize = w * h * 4;
        if (_vrPixelBuffer == null || _vrPixelBuffer.Length != bufSize)
        {
            _vrPixelBuffer = new byte[bufSize];
            VrLog($"VR buffer allocated: {w}x{h}");
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(grid);

        // The mouse pointer, when it is over the window: in the headset there is no other way to see it.
        if (GetCursorPos(out var cursor))
        {
            var p = grid.PointFromScreen(new Point(cursor.X, cursor.Y));
            if (p.X >= 0 && p.Y >= 0 && p.X < w && p.Y < h)
            {
                var pointer = new DrawingVisual();
                using (var dc = pointer.RenderOpen())
                {
                    var arrow = Geometry.Parse("M0,0 L0,20 L5,15 L9,23 L12,22 L8,14 L15,14 Z").Clone();
                    arrow.Transform = new TranslateTransform(p.X, p.Y);
                    dc.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1.5), arrow);
                }
                rtb.Render(pointer);
            }
        }
        rtb.CopyPixels(_vrPixelBuffer, w * 4, 0);

        // Keep the strip at its place and size: the image grows around it when a drawer opens.
        var strip = MainHudBorder.TranslatePoint(new Point(0, 0), grid);
        // The configured width is that of the full HUD; the mini HUD keeps the same scale, so it is smaller in VR too
        // (8 October: scaled to the same width it came out a little larger than the full HUD).
        if (!_miniHudMode) _vrFullStripWidth = hw;
        float metresPerPixel = _vrOverlay.HudStripWidthMeters / (float)_vrFullStripWidth;
        float right = (float)(w / 2.0 - (strip.X + hw / 2)) * metresPerPixel;
        float up = -(float)(h / 2.0 - (strip.Y + hh / 2)) * metresPerPixel;
        _vrOverlay.SetHudLayout(w * metresPerPixel, right, up);

        _vrOverlay.UpdateHudTexture(_vrPixelBuffer, w, h);
        return (w, h);
    }
}
