using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Button _debugRecord = null!;
    private TrackLimitsWindow? _trackLimitsWindow;

    private void OpenTrackLimits()
    {
        if (_trackLimitsWindow != null) { _trackLimitsWindow.Activate(); return; }
        _trackLimitsWindow = new TrackLimitsWindow(_host.TrackLimitsNow);
        _trackLimitsWindow.Closed += (_, _) => _trackLimitsWindow = null;
        _trackLimitsWindow.Show(this);
    }

    /// <summary>The debug tools, as in Windows' settings: the record button with what it does now, and whether a recording goes up too.</summary>
    private Control DebugTools()
    {
        var heading = Label("x.debug_tools", 10); heading.Foreground = new SolidColorBrush(Color.Parse("#FFD93D")); heading.FontWeight = FontWeight.Bold;
        _debugRecord = new Button { Padding = new Thickness(10, 5), Foreground = Brushes.White, Name = "debug_record" };
        _debugRecord.Click += (_, _) =>
        {
            if (_closing) return;
            TryAction(() =>
            {
                if (_host.IsDebugRecording) _host.StopDebugRecording();
                else _host.StartDebugRecording();
                RefreshDebugTools();
            });
        };
        var upload = Check("x.upload_to_server", () => _host.DebugUploadChosen, value => _host.DebugUploadChosen = value);
        upload.Name = "debug_upload"; upload.Foreground = new SolidColorBrush(Color.Parse("#FFD93D"));
        _translations.Add(RefreshDebugTools);
        _profileRefresh.Add(RefreshDebugTools);
        RefreshDebugTools();
        var measurements = Button("track.measure.title", OpenTrackLimits);
        measurements.Name = "track_limits"; measurements.Background = Red; measurements.Foreground = Brushes.White;
        return Stack(heading, measurements, _debugRecord, upload);
    }

    private void RefreshDebugTools()
    {
        var recording = _host.IsDebugRecording;
        _debugRecord.Content = L.Get(recording ? "ui.debug.stop" : "ui.debug.record");
        _debugRecord.Background = new SolidColorBrush(Color.Parse(recording ? "#E63946" : "#FF6B6B"));
        ToolTip.SetTip(_debugRecord, L.Get("x.record_telemetry_diagnostics_for_trouble"));
    }
}
