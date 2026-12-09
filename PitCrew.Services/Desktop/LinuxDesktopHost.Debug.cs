using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private const string DebugUploadSetting = "ui_debug_upload";

    // One recorder per recording, bound to the account that started it: the host swaps its API client at login, and a
    // recording must not go up under the next account.
    private DebugRecorder? _debug;
    private bool _debugConnected;

    public bool IsDebugRecording => _debug?.IsRecording == true;
    public string? DebugSessionKey => IsDebugRecording ? _debug?.SessionKey : null;

    /// <summary>Uploaded once you are logged in, unless you switched that off (a local-only ui_ setting, as on Windows).</summary>
    public bool DebugUploadChosen
    {
        get { lock (_state) return !string.Equals(Store.GetCoachSetting(DebugUploadSetting), "False", StringComparison.OrdinalIgnoreCase); }
        set
        {
            lock (_state)
            {
                Store.SaveCoachSetting(DebugUploadSetting, value.ToString());
                if (_debug != null) _debug.UploadToServer = value && _api.IsLoggedIn;
            }
        }
    }

    /// <summary>Starts a recording; false when neither the folder nor the app's own folder took the file, which is then said in the messages.</summary>
    public bool StartDebugRecording(string? folder = null, string? fallbackFolder = null)
    {
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsDebugRecording) return true;
            var recorder = new DebugRecorder(_api) { UploadToServer = DebugUploadChosen && _api.IsLoggedIn };
            recorder.FallbackDirectory = fallbackFolder ?? Path.Combine(DataRoot, "DebugLogs");
            recorder.OnStatusMessage += OnDebugStatus;
            // A folder that does not exist yet comes back empty on Linux, which would make this path relative to wherever the app started
            folder ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify), "PitCrew", "DebugLogs");
            try { recorder.StartRecording(folder); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                recorder.OnStatusMessage -= OnDebugStatus;
                recorder.Dispose();
                Log("DebugStartFailed: " + error.Message);
                AddMessage("PitCrew", L.Get("ui.debug.write_failed", error.Message));
                Notify();
                return false;
            }
            _debug = recorder;
            Log("DebugStart: " + recorder.OutputPath);
            AddMessage("PitCrew", L.Get("ui.debug.recording"));
        }
        Notify();
        return true;
    }

    /// <summary>Stops and saves; the path of the file, null when nothing was recording.</summary>
    public string? StopDebugRecording()
    {
        string? path;
        lock (_state)
        {
            path = CloseDebugRecording();
            if (path != null) AddMessage("PitCrew", L.Get("ui.debug.saved", Path.GetFileName(path), Path.GetDirectoryName(path) ?? ""));
        }
        Notify();
        return path;
    }

    // Called with _state held. The recorder keeps its status event, because the last upload answers after it stopped.
    private string? CloseDebugRecording()
    {
        var recorder = _debug;
        _debug = null;
        if (recorder == null) return null;
        Log("DebugStop");
        return recorder.StopRecording();
    }

    private void OnDebugStatus(object? sender, string message)
    {
        lock (_state)
        {
            if (_disposed) return;
            AddMessage("PitCrew", message);
        }
        Notify();
    }

    private void RecordDebugEvent(string kind, string message) => _debug?.RecordEvent(kind, message);

    // Called with _state held. Null frames too: they show the connection state.
    private void RecordDebugFrame(TelemetryData? frame)
    {
        if (_debug is not { IsRecording: true } recorder) return;
        var connected = _activeReader?.IsConnected == true;
        if (connected != _debugConnected) { _debugConnected = connected; RecordDebugEvent("connection", $"Game={_currentGame} connected={connected}"); }
        recorder.RecordFrame(frame, new AppDiagnostics
        {
            CurrentSessionId = CurrentSessionId,
            LocalRecordCount = RecordedFrames,
            SharedMemoryConnected = connected,
            TtsAvailable = Tts.SpeechAvailable,
            TtsSpeaking = Tts.IsSpeaking,
            DbInitialized = Store.IsInitialized,
            DbPath = Store.GetDatabasePath(),
            DbSizeBytes = Store.GetDatabaseSize(),
            DbTotalRecords = Store.TotalRecords,
            LastCoachMessage = _messages.LastOrDefault()?.Text,
            LastError = Store.LastInitError,
        });
    }
}
