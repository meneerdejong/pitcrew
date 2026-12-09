using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Rally;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services.Desktop;

public enum DesktopHudMode { Race, Drift, Destruction, Rally }

public sealed record DesktopModeSnapshot(
    DesktopHudMode Mode, bool Automatic, double DriftPoints, double ChainPoints, double Multiplier,
    double SlipAngle, double DriftSeconds, bool HasProximity, double DestructionPoints, double StylePoints,
    double DestructionMeter, double AirTime, bool HasDestructionData, double RallyTime, double RallyDistance,
    double? RallyLength, double? RallyProgress, double? RallyDelta, CarCondition? Condition,
    ConditionArea? ConditionArea, string Pacenote, double DriftBest, DriftScorer.State DriftPhase,
    double? WallDistance, double? OtherDistance, RallyStageTracker.State RallyPhase, int RallySplits, double? RallySplitDelta)
{
    public bool InAir { get; init; }
    public bool ComboActive { get; init; }
    public int ComboTricks { get; init; }
    public double ComboSecondsLeft { get; init; }
}

/// <summary>The existing Core scorers and local run ledgers, without WPF controls or brushes.
/// The host calls frame/lifecycle methods while holding the supplied state lock, also used for async acknowledgements.</summary>
public sealed class DesktopModeController : IDisposable
{
    private readonly LocalTelemetryStore _store;
    private readonly CoachingEngine _engine;
    private readonly object _state;
    private readonly Func<PitCrewApiClient> _api;
    private readonly Func<CancellationToken> _profileToken;
    private readonly Func<int> _sessionId;
    private readonly Func<bool> _offline;
    private readonly Action<string, string>? _log;
    private readonly SemaphoreSlim _uploads = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly AcProximityServer _ac = new();
    /// <summary>CSP's track-limit snapshot for this car on this layout, when the AC app sent a fresh one.</summary>
    public bool TryGetAcTrackLimits(string track, string? layout, string car, out TrackLimitTelemetry? snapshot) => _ac.TryGetTrackLimits(track, layout, car, out snapshot);
    private readonly DriftScorer _drift = new();
    private readonly DestructionScorer _destruction = new();
    private DriftRunRecord? _driftRun;
    private DestructionRunRecord? _destructionRun;
    private RallyStageTracker? _rally;
    private int _rallySession;
    private string _rallyGame = "", _rallyTrack = "", _rallyCar = "";
    private DateTime _driftTick, _rallyTick, _rallyStarted, _lastFrame;
    private ITelemetryReader? _reader;
    private bool _automatic, _hasDestructionData, _hasProximity, _rallySaved, _disposed;
    private DriftProximity _driftProximity = DriftProximity.None;
    public DesktopHudMode EffectiveMode { get; private set; } = DesktopHudMode.Race;

    /// <summary>Start the existing read-only CSP listener even when live mode/scoring work is deliberately skipped.</summary>
    public void EnrichReplay(ITelemetryReader? reader, TelemetryData frame)
    {
        // In a replay the app's replay field; while driving its live field (the other cars: AC's own memory has none)
        if (reader is ACSharedMemoryReader) { _ac.Start(); if (!_ac.TryEnrichReplay(frame)) _ac.TryEnrichLive(frame); }
        else if (_ac.IsListening) _ac.Stop();
    }

    public DesktopModeController(LocalTelemetryStore store, CoachingEngine engine, object sharedStateLock,
        Func<PitCrewApiClient> api, Func<CancellationToken> profileToken, Func<int> sessionId,
        Func<bool> offline, Action<string, string>? log = null)
    {
        _store = store; _engine = engine; _state = sharedStateLock; _api = api;
        _profileToken = profileToken; _sessionId = sessionId; _offline = offline; _log = log;
        _drift.Event += (_, e) => { NoteHudEvent(e); try { _engine.OnDriftEvent(e, _drift.Stats.ChainsBanked); } catch (Exception ex) { Log("DriftCoachError", ex.Message); } };
        _destruction.Event += (_, e) => { NoteHudEvent(e); try { _engine.OnStuntEvent(e); } catch (Exception ex) { Log("DestructionCoachError", ex.Message); } };
    }

    private readonly List<object> _hudEvents = new();

    // The HUD asks several times a second; a window that is not looking must not grow this.
    private void NoteHudEvent(object kind) { if (_hudEvents.Count < 32) _hudEvents.Add(kind); }

    /// <summary>The drift and stunt event kinds since the last call, for the HUD's cartoon. Called under the state lock.</summary>
    public IReadOnlyList<object> TakeHudEvents()
    {
        var taken = _hudEvents.ToArray();
        _hudEvents.Clear();
        return taken;
    }

    public void Apply(ITelemetryReader? reader, string? selectedMode, TelemetryData? boundary = null,
        bool allowBoundaryScoring = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _reader = reader;
        if (reader is ACSharedMemoryReader) _ac.Start();
        else if (_ac.IsListening) _ac.Stop();
        _automatic = !Enum.TryParse<DesktopHudMode>(selectedMode, true, out var next) || !Enum.IsDefined(next);
        if (_automatic) next = AutoMode(reader);
        if (next != EffectiveMode) FinishRuns();
        EffectiveMode = next;
        _engine.DriftMode = next is DesktopHudMode.Drift or DesktopHudMode.Destruction;
        _engine.DestructionMode = next == DesktopHudMode.Destruction;
        _engine.RallyMode = next == DesktopHudMode.Rally;
        // Some readers report the final lap result on the first menu frame. Capture that result
        // before SessionRecorder closes the local session and FinishRuns releases the tracker.
        if (allowBoundaryScoring && boundary is { GameState: not GameState.IngamePlaying, ViewingOtherCar: false, LapsCompleted: >= 1, LastLapTime: > 0 }
            && next == DesktopHudMode.Rally && reader is IRallyStageSource { TimesStages: true }
            && _rally != null && !_rallySaved && _rallySession > 0)
        {
            _lastFrame = boundary.Timestamp;
            UpdateRally(boundary, reader, _rallySession);
        }
    }

    private static DesktopHudMode AutoMode(ITelemetryReader? reader) => reader switch
    {
        BeamNGUdpReader { TimesStages: true } => DesktopHudMode.Rally,
        BeamNGUdpReader { InGameRace: true } => DesktopHudMode.Race,
        BeamNGUdpReader b => b.WheelRadius >= .7f ? DesktopHudMode.Destruction : DesktopHudMode.Drift,
        DirtRally2UdpReader or RbrUdpReader or AcrSharedMemoryReader => reader is IRallyStageSource { TimesStages: false }
            ? DesktopHudMode.Race : DesktopHudMode.Rally,
        _ => DesktopHudMode.Race,
    };

    public void Process(TelemetryData frame, ITelemetryReader? reader, string? selectedMode, bool allowScoring = true,
        bool preserveDuplicateClock = false)
    {
        Apply(reader, selectedMode);
        _lastFrame = frame.Timestamp;
        int session = _sessionId();
        if (_driftRun != null && (_driftRun.SessionId != session || EffectiveMode != DesktopHudMode.Drift)) FinishDrift();
        if (_destructionRun != null && (_destructionRun.SessionId != session || EffectiveMode != DesktopHudMode.Destruction)) FinishDestruction();
        if (_rally != null && (_rallySession != session || EffectiveMode != DesktopHudMode.Rally)) FinishRally();
        if (session <= 0 || frame.GameState != GameState.IngamePlaying || frame.ViewingOtherCar)
        {
            _driftTick = _rallyTick = default;
            return;
        }
        if (!allowScoring)
        {
            // A valid repeated UDP sample adds no score. Keep the last fresh timestamp so
            // the next fresh sample still covers the full time between producer packets.
            if (!preserveDuplicateClock) _driftTick = _rallyTick = default;
            return;
        }
        if (EffectiveMode == DesktopHudMode.Drift)
        {
            if (_driftRun == null)
            {
                _drift.Reset(); _drift.CollisionThreshold = reader is BeamNGUdpReader ? 300 : 500;
                _driftProximity = DriftProximity.None;
                _driftRun = new() { SessionId = session, GameName = reader?.GameName ?? "", TrackName = Track(frame),
                    CarName = frame.CarName, StartedAtUtc = frame.Timestamp.ToUniversalTime() };
                _driftTick = default;
            }
            var proximity = reader is ACSharedMemoryReader ? _ac.Proximity : (reader as IProximitySource)?.Proximity ?? DriftProximity.None;
            _driftProximity = proximity;
            _hasProximity = proximity.HasOther || proximity.HasWall;
            if (_driftTick != default) _drift.Update(frame, (float)(frame.Timestamp - _driftTick).TotalSeconds,
                                                   proximity, (reader as IVehicleStateSource)?.Damage);
            _driftTick = frame.Timestamp;
        }
        else if (EffectiveMode == DesktopHudMode.Destruction)
        {
            if (_destructionRun == null)
            {
                _destruction.Reset();
                _destructionRun = new() { SessionId = session, GameName = reader?.GameName ?? "", TrackName = Track(frame),
                    CarName = frame.CarName, StartedAtUtc = frame.Timestamp.ToUniversalTime() };
            }
            var stunt = (reader as IVehicleStateSource)?.Stunt;
            _hasDestructionData = stunt.HasValue;
            if (stunt is { } value) _destruction.Update(value);
        }
        else if (EffectiveMode == DesktopHudMode.Rally) UpdateRally(frame, reader, session);
    }

    private void UpdateRally(TelemetryData t, ITelemetryReader? reader, int session)
    {
        if (_rally == null)
        {
            _rally = new() { CollisionThreshold = reader is BeamNGUdpReader ? 300 : 500 };
            _rallySession = session; _rallyGame = reader?.GameName ?? ""; _rallyTick = default;
            _rally.Event += OnRally;
        }
        _rallyTrack = Track(t); _rallyCar = t.CarName;
        var timed = reader is IRallyStageSource { TimesStages: true };
        var (condition, area) = RallyStageTracker.ConditionOf(t, (reader as IVehicleStateSource)?.Damage);
        _rally.Update(new RallyFrame(_rallyTick == default ? 0 : (float)(t.Timestamp - _rallyTick).TotalSeconds,
            t.SpeedKph, timed ? t.CurrentLapTime : float.NaN, timed ? t.LapDistance : float.NaN,
            timed && t.TrackLength > 0 ? t.TrackLength : float.NaN, timed && t.LapsCompleted >= 1,
            timed && t.LastLapTime > 0 ? t.LastLapTime : float.NaN, t.LastCollisionMagnitude, condition, area,
            (reader as IRallyCodriverSource)?.Recoveries ?? 0));
        _rallyTick = t.Timestamp;
        if (_rally.Phase == RallyStageTracker.State.Finished && !_rallySaved) SaveRally();
    }

    private void OnRally(object? sender, RallyEvent e)
    {
        if (_rally == null) return;
        if (e.Kind == RallyEventKind.StageStarted)
        {
            _rallyStarted = _lastFrame.ToUniversalTime(); _rallySaved = false;
            var best = _store.GetBestRallyStage(_rallyGame, _rallyTrack);
            _rally.Reference = best == null ? null : new RallyReference(best.Splits, (float)best.StageTime, (float)best.StageLength);
        }
        if (e.Kind == RallyEventKind.StageFinished) SaveRally();
        try { _engine.OnRallyEvent(e, _rally, (_reader as IRallyCodriverSource)?.LastPacenote ?? ""); }
        catch (Exception ex) { Log("RallyCoachError", ex.Message); }
    }

    private void SaveRally()
    {
        if (_rally == null || _rallySaved) return;
        var s = _rally.Stats;
        _store.SaveRallyStage(new RallyStageRecord { SessionId = _rallySession, GameName = _rallyGame, TrackName = _rallyTrack,
            CarName = _rallyCar, StageTime = s.Time, Distance = s.Distance, StageLength = s.Length,
            AverageSpeedKmh = s.AverageSpeedKmh, TopSpeedKmh = s.TopSpeedKmh, Hits = s.Hits,
            WorstCondition = (int)s.WorstCondition, GameTimed = s.GameTimed,
            Splits = s.Complete ? s.Splits : [], StartedAtUtc = _rallyStarted });
        _rallySaved = true;
        Log("RallyStageSaved", _rallyTrack);
    }

    private void FinishDrift()
    {
        if (_driftRun == null) return;
        var run = _driftRun;
        var s = _drift.Finish();
        if (s.DriftSeconds >= 1 && s.TotalPoints >= 1)
        {
            run.TotalPoints = s.TotalPoints; run.BestChainPoints = s.BestChainPoints; run.ChainsBanked = s.ChainsBanked;
            run.ChainsLost = s.ChainsLost; run.Transitions = s.Transitions; run.Spins = s.Spins; run.Hits = s.Hits;
            run.DriftSeconds = s.DriftSeconds; run.DurationSeconds = Math.Max(s.DriftSeconds, (_lastFrame.ToUniversalTime() - run.StartedAtUtc).TotalSeconds);
            run.AverageAngle = s.AverageAngleDeg; run.MaxAngle = s.MaxAngleDeg; run.MaxSpeedKmh = s.MaxSpeedKmh;
            run.BonusPoints = s.BonusPoints; run.NearMisses = s.NearMisses; run.Full360s = s.Full360s;
            run.TandemSeconds = s.TandemSeconds; run.ClosestWall = s.ClosestWall; run.PartsLost = s.PartsLost;
            run.Crashes = s.Crashes; run.DamagePoints = s.DamagePoints;
            _store.SaveDriftRun(run);
            Log("DriftRunSaved", run.ExternalRef);
        }
        _driftRun = null; _driftTick = default;
    }

    private void FinishDestruction()
    {
        if (_destructionRun == null) return;
        var run = _destructionRun;
        var s = _destruction.Finish();
        if (s.TotalPoints >= 1)
        {
            var best = _store.GetBestDestructionTotal(run.TrackName, run.GameName);
            run.DestructionPoints = s.DestructionPoints; run.StylePoints = s.StylePoints; run.BestComboPoints = s.BestComboPoints;
            run.Tricks = s.Tricks; run.Jumps = s.Jumps; run.Flips = s.Backflips + s.Frontflips; run.Rolls = s.BarrelRolls;
            run.PartsLost = s.PartsLost; run.Crushes = s.Crushes; run.DamageDealt = s.DamageDealt; run.CarsWrecked = s.CarsWrecked;
            run.Rollovers = s.Rollovers; run.LongestAir = s.LongestAirSeconds; run.HighestAir = s.HighestAirMeters;
            run.MaxDestruction = s.MaxDestruction; run.DurationSeconds = Math.Max(s.Seconds, (_lastFrame.ToUniversalTime() - run.StartedAtUtc).TotalSeconds);
            _store.SaveDestructionRun(run);
            _destructionRun = null;
            try { _engine.OnDestructionRunFinished(best > 0 && s.TotalPoints > best, run.CarsWrecked); }
            catch (Exception ex) { Log("DestructionCoachError", ex.Message); }
            Log("DestructionRunSaved", run.ExternalRef);
        }
        _destructionRun = null;
    }

    private void FinishRally()
    {
        if (_rally == null) return;
        if (_rally.Phase == RallyStageTracker.State.Finished && !_rallySaved) SaveRally();
        _rally.Event -= OnRally; _rally = null; _rallyTick = default;
    }

    public void FinishRuns() { FinishDrift(); FinishDestruction(); FinishRally(); }

    public void ResetForProfile()
    {
        FinishRuns();
        _drift.Reset(); _destruction.Reset();
        _hasDestructionData = _hasProximity = false; _driftProximity = DriftProximity.None;
        _lastFrame = default;
        _reader = null;
    }

    public async Task<int> UploadPendingAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _offline()) return 0;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _profileToken(), _lifetime.Token);
        var token = linked.Token;
        if (!await _uploads.WaitAsync(0, token)) return 0;
        int uploaded = 0;
        try
        {
            PitCrewApiClient api;
            List<(string Path, object Payload, Action Mark)> pending = [];
            lock (_state)
            {
                token.ThrowIfCancellationRequested(); api = _api();
                if (!api.IsLoggedIn) return 0;
                pending.AddRange(_store.GetUnsyncedDriftRuns().Select(r => ("/api/drift/runs", r.ToUploadPayload(), (Action)(() => _store.MarkDriftRunSynced(r.ExternalRef)))));
                pending.AddRange(_store.GetUnsyncedDestructionRuns().Select(r => ("/api/destruction/runs", r.ToUploadPayload(), (Action)(() => _store.MarkDestructionRunSynced(r.ExternalRef)))));
                pending.AddRange(_store.GetUnsyncedRallyStages().Select(r => ("/api/rally/stages", r.ToUploadPayload(), (Action)(() => _store.MarkRallyStageSynced(r.ExternalRef)))));
            }
            foreach (var item in pending)
            {
                token.ThrowIfCancellationRequested();
                var (okay, _) = await api.PostJsonAsync(item.Path, item.Payload).WaitAsync(token);
                lock (_state)
                {
                    token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(api, _api())) throw new OperationCanceledException(token);
                    if (okay) { item.Mark(); uploaded++; }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log("ModeUploadError", ex.Message); }
        finally { _uploads.Release(); }
        return uploaded;
    }

    public DesktopModeSnapshot Snapshot => new(EffectiveMode, _automatic, _drift.Stats.TotalPoints, _drift.ChainPoints,
        _drift.Multiplier, _drift.SlipAngleDeg, _drift.Stats.DriftSeconds, _hasProximity,
        _destruction.Stats.DestructionPoints, _destruction.Stats.StylePoints, _destruction.DestructionMeter,
        _destruction.AirTime, _hasDestructionData, _rally?.Time ?? 0, _rally?.Distance ?? 0,
        Finite(_rally?.Length), Finite(_rally?.Progress), Finite(_rally is { Phase: RallyStageTracker.State.Finished } finished ? finished.Stats.DeltaToBest : _rally?.LiveDelta),
        _reader is IRallyStageSource { ReportsDamage: false } ? null : _rally?.Condition,
        _reader is IRallyStageSource { ReportsDamage: false } ? null : _rally?.ConditionArea,
        (_reader as IRallyCodriverSource)?.LastPacenote ?? "", _drift.Stats.BestChainPoints, _drift.Phase,
        Finite(_driftProximity.WallNearest), Finite(_driftProximity.OtherGap),
        _rally?.Phase ?? RallyStageTracker.State.Waiting, _rally?.Splits.Count ?? 0, Finite(_rally?.LastSplitDelta))
    {
        InAir = _destruction.InAir, ComboActive = _destruction.ComboActive, ComboTricks = _destruction.ComboTricks,
        ComboSecondsLeft = _destruction.ComboTimeLeft * DestructionScorer.ComboGapSeconds
    };
    private static double? Finite(float? value) => value is { } f && float.IsFinite(f) ? f : null;
    private static string Track(TelemetryData t) => string.IsNullOrEmpty(t.TrackVariation) ? t.TrackName : $"{t.TrackName} {t.TrackVariation}";
    private void Log(string action, string detail)
    {
        try { _log?.Invoke(action, detail); }
        catch { /* Diagnostics must not turn a committed run into a repeated save. */ }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _lifetime.Cancel();
        try { FinishRuns(); }
        finally { _ac.Dispose(); _disposed = true; _lifetime.Dispose(); }
    }
}
