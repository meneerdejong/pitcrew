using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Integrations.Rally;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private DateTime _lastDetection, _lastLiveFrameAt;
    private string? _selectedGame;
    private GameWaitHints? _waitHintsSource;
    private GameWaitHints _waitHints => _waitHintsSource ??= new(Log);
    private void BuildReaders()
    {
        _readers["AMS2"] = new AMS2SharedMemoryReader();
        _readers["AC"] = new ACSharedMemoryReader();
        _readers["ACC"] = new AcCompetizioneSharedMemoryReader();
        _readers["RR"] = new RaceRoomSharedMemoryReader();
        _readers["LMU"] = new LMUSharedMemoryReader();
        _readers["BNG"] = new BeamNGUdpReader();
        _readers["DR2"] = new DirtRally2UdpReader(RallyTelemetrySetup.ReadDirtRally2().Port);
        _readers["RBR"] = new RbrUdpReader(RallyTelemetrySetup.RbrPort);
        _readers["ACR"] = new AcrSharedMemoryReader();
        _readers["ACE"] = new AcEvoSharedMemoryReader();
    }

    private async Task ReadLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        var lastDiagnostic = DateTime.MinValue;
        while (await timer.WaitForNextTickAsync(_lifetime.Token))
        {
            try
            {
                TelemetryData? frame = null;
                lock (_state)
                {
                    if (_selectedGame != Settings.Game || (DateTime.UtcNow - _lastDetection).TotalSeconds >= 2)
                    {
                        _selectedGame = Settings.Game;
                        _lastDetection = DateTime.UtcNow;
                        var game = Settings.Game != "Auto" ? Settings.Game : DetectGame();
                        if (game != _currentGame) SwitchReader(game);
                    }
                    if (_activeReader is { } reader && (reader.IsConnected || reader.TryConnect()))
                    {
                        frame = reader.ReadTelemetry();
                        EnrichTrackLimits(frame, _currentGame);
                        RecordDebugFrame(frame);
                        if (frame != null) { _lastLiveFrameAt = DateTime.UtcNow; TickFrame(frame); }
                    }
                    else { EnrichTrackLimits(null, _currentGame); RecordDebugFrame(null); }
                    CheckGameLinks();
                    if (_waitHints.Check(_currentGame, _activeReader, Engine.ReplayViewingOverride) is { } hint) { AddMessage("PitCrew", hint); Notify(); }
                    // A stopped bridge or UDP source must not leave the last speed displayed as live indefinitely.
                    if (frame == null) Engine.CheckReplayFeed();
                    if (frame == null && _frame != null && (DateTime.UtcNow - _lastLiveFrameAt).TotalSeconds >= 2)
                    { _frame = null; Notify(); }
                }
                if (frame != null) FrameAvailable?.Invoke(frame);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                if ((DateTime.UtcNow - lastDiagnostic).TotalSeconds >= 5) { Log(error.Message); lastDiagnostic = DateTime.UtcNow; }
            }
        }
    }

    private string? DetectGame()
    {
        bool Running(string game) => game switch
        {
            "AMS2" => ProcessCheck.AnyRunning(["AMS2AVX", "AMS2"]),
            "AC" => ProcessCheck.AnyRunning(["acs", "acs_x86"]),
            "ACC" => AcCompetizioneSharedMemoryReader.IsGameProcessRunning(),
            "RR" => RaceRoomSharedMemoryReader.IsGameProcessRunning(),
            "LMU" => LMUSharedMemoryReader.IsGameProcessRunning(),
            "BNG" => BeamNGUdpReader.IsGameProcessRunning(),
            "DR2" => DirtRally2UdpReader.IsGameProcessRunning(),
            "RBR" => RbrUdpReader.IsGameProcessRunning(),
            "ACR" => AcrSharedMemoryReader.IsGameProcessRunning(),
            "ACE" => AcEvoSharedMemoryReader.IsGameProcessRunning(),
            _ => false,
        };
        if (Running(_currentGame)) return _currentGame;
        return SupportedGames.FirstOrDefault(game => game != "Auto" && Running(game));
    }

    private void SwitchReader(string? game)
    {
        RecordDebugEvent("game_switch", $"Switching from {_currentGame} to {game}");
        Engine.SetReplayViewing(false);
        _modes.FinishRuns();
        _recorder.EndSession();
        _recorder.ForgetSessionForNewGame();
        _activeReader?.Disconnect();
        _activeReader = game != null && _readers.TryGetValue(game, out var reader) ? reader : null;
        _currentGame = game ?? "";
        _frame = null;
        CompleteAnonymousTransition();
        Notify();
    }

    /// <summary>A frame enters the identical recorder/coaching pipeline; used by controlled replay/runtime tests too.</summary>
    public void ProcessFrame(TelemetryData frame, string game = "BNG")
    {
        lock (_state)
        {
            if (_currentGame != game) Engine.SetReplayViewing(false);
            if (!string.IsNullOrEmpty(_currentGame) && _currentGame != game && IsRecording) _recorder.EndSession();
            if (_activeReader != null) { _activeReader.Disconnect(); _activeReader = null; }
            _currentGame = game;
            _lastLiveFrameAt = DateTime.UtcNow;
            EnrichTrackLimits(frame, game);
            RecordDebugFrame(frame);
            TickFrame(frame);
        }
        FrameAvailable?.Invoke(frame);
    }

    private void TickFrame(TelemetryData frame)
    {
        CompleteAnonymousTransition();
        _frame = frame;
        _modes.EnrichReplay(_activeReader, frame);
        if (!Engine.ReplayViewingOverride && frame.Replay?.Active != true
            && frame.GameState is not (GameState.IngameReplay or GameState.FrontEndReplay))
            _modes.Apply(_activeReader, Settings.HudMode, frame, allowBoundaryScoring: !frame.ViewingOtherCar);
        _host.Tick(frame);
        CompleteAnonymousTransition();
    }

    private void CompleteAnonymousTransition()
    {
        if (_deferredAnonymous && !IsRecording && !_disposed)
        { _deferredAnonymous = false; Adopt(NewApi(), ""); }
    }

    void SessionHost.IHooks.FrameArrived(TelemetryData frame)
    {
        var wet = frame.RainDensity > 0.05f;
        if (!Engine.ReplayWatching && frame.GameState == GameState.IngamePlaying && !frame.ViewingOtherCar && IsRecording && wet != _cornerWet)
        { _cornerWet = wet; Engine.SetCornerWet(wet); Engine.ResetCornerBests(); }
    }
    void SessionHost.IHooks.Show(TelemetryData frame) { }
    bool SessionHost.IHooks.DriftMode() => _modes.EffectiveMode is DesktopHudMode.Drift or DesktopHudMode.Destruction;
    bool SessionHost.IHooks.DestructionMode() => _modes.EffectiveMode == DesktopHudMode.Destruction;
    bool SessionHost.IHooks.RallyMode() => _modes.EffectiveMode == DesktopHudMode.Rally;
    void SessionHost.IHooks.BeforeSession(TelemetryData frame) { }
    bool SessionHost.IHooks.VoicesOn() => Settings.VoicesEnabled;
    void SessionHost.IHooks.OtherCarFrame(TelemetryData frame) { }
    void SessionHost.IHooks.SessionFrame(TelemetryData frame)
    {
        _delta.SetTrackLength(frame.TrackLength);
        QueuePersonalBest(frame, CurrentSessionId);
        _delta.Frame(frame.LapDistance, frame.CurrentLapTime);
    }
    void SessionHost.IHooks.FieldUpdated(TelemetryData frame) { }
    void SessionHost.IHooks.Analysed(TelemetryData frame) => Championship.Frame(frame, GameName, _recorder.LiveFilter.Recordable);
    void SessionHost.IHooks.AfterSession(TelemetryData frame) => _modes.Process(frame, _activeReader, Settings.HudMode, _recorder.LiveFilter.Recordable,
        preserveDuplicateClock: _recorder.LiveFilter.Live && !_recorder.LiveFilter.Teleport && !_recorder.LiveFilter.Fresh);
    void SessionHost.IHooks.ShowStatus(TelemetryData frame) { }

    void SessionRecorder.IHooks.Log(string action, string detail) => Log(action + ": " + detail);
    void SessionRecorder.IHooks.SessionStarting(TelemetryData frame)
    {
        _voice.OnlineLobby = _currentGame == "AC" ? AcOnlineLobby.Read() : null;
    }
    void SessionRecorder.IHooks.SessionStarted(TelemetryData frame, int sessionId)
    {
        RememberGameDriverName(frame.PlayerName);
        RecordDebugEvent("session", sessionId > 0 ? $"Session {sessionId} started: {frame.TrackName} / {frame.CarName} / {frame.SessionState}"
            : $"Session start failed: DB initialized={Store.IsInitialized}");
        PrepareExperimentSession();
        Engine.OnSessionStart(frame, _activeReader?.GameName ?? _currentGame);
        _participants.StartSession(frame.TrackLength, frame.SessionState == SessionState.Race);
        _corners.StartSession(frame.TrackName, frame.TrackVariation ?? "", frame.TrackLength, _activeReader?.GameName ?? _currentGame);
        if (_corners.CurrentTrack?.Corners.Count > 0) Engine.SetTrackLayout(_corners.CurrentTrack);
        StartCoachContext(frame, sessionId);
        Notify();
    }
    void SessionRecorder.IHooks.LapSaved(TelemetryData frame, int storedLap, bool valid, bool first)
    {
        if (!first)
        {
            Engine.OnLapCompleted(frame.LastLapTime, frame.BestLapTime, frame.LapsCompleted, valid);
            _corners.OnLapCompleted(storedLap);
            _delta.LapCompleted(frame.LastLapTime, valid, complete: true);
        }
        Notify();
    }
    void SessionRecorder.IHooks.LapCountChangedUnsaved(TelemetryData frame) { }
    void SessionRecorder.IHooks.SessionClosing()
    {
        ChangeTalkBackSession();
        EndDeltaReferenceWork();
        try { _modes.FinishRuns(); Championship.StopSession(); } catch (Exception error) { Log(error.Message); }
    }
    void SessionRecorder.IHooks.SessionEnding(int sessionId)
    {
        try
        {
            var note = Engine.MemoryNote();
            Store.SaveCoachNote(sessionId, note.FinishRank, note.GridRank, note.FieldSize, note.ClassName, note.SetupStep);
        }
        catch (Exception error) { Log(error.Message); }
    }
    void SessionRecorder.IHooks.SessionEnded(int sessionId, int records)
    {
        RecordDebugEvent("session", $"Session {sessionId} ended: {records} records saved");
        var coaching = _offline;
        QueueWork(() => { coaching.RecordSessionRatings(sessionId); return Task.CompletedTask; });
        AddMessage("PitCrew", L.Get("ui.session.ended", records));
        QueueChampionshipSync();
        if (!_disposed && Settings.AutoSync && _api.IsLoggedIn && !OfflineMode)
            QueueWork(async () => { await SynchronizeAsync(_lifetime.Token); });
        Notify();
    }
    void SessionRecorder.IHooks.SessionCleared()
    {
        // The old recorder must finish its Frame/EndSession stack before its Store can be replaced.
        Notify();
    }
    void SessionRecorder.IHooks.TelemetrySaved(int records)
    {
        if (Settings.AutoSync && _api.IsLoggedIn && !OfflineMode && (DateTime.UtcNow - _lastAutoSync).TotalMinutes >= 5)
        { _lastAutoSync = DateTime.UtcNow; QueueWork(async () => { await SynchronizeAsync(_lifetime.Token); }); }
    }
    void SessionRecorder.IHooks.SetupSaved(TelemetryData frame) => Engine.OnSetupReceived(frame.BrakeBias,
        frame.TyrePressure ?? new float[4], frame.Wings?.Length >= 2 ? frame.Wings[0] : 0,
        frame.Wings?.Length >= 2 ? frame.Wings[1] : 0, frame.AntiLockSetting, frame.TractionControlSetting);

    public async ValueTask DisposeAsync()
    {
        lock (_state)
        {
            if (_disposed) return;
            _disposed = true;
            AudioDevices.SoundAvailabilityChanged -= OnSoundAvailability;
            CloseDebugRecording();
            _lifetime.Cancel();
            InvalidateIdentity();
        }
        if (_startup != null) try { await _startup; } catch (Exception error) { Log(error.Message); }
        if (_loop != null) try { await _loop; } catch (OperationCanceledException) { }
        await _accounts.WaitAsync();
        try { lock (_state)
        {
            _modes.FinishRuns();
            _recorder.EndSession();
            Championship.StopSession();
        } }
        finally { _accounts.Release(); }
        await Task.WhenAll(_background.Values.ToArray());
        lock (_state)
        {
            _modes.Dispose();
            _cues.Dispose();
            foreach (var reader in _readers.Values) reader.Dispose();
            _voice.Dispose();
            Voices.Dispose();
            Tts.Dispose();
            ElevenLabs.Dispose();
            CustomApi.Dispose();
            _trackLimits.Dispose();
            _gameDucker?.Dispose();
            _talkBackSession.Dispose();
            Ai.Dispose();
            _api.Dispose();
            Store.Dispose();
        }
        _lifetime.Dispose();
    }
}
