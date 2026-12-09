using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Ai;

namespace PitCrewSharp.Services.Replay;

/// <summary>
/// Coaches native game replays without touching live recording, learned references, fuel models or cues. Adapter evidence
/// separates a named scoring field from coherent focus-car measurements. A manual read-only mode handles feeds without
/// a replay flag, but cannot supply replay packets that a game does not emit.
/// </summary>
public sealed class ReplayCoachSession
{
    private readonly ResponseManager _responses;
    private readonly RaceCommentary.IAir _air;
    private readonly Action _stopSpeech;
    private readonly ReplayFrameClock _clock = new();
    private readonly ReplayDrivingReview _review = new();
    private readonly ReplaySoloCommentary _solo;
    // Real-time budget survives scrubbing, pausing and reopening a replay. Starting a new observation window must not
    // reset paid model requests. The callback is optional; all rule-based commentary remains available without it.
    private readonly Queue<DateTime> _aiRequests = new();
    private readonly DateTime _epoch = new(2000, 1, 1);
    private bool _paused;
    private bool _resetOnResume;
    private string _game = "";
    private bool _fieldAvailable;
    private string _focusId = "";
    private DateTime _lastFrameAt;
    /// <summary>Fred opens a watched race once (RaceCommentary.WatchIntro), not again after a scrub or a pause: the race
    /// (game, track, session) he opened last, and the one on screen.</summary>
    private string _introducedFor = "", _introKey = "";
    private bool _spectating;
    public bool ManualViewing { get; set; }
    /// <summary>
    /// Commentary mode (CoachingEngine.BroadcastMode): a live frame of another car than the player's (spectating an online race)
    /// is watched as a replay is, so Fred commentates the race while the player is not driving in it.
    /// </summary>
    public bool Spectating { get; set; }
    public bool Watching { get; private set; }
    public bool Playing { get; private set; }
    public ParticipantTracker Tracker { get; private set; } = new();
    public RaceCommentary? Commentary { get; private set; }
    public Func<DateTime> WallClock { get; set; } = () => DateTime.UtcNow;
    public Func<float, string>? CornerName { get; set; }
    public Func<string, CalmMoments.RaceFacts, CancellationToken, Task<string?>>? AiColour { get; set; }
    public SessionState Session { get; private set; }
    /// <summary>Fred as a running story (commentary mode), for the commentary made at the next baseline.</summary>
    public bool Continuous { get; set; }

    public ReplayCoachSession(ResponseManager responses, RaceCommentary.IAir air, Action stopSpeech)
    { _responses = responses; _air = air; _stopSpeech = stopSpeech; _solo = new(responses, air); }

    /// <returns>True when this frame belongs to replay viewing, including a paused replay.</returns>
    public bool Process(TelemetryData t, string game)
    {
        bool spectating = Spectating && t.ViewingOtherCar && t.GameState == GameState.IngamePlaying && t.Replay?.Active != true;
        bool replay = ManualViewing || spectating || t.Replay?.Active == true || t.GameState is GameState.IngameReplay or GameState.FrontEndReplay;
        string code = ReplayGames.Code(game);
        _spectating = spectating;
        if (code.Length == 0 || (!replay && !(Watching && t.GameState == GameState.IngamePaused)))
        { if (Watching) Stop(); return false; }

        if (Watching && _game != game) Stop();
        if (!Watching) { Watching = true; _game = game; _stopSpeech(); }
        _lastFrameAt = WallClock();
        Session = t.SessionState;
        string focus = t.Replay?.FocusId ?? "";
        if (_focusId != focus)
        {
            Commentary?.Suspend(); _stopSpeech(); _review.Reset();
            _focusId = focus;
        }
        if (ManualViewing && t.GameState is GameState.Exited or GameState.FrontEnd or GameState.IngameRestarting or GameState.IngameInMenuTimeTicking)
        { Pause(resetOnResume: true); return true; }
        if (ManualViewing && !spectating && (t.Replay?.Active == false || code == "AMS2" && t.Replay == null && t.GameState == GameState.IngamePlaying))
        { Pause(resetOnResume: true); return true; } // selecting a viewing mode does not turn explicitly live data into replay evidence
        if (t.GameState == GameState.IngamePaused || t.Replay?.PlaybackSpeed == 0)
        { Pause(resetOnResume: true); return true; }

        var step = _clock.Read(t, WallClock());
        bool hasField = (t.Replay?.FieldAvailable ?? code == "AMS2") && t.Participants.Length >= 2 && t.TrackLength >= 100;
        var field = FieldSnapshot(t, hasField);
        if (step.Kind is ReplayFrameClock.Change.Baseline or ReplayFrameClock.Change.Seek || Commentary == null || hasField != _fieldAvailable)
        {
            _fieldAvailable = hasField;
            ResetObservers(field);
            // The first frame after a pause/scrub is the new baseline. Nothing that happened while we were not observing
            // continuously can be presented as a fresh overtake, race start or finish.
            _paused = _resetOnResume = false;
            Playing = false;
            return true;
        }
        if (step.Kind == ReplayFrameClock.Change.Paused) { Pause(); return true; }
        if (step.Kind != ReplayFrameClock.Change.Advanced) { Playing = false; return true; }
        if (_paused && _resetOnResume)
        { ResetObservers(field); _paused = _resetOnResume = false; Playing = false; return true; }
        _paused = false;

        Playing = true;
        if (AiColour == null && Commentary.AiColour != null) Commentary.Suspend();
        Commentary.AiColour = AiColour != null ? RequestColour : null;
        Commentary.CornerName = CornerName;
        if (_fieldAvailable) { Tracker.Update(field); Commentary.Observe(field); }
        bool technical = t.Replay is { VehicleTelemetryAvailable: true, InputsAvailable: true, WheelTelemetryAvailable: true }
            || t.Replay == null && code == "AMS2" && !t.ViewingOtherCar;
        if (technical) _review.Observe(t, step.Seconds); else _review.Reset();
        if (!(_fieldAvailable && Commentary.SpeakNext()) && _air.IsClear() && _review.Take() is { } line)
        {
            string text = _responses.GetRandomResponse(line.Persona, line.Trigger);
            if (text.Length > 0) _air.Say(text, line.Persona, line.Trigger);
        }
        if (!_fieldAvailable)
        {
            _solo.CircuitHistoryAvailable = code is not ("ACR" or "RBR");
            _solo.Observe(t, _clock.ElapsedSeconds);
        }
        return true;
    }

    public void Stop()
    {
        Commentary?.Suspend(); Commentary = null;
        Watching = Playing = _paused = _resetOnResume = false;
        _clock.Reset(); _review.Reset(); _stopSpeech();
        _focusId = "";
        _solo.Reset();
        _introducedFor = _introKey = "";
    }

    /// <summary>Also called when a reader has stopped emitting packets; old audio must not continue over frozen pictures.</summary>
    public void CheckFeed()
    {
        if (Watching && (WallClock() - _lastFrameAt).TotalSeconds >= 0.5) Pause(resetOnResume: true);
    }

    private void Pause(bool resetOnResume = false)
    {
        if (!_paused) { Commentary?.Suspend(); _stopSpeech(); _review.ClearPending(); _solo.Suspend(_clock.ElapsedSeconds); }
        _resetOnResume |= resetOnResume;
        Playing = false; _paused = true;
    }

    private void ResetObservers(TelemetryData field)
    {
        if (Commentary?.WatchIntroSaid == true) _introducedFor = _introKey;
        _introKey = $"{_game}|{field.TrackName}|{field.TrackVariation}|{field.SessionState}";
        var intro = _introducedFor == _introKey ? RaceCommentary.WatchIntro.None
            : _spectating ? RaceCommentary.WatchIntro.Live : RaceCommentary.WatchIntro.Replay;
        Commentary?.Suspend(); _stopSpeech(); _review.Reset(); _solo.Suspend(_clock.ElapsedSeconds);
        Tracker = new ParticipantTracker { Clock = () => _epoch.AddSeconds(_clock.ElapsedSeconds), InferRetirementWhenMissing = false };
        Tracker.StartSession(field.TrackLength, field.SessionState is SessionState.Race or SessionState.FormationLap);
        Commentary = new RaceCommentary(_responses, _air)
        {
            ReplayViewing = true,
            Continuous = Continuous,
            Clock = () => _epoch.AddSeconds(_clock.ElapsedSeconds),
            CornerName = CornerName,
            AiColour = AiColour != null ? RequestColour : null,
        };
        Commentary.Attach(Tracker);
        Commentary.StartSession(field, _game, quietIntro: true, watchIntro: intro);
        Tracker.Update(field); // first observation quietly establishes the field, even if already racing/finished
    }

    private static TelemetryData FieldSnapshot(TelemetryData t, bool available) => new()
    {
        GameState = t.GameState,
        SessionState = t.SessionState,
        RaceState = t.Participants.Any(p => p.IsActive && p.RaceState == RaceState.Racing) ? RaceState.Racing : t.RaceState,
        TrackName = t.TrackName, TrackVariation = t.TrackVariation, TrackLength = t.TrackLength,
        NumParticipants = available ? t.NumParticipants : 0, Participants = available ? t.Participants : Array.Empty<ParticipantData>(),
        // The native event countdown may refer to the live session while a different point is shown in replay. Matching
        // rates do not establish its absolute offset. Until game validation establishes that contract, the race hour and
        // time to the flag are unknown. The independent picture clock still measures gaps/trends and speech budgets.
        LapsInEvent = t.LapsInEvent,
        SessionDuration = t.Replay?.RaceClockAvailable == true ? t.SessionDuration : 0,
        SessionTimeRemaining = t.Replay?.RaceClockAvailable == true ? t.SessionTimeRemaining : 0,
        AmbientTemp = t.Replay is null or { WeatherAvailable: true } ? t.AmbientTemp : float.NaN,
        TrackTemp = t.Replay is null or { WeatherAvailable: true } ? t.TrackTemp : float.NaN,
        RainDensity = t.Replay is null or { WeatherAvailable: true } ? t.RainDensity : float.NaN,
        WindSpeed = t.Replay is null or { WeatherAvailable: true } ? t.WindSpeed : float.NaN,
        HighestFlag = t.HighestFlag, YellowFlagState = t.YellowFlagState,
        PlayerName = "", Position = 0, ViewingOtherCar = true,
    };

    private Task<string?> RequestColour(string persona, CalmMoments.RaceFacts facts, CancellationToken cancellation)
    {
        if (AiColour is not { } ask || cancellation.IsCancellationRequested) return Task.FromResult<string?>(null);
        var now = WallClock();
        lock (_aiRequests)
        {
            while (_aiRequests.Count > 0 && now - _aiRequests.Peek() >= TimeSpan.FromHours(1)) _aiRequests.Dequeue();
            if (_aiRequests.Count >= 8) return Task.FromResult<string?>(null);
            _aiRequests.Enqueue(now);
        }
        return ask(persona, facts, cancellation);
    }
}
