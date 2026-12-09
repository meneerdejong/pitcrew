using System.Collections.Concurrent;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Carlo as the spotter (RaceSpotter in Core): "car left", "three wide", "clear", slow and stopped cars and accidents ahead, and
/// the rivals going in and out of the pits. Asked for by a user who wants to drive without CrewChief (17 October 2026). Max
/// did this until 23 October 2026, then Jack; since 30 October it is Carlo's, with one switch ("ask Carlo to be your spotter":
/// the owner found the eight switches of the spotter too much). The race engineer on the radio is the one who spots.
///
/// The calls go before everyone:
///  - the fixed lines are spoken once per session into clips (Carlo's voice, the coaching language) and played on the cue
///    player the moment they are called, cutting whatever sounds (it is said again after); until a clip is ready, or for a
///    line with a name, the speech queue takes it first (TtsService.SpeakSpotter);
///  - while a car is alongside nobody else talks: the queue holds (TtsService.SpotterHold), Fred, Carlo and Jack's general
///    tips wait, and Jack's countdown words are left out. At most <see cref="MaxHoldSeconds"/> at a time, so two by two behind
///    a safety car does not silence the others for minutes;
///  - what the spotter has said is said: a rival he called into the pits is not called again by Fred, Carlo or Jack's
///    coaching, and a slow car he called is not called again as a flag (SpeechTopics, both ways: whoever says it first);
///  - one switch under Carlo in the Coaches tab, apart from his race-engineer one and his sliders: on, he says every call and
///    the window glows where the cars around you are (MainWindow.SpotterGlow.cs). A driver's "quiet" for Carlo does not quiet
///    them. The spotter claims topics as <see cref="SpotterTopicOwner"/>, not as Carlo: what Carlo the engineer just said
///    ("Verstappen pits") is not said again by Carlo the spotter.
/// </summary>
public partial class CoachingEngine
{
    private readonly RaceSpotter _spotter = new();
    private readonly SpotterAudioGate _spotterAudio = new();
    private readonly SpeechTopics _topics = new();
    private CuePlayer? _spotterCues;
    private static readonly ConcurrentDictionary<string, CueClip> SpotterClips = new();
    private double _alongsideSince = double.NaN;
    private string _spotterClipsFor = "";   // the voice and language the clips were made in
    private const string SpotterVoice = RaceAwareness.SpotterVoice;
    private const string SpotterTopicOwner = "Spotter";
    private string SpotterClipSet => $"{_ttsService.VoiceKey(SpotterVoice)}|{_responseManager.CurrentLanguage}";

    /// <summary>The spotter's side calls hold the others this long at most, in one go.</summary>
    public const double MaxHoldSeconds = 8;

    /// <summary>The spotter watches the cars around you (the setting): his calls and the glow.</summary>
    public bool SpotterEnabled { get; set; } = true;

    /// <summary>Carlo says the spotter's calls. Off (the test tools): the window glows, nothing is said and nobody waits.</summary>
    public bool SpotterSpoken { get => _spotterSpoken; set => _spotterSpoken = value; }
    private bool _spotterSpoken = true;

    /// <summary>Which calls he makes (the setting).</summary>
    public RaceSpotter.Calls SpotterCalls
    {
        get => _spotter.Enabled;
        set => _spotter.Enabled = value;
    }

    /// <summary>The cars around you this frame, where they are and how close (RaceSpotter.Mirror): the window's glow.</summary>
    public IReadOnlyList<RaceSpotter.MirrorCar> SpotterMirror =>
        _spotterLive ? _spotter.Mirror : Array.Empty<RaceSpotter.MirrorCar>();

    /// <summary>Where a car at that place shows on the HUD's edge (RaceSpotter.MirrorPoint, for this car's size).</summary>
    public (float X, float Y) SpotterMirrorPoint(float lon, float lat) => _spotter.MirrorPoint(lon, lat);

    private bool _spotterLive;
    private bool _spotterFieldNoted;

    /// <summary>Every call, also the ones not spoken, for the log (sync.log).</summary>
    public event Action<string>? OnSpotter;

    /// <summary>A car is alongside and the spotter has the air: the other coaches wait.</summary>
    private bool SpotterHolding
    {
        get
        {
            if (!SpotterEnabled || !SpotterSpoken || !TtsEnabled || !_spotter.Alongside || !_spotter.Enabled.HasFlag(RaceSpotter.Calls.Sides)) return false;
            return double.IsNaN(_alongsideSince) || SpotterClock - _alongsideSince < MaxHoldSeconds;
        }
    }

    private double SpotterClock => CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds;

    /// <summary>
    /// Every frame of the player's own live driving, as early in the tick as possible (MainWindow.OnTelemetryTick, before the
    /// awaited work): the spotter is the one thing that may not wait.
    /// </summary>
    public void UpdateSpotter(TelemetryData t)
    {
        bool live = SpotterEnabled && t.GameState == GameState.IngamePlaying && !t.ViewingOtherCar && t.IsRacing
                    && !DriftMode && !RallyMode && !GhostsOnly(t);   // a ghost in a time trial is not a car alongside
        _spotterLive = live;
        if (!live)
        {
            if (_spotter.Alongside) _spotter.Reset();
            ReleaseHold();
            return;
        }

        if (!_spotterFieldNoted)
        {
            // Once a session, for a report of a quiet spotter (1 November 2026, AMS2): did he see any cars at all?
            _spotterFieldNoted = true;
            int others = Math.Max(0, (t.Participants?.Count(p => p.IsActive) ?? 0) - 1);
            OnSpotter?.Invoke($"Spotter: watching, {others} other cars in the game's field, {t.OtherCars?.Length ?? 0} by position only, voices {(TtsEnabled ? "on" : "off")}");
        }

        double now = SpotterClock;
        foreach (var call in _spotter.Update(t, now))
            SaySpotter(call, now);

        if (_spotter.Alongside) { if (double.IsNaN(_alongsideSince)) _alongsideSince = now; }
        else _alongsideSince = double.NaN;
        _ttsService.SpotterHold = SpotterHolding;
    }

    private void ReleaseHold()
    {
        _alongsideSince = double.NaN;
        if (_ttsService.SpotterHold) _ttsService.SpotterHold = false;
    }

    /// <summary>A new session: the spotter forgets the field, the car size is the new car's, his lines are made ready.</summary>
    private void ResetSpotter(TelemetryData t)
    {
        _spotter.Reset();
        _spotterAudio.Reset();
        _spotter.ForCar(IsKart(t.CarClass));
        _spotterFieldNoted = false;
        if (!SpotterEnabled) OnSpotter?.Invoke("Spotter: off (the setting)");
        _topics.Reset();
        ReleaseHold();
        PrepareSpotterClips();
    }

    /// <summary>The spotter's fixed lines, spoken into clips in the background (a few seconds, once per voice and language).</summary>
    public void PrepareSpotterClips()
    {
        if (_spotterCues == null || !_ttsService.SpeechAvailable || !SpotterSpoken) return;
        _spotterCues.EnsureStarted(_ttsService.DeviceNumber);
        string clipSet = SpotterClipSet;
        _spotterClipsFor = clipSet;
        // Stored under the text as it is spoken (after L.Agree), the way SaySpotter looks it up
        var texts = SpotterTriggers
            .SelectMany(trigger => _responseManager.GetAllResponses(SpotterVoice, trigger))
            .Where(text => text.Length > 0 && !text.Contains('{'))
            .Select(L.Agree)
            .Distinct()
            .ToList();
        _ = Task.Run(async () =>
        {
            foreach (var text in texts)
            {
                // Rendering runs in the background while the player can change language or voice.
                // Never label a clip made under the new settings as one of the old set.
                if (SpotterClipSet != clipSet) return;
                string key = $"{clipSet}|{text}";
                if (SpotterClips.ContainsKey(key)) continue;
                var wav = await _ttsService.RenderWavAsync(text, SpotterVoice);
                if (SpotterClipSet != clipSet) return;
                if (wav != null && CuePlayer.Load(wav) is { } clip) SpotterClips[key] = clip;
            }
        });
    }

    /// <summary>The triggers of the spotter, in the order of the editor.</summary>
    public static readonly string[] SpotterTriggers =
    {
        "spot_car_left", "spot_car_right", "spot_three_wide_middle", "spot_three_wide_left", "spot_three_wide_right",
        "spot_still_there", "spot_clear_left", "spot_clear_right", "spot_clear", "spot_slow_car_ahead", "spot_stopped_ahead",
        "spot_accident_ahead", "spot_pit_in", "spot_pit_out_ahead", "spot_pit_out_behind", "spot_faster_behind",
        "spot_faster_class_behind",
    };

    private void SaySpotter(RaceSpotter.Call call, double now)
    {
        if (!SpotterSpoken)
        {
            OnSpotter?.Invoke($"Spotter {call.Trigger}: not said, spoken calls are off ({call.Why})");
            return;
        }
        // Drop reminders and pit-entry news while a clip is playing, before claiming its topic. Side changes,
        // hazards, faster cars and pit exits still interrupt immediately.
        double audioNow = Environment.TickCount64 / 1000.0;
        if (!_spotterAudio.ShouldSpeak(call, audioNow))
        {
            OnSpotter?.Invoke($"Spotter {call.Trigger}: not said, another spotter clip is playing ({call.Why})");
            return;
        }
        // Whoever says it first owns it: a rival Fred or Carlo has just called into the pits is not called again by the spotter
        string? topic = call.Kind switch
        {
            RaceSpotter.Kind.Pit when call.Driver != null => call.Trigger == "spot_pit_in"
                ? SpeechTopics.PitIn(call.Driver) : SpeechTopics.PitOut(call.Driver),
            RaceSpotter.Kind.Hazard => SpeechTopics.HazardAhead,
            RaceSpotter.Kind.Behind => SpeechTopics.FasterBehind,
            _ => null,
        };
        double lag = (now - call.Since) * 1000;
        // The blue flag he just called is the same car
        if (call.Kind == RaceSpotter.Kind.Behind && _topics.SaidWithin(SpeechTopics.FasterBehind, now, 20))
        {
            OnSpotter?.Invoke($"Spotter {call.Trigger}: not said, the blue flag was just called ({call.Why})");
            return;
        }
        if (topic != null && !_topics.TryClaim(topic, SpotterTopicOwner, now, call.Kind == RaceSpotter.Kind.Hazard ? 20 : SpeechTopics.TopicSeconds))
        {
            OnSpotter?.Invoke($"Spotter {call.Trigger}: not said, already said by another coach ({call.Why})");
            return;
        }

        string text = _responseManager.GetRandomResponse(SpotterVoice, call.Trigger);
        // {0}: the surname of a driver, or the class of the faster car (as the game names it)
        if (call.Driver != null && text.Contains("{0}"))
            text = SafeFormat(text, call.Kind == RaceSpotter.Kind.Behind ? call.Driver : DriverNames.Surname(call.Driver)) ?? "";
        if (string.IsNullOrEmpty(text) || text.Contains('{'))
        {
            OnSpotter?.Invoke($"Spotter {call.Trigger}: no line ({call.Why})");
            return;
        }
        text = L.Agree(text);

        string how = "not spoken";
        if (TtsEnabled && _ttsService.SpeechAvailable)
        {
            // Not counted as "a coach just spoke" for the others' pacing: in traffic the spotter calls every few seconds, and
            // Jack's coaching and Carlo would have waited out their 12 s after each call for the whole race. While a car is
            // alongside they hold anyway (SpotterHolding).
            if (_spotterCues is { Ready: true } cues && SpotterClips.TryGetValue($"{SpotterClipSet}|{text}", out var clip))
            {
                // The clip at once: what sounds is cut (said again after), a side call cuts the one before it
                _ttsService.InterruptCurrent();
                cues.StopAll();
                cues.Volume = _ttsService.Volume;
                _ttsService.HoldFor(TimeSpan.FromSeconds(clip.Duration + 0.15));
                cues.Play(clip);
                _spotterAudio.Started(audioNow, clip.Duration);
                how = "clip";
            }
            else
            {
                // No clip: the language or Carlo's voice changed since the session began; make them for the next call
                if (_spotterClipsFor != SpotterClipSet) PrepareSpotterClips();
                _ttsService.SpeakSpotter(text, SpotterVoice, replaceWaiting: call.Kind == RaceSpotter.Kind.Side,
                    maxWait: call.Kind == RaceSpotter.Kind.Side ? null : 6);
                how = "speech";
            }
        }
        // The sides are not written in the chat (dozens a race); the hazards and the pits are news
        if (call.Kind != RaceSpotter.Kind.Side) OnCoachMessage?.Invoke(this, (text, SpotterVoice));
        OnSpotter?.Invoke($"Spotter {call.Trigger} ({how}, {lag:F0} ms after the moment): {call.Why}");
    }

    /// <summary>For the other coaches: may they say this, or did someone (the spotter) say it already? Claims it when they may.</summary>
    private bool ClaimTopic(string topic, string coach, double window = SpeechTopics.TopicSeconds) =>
        _topics.TryClaim(topic, coach, SpotterClock, window);
}
