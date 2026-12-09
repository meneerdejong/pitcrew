using System.Collections.Concurrent;
using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// Waar de bochtcoach in de app naartoe praat.
///
/// Gewone berichten gaan als tekst naar het chatvenster en via de stem in de
/// spraakrij. Wat op de tel moet klinken - de aftel-woorden en de aanwijzing
/// vlak voor de bocht - wordt vooraf ingesproken en via de <see cref="CuePlayer"/>
/// direct afgespeeld. Tijdens het aftellen staat de spraakrij stil en wordt
/// wat er klinkt afgebroken: niets praat door het aftellen heen.
/// </summary>
public sealed class CornerCoachVoice : ICornerCoachOutput
{
    private const string Coach = "Jack";

    private readonly TtsService _tts;
    private readonly CuePlayer _cues;
    private readonly CornerCoachPhrases _phrases;

    /// <summary>Tekst in beeld (chat) en in het coachlogboek.</summary>
    public Action<string>? Show { get; set; }
    /// <summary>Mag Jack nu praten (TTS aan, Jack aan, niet op nul gezet voor deze sessie)?</summary>
    public Func<bool>? CanTalk { get; set; }
    public Action<TrackCornerMap>? MapReadyHandler { get; set; }

    // Ingesproken woorden per stem: bij een andere stem opnieuw.
    private static readonly ConcurrentDictionary<string, CueClip> CueCache = new();
    private readonly ConcurrentDictionary<int, CueClip> _prepared = new();
    private readonly ConcurrentDictionary<int, bool> _preparing = new();
    private string _preparedSignature = "";

    private void EnsurePreparedCurrent()
    {
        string sig = $"{_tts.VoiceKey(Coach)}|{_tts.Language}";
        if (_preparedSignature != sig)
        {
            _preparedSignature = sig;
            _prepared.Clear();
            _preparing.Clear();
        }
    }

    /// <summary>Jack's words for a message (the engine's talk-back answers use them too).</summary>
    public CornerCoachPhrases Phrases => _phrases;

    public CornerCoachVoice(TtsService tts, CuePlayer cues, CornerCoachPhrases phrases)
    {
        _tts = tts;
        _cues = cues;
        _phrases = phrases;
    }

    /// <summary>
    /// De aftel-woorden inspreken met Jacks huidige stem, op de achtergrond.
    /// Aan het begin van elke sessie; wat er al is wordt niet opnieuw gedaan.
    /// </summary>
    public void PrepareCues()
    {
        EnsurePreparedCurrent();
        _cues.EnsureStarted(_tts.DeviceNumber);
        _cues.Volume = _tts.Volume;
        if (!_tts.SpeechAvailable) return;

        string voice = _tts.VoiceKey(Coach);
        string lang = _tts.Language;
        _ = Task.Run(async () =>
        {
            foreach (CueWord word in Enum.GetValues<CueWord>())
            {
                string text = _phrases.CueText(word);
                string key = $"{voice}|{lang}|{text}";
                if (CueCache.ContainsKey(key)) continue;
                var wav = await _tts.RenderWavAsync(text, Coach);
                if (wav != null && CuePlayer.Load(wav) is { } clip) CueCache[key] = clip;
            }
        });
    }

    public bool Busy => _tts.Running && _tts.IsBusy;

    public float Estimate(CoachMessage message)
    {
        EnsurePreparedCurrent();
        return _prepared.TryGetValue(message.Id, out var clip)
            ? clip.Duration
            : CornerCoachPhrases.EstimateSeconds(_phrases.Text(message));
    }

    public void Prepare(CoachMessage message)
    {
        EnsurePreparedCurrent();
        if (!_tts.SpeechAvailable || _prepared.ContainsKey(message.Id) || !_preparing.TryAdd(message.Id, true)) return;
        string sig = _preparedSignature;
        string text = _phrases.Text(message);
        _ = Task.Run(async () =>
        {
            var wav = await _tts.RenderWavAsync(text, Coach);
            if (_preparedSignature == sig && wav != null && CuePlayer.Load(wav) is { } clip) _prepared[message.Id] = clip;
            _preparing.TryRemove(message.Id, out _);
        });
    }

    /// <summary>
    /// Until then Jack's general word after a mistake in the race ("Schud het van je af") stays unsaid: RaceAwareness has
    /// just named the off or spin itself, with the corner.
    /// </summary>
    public DateTime QuietMistakesUntil { get; set; } = DateTime.MinValue;

    /// <summary>The time for the quiet spells and <see cref="LastLine"/>: the engine's speech clock, so a replay (faster than
    /// real time) keeps them as long as in a drive.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;

    /// <summary>Until then the corner coach's "that corner has caught you out twice" is cut to its cause: awareness just said
    /// the repeat itself ("McLeans again").</summary>
    public DateTime QuietRepeatUntil { get; set; } = DateTime.MinValue;

    /// <summary>The corner awareness named (as CornerCoachPhrases.ShortName says it); null: any corner. A repeat line about
    /// another corner keeps its name ("three times now at Turn 9" right after "you're off at Turn 8", Cascais replay).</summary>
    public string? QuietRepeatCorner { get; set; }

    /// <summary>While true Jack's race tips ("a good moment to work on something, carry more speed through X") wait: he has
    /// just asked for calm laps (CoachingEngine.HoldRaceTips).</summary>
    public Func<bool>? HoldTips { get; set; }

    /// <summary>A race tip was said: CoachingEngine then leaves out a "calm down" line straight after it.</summary>
    public Action? TipSaid { get; set; }

    /// <summary>When the corner coach last said something (a line or a countdown word): how long it has had nothing to say.</summary>
    public DateTime LastLine { get; private set; } = DateTime.MinValue;
    /// <summary>The last line said, as MuteKey (what "stop telling me that" mutes).</summary>
    public string? LastKey { get; private set; }
    /// <summary>A line (MuteKey) the driver asked not to hear again: not said.</summary>
    public Func<string, bool>? Muted { get; set; }

    /// <summary>What "stop telling me that" mutes: the first phrase, at the corner it is about. "Brake later into turn 5" muted
    /// leaves "brake later" at the other corners.</summary>
    public static string MuteKey(CoachMessage message)
    {
        var first = message.Phrases[0];
        return first.Args.FirstOrDefault(a => a is TurnRef { Turn: not null }) is TurnRef turn ? $"{first.Key}@{CornerCoachPhrases.ShortName(turn.Turn)}" : first.Key;
    }

    /// <summary>A car is alongside and Max has the air (CoachingEngine.Spotter): no countdown word through it.</summary>
    public Func<bool>? SpotterBusy { get; set; }

    /// <summary>"{0} went into the pits, that place is yours": false when another coach (Max) has just called that driver
    /// in; the line is then left out.</summary>
    public Func<string, bool>? ClaimPit { get; set; }

    public void Say(CoachMessage message)
    {
        if (message.Topic == "race-mistake" && Clock() < QuietMistakesUntil) return;
        if (ClaimPit != null && message.Phrases.Any(p => p.Key == "rc_position_pit"))
        {
            message.Phrases.RemoveAll(p => p.Key == "rc_position_pit" && p.Args.FirstOrDefault() is string name && !ClaimPit(name));
            if (message.Phrases.Count == 0) return;
        }
        if (message.Topic == "incident" && Clock() < QuietRepeatUntil
            && (QuietRepeatCorner == null || message.Phrases.Any(p => p.Key == "cc_repeat_incident" && p.Args.FirstOrDefault() is TurnRef r
                                                                  && CornerCoachPhrases.ShortName(r.Turn) == QuietRepeatCorner)))
        {
            // Awareness has just named the off at this corner: only the cause is new ("too much throttle too early").
            message.Phrases.RemoveAll(p => p.Key is "cc_repeat_incident" or "cc_margin");
            if (message.Phrases.Count == 0) return;
        }
        if (message.Topic == "race-tip" && HoldTips?.Invoke() == true) return;
        // A line the driver asked not to hear again this session (talk-back "stop telling me that")
        if (Muted != null && message.Phrases.Count > 0 && Muted(MuteKey(message))) return;
        // The text is made of the phrases the message has now: one taken out above is not said. It was: the text made when the
        // message was queued was kept whole, and "West Horseshoe has caught you out three times now" came 10 s after "you're
        // off at West Horseshoe" (Daytona replay, 21 October).
        string text = _phrases.Text(message);
        if (string.IsNullOrWhiteSpace(text)) return;
        LastLine = Clock();
        LastKey = MuteKey(message);
        Show?.Invoke(text);
        if (CanTalk?.Invoke() == false) return;
        if (message.Topic == "race-tip") TipSaid?.Invoke();

        if (message.Timed)
        {
            if (SpotterBusy?.Invoke() == true) return;   // a cue said late is wrong; Max has the air
            EnsurePreparedCurrent();
            _tts.InterruptCurrent();
            if (_prepared.TryGetValue(message.Id, out var clip) && _cues.Ready)
            {
                _cues.Volume = _tts.Volume;
                _tts.HoldFor(TimeSpan.FromSeconds(clip.Duration + 0.3));   // nothing from the queue through the cue
                _cues.Play(clip);
                return;
            }
            // Nog niet ingesproken: dan maar via de gewone weg, iets later.
            _tts.Speak(text, Coach, interrupt: true);
            return;
        }

        // A place won or lost is about this moment: queued behind Fred and Ed it came 21 s late at Speedland (9 October),
        // when the place had long changed again. Said within a few seconds or not at all.
        _tts.SpeakQueued(text, Coach, message.Topic == "race-position" ? RaceMomentMaxWaitSeconds : null);
    }

    private const double RaceMomentMaxWaitSeconds = 8.0;

    public void Cue(CueWord word)
    {
        if (CanTalk?.Invoke() == false || !_cues.Ready || SpotterBusy?.Invoke() == true) return;
        string key = $"{_tts.VoiceKey(Coach)}|{_tts.Language}|{_phrases.CueText(word)}";
        if (CueCache.TryGetValue(key, out var clip))
        {
            LastLine = Clock();
            LastKey = null;   // a countdown word is not a line to mute; "stop telling me that" is then not about the one before
            _cues.Volume = _tts.Volume;
            _tts.HoldFor(TimeSpan.FromSeconds(clip.Duration + 0.3));
            _cues.Play(clip);
        }
    }

    private CancellationTokenSource? _holdWatchdog;

    public void CueWindow(bool active)
    {
        // A count-down Jack does not say (quiet for a lap, or 0% this session) holds nobody and cuts nobody off.
        if (active && CanTalk?.Invoke() == false) active = false;
        _tts.QueueHeld = active;
        _holdWatchdog?.Cancel();
        if (!active) return;

        _tts.InterruptCurrent();

        // Vangnet: een aftellen duurt nooit langer dan een paar seconden. Blijft
        // de rij toch staan (sessie afgebroken midden in een bocht), dan na 15 s
        // weer vrijgeven - anders zwijgen alle coaches.
        var cts = _holdWatchdog = new CancellationTokenSource();
        _ = Task.Delay(15000, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) _tts.QueueHeld = false;
        }, TaskScheduler.Default);
    }

    public void MapReady(TrackCornerMap map) => MapReadyHandler?.Invoke(map);

    /// <summary>
    /// Ook naar sync.log, net als Carlo: wat Jack koos en waarom (focus, terugkoppeling, van de baan, verkeer). Na de
    /// rit van 1 oktober stond daar niets van, alleen wat hij zei.
    /// </summary>
    public void Log(string text)
    {
        System.Diagnostics.Debug.WriteLine($"[CornerCoach] {text}");
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Jack: {text}{Environment.NewLine}");
    }
}
