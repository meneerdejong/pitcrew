using Avalonia.Controls;
using Avalonia.Interactivity;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeTrackLimitsAsync(Action<string, bool> check)
    {
        Navigate("settings"); await Task.Delay(100);
        check("window_stays_on_top_by_default", Topmost);
        var button = (Button)FindNamed(_pages["settings"], "track_limits")!;
        button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Task.Delay(100);
        var window = _trackLimitsWindow;
        check("track_limits_button_opens_the_window", window?.IsVisible == true && window.Title == L.Get("track.measure.title"));
        check("track_limits_window_starts_with_31_rows", window?.Shown?.Values.Count == 31);
        button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Task.Delay(50);
        check("track_limits_second_click_keeps_one_window", ReferenceEquals(window, _trackLimitsWindow));
        window?.Close(); await Task.Delay(50);
        check("track_limits_closes_cleanly", _trackLimitsWindow == null);

        var frame = new TelemetryData { TrackName = "Fixture", TrackVariation = "GP", CarName = "Car", TyresOut = 2, TrackLimits = new TrackLimitTelemetry
        {
            Source = "fixture", WheelsOutside = 2, Wheels = [new WheelTrackTelemetry { SurfaceName = "gravel" }], Channels = { ["fixture.channel"] = 1.5 },
        } };
        var live = new TrackLimitsWindow(() => TrackLimitsReport.Build("AC", frame, ""));
        live.Show(this); await Task.Delay(400);
        check("track_limits_window_shows_live_values", live.Shown is { State: var state, Wheels.Count: 1, Channels.Count: > 0 } && state == L.Get("track.measure.receiving"));
        frame.TrackLimits.WheelsOutside = 4;
        string Outside() => live.Shown?.Values.First(row => row.Name == L.Get("track.measure.outside")).Value ?? "";
        for (int i = 0; i < 200 && Outside() != "4"; i++) await Task.Delay(20);
        check("track_limits_window_follows_the_data", Outside() == "4");
        live.Close();
    }
}
