using System;
using System.Threading.Tasks;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Recording;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The recording of a drive is SessionRecorder's (PitCrew.Services): which frames are live driving, session start, change and
/// end, laps, saving. Here: what the app does at its moments (the hooks, in the order they ran when this was all in
/// HandleSession), and the session's details under the names the rest of the window has always used.
/// </summary>
public partial class MainWindow : SessionRecorder.IHooks
{
    private SessionRecorder? _recorder;   // made in the constructor, right after the local store

    private SessionRecorder Recorder => _recorder!;
    private int _currentSessionId => _recorder?.SessionId ?? 0;
    private string _currentTrackName => _recorder?.TrackName ?? "";
    private string _currentTrackVariation => _recorder?.TrackVariation ?? "";
    private string _currentCarName => _recorder?.CarName ?? "";
    private string _currentSessionType => _recorder?.SessionType ?? "";
    private int _lastLap => _recorder?.LastLap ?? 0;
    private LiveFrameFilter _liveFilter => Recorder.LiveFilter;

    private int _localRecordCount
    {
        get => _recorder?.RecordCount ?? 0;
        set { if (_recorder != null) _recorder.RecordCount = value; }
    }

    void SessionRecorder.IHooks.Log(string action, string detail) => LogAction(action, detail);

    void SessionRecorder.IHooks.SessionStarting(TelemetryData t)
    {
        StartDeltaSession(t);   // the delta starts over, also when the database is not ready
        // Assetto Corsa online: the server from race.ini, so PitCrew users on the same server share a race room.
        _voiceChatManager.OnlineLobby = _currentGameType == "AC" ? PitCrewSharp.Core.SharedMemory.AcOnlineLobby.Read() : null;
        if (_voiceChatManager.OnlineLobby != null) LogAction("RaceLobby", "Assetto Corsa online server detected");

        // A championship round the player retired from and that still waits is settled before anything new starts
        ChampOnRaceLeft();
    }

    void SessionRecorder.IHooks.SessionStarted(TelemetryData t, int sessionId)
    {
        if (sessionId > 0)
        {
            _debugRecorder.RecordEvent("session", $"Session {sessionId} started: {t.TrackName} / {t.CarName} / {t.SessionState}");

            // Draait er een AMS2-kampioenschap, dan weet de kalender nu welk
            // circuit deze ronde is - zonder dat iemand het hoeft over te tikken.
            ChampNoteTrackFromGame(t.TrackName, t.TrackVariation, t.CarClass, _memoryReader.GameName);

            // Nieuwe sessie, dus de uitslag van deze ronde is nog niet verwerkt.
            _champRoundCaptured = false;
            _champRetired.Reset();
            _champRetiredFrame = null;

            // The AI's laps against their skills, from the AI files as AMS2 has them now
            AiLapsSessionStart(_memoryReader.GameName);
        }
        else
        {
            _debugRecorder.RecordEvent("session", $"Session start failed: DB initialized={_localStore.IsInitialized}");
        }

        // Notify coaching engine with full session context (once per session, regardless of DB success)
        _coachingEngine.OnSessionStart(t, _memoryReader.GameName);
        RememberGameDriverName(t.PlayerName);

        // Carlo: het raceplan voor dit circuit (kampioenschap of eigen plan) en wat hij al weet.
        CarloSessionStarted(t);

        // Jacks bochtcoach: bochtkaart en je eerdere sessies op deze baan laden.
        _cornerWet = t.RainDensity > WetRain;
        _cornerWetSince = DateTime.UtcNow;
        _coachingEngine.SetCornerWet(_cornerWet);
        _ = LoadCornerCoachDataAsync(_memoryReader.GameName ?? "", t.TrackName, t.TrackVariation ?? "",
            t.CarName, t.TrackLength, sessionId, _cornerWet);

        // Start participant tracker for Fred's multi-driver commentary
        bool isRace = t.SessionState == SessionState.Race;
        _participantTracker.StartSession(t.TrackLength, isRace);

        // Brandstofschatting schoon voor de nieuwe sessie.
        _hudFuel.Reset();

        // Start corner detection for this track
        _cornerDetectionService.StartSession(t.TrackName, t.TrackVariation, t.TrackLength, _memoryReader.GameName);
        _cornerSessionStarted = true;

        // If track layout was already learned, load it immediately for pre-corner coaching
        if (_cornerDetectionService.CurrentTrack?.Corners.Count > 0)
        {
            _coachingEngine.SetTrackLayout(_cornerDetectionService.CurrentTrack);
            _cornerAnalysisEngine.AnalyzeCorners(_cornerDetectionService.CurrentTrack, _apiClient.Username ?? "driver");
            System.Diagnostics.Debug.WriteLine($"[Corners] Loaded existing track: {_cornerDetectionService.CurrentTrack.Corners.Count} corners");
        }

        UpdateDataStatus(sessionId > 0);
    }

    void SessionRecorder.IHooks.LapSaved(TelemetryData t, int storedLap, bool valid, bool first)
    {
        // The delta judges the lap as it is saved: complete, driven live, and the game's verdict seen during it.
        _delta.LapCompleted(t.LastLapTime, valid, complete: true);
        if (valid && (_sessionBestLap <= 0 || t.LastLapTime < _sessionBestLap))
            _sessionBestLap = t.LastLapTime;

        // Coaches and corner detection as before: not for the first lap.
        if (!first)
        {
            _coachingEngine.OnLapCompleted(t.LastLapTime, t.BestLapTime, t.LapsCompleted, valid);
            if (_cornerSessionStarted)
                _cornerDetectionService.OnLapCompleted(storedLap);
        }
    }

    void SessionRecorder.IHooks.LapCountChangedUnsaved(TelemetryData t) =>
        _delta.LapCompleted(t.LastLapTime, valid: false, complete: false);

    // A championship race the player was out of, left before every car was home: it still counts
    void SessionRecorder.IHooks.SessionClosing() { StopPersonalDeltaLoading(); ChampOnRaceLeft(); }

    void SessionRecorder.IHooks.SessionEnding(int sessionId)
    {
        AiLapsSessionEnd();
        // For the coaches' memory next time: the place in the race and Carlo's last setup step (the rest is in the data)
        try
        {
            var note = _coachingEngine.MemoryNote();
            _localStore.SaveCoachNote(sessionId, note.FinishRank, note.GridRank, note.FieldSize, note.ClassName, note.SetupStep);
        }
        catch (Exception ex) { LogAction("CoachMemoryError", ex.Message); }
    }

    void SessionRecorder.IHooks.SessionEnded(int sessionId, int records)
    {
        // The local driver ratings (the fallback when the server's cannot be had): once per session, in the background
        var endedSession = sessionId;
        var coaching = OfflineCoaching;   // made here, on the UI thread (one service, one lock)
        _ = Task.Run(() => coaching.RecordSessionRatings(endedSession));
        ShowChat(L.Get("ui.session.ended", records));
        System.Diagnostics.Debug.WriteLine($"[Session] Ended session {sessionId} with {records} records");
        _debugRecorder.RecordEvent("session", $"Session {sessionId} ended: {records} records saved");

        // Final sync at session end to flush remaining records
        if (AutoSyncCheck?.IsChecked == true && _apiClient.IsLoggedIn && !_syncInProgress)
        {
            System.Diagnostics.Debug.WriteLine("[Session] Final sync triggered at session end");
            _ = PerformSyncAsync(silent: true);
        }
    }

    void SessionRecorder.IHooks.SessionCleared()
    {
        _cornerSessionStarted = false;
        UpdateDataStatus(false);
        if (_recordingProfileSwitch.SessionCleared())
        {
            SwitchToAnonymousStorage();
        }
    }

    void SessionRecorder.IHooks.TelemetrySaved(int records)
    {
        // Update counter display periodically
        if ((DateTime.Now - _lastDbUpdate).TotalSeconds >= 1)
        {
            DataCountText.Text = $"↑{records}";
            _lastDbUpdate = DateTime.Now;
        }

        // Auto-sync during session: every 5 minutes if enabled
        if (AutoSyncCheck?.IsChecked == true && _apiClient.IsLoggedIn && !_syncInProgress
            && (DateTime.Now - _lastAutoSync).TotalMinutes >= 5)
        {
            _lastAutoSync = DateTime.Now;
            System.Diagnostics.Debug.WriteLine($"[Session] Auto-sync during session triggered ({records} records)");
            _ = PerformSyncAsync(silent: true);
        }
    }

    void SessionRecorder.IHooks.SetupSaved(TelemetryData t)
    {
        // Also inform coaching engine about setup (Carlo will analyze it)
        _coachingEngine.OnSetupReceived(t.BrakeBias, t.TyrePressure ?? new float[4],
            t.Wings?.Length >= 2 ? t.Wings[0] : 0,
            t.Wings?.Length >= 2 ? t.Wings[1] : 0,
            t.AntiLockSetting, t.TractionControlSetting);
    }
}
