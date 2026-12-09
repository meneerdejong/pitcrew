using System.Text.Json;
using System.Text.Json.Serialization;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;
using SystemTimer = System.Timers.Timer;

namespace PitCrewSharp.Services;

/// <summary>
/// Records telemetry data and internal app state to a JSON debug file.
/// Optionally uploads frames to the server in real-time for remote diagnostics.
/// Records at reduced rate (2Hz instead of 20Hz) to keep file sizes manageable.
/// Recording continues indefinitely until manually stopped or the app closes.
/// </summary>
public class DebugRecorder : IDisposable
{
    private readonly List<DebugFrame> _frames = new();
    private readonly List<DebugFrame> _uploadBuffer = new();
    private readonly object _lock = new();
    private readonly PitCrewApiClient? _apiClient;
    private bool _isRecording;
    private string? _outputPath;
    private string? _sessionKey;
    private DateTime _lastRecordTime = DateTime.MinValue;
    private DateTime _recordingStartTime;
    private int _droppedFrames;
    private int _fileSegment;
    private SystemTimer? _uploadTimer;

    // Record at 2Hz (every 500ms) to keep files small
    private const double RecordIntervalMs = 500;
    // Max frames before auto-flushing to disk (about 30 minutes at 2Hz)
    private const int MaxFrames = 3600;
    // Upload interval: send buffered frames to server every 30 seconds
    private const double UploadIntervalMs = 30_000;

    public bool IsRecording => _isRecording;
    public string? OutputPath => _outputPath;
    public string? SessionKey => _sessionKey;

    /// <summary>
    /// When true, debug frames are also uploaded to the server in real-time
    /// </summary>
    public bool UploadToServer { get; set; }

    public event EventHandler<string>? OnStatusMessage;

    /// <summary>Where a recording goes when the Documents folder refuses it. Windows' ransomware protection (Controlled Folder
    /// Access) or a Documents folder moved to a drive that is gone make CreateDirectory throw, and the record button crashed the
    /// app (bug report #9, 25 October 2026: "Could not find file ...\Documents\PitCrew\DebugLogs").</summary>
    public string FallbackDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "DebugLogs");

    public DebugRecorder(PitCrewApiClient? apiClient = null)
    {
        _apiClient = apiClient;
    }

    /// <summary>
    /// Start recording debug data to a file (and optionally to server)
    /// </summary>
    public void StartRecording(string? outputDirectory = null)
    {
        if (_isRecording) return;

        if (string.IsNullOrEmpty(outputDirectory))
        {
            outputDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "PitCrew", "DebugLogs"
            );
        }

        try
        {
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            outputDirectory = FallbackDirectory;
            Directory.CreateDirectory(outputDirectory);
        }

        var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        _sessionKey = $"debug_{timestamp}";
        _outputPath = Path.Combine(outputDirectory, $"pitcrew_{_sessionKey}.json");

        lock (_lock)
        {
            _frames.Clear();
            _uploadBuffer.Clear();
            _droppedFrames = 0;
            _fileSegment = 0;
            _isRecording = true;
            _recordingStartTime = DateTime.Now;
            _lastRecordTime = DateTime.MinValue;
        }

        // Add a header frame with system info
        var header = new DebugFrame
        {
            FrameType = "header",
            WallClock = DateTime.Now.ToString("o"),
            DiagMessage = $"PitCrew Debug Recording started | " +
                          $"AppVersion: {GetAppVersion()} | " +
                          $"OS: {Environment.OSVersion} | " +
                          $"CLR: {Environment.Version} | " +
                          $"BaseDir: {AppDomain.CurrentDomain.BaseDirectory}"
        };

        lock (_lock)
        {
            _frames.Add(header);
            QueueUpload(header);
        }

        // Start upload timer if server upload is enabled
        if (UploadToServer && _apiClient != null)
        {
            _uploadTimer = new SystemTimer(UploadIntervalMs);
            _uploadTimer.Elapsed += async (s, e) => await FlushToServer();
            _uploadTimer.AutoReset = true;
            _uploadTimer.Start();
        }

        var msg = UploadToServer && _apiClient != null
            ? L.Get("ui.debug.rec_upload", Path.GetFileName(_outputPath))
            : L.Get("ui.debug.rec_local", Path.GetFileName(_outputPath));
        OnStatusMessage?.Invoke(this, msg);
    }

    private static string GetAppVersion()
    {
        try
        {
            var asm = System.Reflection.Assembly.GetEntryAssembly();
            return asm?.GetName().Version?.ToString(3) ?? "unknown";
        }
        catch { return "unknown"; }
    }

    /// <summary>
    /// Record a telemetry frame + internal state
    /// </summary>
    public void RecordFrame(TelemetryData? telemetry, AppDiagnostics diag)
    {
        if (!_isRecording) return;

        // Throttle to 2Hz
        var now = DateTime.Now;
        if ((now - _lastRecordTime).TotalMilliseconds < RecordIntervalMs)
        {
            _droppedFrames++;
            return;
        }
        _lastRecordTime = now;

        var frame = new DebugFrame
        {
            FrameType = "telemetry",
            WallClock = now.ToString("o"),
            ElapsedSeconds = (now - _recordingStartTime).TotalSeconds,

            // Telemetry snapshot
            GameState = telemetry?.GameState.ToString(),
            SessionState = telemetry?.SessionState.ToString(),
            RaceState = telemetry?.RaceState.ToString(),
            TrackName = telemetry?.TrackName,
            CarName = telemetry?.CarName,
            SpeedKph = telemetry?.SpeedKph ?? 0,
            RPM = telemetry?.RPM ?? 0,
            MaxRPM = telemetry?.MaxRPM ?? 0,
            Gear = telemetry?.Gear ?? 0,
            Throttle = telemetry?.Throttle ?? 0,
            Brake = telemetry?.Brake ?? 0,
            Steering = telemetry?.Steering ?? 0,
            LapsCompleted = telemetry?.LapsCompleted ?? 0,
            LapDistance = telemetry?.LapDistance ?? 0,
            CurrentLapTime = telemetry?.CurrentLapTime ?? 0,
            LastLapTime = telemetry?.LastLapTime ?? 0,
            BestLapTime = telemetry?.BestLapTime ?? 0,
            Position = telemetry?.Position ?? 0,
            NumParticipants = telemetry?.NumParticipants ?? 0,
            FuelLevel = telemetry?.FuelLevel ?? 0,
            FuelCapacity = telemetry?.FuelCapacity ?? 0,
            TyreTemp = telemetry?.TyreTemp,
            TyreWear = telemetry?.TyreWear,
            IsRacing = telemetry?.IsRacing ?? false,
            Version = telemetry?.Version ?? 0,
            LapInvalidated = telemetry?.LapInvalidated ?? false,
            LapValidityKnown = telemetry?.LapValidityKnown,
            TyresOut = telemetry?.TyresOut ?? -1,
            TrackLimits = TrackLimitTelemetryCodec.Deserialize(TrackLimitTelemetryCodec.Serialize(telemetry?.TrackLimits)),

            // App diagnostics
            Diag = diag
        };

        lock (_lock)
        {
            _frames.Add(frame);
            QueueUpload(frame);

            // Auto-flush to disk when buffer is full, but keep recording
            if (_frames.Count >= MaxFrames)
            {
                _fileSegment++;
                FlushToDisk();
                _frames.Clear();

                // Add continuation marker so new segment is recognizable
                var continuation = new DebugFrame
                {
                    FrameType = "continuation",
                    WallClock = DateTime.Now.ToString("o"),
                    ElapsedSeconds = (DateTime.Now - _recordingStartTime).TotalSeconds,
                    DiagMessage = $"Segment {_fileSegment} — recording continues"
                };
                _frames.Add(continuation);

                OnStatusMessage?.Invoke(this, L.Get("ui.debug.segment_saved", _fileSegment));
            }
        }
    }

    /// <summary>
    /// Record a diagnostic event (TTS, session change, error, etc.)
    /// </summary>
    public void RecordEvent(string eventType, string message)
    {
        if (!_isRecording) return;

        var frame = new DebugFrame
        {
            FrameType = "event",
            WallClock = DateTime.Now.ToString("o"),
            ElapsedSeconds = (DateTime.Now - _recordingStartTime).TotalSeconds,
            DiagEventType = eventType,
            DiagMessage = message
        };

        lock (_lock)
        {
            _frames.Add(frame);
            QueueUpload(frame);
        }
    }

    /// <summary>
    /// Stop recording and save remaining data to disk (and server)
    /// </summary>
    public string? StopRecording()
    {
        if (!_isRecording) return null;

        _isRecording = false;

        // Stop upload timer
        _uploadTimer?.Stop();
        _uploadTimer?.Dispose();
        _uploadTimer = null;

        // Add footer
        var footer = new DebugFrame
        {
            FrameType = "footer",
            WallClock = DateTime.Now.ToString("o"),
            ElapsedSeconds = (DateTime.Now - _recordingStartTime).TotalSeconds,
            DiagMessage = $"Recording stopped | {_fileSegment} segments | {_droppedFrames} dropped (throttled)"
        };

        lock (_lock)
        {
            _frames.Add(footer);
            QueueUpload(footer);
        }

        // A completed segment already owns its number; the remaining frames need a new file.
        if (_fileSegment > 0) _fileSegment++;
        var path = FlushToDisk();

        // Final server upload of remaining buffer
        if (UploadToServer && _apiClient != null)
        {
            _ = FlushToServer();
        }

        if (path != null) OnStatusMessage?.Invoke(this, L.Get("ui.debug.saved_file", Path.GetFileName(path)));

        lock (_lock) { _frames.Clear(); }

        return path;
    }

    /// <summary>
    /// Flush current frames to disk
    /// </summary>
    private string? FlushToDisk()
    {
        if (string.IsNullOrEmpty(_outputPath)) return null;

        try
        {
            List<DebugFrame> snapshot;
            lock (_lock) { snapshot = new List<DebugFrame>(_frames); }

            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            };
            var json = JsonSerializer.Serialize(snapshot, options);

            // If we have segments, append segment number to filename
            var path = _outputPath;
            if (_fileSegment > 0)
            {
                var dir = Path.GetDirectoryName(path) ?? "";
                var name = Path.GetFileNameWithoutExtension(path);
                path = Path.Combine(dir, $"{name}_seg{_fileSegment}.json");
            }

            File.WriteAllText(path, json);
            return path;
        }
        catch (Exception ex)
        {
            OnStatusMessage?.Invoke(this, L.Get("ui.debug.write_failed", ex.Message));
            return null;
        }
    }

    /// <summary>
    /// Flush buffered frames to the server
    /// </summary>
    private async Task FlushToServer()
    {
        if (_apiClient == null || string.IsNullOrEmpty(_sessionKey)) return;

        List<DebugFrame> batch;
        lock (_lock)
        {
            if (_uploadBuffer.Count == 0) return;
            batch = new List<DebugFrame>(_uploadBuffer);
            _uploadBuffer.Clear();
        }

        try
        {
            var success = await _apiClient.SendDebugBatchAsync(_sessionKey, batch);
            if (!success)
            {
                OnStatusMessage?.Invoke(this, L.Get("ui.debug.upload_failed", batch.Count));
                // Put frames back so they're retried next cycle
                lock (_lock) { RetryUpload(batch); }
            }
        }
        catch (Exception ex)
        {
            OnStatusMessage?.Invoke(this, L.Get("ui.debug.upload_error", ex.Message));
            lock (_lock) { RetryUpload(batch); }
        }
    }

    // Called with _lock held. Local-only recordings never retain a second copy of every segment.
    private void QueueUpload(DebugFrame frame)
    {
        if (!UploadToServer || _apiClient == null) return;
        if (_uploadBuffer.Count >= MaxFrames) _uploadBuffer.RemoveAt(0);
        _uploadBuffer.Add(frame);
    }

    private void RetryUpload(List<DebugFrame> batch)
    {
        if (!UploadToServer || _apiClient == null) { _uploadBuffer.Clear(); return; }
        _uploadBuffer.InsertRange(0, batch);
        if (_uploadBuffer.Count > MaxFrames) _uploadBuffer.RemoveRange(0, _uploadBuffer.Count - MaxFrames);
    }

    public void Dispose()
    {
        if (_isRecording) StopRecording();
        _uploadTimer?.Dispose();
    }
}

/// <summary>
/// A single frame in the debug recording
/// </summary>
public class DebugFrame
{
    public bool LapInvalidated { get; set; }
    public bool? LapValidityKnown { get; set; }
    public int TyresOut { get; set; } = -1;
    public TrackLimitTelemetry? TrackLimits { get; set; }

    // Frame metadata
    public string FrameType { get; set; } = "telemetry"; // header, telemetry, event, footer, continuation
    public string WallClock { get; set; } = "";
    public double ElapsedSeconds { get; set; }

    // Telemetry snapshot (null when FrameType != telemetry)
    public string? GameState { get; set; }
    public string? SessionState { get; set; }
    public string? RaceState { get; set; }
    public string? TrackName { get; set; }
    public string? CarName { get; set; }
    public float SpeedKph { get; set; }
    public float RPM { get; set; }
    public float MaxRPM { get; set; }
    public int Gear { get; set; }
    public float Throttle { get; set; }
    public float Brake { get; set; }
    public float Steering { get; set; }
    public int LapsCompleted { get; set; }
    public float LapDistance { get; set; }
    public float CurrentLapTime { get; set; }
    public float LastLapTime { get; set; }
    public float BestLapTime { get; set; }
    public int Position { get; set; }
    public int NumParticipants { get; set; }
    public float FuelLevel { get; set; }
    public float FuelCapacity { get; set; }
    public float[]? TyreTemp { get; set; }
    public float[]? TyreWear { get; set; }
    public bool IsRacing { get; set; }
    public uint Version { get; set; }

    // App diagnostics (null when FrameType != telemetry)
    public AppDiagnostics? Diag { get; set; }

    // Event data (null when FrameType != event)
    public string? DiagEventType { get; set; }
    public string? DiagMessage { get; set; }
}

/// <summary>
/// Internal app state for diagnostics
/// </summary>
public class AppDiagnostics
{
    public int CurrentSessionId { get; set; }
    public int LocalRecordCount { get; set; }
    public bool SharedMemoryConnected { get; set; }
    public bool TtsAvailable { get; set; }
    public bool TtsSpeaking { get; set; }
    public bool DbInitialized { get; set; }
    public string? DbPath { get; set; }
    public long DbSizeBytes { get; set; }
    public int DbTotalRecords { get; set; }
    public string? LastCoachMessage { get; set; }
    public string? LastError { get; set; }
}
