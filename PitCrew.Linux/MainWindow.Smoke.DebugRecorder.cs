using Avalonia.Controls;
using Avalonia.Interactivity;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeDebugRecorderAsync(Action<string, bool> check)
    {
        Navigate("settings"); await Task.Delay(100);
        void Click() => _debugRecord.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        check("debug_button_shows_record", (_debugRecord.Content as string) == L.Get("ui.debug.record") && !_host.IsDebugRecording);
        Click(); await Task.Delay(50);
        check("debug_button_starts_and_shows_stop", _host.IsDebugRecording && (_debugRecord.Content as string) == L.Get("ui.debug.stop"));
        check("debug_start_is_told", _host.Messages.Any(line => line.Text == L.Get("ui.debug.recording")));
        var folder = Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "Documents", "PitCrew", "DebugLogs");
        Click(); await Task.Delay(50);
        check("debug_button_stops_and_shows_record", !_host.IsDebugRecording && (_debugRecord.Content as string) == L.Get("ui.debug.record"));
        check("debug_file_in_the_documents_folder", Directory.Exists(folder) && Directory.GetFiles(folder, "pitcrew_debug_*.json").Length == 1);
    }
}
