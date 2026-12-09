using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PitCrewSharp.App;

/// <summary>
/// The settings shelf below the HUD. It opened at a fixed window height (HudOnlyHeight + DefaultSettingsHeight = 350 DIP
/// under the HUD), but the tabs want 366 to 668 (Account &amp; Sync 528, AI 668, Sound 653, Coach settings 445), so the
/// bottom of every tab was cut off until the window was enlarged by hand. tools/loc-test --layout prints the numbers.
/// </summary>
public partial class MainWindow
{
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    /// <summary>What the visible settings tab wants below the HUD, measured at the window's width.</summary>
    private double MeasureSettingsHeight()
    {
        SettingsPanel.InvalidateMeasure();
        SettingsPanel.Measure(new Size(Math.Max(ActualWidth, MinWidth), double.PositiveInfinity));
        return Math.Ceiling(SettingsPanel.DesiredSize.Height);
    }

    /// <summary>The work area (screen minus taskbar) of the monitor the window is on, in DIP.</summary>
    private Rect CurrentWorkAreaDip()
    {
        try
        {
            var monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, 2 /* MONITOR_DEFAULTTONEAREST */);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                return new Rect(info.Work.Left / dpi.DpiScaleX, info.Work.Top / dpi.DpiScaleY,
                    (info.Work.Right - info.Work.Left) / dpi.DpiScaleX, (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY);
            }
        }
        catch (Exception) { /* fall back to the primary screen */ }
        return SystemParameters.WorkArea;
    }

    private double _settingsFitHeight;   // the window height FitSettingsHeight set last
    private bool _settingsUserSized;     // the user resized the window by hand while the shelf is open

    /// <summary>
    /// With both drawers open the dashboard (row 0, *) gives way to the settings, down to this; the window stays on the
    /// screen. On a 1200-high screen both drawers made the window 1190 high and pushed it off the bottom (26 Oct 2026).
    /// </summary>
    private const double MinDashboardWithSettings = 250;

    /// <summary>
    /// Sizes the window to the visible settings tab, within the work area of the screen it is on, and keeps the bottom
    /// on that screen. Every tab gets the height it needs (growing and shrinking). Once the user has resized the window
    /// by hand it only ever grows, so a height they chose is never taken away. AdjustWindowHeight resets this.
    /// </summary>
    private void FitSettingsHeight()
    {
        if (!_settingsExpanded || _closing) return;

        var work = CurrentWorkAreaDip();
        var wants = Math.Max(DefaultSettingsHeight, MeasureSettingsHeight());
        double target;
        if (_dashboardExpanded)
        {
            var settings = Math.Min(wants, Math.Max(DefaultSettingsHeight, work.Height - HudOnlyHeight - MinDashboardWithSettings));
            target = Math.Min(HudOnlyHeight + DefaultDashboardHeight + settings, Math.Max(work.Height, HudOnlyHeight + DefaultSettingsHeight));
        }
        else
        {
            var room = Math.Max(DefaultSettingsHeight, work.Height - HudOnlyHeight);
            target = HudOnlyHeight + Math.Min(wants, room);
        }

        // A height other than the one set last time was chosen by the user.
        if (!_settingsUserSized && _settingsFitHeight > 0 && Math.Abs(Height - _settingsFitHeight) > 1.5)
            _settingsUserSized = true;

        if (_settingsUserSized)
        {
            if (target > Height + 0.5) Height = target;
        }
        else if (Math.Abs(target - Height) > 0.5)
        {
            Height = target;
        }
        _settingsFitHeight = Height;

        // The window grows downwards from the HUD; pull it up when that would put the bottom off the screen (with both
        // drawers open too: the window is no taller than the screen, so it fits).
        if (Top + Height > work.Bottom)
            Top = Math.Max(work.Top, work.Bottom - Height);
    }
}
