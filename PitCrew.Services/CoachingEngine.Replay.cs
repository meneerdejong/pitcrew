using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.Replay;

namespace PitCrewSharp.Services;

public partial class CoachingEngine
{
    private ReplayCoachSession? _replayCoaches;
    public bool ReplayWatching => _replayCoaches?.Watching == true;
    public ReplayCoachSession? ReplayCoaches => _replayCoaches;
    private DateTime _lastReplaySpeech = DateTime.MinValue;
    private readonly Random _replayRandom = ReplayMode.NewRandom();
    public bool ReplayViewingOverride { get; private set; }

    /// <summary>The viewer's explicit choice for games whose feed has no native replay flag. Never persisted.</summary>
    public void SetReplayViewing(bool enabled)
    {
        if (ReplayViewingOverride == enabled) return;
        ReplayViewingOverride = enabled;
        _replayCoaches?.Stop();
        _commentary.Suspend(); Calm?.Reset(); _cornerCoach?.Pause();
        StopReplaySpeech();
    }

    public void CheckReplayFeed() => _replayCoaches?.CheckFeed();

    /// <summary>Before the live pipeline. All replay observers and speech cadences are independent of the live coaches.</summary>
    public bool UpdateReplayViewing(TelemetryData frame, string game)
    {
        _replayCoaches ??= new ReplayCoachSession(_responseManager, new ReplayAir(this), StopReplaySpeech);
        _replayCoaches.ManualViewing = ReplayViewingOverride;
        _replayCoaches.Spectating = BroadcastMode;   // commentary mode: another car on screen live is watched like a replay
        _replayCoaches.Continuous = BroadcastMode;
        bool sameTrack = string.Equals(frame.TrackName, _trackName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(frame.TrackVariation ?? "", _trackVariation, StringComparison.OrdinalIgnoreCase)
            && _cornerCoach?.Map is { } map && Math.Abs(map.TrackLength - frame.TrackLength) < 5;
        _replayCoaches.CornerName = sameTrack ? d => CornerNameAt(d) ?? GetCornerName(d) : null;
        bool wasWatching = ReplayWatching;
        string frequencySession = frame.SessionState switch
        {
            Core.SharedMemory.SessionState.Race or Core.SharedMemory.SessionState.FormationLap => "Race",
            Core.SharedMemory.SessionState.Qualify => "Qualify",
            Core.SharedMemory.SessionState.TimeAttack => "TimeAttack",
            _ => "Practice",
        };
        _replayCoaches.AiColour = FredEnabled && TtsEnabled && GetSessionFrequency("Fred", frequencySession) > 0
            ? _commentary.AiColour : null;
        bool viewing = _replayCoaches.Process(frame, game);
        if (viewing && !wasWatching)
        {
            // Delayed AI answers and instructions from the drive may not surface in a broadcast. Pause removes the cue
            // plan, not its learned references; coming back to live driving keeps the live session's measurements.
            _commentary.Suspend();
            Calm?.Reset();
            _cornerCoach?.Pause();
            _spotter.Reset();
            ReleaseHold();
            StopReplaySpeech();
        }
        return viewing;
    }

    private void StopReplaySpeech()
    {
        _ttsService.Stop();
        _ttsService.QueueHeld = false;
        _ttsService.SpotterHold = false;
        _spotterCues?.StopAll();
        _lastReplaySpeech = DateTime.MinValue;
    }

    private sealed class ReplayAir(CoachingEngine engine) : RaceCommentary.IAir
    {
        public bool IsClear() => engine._replayCoaches?.Playing == true && engine.TtsEnabled
            && !engine._ttsService.IsBusy
            && (DateTime.UtcNow - engine._lastReplaySpeech).TotalSeconds >= (engine._ttsService.SpeechAvailable ? 1 : 8);

        public bool Say(string text, string persona, string trigger)
        {
            if (!IsClear() || (persona == "Jack" && !engine.JackEnabled) || (persona == "Carlo" && !engine.CarloEnabled)
                || (persona == "Fred" && !engine.FredEnabled)) return false;
            string session = engine._replayCoaches!.Session switch
            {
                Core.SharedMemory.SessionState.Race or Core.SharedMemory.SessionState.FormationLap => "Race",
                Core.SharedMemory.SessionState.Qualify => "Qualify",
                Core.SharedMemory.SessionState.TimeAttack => "TimeAttack",
                _ => "Practice",
            };
            int frequency = engine.GetSessionFrequency(persona, session);
            if (frequency <= 0 || (frequency < 100 && engine._replayRandom.Next(100) >= frequency)) return false;
            text = L.Agree(text);
            engine._lastReplaySpeech = DateTime.UtcNow;
            engine.OnCoachMessage?.Invoke(engine, (text, persona));
            if (engine._ttsService.SpeechAvailable)
                engine._ttsService.Speak(text, persona, maxWait: 3, trigger: trigger);
            return true;
        }
    }
}
