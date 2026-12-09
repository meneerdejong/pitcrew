using System.Diagnostics;
using NAudio.Wave;
using SherpaOnnx;

namespace PitCrewSharp.Services;

/// <summary>
/// "Hey Jack", "hey Carlo", "hey Fred" instead of the note button (24 October 2026, the owner: "so we don't have to push a
/// button"). The microphone is listened to here, on this PC only: a keyword spotter (sherpa-onnx, the small GigaSpeech
/// zipformer, English, 3.3M parameters) hears the three phrases, and nothing is recorded, kept or sent until it does.
///
/// After a wake word the note starts as if the button went down (VoiceNoteService.BeginFromWakeWord), fed from this same
/// microphone stream with the two seconds before it, so "hey Carlo, how much fuel" in one breath keeps all its words. Silero
/// VAD (which hears everything, so it knows whether the driver is still talking at the wake word) ends it when the driver
/// stops talking, after the longest question, or three seconds after a wake word with nothing more said. The coach named goes
/// with the note (VoiceNoteContext.WokenBy): "how much fuel?" after "hey Fred" is Fred's.
///
/// While a coach speaks (and a moment after) the spotter does not listen: the coaches' own voices through speakers ("Carlo"
/// in Fred's commentary) must not wake anyone. Local fixtures use Voices\wake-word. Upstream identifies the keyword model
/// as Apache-2.0; the VAD is the k2-fsa Silero export. See PitCrew.Linux/Licenses/README.md.
/// </summary>
public sealed class WakeWordService : IDisposable
{
    public const string FolderName = "wake-word";
    private const int Rate = 16000;
    private static readonly WaveFormat Format = new(Rate, 16, 1);

    /// <summary>
    /// The phrases in the model's word pieces, each with its coach after the @. "Hey" or "he" (the Dutch "hé", a quick "hey")
    /// and the name wake anywhere. The name alone, or after "a" (how the spotter often hears a "hey"), only at the start of what
    /// the driver says ("-start", checked with the voice detector): the owner's own notes mostly began "Carlo, ..." (the button
    /// habit), and the spotter heard his Dutch "Carlo" well, while a name in the middle ("Carlo says the tyres are fine", "Jack
    /// will like that") must not wake anyone (tools/talkback-sim --wake, 24 October 2026). More forms of "Fred" (▁F R ED, the
    /// Dutch "Fret", "hefred") woke no more test sentences and woke more often on coach lines: left out. The model's bpe.model is a
    /// SentencePiece unigram model; these are split the way its own example keywords are (Voices\wake-word\README.md).
    /// </summary>
    public const string DefaultKeywords =
        "▁HE Y ▁JA CK @Jack\n▁HE ▁JA CK @Jack\n▁A ▁JA CK @Jack-start\n▁JA CK @Jack-start\n▁HE Y ▁C AR LO @Carlo\n▁HE ▁C AR LO @Carlo\n▁A ▁C AR LO @Carlo-start\n▁C AR LO @Carlo-start\n▁HE Y ▁F RE D @Fred\n▁HE ▁F RE D @Fred\n▁A ▁F RE D @Fred-start\n▁F RE D @Fred-start";

    /// <summary>The phrases listened for (set before <see cref="Load"/>; tools/talkback-sim tries others).</summary>
    public string Keywords { get; set; } = DefaultKeywords;

    /// <summary>
    /// The keywords file the spotter reads besides <see cref="Keywords"/> (null: the model folder's). It must hold the same
    /// phrases: with phrases of the driver's own, the app writes one of its own (WriteKeywordsFile), as the model folder in
    /// Program Files can't be written and its "hey Jack" would still wake.
    /// </summary>
    public string? KeywordsFile { get; set; }

    /// <summary>The default phrases of one coach (Jack, Carlo, Fred).</summary>
    public static IEnumerable<string> DefaultKeywordsOf(string coach) =>
        DefaultKeywords.Split('\n').Where(l => l.EndsWith("@" + coach) || l.EndsWith("@" + coach + "-start"));

    /// <summary>
    /// The keywords for these coaches' phrases: a coach without one of their own (null or empty) keeps the default ones. Null
    /// when a phrase can't be written in the model's word pieces (<paramref name="unusable"/> says which coach).
    /// </summary>
    public static string? BuildKeywords(IReadOnlyDictionary<string, string?> phrases, string folder, out string? unusable)
    {
        unusable = null;
        HashSet<string>? pieces = null;
        var lines = new List<string>();
        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
        {
            var phrase = phrases.GetValueOrDefault(coach);
            if (string.IsNullOrWhiteSpace(phrase)) { lines.AddRange(DefaultKeywordsOf(coach)); continue; }
            pieces ??= Pieces(folder);
            var keyword = ToPieces(phrase, pieces);
            if (keyword == null) { unusable = coach; return null; }
            lines.Add($"{keyword} @{coach}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>The model's word pieces (tokens.txt: "piece id" per line).</summary>
    public static HashSet<string> Pieces(string folder)
    {
        var set = new HashSet<string>();
        var file = Path.Combine(folder, "tokens.txt");
        if (!System.IO.File.Exists(file)) return set;
        foreach (var line in System.IO.File.ReadAllLines(file, System.Text.Encoding.UTF8))
        {
            int space = line.LastIndexOf(' ');
            if (space > 0) set.Add(line[..space]);
        }
        return set;
    }

    /// <summary>
    /// A phrase in the model's word pieces, as few as can spell each word ("radio Carlo" → "▁RA DI O ▁C AR LO"), or null when a
    /// word can't be spelled with them (the model is English: letters A to Z and the apostrophe). Accents go ("hé" is "HE").
    /// The model's own bpe.model would split some words differently; the spotter still hears these, as its example
    /// keywords show (Voices\wake-word\README.md).
    /// </summary>
    public static string? ToPieces(string phrase, IReadOnlySet<string> pieces)
    {
        var plain = new System.Text.StringBuilder();
        foreach (char c in phrase.Normalize(System.Text.NormalizationForm.FormD))
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                plain.Append(c);
        var words = plain.ToString().ToUpperInvariant()
            .Split(new[] { ' ', ',', '.', '!', '?', '-', ';', ':' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || pieces.Count == 0) return null;
        var result = new List<string>();
        foreach (var word in words)
        {
            if (word.Any(c => c is not (>= 'A' and <= 'Z') and not '\'')) return null;
            // Fewest pieces: the first starts the word (▁...), the others go on with it. Or the bare ▁ and then pieces that
            // go on ("YO" has no ▁YO or ▁Y: "▁ Y O"); the model has every letter on its own, so any word of A to Z works.
            var split = Spell(word, pieces, bare: false);
            var alone = pieces.Contains("▁") ? Spell(word, pieces, bare: true) : null;
            if (alone != null && (split == null || alone.Count + 1 < split.Count)) split = new List<string> { "▁" }.Concat(alone).ToList();
            if (split == null) return null;
            result.AddRange(split);
        }
        return string.Join(' ', result);
    }

    /// <summary>A word in the fewest pieces; the first one with ▁ unless <paramref name="bare"/> (then ▁ goes before them).</summary>
    private static List<string>? Spell(string word, IReadOnlySet<string> pieces, bool bare)
    {
        int n = word.Length;
        var best = new int[n + 1];
        var from = new int[n + 1];
        Array.Fill(best, int.MaxValue);
        best[0] = 0;
        string Piece(int start, int end) => (start == 0 && !bare ? "▁" : "") + word[start..end];
        for (int end = 1; end <= n; end++)
            for (int start = 0; start < end; start++)
            {
                if (best[start] == int.MaxValue || !pieces.Contains(Piece(start, end)) || best[start] + 1 >= best[end]) continue;
                best[end] = best[start] + 1;
                from[end] = start;
            }
        if (best[n] == int.MaxValue) return null;
        var split = new List<string>();
        for (int end = n; end > 0; end = from[end]) split.Add(Piece(from[end], end));
        split.Reverse();
        return split;
    }

    /// <summary>The keywords into a file of the app's own for the spotter (UTF-8, the pieces' ▁ only survives in it).</summary>
    public static void WriteKeywordsFile(string path, string keywords)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, keywords.Replace("\n", Environment.NewLine) + Environment.NewLine, new System.Text.UTF8Encoding(false));
    }

    /// <summary>How sure the spotter must be (sherpa-onnx's keywords threshold, 0..1). Tuned with tools/talkback-sim --wake.</summary>
    public float Threshold { get; set; } = 0.25f;

    /// <summary>How much the keyword paths are favoured over other speech (sherpa-onnx's keywords score).</summary>
    public float Score { get; set; } = 1.0f;

    /// <summary>How many paths the spotter follows at once (sherpa-onnx's max active paths). 8, not 4: 36 of 40 test sentences
    /// woke the right coach against 33, with no more false wakes (tools/talkback-sim --wake, 24 October 2026).</summary>
    public int MaxActivePaths { get; set; } = 8;

    /// <summary>
    /// The sound before the wake word that goes into the note. The spotter hears a phrase a moment after it was said, and a
    /// short question said in the same breath can be over by then ("hey Jack, where am I losing time?"): it is in here.
    /// </summary>
    private const double PreRollSeconds = 2.0;
    /// <summary>The note ends this long after the driver stopped talking.</summary>
    private const double EndSilenceSeconds = 0.8;
    /// <summary>
    /// The driver was quiet when the wake word was heard and says nothing for this long: the note ends with what it has. Not
    /// thrown away: the question may be in the second before (the test lost them that way, 24 October 2026).
    /// </summary>
    private const double NothingSaidSeconds = 3.0;
    /// <summary>After a coach's line the spotter waits this long before it listens again (the room's echo, a queued line).</summary>
    private const double AfterCoachSeconds = 0.5;
    /// <summary>A "-start" phrase (the bare name) wakes only when the driver started talking at most this long before it was heard.</summary>
    private const double StartWindowSeconds = 1.5;

    private readonly VoiceNoteService _notes;
    private readonly string _folder;
    private readonly object _lock = new();
    private KeywordSpotter? _spotter;
    private OnlineStream? _stream;
    private VoiceActivityDetector? _vad;
    private IWaveIn? _waveIn;
    private readonly byte[] _preRoll = new byte[(int)(Rate * 2 * PreRollSeconds)];
    private int _preRollAt;
    private bool _preRollFull;
    private string? _woken;
    private long _wokenAt, _lastSpeechAt;
    private bool _spoke;
    private bool _talking;
    private long _talkingSince;
    private bool _coachWasTalking;
    private bool _failed;
    private long _startGeneration;

    /// <summary>A coach is talking now, and how long ago the last line ended (TtsService.IsSpeaking, SecondsSinceSpeechEnded).</summary>
    public Func<(bool Talking, double SecondsSinceEnd)>? CoachSpeech { get; set; }

    /// <summary>The microphone by name (found again when Windows renumbers them), and its number: the note button's.</summary>
    public string? InputDeviceName { get; set; }
    public int InputDevice { get; set; } = -1;

    public event Action<string>? OnDiagnostic;

    /// <summary>A wake word was heard and a note started for this coach.</summary>
    public event Action<string>? OnWoken;

    public WakeWordService(VoiceNoteService notes, string folder)
    {
        _notes = notes;
        _folder = folder;
    }

    public bool IsListening { get { lock (_lock) return _waveIn != null; } }

    /// <summary>The model files are in <paramref name="folder"/> (Voices\wake-word).</summary>
    public static bool IsInstalled(string folder) =>
        File(folder, "encoder*.onnx") != null && File(folder, "decoder*.onnx") != null && File(folder, "joiner*.onnx") != null
        && System.IO.File.Exists(Path.Combine(folder, "tokens.txt")) && System.IO.File.Exists(Path.Combine(folder, "silero_vad.onnx"))
        && System.IO.File.Exists(Path.Combine(folder, "keywords.txt"));

    /// <summary>A model file, int8 first.</summary>
    private static string? File(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder)
                ? Directory.GetFiles(folder, pattern).OrderBy(f => f.Contains("int8") ? 0 : 1).FirstOrDefault()
                : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>The spotter and the voice detector, from the model files (also for tools/talkback-sim, without a microphone).</summary>
    public void Load()
    {
        lock (_lock)
        {
            if (_spotter != null) return;
            var sw = Stopwatch.StartNew();
            var config = new KeywordSpotterConfig();
            config.FeatConfig.SampleRate = Rate;
            config.FeatConfig.FeatureDim = 80;
            config.ModelConfig.Transducer.Encoder = File(_folder, "encoder*.onnx")!;
            config.ModelConfig.Transducer.Decoder = File(_folder, "decoder*.onnx")!;
            config.ModelConfig.Transducer.Joiner = File(_folder, "joiner*.onnx")!;
            config.ModelConfig.Tokens = Path.Combine(_folder, "tokens.txt");
            config.ModelConfig.NumThreads = 1;
            config.ModelConfig.Provider = "cpu";
            config.MaxActivePaths = MaxActivePaths;
            config.NumTrailingBlanks = 1;
            config.KeywordsScore = Score;
            config.KeywordsThreshold = Threshold;
            // The config's text goes to the native side in the Windows code page: the pieces (▁) only survive in a UTF-8 file,
            // or in CreateStream's own keywords (sent as UTF-8), which are the ones used
            config.KeywordsFile = KeywordsFile ?? Path.Combine(_folder, "keywords.txt");
            _spotter = new KeywordSpotter(config);
            // The stream listens for its own phrases and the file's together (the file's label wins where both have the same
            // pieces): the file must hold the same phrases, or a phrase taken out here would still wake
            var inFile = System.IO.File.ReadAllLines(config.KeywordsFile).Select(l => l.Trim()).Where(l => l.Length > 0);
            if (!inFile.ToHashSet().SetEquals(Keywords.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)))
                Log("keywords.txt does not hold the same phrases as WakeWordService.Keywords");
            _stream = _spotter.CreateStream(Keywords);

            var vad = new VadModelConfig();
            vad.SileroVad.Model = Path.Combine(_folder, "silero_vad.onnx");
            vad.SileroVad.Threshold = 0.5f;
            vad.SileroVad.MinSilenceDuration = 0.25f;
            vad.SileroVad.MinSpeechDuration = 0.15f;
            vad.SileroVad.WindowSize = 512;
            vad.SileroVad.MaxSpeechDuration = 20f;
            vad.SampleRate = Rate;
            vad.NumThreads = 1;
            vad.Provider = "cpu";
            _vad = new VoiceActivityDetector(vad, 30f);
            Log($"loaded in {sw.ElapsedMilliseconds} ms (threshold {Threshold}, score {Score})");
        }
    }

    /// <summary>Starts listening on the microphone. False (and a line in the log) when the model or the microphone is missing.</summary>
    public bool Start(CancellationToken cancellationToken = default)
    {
        var generation = Interlocked.Read(ref _startGeneration);
        if (cancellationToken.IsCancellationRequested) return false;
        if (!IsInstalled(_folder))
        {
            Log($"no model in {_folder}");
            return false;
        }
        try
        {
            Load();
            lock (_lock)
            {
                if (cancellationToken.IsCancellationRequested || generation != Interlocked.Read(ref _startGeneration)) return false;
                if (_waveIn != null) return true;
                int device = AudioCaptureService.FindInputDevice(InputDeviceName, InputDevice);
                if (device < 0 && OperatingSystem.IsWindows()) device = 0;
                _waveIn = AudioDevices.CreateInput(device, Format, bufferMilliseconds: 50);
                _waveIn.DataAvailable += OnData;
                _waveIn.StartRecording();
                _failed = false;
                Log($"listening on {(device < 0 ? Localization.L.Get("ui.linux.default_device") : AudioDevices.InputName(device))}");
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"cannot listen: {ex.Message}");
            Stop();
            return false;
        }
    }

    /// <summary>Stops listening (a note it started is ended first).</summary>
    public void Stop()
    {
        Interlocked.Increment(ref _startGeneration);
        string? woken;
        lock (_lock)
        {
            woken = _woken;
            _woken = null;
            var waveIn = _waveIn;
            _waveIn = null;
            if (waveIn != null)
            {
                waveIn.DataAvailable -= OnData;
                try { waveIn.StopRecording(); } catch { }
                try { waveIn.Dispose(); } catch { }
                Log("stopped");
            }
        }
        if (woken != null) _notes.Finish();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        try
        {
            Hear(e.Buffer, e.BytesRecorded, Stopwatch.GetTimestamp());
        }
        catch (Exception ex)
        {
            // Not again every 50 ms: the listener stops (a model the runtime cannot run, 24 October 2026)
            if (_failed) return;
            _failed = true;
            Log($"failed, stopped listening: {ex.Message}");
            Task.Run(Stop);
            OnFailed?.Invoke(ex.Message);
        }
    }

    /// <summary>Listening failed and stopped (the app shows it under the switch).</summary>
    public event Action<string>? OnFailed;

    /// <summary>
    /// A piece of the microphone's sound (16 kHz mono 16-bit) at <paramref name="now"/> (Stopwatch ticks): listened to for a
    /// wake word, or, after one, fed to the note until the driver stops talking. Public for tools/talkback-sim, which plays
    /// recordings through it.
    /// </summary>
    public void Hear(byte[] buffer, int count, long now)
    {
        Action? after = null;
        lock (_lock)
        {
            if (_spotter == null || _stream == null || _vad == null) return;
            var samples = new float[count / 2];
            for (int i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;

            // The voice detector hears everything: at a wake word it knows whether the driver is still talking
            _vad.AcceptWaveform(samples);
            bool speech = _vad.IsSpeechDetected();
            while (!_vad.IsEmpty()) _vad.Pop();
            if (speech && !_talking) _talkingSince = now;
            _talking = speech;

            if (_woken != null)
            {
                after = AfterWake(buffer, count, speech, now);
            }
            else if (CoachSpeech?.Invoke() is { } coach && (coach.Talking || coach.SecondsSinceEnd < AfterCoachSeconds))
            {
                _coachWasTalking = true;
            }
            else
            {
                if (_coachWasTalking)
                {
                    // Nothing of the coach's line stays in the spotter
                    _spotter.Reset(_stream);
                    _coachWasTalking = false;
                }
                _stream.AcceptWaveform(Rate, samples);
                while (_spotter.IsReady(_stream))
                {
                    _spotter.Decode(_stream);
                    var keyword = _spotter.GetResult(_stream).Keyword;
                    if (keyword.Length == 0) continue;
                    _spotter.Reset(_stream);
                    // The bare name only at the start of what the driver says, not in the middle of a remark
                    if (keyword.EndsWith("-start") && Stopwatch.GetElapsedTime(_talkingSince, now).TotalSeconds > StartWindowSeconds)
                    {
                        Log($"{keyword[..^"-start".Length]} named in the middle of a sentence: not woken");
                        break;
                    }
                    after = Wake(keyword.Split('-')[0], speech, now);
                    break;
                }
            }
            KeepForPreRoll(buffer, count);
        }
        after?.Invoke();
    }

    /// <summary>Call inside the lock. What to do once the lock is let go.</summary>
    private Action Wake(string coach, bool talking, long now)
    {
        var preRoll = PreRoll();
        _woken = coach;
        _wokenAt = now;
        // Still talking: the question runs on from the wake word, and the note ends when it stops. Quiet: the question comes
        // after a pause ("hey Carlo." ... "when do I box?")
        _spoke = talking;
        _lastSpeechAt = now;
        Log($"hey {coach}{(talking ? ", still talking" : "")}");
        return () =>
        {
            if (_notes.BeginFromWakeWord(coach, preRoll))
            {
                OnWoken?.Invoke(coach);
                return;
            }
            lock (_lock) _woken = null;   // a note was running already (the button)
            Log("a note was already being made");
        };
    }

    /// <summary>Call inside the lock. The sound into the note; the end of the note when the driver stopped talking.</summary>
    private Action? AfterWake(byte[] buffer, int count, bool speech, long now)
    {
        _notes.Feed(buffer, count);
        double since = Stopwatch.GetElapsedTime(_wokenAt, now).TotalSeconds;
        // A coach talking (his voice leaking into the microphone, or the game's commentary) is not the driver going on: the
        // note ran to its longest that way (24 October 2026)
        if (speech && CoachSpeech?.Invoke() is { Talking: true }) speech = false;
        if (speech)
        {
            _spoke = true;
            _lastSpeechAt = now;
        }
        if (_spoke && !speech && Stopwatch.GetElapsedTime(_lastSpeechAt, now).TotalSeconds > EndSilenceSeconds
            || !_spoke && since > NothingSaidSeconds
            || since > VoiceNoteService.AskMaxLength.TotalSeconds)
        {
            Done();
            return _notes.Finish;
        }
        return null;
    }

    /// <summary>Call inside the lock: listening for a wake word again.</summary>
    private void Done()
    {
        _woken = null;
        _spotter!.Reset(_stream!);
    }

    /// <summary>Call inside the lock.</summary>
    private void KeepForPreRoll(byte[] buffer, int count)
    {
        for (int i = 0; i < count; i++)
        {
            _preRoll[_preRollAt++] = buffer[i];
            if (_preRollAt == _preRoll.Length) { _preRollAt = 0; _preRollFull = true; }
        }
    }

    /// <summary>Call inside the lock. The last <see cref="PreRollSeconds"/>, oldest first.</summary>
    private byte[] PreRoll()
    {
        if (!_preRollFull) return _preRoll[.._preRollAt];
        var copy = new byte[_preRoll.Length];
        Array.Copy(_preRoll, _preRollAt, copy, 0, _preRoll.Length - _preRollAt);
        Array.Copy(_preRoll, 0, copy, _preRoll.Length - _preRollAt, _preRollAt);
        return copy;
    }

    private void Log(string text)
    {
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] WakeWord: {text}{Environment.NewLine}");
        OnDiagnostic?.Invoke(text);
    }

    public void Dispose()
    {
        Stop();
        lock (_lock)
        {
            _stream?.Dispose();
            _stream = null;
            _spotter?.Dispose();
            _spotter = null;
            _vad?.Dispose();
            _vad = null;
        }
    }
}
