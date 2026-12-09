using System.Runtime.InteropServices;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    /// <summary>
    /// What the app knows for a bug report, the same keys as Windows' BuildBugReportContext. No passwords, tokens or API keys:
    /// of the AI setting only the provider and model go along. Paths are cleaned when the report is built (BugReportBuilder.Build).
    /// </summary>
    public Dictionary<string, object?> BugReportContext(int screenWidth, int screenHeight, double scale)
    {
        lock (_state)
        {
            var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
            long? uptime = null;
            try { uptime = (long)(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMinutes; }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return new Dictionary<string, object?>
            {
                ["app_version"] = version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "?",
                ["os"] = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}",
                ["dotnet"] = RuntimeInformation.FrameworkDescription,
                ["ui_language"] = L.Lang,
                ["coaching_language"] = Responses.CurrentLanguage,
                ["uptime_minutes"] = uptime,
                ["screen"] = new Dictionary<string, object?> { ["width"] = screenWidth, ["height"] = screenHeight, ["dpi_scale"] = Math.Round(scale, 2) },
                ["game"] = GameName,
                ["game_connected"] = _activeReader?.IsConnected == true,
                ["track"] = _frame?.TrackName ?? "",
                ["track_variation"] = _frame?.TrackVariation ?? "",
                ["car"] = _frame?.CarName ?? "",
                ["session"] = new Dictionary<string, object?> { ["local_id"] = CurrentSessionId, ["records"] = RecordedFrames },
                ["logged_in"] = _api.IsLoggedIn,
                ["server"] = _api.BaseUrl,
                ["ai"] = new Dictionary<string, object?> { ["provider"] = Ai.Provider, ["model"] = Ai.IsConfigured ? Ai.Model : null },
                ["database"] = new Dictionary<string, object?>
                {
                    ["path"] = Store.GetDatabasePath(),
                    ["size_mb"] = Store.GetDatabaseSize() / (1024 * 1024),
                    ["total_records"] = Store.TotalRecords,
                },
                ["debug_recording"] = new Dictionary<string, object?>
                {
                    ["active"] = IsDebugRecording,
                    ["session_key"] = DebugSessionKey,
                },
            };
        }
    }
}
