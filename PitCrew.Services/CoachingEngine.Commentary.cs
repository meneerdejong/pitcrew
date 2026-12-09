namespace PitCrewSharp.Services;

/// <summary>
/// Fred (zie <see cref="RaceCommentary"/>) aan de coaches gehangen: hij
/// deelt de zendtijd met Jack en Carlo, en krijgt het veld uit de
/// <see cref="ParticipantTracker"/>.
/// </summary>
public partial class CoachingEngine : RaceCommentary.IAir
{
    private readonly RaceCommentary _commentary;
    private ParticipantTracker? _participantTracker;

    public RaceCommentary Commentary => _commentary;

    /// <summary>
    /// Set the participant tracker for Fred's multi-driver commentary.
    /// </summary>
    public void SetParticipantTracker(ParticipantTracker tracker)
    {
        _participantTracker = tracker;
        _commentary.Attach(tracker);
    }

    // Fred praat alleen als niemand net iets zei en Jack niet aftelt. Een
    // gebeurtenis van een ander type mag wel direct na een eerdere: de
    // blokkade op hetzelfde type (voor tips die je niet twee keer wilt horen)
    // geldt niet voor commentaar, waar "weer een inhaalactie" gewoon nieuws is.
    // With sound, "nobody just said something" means the speakers: Fred goes when the queue is empty and the last line ended two
    // seconds ago. The 12-second gap since the last line was handed over made him wait up to ten seconds for nothing (a
    // hand-over is not audio: Ed's line 2 s after Fred's counts as "just said" for twelve more seconds), and the third real
    // drive measured a median of 15 s between a pass and Fred. Without sound (or without voices) the clock stays.
    bool RaceCommentary.IAir.IsClear()
    {
        if (CueWindowHolds || SpotterHolding) return false;
        double sinceHandOver = (SpeechNow - _lastCoachMessage).TotalSeconds;
        if (!TtsEnabled || !_ttsService.SpeechAvailable) return sinceHandOver >= MinMessageInterval;
        // One second of quiet is enough (was two): a broadcast does not pause between lines (Spa, 1 October: "much too slow").
        return !_ttsService.IsBusy && _ttsService.SecondsSinceSpeechEnded >= 1.0 && sinceHandOver >= 1.0;
    }


    bool RaceCommentary.IAir.Taken(string topic, string persona) => _topics.TakenByOther(topic, persona, SpotterClock);

    void RaceCommentary.IAir.Claim(string topic, string persona) => _topics.TryClaim(topic, persona, SpotterClock);


    bool RaceCommentary.IAir.Say(string text, string persona, string trigger) => Speak(text, persona, trigger);

    void RaceCommentary.IAir.Interrupt(string persona) => _ttsService.CutVoice(persona);
}
