using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>A real native topmost tool window, including on X11; the compositor controls topmost on Wayland.</summary>
public sealed class MiniHudWindow : Window
{
    private readonly TextBlock _text = new() { FontSize = 20, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
    public MiniHudWindow()
    {
        Title = "PitCrew HUD"; Width = 440; Height = 210; MinWidth = 300; MinHeight = 150;
        Topmost = true; ShowInTaskbar = false; Background = new SolidColorBrush(Color.Parse("#111d30"));
        Content = new Border { Padding = new Thickness(15), Child = _text };
        KeyDown += (_, e) => LinuxKeyboardInput.ReportKey(e.Key.ToString(), true);
        KeyUp += (_, e) => LinuxKeyboardInput.ReportKey(e.Key.ToString(), false);
        LostFocus += (_, _) => LinuxKeyboardInput.ReleaseAll();
        Deactivated += (_, _) => LinuxKeyboardInput.ReleaseAll();
        Closed += (_, _) => LinuxKeyboardInput.ReleaseAll();
    }
    public void Update(TelemetryData? f, DesktopModeSnapshot mode)
    {
        _text.Text = f == null ? L.Get("ui.dashboard.offline_sub") :
            $"{f.SpeedKph:0} km/h   {L.Get("x.gear")} {f.Gear}   {L.Get("x.lap")} {f.CurrentLap}\n" +
            $"{L.Get("x.time")} {TimeSpan.FromSeconds(Math.Max(0, f.CurrentLapTime)):m\\:ss\\.fff}   Δ {f.SplitTime:+0.00;-0.00;0.00}\n" +
            $"{L.Get("x.throttle")} {f.Throttle:P0}   {L.Get("x.brake")} {f.Brake:P0}\n" +
            $"{L.Get("x.tyres")} {string.Join(" / ", f.TyreTemp.Select(t => t.ToString("0", L.Culture)))} °C\n" +
            L.Get("ui.drift.mode_" + mode.Mode.ToString().ToLowerInvariant());
    }
}
