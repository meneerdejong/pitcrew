using System.Diagnostics;
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace PitCrewSharp.Services;

/// <summary>
/// Text-to-Speech: <see cref="SpeechEngine"/> (sherpa-onnx in this process: Supertonic 3 for every language, Piper voices
/// for whoever picks one) + NAudio for playback.
///
/// Audio fix history:
///   v3.0 - SoundPlayer.PlaySync() caused exclusive audio device access → AMS2 conflict
///   v3.1 - NAudio WaveOutEvent shared mode → fixed AMS2 conflict but audio cut short
///   v3.1.1 - Fixed playback: use dedicated STA thread for WaveOutEvent (needs message pump),
///            and proper read-then-play sequencing to avoid file access races.
///   2026-10 - piper.exe per line replaced by sherpa-onnx in the process; WAVs stay in memory.
/// </summary>
public class TtsService : IDisposable
{
    private SpeechEngine? _engine;
    private string _modelsPath = "";
    private string _voicesPath = "";
    private readonly List<string> _legacyVoicesPaths = new();
    private bool _speechAvailable;
    private Task? _warmUp;

    private readonly Queue<SpeechRequest> _speechQueue = new();
    private readonly object _queueLock = new();
    private long _speechGeneration;
    private CancellationTokenSource? _cts;
    private Task? _speechTask;
    private bool _isSpeaking;
    private DateTime _lastSpeechStart = DateTime.MinValue;

    // Playback cancellation for interrupt support
    private CancellationTokenSource? _playbackCts;
    private readonly object _playbackLock = new();

    // Maximum queue size (drop old messages if queue gets too big)
    private const int MaxQueueSize = 3;
    // A line that has waited this long is news from the past: dropped (and logged) instead of spoken
    private const double MaxWaitSeconds = 25.0;
    // Fred and Ed describe what just happened: in a full race their lines waited up to 13 s behind each other (2 October),
    // and a pass described 13 s late is about a different race. Their lines go after this.
    private const double CommentaryMaxWaitSeconds = 12.0;
    // A flag or the player's own off (RaceAwareness): said now or not at all
    private const double UrgentMaxWaitSeconds = 5.0;
    // Max the spotter: "car left" a second late is about a car that has gone
    private const double SpotterMaxWaitSeconds = 1.5;
    // A line that waited this long is worth a line in the log
    private const double LateSeconds = 3.0;
    private DateTime _lastSpeechEnd = DateTime.MinValue;

    // The coaches in order of importance (the owner, 26 October 2026: "Jack is the most important coach, then Carlo, then
    // Fred"). A line of a more important coach goes ahead of the waiting lines of a less important one, and cuts into one that
    // sounds: that one fades out over PriorityFadeOutMs ("smoothly off, and smoothly on again when Carlo is done"), and the
    // rest of it, from the sentence that was cut, comes back after the other line, fading in over ResumeFadeInMs.
    private const int PriorityFadeOutMs = 350;
    private const int ResumeFadeInMs = 250;

    /// <summary>How important a coach's lines are: Jack 3, Carlo 2, Fred 1 (anyone else as Carlo).</summary>
    internal static int Rank(string voice) => voice switch { "Jack" => 3, "Carlo" => 2, "Fred" => 1, _ => 2 };

    private volatile int _speakingRank;
    private volatile int _cancelFadeMs = FadeOutMs;   // how the line being cancelled fades out
    private volatile bool _cutForPriority;            // the line just cut makes way for a more important one: no pause after

    public bool IsSpeaking => _isSpeaking;

    /// <summary>The queue is being played (Initialize ran and the player has not stopped). Without it nothing ever leaves the queue.</summary>
    public bool Running => _speechTask is { IsCompleted: false };

    /// <summary>Something is being spoken or waits to be spoken.</summary>
    public bool IsBusy
    {
        get
        {
            lock (_queueLock) return _isSpeaking || _speechQueue.Count > 0;
        }
    }

    /// <summary>Seconds since the last line ended (a large number when nothing was spoken yet).</summary>
    public double SecondsSinceSpeechEnded =>
        _lastSpeechEnd == DateTime.MinValue ? 9999 : (DateTime.Now - _lastSpeechEnd).TotalSeconds;

    /// <summary>The coaches can speak: the voices were found and the engine passed its first line.</summary>
    public bool SpeechAvailable => _speechAvailable;

    /// <summary>
    /// The language the coaches speak ("nl"). Supertonic reads every language with the same voices and is told which one
    /// it reads; it follows the coaching language.
    /// </summary>
    public string Language { get; set; } = "en";

    /// <summary>
    /// Playback volume (0.0 = silent, 1.0 = 100%, up to 2.0). Default 0.8 (80%). A gain on the samples, not the Windows
    /// mixer: see <see cref="VoiceOutput"/>.
    /// </summary>
    public float Volume { get; set; } = 0.8f;

    /// <summary>
    /// Audio output device number (-1 = default system device).
    /// </summary>
    public int DeviceNumber { get; set; } = -1;

    /// <summary>
    /// Get list of available audio output devices.
    /// </summary>
    public List<(int DeviceIndex, string Name)> GetOutputDevices(string defaultName) => VoiceOutput.List(defaultName);

    public event EventHandler<string>? OnSpeak;
    /// <summary>
    /// Diagnostic events for debug recording (errors, warnings, state changes)
    /// </summary>
    public event EventHandler<string>? OnDiagnostic;

    /// <summary>
    /// Each coach's own Supertonic voice: they are men in the stories, and Supertonic has five male voices (M1 is the
    /// highest at about 125 Hz, M2 and M5 the lowest at about 88 Hz). Jack and Carlo speak most and sound furthest apart.
    /// Three coaches since 23 October 2026 (Max's spotter calls went to Jack, Ed's lines to Fred): three voices, so the
    /// engine keeps them all loaded (SpeechEngine: about 220 MB and a second of a core each time one is loaded again).
    /// </summary>
    private static readonly Dictionary<string, (string Voice, float Speed)> CoachDefaults = new()
    {
        ["Jack"]  = (SpeechEngine.SupertonicVoice("M1"), 1.0f),
        ["Carlo"] = (SpeechEngine.SupertonicVoice("M5"), 1.1f),
        ["Fred"]  = (SpeechEngine.SupertonicVoice("M4"), 1.2f),
    };

    // Voice settings per coach
    public Dictionary<string, VoiceSettings> Voices { get; } = CoachDefaults.ToDictionary(
        kv => kv.Key, kv => new VoiceSettings { ModelFile = kv.Value.Voice, Speed = kv.Value.Speed });

    /// <summary>The coach's Supertonic voice ("supertonic:M1" for Jack): always there, the fallback for a missing Piper voice.</summary>
    public static string DefaultVoiceFor(string coach) =>
        CoachDefaults.TryGetValue(coach, out var d) ? d.Voice : CoachDefaults["Jack"].Voice;

    /// <summary>
    /// The Piper voices the coaches start with, per language (8 October 2026: the user went back to Piper, "they just sound
    /// better"). English is the user's own choice. They are downloaded when needed (VoiceManagerService); until then the
    /// coach speaks with his Supertonic voice. Italian and Russian have one or two usable Piper voices, so every coach would
    /// sound the same, and Korean and Japanese have none: those stay on Supertonic.
    /// </summary>
    private static readonly Dictionary<string, Dictionary<string, string>> PiperDefaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = new() { ["Jack"] = "en_GB-cori-high", ["Carlo"] = "en_US-lessac-high", ["Fred"] = "en_US-libritts-high" },
        ["nl"] = new() { ["Jack"] = "nl_NL-pim-medium", ["Carlo"] = "nl_NL-ronnie-medium", ["Fred"] = "nl_BE-rdh-medium" },
        ["de"] = new() { ["Jack"] = "de_DE-thorsten-high", ["Carlo"] = "de_DE-karlsson-low", ["Fred"] = "de_DE-thorsten_emotional-medium" },
        ["fr"] = new() { ["Jack"] = "fr_FR-tom-medium", ["Carlo"] = "fr_FR-gilles-low", ["Fred"] = "fr_FR-upmc-medium" },
        ["es"] = new() { ["Jack"] = "es_ES-davefx-medium", ["Carlo"] = "es_ES-sharvard-medium", ["Fred"] = "es_MX-ald-medium" },
        ["pl"] = new() { ["Jack"] = "pl_PL-darkman-medium", ["Carlo"] = "pl_PL-bass-high", ["Fred"] = "pl_PL-mc_speech-medium" },
    };

    /// <summary>"es-ar" -> "es": Piper voices are per language family.</summary>
    public static string LanguageFamily(string lang) => (lang ?? "en").Split('-')[0].ToLowerInvariant();

    /// <summary>The voice a coach starts with in a language: a Piper voice file ("en_GB-cori-high.onnx") or his Supertonic voice.</summary>
    public static string PreferredVoiceFor(string coach, string lang) =>
        PiperDefaults.TryGetValue(LanguageFamily(lang), out var voices) && voices.TryGetValue(coach, out var id)
            ? id + ".onnx"
            : DefaultVoiceFor(coach);

    /// <summary>A voice PitCrew set by itself (a coach's Supertonic voice or a default Piper voice of any language).</summary>
    public static bool IsAppDefaultVoice(string coach, string modelFile)
    {
        if (string.Equals(modelFile, DefaultVoiceFor(coach), StringComparison.OrdinalIgnoreCase)) return true;
        string id = Path.GetFileNameWithoutExtension(modelFile);
        return PiperDefaults.Values.Any(v => v.TryGetValue(coach, out var d) && string.Equals(d, id, StringComparison.OrdinalIgnoreCase));
    }

    public string DefaultVoice { get; set; } = "Jack";

    /// <summary>
    /// A TTS server the player chose (Custom API or ElevenLabs): when set, it makes the coaches' lines, the spotter's clips and Jack's
    /// cue words too. Until 1 November 2026 it only made the Test button's line, and the coaches went on in the app's
    /// voices. When the server fails, the coach speaks with his own voice in the app for a while.
    /// </summary>
    public IExternalVoice? ExternalVoice { get; set; }
    private DateTime _externalDownUntil = DateTime.MinValue;
    private const double ExternalRetrySeconds = 30;

    /// <summary>What the coach sounds like on the server ("" = he speaks with his voice in the app).</summary>
    private string ExternalKey(string coach) => ExternalVoice?.Key(coach) ?? "";

    /// <summary>
    /// Set the voice model for a specific coach: "supertonic:M1", or a Piper voice file ("nl_BE-nathalie-medium.onnx").
    /// Speed is kept at the coach's default unless explicitly overridden.
    /// </summary>
    public void SetCoachVoice(string coach, string modelFile, float? speed = null)
    {
        if (!Voices.ContainsKey(coach)) return;

        // Ensure .onnx extension for Piper voices
        if (!SpeechEngine.IsSupertonic(modelFile) && !modelFile.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
            modelFile += ".onnx";

        var defaultSpeed = CoachDefaults.TryGetValue(coach, out var d) ? d.Speed : 1.0f;
        Voices[coach] = new VoiceSettings { ModelFile = modelFile, Speed = speed ?? defaultSpeed };

        System.Diagnostics.Debug.WriteLine($"[TTS] Coach {coach} voice set to: {modelFile}");
    }

    /// <summary>
    /// Where downloaded and imported Piper voices live: %LOCALAPPDATA%\PitCrew\Voices. Not next to the app: that is
    /// Program Files for an installed copy, and the app runs without the rights to write there.
    /// </summary>
    public string VoicesPath => _voicesPath;

    /// <summary>The "Voices" folder that came with the app (supertonic-3, espeak-ng-data, wake-word); "" when not found.</summary>
    public string ModelsPath => _modelsPath;

    /// <summary>Folders of earlier versions that may still hold Piper voices (read-only; a voice used from there is copied over).</summary>
    public IReadOnlyList<string> LegacyVoicesPaths => _legacyVoicesPaths;

    /// <summary>
    /// Find the voices (a "Voices" folder with supertonic-3 and espeak-ng-data, next to the app or in a folder above it)
    /// and start the engine. Loading Supertonic and the first line happen in the background.
    /// </summary>
    public void Initialize(string basePath, string? voicesPath = null)
    {
        _voicesPath = voicesPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Voices");
        try { Directory.CreateDirectory(_voicesPath); }
        catch (Exception ex) { OnDiagnostic?.Invoke(this, $"[TTS] Cannot create {_voicesPath}: {ex.Message}"); }

        foreach (var legacy in new[] { Path.Combine(basePath, "Piper", "voices"), Path.Combine(basePath, "voices") })
            if (Directory.Exists(legacy)) _legacyVoicesPaths.Add(legacy);

        _modelsPath = FindModelsPath(basePath) ?? "";
        if (_modelsPath.Length > 0)
        {
            _engine = new SpeechEngine(Path.Combine(_modelsPath, "supertonic-3"), Path.Combine(_modelsPath, "espeak-ng-data"));
            _engine.OnDiagnostic += msg => OnDiagnostic?.Invoke(this, msg);
            _speechAvailable = _engine.SupertonicPresent;
            OnDiagnostic?.Invoke(this, $"[TTS] Voices={_modelsPath}, Supertonic={_engine.SupertonicPresent}, espeak={_engine.EspeakPresent}, user voices={_voicesPath}");
        }

        if (!_speechAvailable)
        {
            System.Diagnostics.Debug.WriteLine("[TTS] Warning: voices not found, speech disabled");
            OnDiagnostic?.Invoke(this, "[TTS] Voices (supertonic-3) not found — speech disabled");
        }
        else
        {
            _warmUp = Task.Run(WarmUpAsync);
        }

        // Start speech processor
        _cts = new CancellationTokenSource();
        _speechTask = Task.Run(ProcessSpeechQueue, _cts.Token);
    }

    /// <summary>The "Voices" folder next to the app, or in a folder above it (a development build in bin\...).</summary>
    private static string? FindModelsPath(string basePath)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(basePath));
        for (int up = 0; dir != null && up < 8; up++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Voices");
            if (SpeechEngine.HasSupertonic(Path.Combine(candidate, "supertonic-3"))) return candidate;
        }
        var cwd = Path.Combine(Directory.GetCurrentDirectory(), "Voices");
        return SpeechEngine.HasSupertonic(Path.Combine(cwd, "supertonic-3")) ? cwd : null;
    }

    /// <summary>
    /// Load Supertonic and speak a test line into memory: a voice that makes no sound would otherwise only show up as
    /// silence during a race.
    /// </summary>
    private async Task WarmUpAsync()
    {
        try
        {
            var sw = Stopwatch.StartNew();
            if (_engine == null || !await _engine.LoadAsync())
            {
                _speechAvailable = false;
                OnDiagnostic?.Invoke(this, "[TTS] SelfTest FAIL: the engine did not load — speech disabled");
                return;
            }
            var audio = await _engine.SynthesizeAsync("Testing one two three.", DefaultVoiceFor("Jack"), "en", 1.0f);
            if (audio == null || audio.Seconds < 0.5)
            {
                _speechAvailable = false;
                OnDiagnostic?.Invoke(this, $"[TTS] SelfTest FAIL: {(audio == null ? "no audio" : $"{audio.Seconds:F2} s audio")} — speech disabled");
                return;
            }
            OnDiagnostic?.Invoke(this, $"[TTS] SelfTest PASSED: {audio.Seconds:F2} s audio, ready after {sw.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            _speechAvailable = false;
            OnDiagnostic?.Invoke(this, $"[TTS] SelfTest EXCEPTION: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Queue text to be spoken
    /// </summary>
    public void Speak(string text, string? voice = null, bool interrupt = false, double? maxWait = null, string? trigger = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // (There used to be a rule here that dropped every line coming less than three seconds after the START of the previous
        // one. Ed answers Fred two seconds after Fred begins, so his lines showed as text in the HUD and never sounded. The
        // coaches pace themselves; a line waits its turn in the queue.)
        lock (_queueLock)
        {
            if (interrupt)
            {
                _speechGeneration++;
                _speechQueue.Clear();
                CancelCurrentPlayback();
            }

            Insert(new SpeechRequest
            {
                Text = text,
                Voice = voice ?? DefaultVoice,
                MaxWait = maxWait ?? WaitLimit(voice ?? DefaultVoice),
                SpeedMultiplier = CommentaryDelivery.SpeedMultiplier(voice ?? DefaultVoice, trigger),
            }, MaxQueueSize);

            System.Diagnostics.Debug.WriteLine($"[TTS] Queued: '{text}' (queue size: {_speechQueue.Count})");
        }
        CutForRank(voice ?? DefaultVoice);
    }

    /// <summary>
    /// Into the queue by importance (<see cref="Rank"/>): after the urgent lines, ahead of the waiting lines of a less important
    /// coach, behind those of the same rank (a resumed line ahead of those too). Over <paramref name="maxSize"/> the least
    /// important, oldest waiting line goes. Caller holds _queueLock.
    /// </summary>
    private void Insert(SpeechRequest request, int maxSize)
    {
        int rank = Rank(request.Voice);
        var waiting = _speechQueue.ToArray();
        _speechQueue.Clear();
        bool placed = false;
        foreach (var r in waiting)
        {
            if (!placed && !r.Urgent && (Rank(r.Voice) < rank || request.Resumed && !r.Resumed && Rank(r.Voice) == rank))
            {
                _speechQueue.Enqueue(request);
                placed = true;
            }
            _speechQueue.Enqueue(r);
        }
        if (!placed) _speechQueue.Enqueue(request);

        while (_speechQueue.Count > maxSize)
        {
            var victim = _speechQueue.Where(r => !r.Urgent && !ReferenceEquals(r, request))
                .OrderBy(r => Rank(r.Voice)).ThenBy(r => r.Queued).FirstOrDefault() ?? _speechQueue.Peek();
            var rest = _speechQueue.Where(r => !ReferenceEquals(r, victim)).ToArray();
            _speechQueue.Clear();
            foreach (var r in rest) _speechQueue.Enqueue(r);
            OnDiagnostic?.Invoke(this, $"[TTS] dropped (queue full): {victim.Voice}: '{Shorten(victim.Text)}'");
        }
    }

    /// <summary>A line of <paramref name="voice"/> just queued: a less important coach who is speaking fades out for it.</summary>
    private void CutForRank(string voice)
    {
        bool cut;
        lock (_queueLock)
            cut = _isSpeaking && !_speakingUrgent && !_speakingSpotter && Rank(voice) > _speakingRank;
        if (!cut) return;
        _cutForPriority = true;
        CancelCurrentPlayback(resume: true, fadeMs: PriorityFadeOutMs);
    }

    /// <summary>
    /// A voice's own news overtakes what it is saying: its lines waiting in the queue go, and its line that sounds now fades out
    /// without coming back. Fred's welcome still running when the lights go out (26 October 2026). Only for Fred, whose rank
    /// nobody else has; a line of another coach is left alone.
    /// </summary>
    public void CutVoice(string voice)
    {
        bool cut;
        lock (_queueLock)
        {
            var rest = _speechQueue.Where(r => r.Voice != voice).ToArray();
            _speechQueue.Clear();
            foreach (var r in rest) _speechQueue.Enqueue(r);
            cut = _isSpeaking && !_speakingUrgent && !_speakingSpotter && Rank(voice) == 1 && _speakingRank == 1;
        }
        if (!cut) return;
        _cutForPriority = true;
        CancelCurrentPlayback(resume: false, fadeMs: PriorityFadeOutMs);
    }

    /// <summary>
    /// Zolang dit aan staat speelt de wachtrij niets af: Jack telt af naar een
    /// bocht en niets mag daar doorheen praten. Berichten blijven wachten.
    /// </summary>
    public bool QueueHeld { get; set; }

    /// <summary>
    /// Het bericht dat nu klinkt afbreken voor Jacks bochtaanwijzing (de wachtrij blijft staan). Het klinkt kort uit, en de
    /// afgebroken zin komt daarna opnieuw, vanaf zijn begin, vooraan in de rij: Fred die midden in een zin ophield en nooit
    /// meer verderging klonk alsof de stem halverwege de zin veranderde (2 oktober 2026).
    /// </summary>
    public void InterruptCurrent() => CancelCurrentPlayback(resume: true);

    /// <summary>
    /// Niets uit de rij laten klinken tot de bochtaanwijzing (die via de CuePlayer naast de rij speelt) voorbij is: anders
    /// begon het volgende bericht een halve seconde na de onderbreking, dwars door de aanwijzing heen.
    /// </summary>
    public void HoldFor(TimeSpan duration)
    {
        var until = DateTime.Now + duration;
        lock (_queueLock)
            if (until > _holdUntil) _holdUntil = until;
    }

    private DateTime _holdUntil = DateTime.MinValue;
    private volatile bool _resumeCancelled;   // the playback being cancelled is to be said again (an interrupt, not a stop)

    /// <summary>
    /// Achteraan in de wachtrij, zonder de drie-secondenregel van <see cref="Speak"/>.
    /// Voor berichten waarvan de coach het moment al gekozen heeft: die mogen
    /// niet stil wegvallen omdat een andere coach net iets zei.
    /// </summary>
    /// <param name="maxWait">Seconds after which the line is dropped instead of spoken (default: the voice's limit).</param>
    public void SpeakQueued(string text, string? voice = null, double? maxWait = null, string? trigger = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_queueLock)
        {
            Insert(new SpeechRequest
            {
                Text = text, Voice = voice ?? DefaultVoice, MaxWait = maxWait ?? WaitLimit(voice ?? DefaultVoice),
                SpeedMultiplier = CommentaryDelivery.SpeedMultiplier(voice ?? DefaultVoice, trigger),
            }, MaxQueueSize);
        }
        CutForRank(voice ?? DefaultVoice);
    }

    private static double WaitLimit(string voice) =>
        voice is "Fred" ? CommentaryMaxWaitSeconds : MaxWaitSeconds;

    /// <summary>
    /// A coach answering the driver (TalkBack): next in line, after the urgent lines (a flag, Max) but before everything else
    /// that waits, and nothing that sounds now is cut off. Like any line it waits for Jack's countdown (the queue is held).
    /// </summary>
    public void SpeakReply(string text, string voice, double maxWait = 10)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_queueLock)
        {
            var waiting = _speechQueue.ToArray();
            _speechQueue.Clear();
            foreach (var r in waiting.Where(r => r.Urgent)) _speechQueue.Enqueue(r);
            _speechQueue.Enqueue(new SpeechRequest { Text = text, Voice = voice, MaxWait = maxWait });
            foreach (var r in waiting.Where(r => !r.Urgent))
            {
                if (_speechQueue.Count < MaxQueueSize + 1) _speechQueue.Enqueue(r);
                else OnDiagnostic?.Invoke(this, $"[TTS] dropped (queue full): {r.Voice}: '{Shorten(r.Text)}'");
            }
        }
    }

    /// <summary>
    /// A line that cannot wait (RaceAwareness: a flag, a penalty, the player's own spin): first in the queue, ahead of other
    /// urgent lines only by order, and what sounds now is cut off unless it is urgent itself (it fades and is said again
    /// after, as for Jack's corner cue). It also goes through a held queue (the corner countdown): only a cue clip that is
    /// playing is waited for. Dropped when it could not be said within <see cref="UrgentMaxWaitSeconds"/>, or
    /// <paramref name="maxWait"/> for a line that stays true longer (a penalty to serve).
    /// </summary>
    public void SpeakUrgent(string text, string voice, double? maxWait = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        bool cut;
        lock (_queueLock)
        {
            var waiting = _speechQueue.ToArray();
            _speechQueue.Clear();
            foreach (var r in waiting.Where(r => r.Urgent)) _speechQueue.Enqueue(r);   // Max's spotting first, then urgent by order
            _speechQueue.Enqueue(new SpeechRequest { Text = text, Voice = voice, Urgent = true, MaxWait = maxWait ?? UrgentMaxWaitSeconds });
            foreach (var r in waiting.Where(r => !r.Urgent))
            {
                if (_speechQueue.Count < MaxQueueSize + 1) _speechQueue.Enqueue(r);
                else OnDiagnostic?.Invoke(this, $"[TTS] dropped (queue full): {r.Voice}: '{Shorten(r.Text)}'");
            }
            cut = _isSpeaking && !_speakingUrgent && !_spotterHold;
        }
        if (cut) CancelCurrentPlayback(resume: true);
    }

    private volatile bool _speakingUrgent;   // what sounds now is an urgent line: nothing cuts it
    private volatile bool _speakingSpotter;  // what sounds now is Max spotting: only his next call cuts it

    /// <summary>
    /// A car is alongside (RaceSpotter): nothing from the queue sounds but Max's own calls, and what sounds now is cut off
    /// (and said again after, as for an urgent line). The flags and other urgent lines wait, and the time held does not
    /// count against their few seconds.
    /// </summary>
    public bool SpotterHold
    {
        get => _spotterHold;
        set
        {
            bool cut;
            lock (_queueLock)
            {
                cut = value && !_spotterHold && _isSpeaking && !_speakingSpotter;
                _spotterHold = value;
            }
            if (cut) CancelCurrentPlayback(resume: true);
        }
    }
    private volatile bool _spotterHold;

    /// <summary>
    /// Max's spotter call when its clip is not ready (CoachingEngine plays the prepared clips itself): before everything,
    /// also an urgent line, which is cut and said again after. A call that is still waiting is replaced by the new one when
    /// <paramref name="replaceWaiting"/> (the sides: only the latest is true). Dropped after <see cref="SpotterMaxWaitSeconds"/>.
    /// </summary>
    public void SpeakSpotter(string text, string voice, bool replaceWaiting, double? maxWait = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        bool cut;
        lock (_queueLock)
        {
            var waiting = _speechQueue.ToArray();
            _speechQueue.Clear();
            foreach (var r in waiting.Where(r => r.Spotter && !replaceWaiting)) _speechQueue.Enqueue(r);
            _speechQueue.Enqueue(new SpeechRequest
            {
                Text = text, Voice = voice, Urgent = true, Spotter = true, MaxWait = maxWait ?? SpotterMaxWaitSeconds,
            });
            foreach (var r in waiting.Where(r => !r.Spotter))
            {
                if (_speechQueue.Count < MaxQueueSize + 2) _speechQueue.Enqueue(r);
                else OnDiagnostic?.Invoke(this, $"[TTS] dropped (queue full): {r.Voice}: '{Shorten(r.Text)}'");
            }
            cut = _isSpeaking && (!_speakingSpotter || replaceWaiting);
        }
        if (cut) CancelCurrentPlayback(resume: !_speakingSpotter);
    }

    /// <summary>
    /// Spreek een tekst in zonder af te spelen: de WAV komt terug. Voor de
    /// aftel-woorden en de aanwijzing vlak voor een bocht, die op de tel moeten
    /// klinken (zie CuePlayer).
    /// </summary>
    public async Task<byte[]?> RenderWavAsync(string text, string voice)
    {
        if (!_speechAvailable || string.IsNullOrWhiteSpace(text)) return null;
        if (!Voices.TryGetValue(voice, out var settings)) settings = Voices[DefaultVoice];
        return await RenderAsync(text, voice, settings, CancellationToken.None);
    }

    /// <summary>Het stemmodel van een coach, om ingesproken woorden per stem te bewaren.</summary>
    public string VoiceKey(string coach) =>
        Voices.TryGetValue(coach, out var v)
            ? ExternalKey(coach) is { Length: > 0 } external ? $"{external}@{v.Speed:F2}"
            : SpeechEngine.IsSupertonic(v.ModelFile) ? $"{v.ModelFile}@{v.Speed:F2}@{Language}" : $"{v.ModelFile}@{v.Speed:F2}"
            : "";

    /// <summary>
    /// Pre-recorded audio from a language pack was made on the server with a Piper voice. A coach who speaks with
    /// Supertonic would change voice halfway through a session with it, so it is only for coaches with a Piper voice.
    /// </summary>
    public bool UsesPackAudio(string coach) =>
        Voices.TryGetValue(coach, out var v) && !SpeechEngine.IsSupertonic(v.ModelFile) && ExternalKey(coach).Length == 0;

    /// <summary>
    /// Queue a pre-recorded audio file for playback.
    /// Skips synthesis entirely and plays the WAV file directly.
    /// </summary>
    public void SpeakPreRecorded(string audioFilePath, string? voice = null, bool interrupt = false)
    {
        if (string.IsNullOrWhiteSpace(audioFilePath) || !File.Exists(audioFilePath)) return;

        lock (_queueLock)
        {
            if (interrupt)
            {
                _speechGeneration++;
                _speechQueue.Clear();
                CancelCurrentPlayback();
            }

            while (_speechQueue.Count >= MaxQueueSize)
            {
                var dropped = _speechQueue.Dequeue();
                OnDiagnostic?.Invoke(this, $"[TTS] dropped (queue full): {dropped.Voice}: '{Shorten(dropped.Text)}'");
            }

            _speechQueue.Enqueue(new SpeechRequest
            {
                Text = Path.GetFileNameWithoutExtension(audioFilePath), // For logging
                Voice = voice ?? DefaultVoice,
                PreRecordedPath = audioFilePath
            });

            System.Diagnostics.Debug.WriteLine($"[TTS] Queued pre-recorded: '{Path.GetFileName(audioFilePath)}'");
        }
    }

    private static string Shorten(string text) => text.Length <= 60 ? text : text[..60] + "...";

    /// <summary>
    /// Stop all speech immediately
    /// </summary>
    public void Stop()
    {
        lock (_queueLock)
        {
            _speechGeneration++;
            _speechQueue.Clear();
            CancelCurrentPlayback();
            _isSpeaking = false;
        }
    }

    /// <summary>
    /// Signal the current playback to stop
    /// </summary>
    private void CancelCurrentPlayback(bool resume = false, int fadeMs = FadeOutMs)
    {
        lock (_playbackLock)
        {
            try
            {
                _resumeCancelled = resume;
                _cancelFadeMs = fadeMs;
                _playbackCts?.Cancel();
            }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task ProcessSpeechQueue()
    {
        while (_cts != null && !_cts.Token.IsCancellationRequested)
        {
            SpeechRequest? request = null;
            long requestGeneration = 0;

            lock (_queueLock)
            {
                if (_speechQueue.Count > 0)
                {
                    var first = _speechQueue.Peek();
                    // A car alongside: only Max's calls (they also go through a held queue and the clip hold, being the clip's
                    // own words late); the urgent lines wait without their clock running.
                    if (_spotterHold && !first.Spotter)
                    {
                        foreach (var r in _speechQueue) if (r.Urgent) r.HeldSeconds += 0.1;
                    }
                    // Max's line waits only for a clip that is playing (HoldFor: his own prepared call, or Jack's cue word),
                    // not for the corner countdown or another coach
                    else if (DateTime.Now >= _holdUntil && (first.Spotter || !QueueHeld || first.Urgent))
                    {
                        request = _speechQueue.Dequeue();
                        requestGeneration = _speechGeneration;
                    }
                }
            }

            if (request != null)
            {
                double waited = (DateTime.Now - request.Queued).TotalSeconds - request.HeldSeconds;
                if (waited > request.MaxWait)
                {
                    OnDiagnostic?.Invoke(this, $"[TTS] dropped (waited {waited:F0} s): {request.Voice}: '{Shorten(request.Text)}'");
                    continue;
                }
                if (waited >= LateSeconds)
                    OnDiagnostic?.Invoke(this, $"[TTS] late: {request.Voice} waited {waited:F1} s: '{Shorten(request.Text)}'");

                // One cancellation for the whole line: an interrupt also stops the sentences that are still to come
                var playbackCts = BeginPlayback(requestGeneration, request.Urgent, request.Spotter, Rank(request.Voice));
                if (playbackCts == null) continue;

                // A pre-recorded line's Text is its file name; its words were shown when the coach said it.
                if (!request.Resumed && string.IsNullOrEmpty(request.PreRecordedPath)) OnSpeak?.Invoke(this, request.Text);

                try
                {
                    // Check if this is a pre-recorded audio file
                    if (!string.IsNullOrEmpty(request.PreRecordedPath) && File.Exists(request.PreRecordedPath))
                    {
                        System.Diagnostics.Debug.WriteLine($"[TTS] Playing pre-recorded: {Path.GetFileName(request.PreRecordedPath)}");
                        await PlayWavAsync(await File.ReadAllBytesAsync(request.PreRecordedPath), 1.0f, playbackCts.Token);
                    }
                    else
                    {
                        await SpeakInternal(request.Text, request.Voice, playbackCts.Token, request.SpeedMultiplier, requestGeneration,
                            request.Resumed ? ResumeFadeInMs : 0);
                    }
                }
                catch (Exception ex)
                {
                    OnDiagnostic?.Invoke(this, $"[TTS] Exception: {ex.Message}");
                }

                _isSpeaking = false;
                _speakingUrgent = false;
                _speakingSpotter = false;
                _lastSpeechEnd = DateTime.Now;

                // Small delay between messages; an urgent line waiting next goes almost at once, and so does the line a less
                // important one just faded out for (the fade was the pause)
                bool urgentNext;
                lock (_queueLock) urgentNext = _speechQueue.Count > 0 && _speechQueue.Peek().Urgent;
                bool madeWay = _cutForPriority;
                _cutForPriority = false;
                await Task.Delay(urgentNext || madeWay ? 100 : 500);
            }
            else
            {
                await Task.Delay(100);
            }
        }
    }

    private CancellationTokenSource? BeginPlayback(long generation, bool urgent, bool spotter, int rank)
    {
        lock (_queueLock)
        {
            // Stop can run after dequeue but before the line registers its cancellation source. A stopped generation
            // must never start afterward, and registration must be visible before Stop can cancel the current line.
            if (generation != _speechGeneration) return null;
            lock (_playbackLock)
            {
                _playbackCts?.Dispose();
                _playbackCts = new CancellationTokenSource();
                _isSpeaking = true;
                _speakingUrgent = urgent;
                _speakingSpotter = spotter;
                _speakingRank = rank;
                _cancelFadeMs = FadeOutMs;
                _lastSpeechStart = DateTime.Now;
                return _playbackCts;
            }
        }
    }

    /// <summary>
    /// Speak a line sentence by sentence: the next sentence is made while the one before it sounds (making takes about a
    /// quarter of the time it sounds), so a long line starts as soon as a short one.
    /// </summary>
    /// <param name="fadeInMs">The first sentence fades in over this (the rest of a line that made way for another coach).</param>
    private async Task SpeakInternal(string text, string voice, CancellationToken ct, float speedMultiplier = 1f, long? generation = null,
        int fadeInMs = 0)
    {
        if (!_speechAvailable)
        {
            System.Diagnostics.Debug.WriteLine($"[TTS] Would speak: '{text}' (speech not available)");
            OnDiagnostic?.Invoke(this, "[TTS] Speech not available — speech disabled");
            return;
        }

        // Get voice settings
        var settings = SettingsFor(voice, speedMultiplier);

        var parts = SplitSentences(text);
        var next = TakePrefetch(PrefetchKey(voice, settings, parts[0])) ?? RenderAsync(parts[0], voice, settings, ct);
        for (int i = 0; i < parts.Count; i++)
        {
            var wav = await next;
            if (i + 1 < parts.Count) next = RenderAsync(parts[i + 1], voice, settings, ct);
            else PrefetchNextLine();
            if (!ct.IsCancellationRequested && wav != null) await PlayWavAsync(wav, settings.Pitch, ct, i == 0 ? fadeInMs : 0);
            if (ct.IsCancellationRequested)
            {
                if (_resumeCancelled) Requeue(string.Join(" ", parts.Skip(i)), voice, speedMultiplier, generation);
                return;
            }
        }
        System.Diagnostics.Debug.WriteLine($"[TTS] Finished speaking: '{text}'");
    }

    // The first sentence of the next line, made while the last sentence of this one sounds: the heavier Piper voices
    // ("high", 8 October) otherwise added their making time to every gap between two lines.
    private string? _prefetchKey;
    private Task<byte[]?>? _prefetchTask;

    private string PrefetchKey(string voice, VoiceSettings settings, string sentence) =>
        $"{voice}|{ExternalKey(voice)}|{settings.ModelFile}|{settings.Speed}|{sentence}";

    private VoiceSettings SettingsFor(string voice, float speedMultiplier)
    {
        if (!Voices.TryGetValue(voice, out var saved)) saved = Voices[DefaultVoice];
        // A line owns its delivery: changing Fred's excitement must not alter the user's settings or the next line.
        return new VoiceSettings { ModelFile = saved.ModelFile, Speed = saved.Speed * speedMultiplier, Pitch = saved.Pitch };
    }

    private Task<byte[]?>? TakePrefetch(string key)
    {
        lock (_queueLock)
        {
            if (_prefetchKey != key) return null;
            var task = _prefetchTask;
            _prefetchKey = null;
            _prefetchTask = null;
            return task;
        }
    }

    private void PrefetchNextLine()
    {
        lock (_queueLock)
        {
            if (_speechQueue.Count == 0) return;
            var request = _speechQueue.Peek();
            if (!string.IsNullOrEmpty(request.PreRecordedPath)) return;
            var settings = SettingsFor(request.Voice, request.SpeedMultiplier);
            var parts = SplitSentences(request.Text);
            if (parts.Count == 0) return;
            string key = PrefetchKey(request.Voice, settings, parts[0]);
            if (key == _prefetchKey) return;
            _prefetchKey = key;
            _prefetchTask = RenderAsync(parts[0], request.Voice, settings, CancellationToken.None);
        }
    }

    /// <summary>The rest of an interrupted line, from the sentence that was cut, at the front of the queue.</summary>
    private void Requeue(string text, string voice, float speedMultiplier = 1f, long? generation = null)
    {
        lock (_queueLock)
        {
            // A delayed synthesis or playback can finish after Stop, even if an earlier interrupt asked it to resume.
            if (generation.HasValue && generation.Value != _speechGeneration) return;
            // After the line that cut in (urgent, or a more important coach), ahead of the others of its own coach rank
            Insert(new SpeechRequest
            {
                Text = text, Voice = voice, Resumed = true, MaxWait = WaitLimit(voice), SpeedMultiplier = speedMultiplier,
            }, MaxQueueSize + 1);
        }
        OnDiagnostic?.Invoke(this, $"[TTS] interrupted, said again after the cue: {voice}: '{Shorten(text)}'");
    }

    /// <summary>
    /// Sentences of a line, a short one ("P3.") kept with the next so it is not a clip of its own. "1.2" is not split:
    /// only an end mark followed by a space ends a sentence. Japanese writes no space between sentences: there 。！？ end one
    /// by themselves (not before a closing bracket: 「ボックス！」 stays whole).
    /// </summary>
    internal static List<string> SplitSentences(string text)
    {
        const int MinLength = 20;
        var result = new List<string>();
        string pending = "";
        foreach (var piece in Regex.Split(text.Trim(), @"(?<=[.!?…。！？])\s+|(?<=[。！？])(?![。！？」』）)\s])|(?<=[。！？][」』）)])(?=\S)"))
        {
            if (piece.Length == 0) continue;
            pending = pending.Length == 0 ? piece : pending + " " + piece;
            if (pending.Length >= MinLength)
            {
                result.Add(pending);
                pending = "";
            }
        }
        if (pending.Length > 0)
        {
            if (result.Count > 0) result[^1] += " " + pending;
            else result.Add(pending);
        }
        if (result.Count == 0) result.Add(text);
        return result;
    }

    /// <summary>
    /// The voice a coach actually speaks with: the chosen Piper voice when it can be used (copied over from an older
    /// version's folder when that is where it is), else the coach's Supertonic voice. Supertonic speaks every language, so
    /// a coach is never silent because of a missing voice.
    /// </summary>
    internal string ResolveVoice(string coach, VoiceSettings settings)
    {
        if (SpeechEngine.IsSupertonic(settings.ModelFile)) return settings.ModelFile;

        var path = string.IsNullOrEmpty(_voicesPath) ? "" : Path.Combine(_voicesPath, settings.ModelFile);
        if (path.Length > 0 && !File.Exists(path))
        {
            foreach (var legacy in _legacyVoicesPaths)
            {
                var old = Path.Combine(legacy, settings.ModelFile);
                if (!File.Exists(old) || !File.Exists(old + ".json")) continue;
                try
                {
                    File.Copy(old + ".json", path + ".json", overwrite: true);
                    File.Copy(old, path, overwrite: true);
                    OnDiagnostic?.Invoke(this, $"[TTS] Copied {settings.ModelFile} from {legacy}");
                }
                catch (Exception ex)
                {
                    OnDiagnostic?.Invoke(this, $"[TTS] Could not copy {settings.ModelFile} from {legacy}: {ex.Message}");
                }
                break;
            }
        }

        if (path.Length > 0 && File.Exists(path))
        {
            if (PiperVoiceConverter.EnsureConverted(path, out var error)) return path;
            OnDiagnostic?.Invoke(this, $"[TTS] Voice {settings.ModelFile} cannot be used ({error})");
        }

        var fallback = DefaultVoiceFor(coach);
        OnDiagnostic?.Invoke(this, $"[TTS] Model missing or unusable: {settings.ModelFile}, speaking with {fallback}");
        return fallback;
    }

    /// <summary>A WAV of the text in this coach's voice, or null when it could not be made.</summary>
    private async Task<byte[]?> RenderAsync(string text, string coach, VoiceSettings settings, CancellationToken ct)
    {
        if (ExternalVoice is { } external && external.Key(coach).Length > 0 && DateTime.Now >= _externalDownUntil)
        {
            var wav = await external.RenderWavAsync(text, coach, settings.Speed, ct);
            if (wav != null || ct.IsCancellationRequested) return wav;
            // Down or wrong: not a wait of seconds before every line
            _externalDownUntil = DateTime.Now.AddSeconds(ExternalRetrySeconds);
            OnDiagnostic?.Invoke(this, $"[TTS] Server voice ({external.GetType().Name.Replace("TtsService", "")}) gave no audio for {coach} ({external.LastError}): own voice for {ExternalRetrySeconds:F0} s");
        }
        if (_engine == null) return null;
        try
        {
            var voice = ResolveVoice(coach, settings);
            var audio = await _engine.SynthesizeAsync(text, voice, Language, settings.Speed, ct);
            if (audio == null)
            {
                OnDiagnostic?.Invoke(this, $"[TTS] No audio for {coach}: '{Shorten(text)}'");
                return null;
            }
            return audio.ToWav();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TTS] Error: {ex.Message}");
            OnDiagnostic?.Invoke(this, $"[TTS] Exception: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Play a WAV using NAudio WaveOutEvent in shared mode.
    ///
    /// Key design decisions:
    /// - Play from a MemoryStream: nothing to lock or clean up on disk.
    /// - WaveOutEvent uses a callback model that works on threadpool threads
    ///   (unlike WaveOut which needs a window handle or sync context).
    /// - We wait for PlaybackStopped event to know when audio is done.
    /// </summary>
    /// <summary>How long an interrupted line takes to fade out.</summary>
    private const int FadeOutMs = 60;

    private async Task PlayWavAsync(byte[] wavBytes, float pitch, CancellationToken ct, int fadeInMs = 0)
    {
        if (ct.IsCancellationRequested) return;
        try
        {
            var memStream = new MemoryStream(wavBytes);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Create reader from memory stream (no file lock)
            var reader = new WaveFileReader(memStream);
            var player = AudioDevices.CreateOutput(DeviceNumber,  // Configurable output device
                desiredLatency: 200,            // 200ms buffer — more stable than default 300ms
                numberOfBuffers: 3);            // Triple buffering for smooth playback

            System.Diagnostics.Debug.WriteLine($"[TTS] Playing WAV: {wavBytes.Length} bytes, {reader.WaveFormat.SampleRate}Hz, {reader.WaveFormat.Channels}ch, duration={reader.TotalTime.TotalSeconds:F2}s, pitch={pitch:F2}");
            OnDiagnostic?.Invoke(this, $"[TTS] Playing {reader.TotalTime.TotalSeconds:F1}s audio ({wavBytes.Length}B, pitch={pitch:F2})");

            // Build audio pipeline: apply pitch shift if not default, and a fader so an interrupt fades out instead of
            // stopping dead (16-bit out, as before)
            ISampleProvider samples = reader.ToSampleProvider();
            if (Math.Abs(pitch - 1.0f) > 0.01f)
            {
                // Use smaller FFT size (1024) to avoid echo/phasing artifacts on speech audio
                // Default 4096 causes audible echo with short speech segments
                samples = new NAudio.Wave.SampleProviders.SmbPitchShiftingSampleProvider(samples, 1024, 4L, pitch);
            }
            var fader = new NAudio.Wave.SampleProviders.FadeInOutSampleProvider(VoiceOutput.Boost(samples, Volume), fadeInMs > 0);
            if (fadeInMs > 0) fader.BeginFadeIn(fadeInMs);
            IWaveProvider audioSource = fader.ToWaveProvider16();

            player.PlaybackStopped += (s, e) =>
            {
                if (e.Exception != null)
                {
                    System.Diagnostics.Debug.WriteLine($"[TTS] Playback error: {e.Exception.Message}");
                    OnDiagnostic?.Invoke(this, $"[TTS] Playback error: {e.Exception.Message}");
                }

                // Dispose in correct order: player first, then reader/stream
                try { player.Dispose(); } catch { }
                try { reader.Dispose(); } catch { }
                try { memStream.Dispose(); } catch { }

                tcs.TrySetResult(e.Exception == null);
            };

            // Initialize and play
            player.Init(audioSource);
            VoiceOutput.ResetMixer(player);
            if (ct.IsCancellationRequested)
            {
                player.Dispose(); reader.Dispose(); memStream.Dispose();
                return;
            }
            player.Play();

            // Wait for playback to complete, cancellation, or safety timeout
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                ct,
                new CancellationTokenSource(30000).Token);

            try
            {
                await tcs.Task.WaitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine("[TTS] Playback cancelled/timeout");
                try
                {
                    int fade = _cancelFadeMs;
                    fader.BeginFadeOut(fade);
                    await Task.Delay(fade + 20);
                    player.Stop(); // This triggers PlaybackStopped which does cleanup
                }
                catch { }

                // Wait briefly for the PlaybackStopped handler to fire
                try { await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch { }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TTS] PlayWav error: {ex.Message}");
            OnDiagnostic?.Invoke(this, $"[TTS] PlayWav exception: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _speechTask?.Wait(2000); } catch { }
        try { _warmUp?.Wait(3000); } catch { }
        CancelCurrentPlayback();
        _cts?.Dispose();
        lock (_playbackLock)
        {
            _playbackCts?.Dispose();
        }
        _engine?.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>A voice outside the app (CustomApiTtsService): makes a coach's line as a WAV, or null when it cannot.</summary>
public interface IExternalVoice
{
    /// <summary>What the coach sounds like with it, for the caches ("" = not this coach: his voice in the app).</summary>
    string Key(string coach);

    Task<byte[]?> RenderWavAsync(string text, string coach, float speed, CancellationToken ct);

    /// <summary>Why the last line gave no audio, for the log.</summary>
    string LastError { get; }
}

public class VoiceSettings
{
    /// <summary>"supertonic:M1", or a Piper voice file ("nl_BE-nathalie-medium.onnx").</summary>
    public string ModelFile { get; set; } = "";
    public float Speed { get; set; } = 1.0f;
    public float Pitch { get; set; } = 1.0f;
}

internal class SpeechRequest
{
    public string Text { get; set; } = "";
    public string Voice { get; set; } = "";
    /// <summary>Delivery chosen from this line's event, preserved when the line resumes after an interruption.</summary>
    public float SpeedMultiplier { get; init; } = 1f;
    /// <summary>When it was handed over, to see how long it waited behind other speech.</summary>
    public DateTime Queued { get; } = DateTime.Now;
    /// <summary>
    /// If set, play this pre-recorded audio file directly instead of synthesizing.
    /// </summary>
    public string? PreRecordedPath { get; set; }
    /// <summary>The rest of a line that was interrupted: its text was shown when it first sounded.</summary>
    public bool Resumed { get; init; }
    /// <summary>A flag or the player's own incident: first in line, not cut off.</summary>
    public bool Urgent { get; init; }
    /// <summary>Max spotting: before the urgent lines, through every hold.</summary>
    public bool Spotter { get; init; }
    /// <summary>Seconds it waited while a car was alongside (TtsService.SpotterHold): not counted as waiting.</summary>
    public double HeldSeconds { get; set; }
    /// <summary>Seconds it may wait before it is dropped as old news.</summary>
    public double MaxWait { get; init; } = 25.0;
}
