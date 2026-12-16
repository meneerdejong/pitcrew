using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// RaceAwareness in the app: the flags from the spotter (since 18 October: the owner, "Carlo has triggers for flags. This
/// should go to Max"; Jack spotted when Max went, 23 October, Carlo since 30 October; the spotter switch decides, not Carlo's
/// own), race control, warnings and penalties from Carlo, the player's offs and spins from Jack, said at once
/// (TtsService.SpeakUrgent: before the commentary, cutting it short) instead of waiting their turn in the priority chain of
/// AnalyzeTelemetry with its 12 seconds between lines. The player's offs and spins also go to Fred, who calls them like any
/// other driver's. See PitCrew.Core/Coaching/RaceAwareness.cs for what is called when.
/// </summary>
public partial class CoachingEngine
{
    private readonly RaceAwareness _awareness = new();

    /// <summary>Every call, also the ones not spoken (coach off, silent this session), for the log.</summary>
    public event Action<string>? OnAwareness;

    private void UpdateAwareness(TelemetryData t)
    {
        if (RallyMode) return;   // on a stage gravel is the road and there are no flags
        double now = CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds;
        bool race = t.SessionState == SessionState.Race;
        _awareness.DriftCar = DriftMode;
        foreach (var call in _awareness.Update(t, now, d => CornerNameAt(d), race))
        {
            if (call.Coach == "Fred")
            {
                // The player's own off or spin, for the commentary: by name, like anyone's
                if (FredEnabled && _commentary != null && _commentary.PlayerIncident(call.Trigger, t.LapDistance))
                    OnAwareness?.Invoke($"Fred player {call.Trigger}: {call.Why}");
                continue;
            }
            SayAwareness(call);
        }
    }

    private void SayAwareness(RaceAwareness.Call call)
    {
        string trigger = call.Trigger;
        string? text = null;
        if (call.Corner != null && _responseManager.GetRandomResponse(call.Coach, trigger + "_at") is { Length: > 0 } at)
        {
            trigger += "_at";
            text = SafeFormat(at, call.Corner);
        }
        text ??= _responseManager.GetRandomResponse(call.Coach, trigger);
        if (call.Corner != null && text.Contains("{0}")) text = SafeFormat(text, call.Corner);
        else if (call.Args is { Length: > 0 } args && !string.IsNullOrEmpty(text)) text = SafeFormat(text, args);
        if (string.IsNullOrEmpty(text) || text.Contains('{'))
        {
            OnAwareness?.Invoke($"{call.Coach} {trigger}: no line ({call.Why})");
            return;
        }
        text = FreshAwarenessText(call.Coach, trigger, text, call.Corner);

        bool spoken = SpeakAwareness(text, call.Coach, trigger, call.Urgent);
        if (spoken) _awarenessTexts[text] = SpeechNow;
        OnAwareness?.Invoke($"{call.Coach} {trigger}{(call.Urgent ? " (urgent)" : "")}{(spoken ? "" : " not spoken")}: {call.Why}");

        // Jack has named the off or spin: his general "shake it off" for the same moment would only repeat it vaguely
        if (spoken && call.Coach == "Jack" && _cornerVoice != null)
        {
            _cornerVoice.QuietMistakesUntil = SpeechNow.AddSeconds(30);
            if (trigger.StartsWith("aw_off_repeat"))
            {
                _cornerVoice.QuietRepeatUntil = SpeechNow.AddSeconds(60);
                _cornerVoice.QuietRepeatCorner = null;
            }
            // Any off or spin named at a corner: the corner coach's "Turn 8 has caught you out twice now" about the same corner
            // comes down to its cause (Cascais replay, 17 Oct: three off lines in 13 s, one of them without a cause)
            else if (call.Corner != null && (trigger.StartsWith("aw_off") || trigger.StartsWith("aw_spin")))
            {
                _cornerVoice.QuietRepeatUntil = SpeechNow.AddSeconds(30);
                _cornerVoice.QuietRepeatCorner = call.Corner;
            }
        }
    }

    private readonly Dictionary<string, DateTime> _awarenessTexts = new();
    private const double AwarenessSameWordsSeconds = 300;

    /// <summary>
    /// The same call about the same corner within minutes, in the same words, sounds like a recording: "Surtees, you're off.
    /// Rejoin carefully, cars are coming." twice in three and a half minutes (Brands Hatch race replay, 21 October; four
    /// variants, the random pick only avoids the last two). Then another of its variants that was not said lately.
    /// </summary>
    private string FreshAwarenessText(string coach, string trigger, string text, string? corner)
    {
        var now = SpeechNow;
        foreach (var old in _awarenessTexts.Where(p => (now - p.Value).TotalSeconds > AwarenessSameWordsSeconds).Select(p => p.Key).ToList())
            _awarenessTexts.Remove(old);
        if (!_awarenessTexts.ContainsKey(text)) return text;
        var others = _responseManager.GetAllResponses(coach, trigger)
            .Select(v => corner != null && v.Contains("{0}") ? SafeFormat(v, corner) : v)
            .Where(v => !string.IsNullOrEmpty(v) && !v!.Contains('{') && !_awarenessTexts.ContainsKey(v))
            .Select(v => v!).ToList();
        return others.Count > 0 ? others[Replay.ReplayMode.Shared.Next(others.Count)] : text;
    }

    /// <summary>
    /// Like <see cref="Speak"/>, without the waiting between lines (CanSpeak): a flag is said when it is shown. The coach must
    /// be on and not silenced for this session; the "how often" slider drops no flag and nothing urgent, only the rest.
    /// </summary>
    private bool SpeakAwareness(string message, string voice, string messageType, bool urgent)
    {
        if (!TtsEnabled) return false;
        bool flag = RaceAwareness.IsSpotterFlag(messageType);
        if (flag && (!SpotterEnabled || !SpotterSpoken || !SpotterCalls.HasFlag(RaceSpotter.Calls.Flags))) return false;
        // A spotter flag is Carlo's voice, but his switch as spotter decides it, not his race-engineer switch
        if (!flag && voice == "Jack" && !JackEnabled) return false;
        if (!flag && voice == "Carlo" && !CarloEnabled) return false;
        if (!flag && GetCurrentFrequency(voice) <= 0) return false;
        if (!flag && !urgent && LeftOutBySlider(voice)) return false;
        if (SilencedForThisCar(messageType)) return false;
        if (!urgent && IsQuiet(voice)) return false;   // a quiet lap the driver asked for (TalkBack); flags still come
        // The white flag for a slow car: the spotter may just have called it ("slow car ahead"), or the accident it is for. The blue flag
        // right after his "faster car behind" says it twice.
        if (messageType == "aw_flag_slow_car" && !ClaimOnce(SpeechTopics.HazardAhead, voice)) return false;
        if (messageType == "aw_flag_blue" && !ClaimOnce(SpeechTopics.FasterBehind, voice)) return false;
        message = L.Agree(message);
        if (!_topics.TryClaimText(message, voice, SpotterClock)) return false;

        _lastCoachMessage = SpeechNow;
        if (voice is "Jack" or "Carlo") _lastInstructionAt = SpeechNow;
        _lastMessageType = messageType;
        _recentMessages.Enqueue((messageType, SpeechNow));
        while (_recentMessages.Count > MaxRecentMessages)
            _recentMessages.Dequeue();

        OnCoachMessage?.Invoke(this, (message, voice));
        if (_ttsService.SpeechAvailable)
        {
            // A penalty is still to serve laps later: it waits its turn longer than a flag (28 Oct 2026, RaceRoom Imola: Carlo's
            // "drive-through" waited 5 s behind the spotter's calls and was dropped)
            if (urgent) _ttsService.SpeakUrgent(message, voice, messageType.StartsWith("aw_penalty_") ? 30 : null);
            else _ttsService.SpeakQueued(message, voice);
        }
        return true;
    }

    /// <summary>Nobody (the same coach included) said this in the last 20 s: claimed. For Max's two ways of saying one thing.</summary>
    private bool ClaimOnce(string topic, string coach)
    {
        if (_topics.SaidWithin(topic, SpotterClock, 20)) return false;
        return _topics.TryClaim(topic, coach, SpotterClock, 20);
    }
}
