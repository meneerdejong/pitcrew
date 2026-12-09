using System.Diagnostics;
using SherpaOnnx;

namespace PitCrewSharp.Services;

/// <summary>A spoken line: mono samples (-1..1) at their own rate.</summary>
public sealed record SpeechAudio(float[] Samples, int SampleRate)
{
    public double Seconds => Samples.Length / (double)SampleRate;

    /// <summary>16-bit PCM WAV, what NAudio's WaveFileReader and the cue player read.</summary>
    public byte[] ToWav()
    {
        using var ms = new MemoryStream(44 + Samples.Length * 2);
        using var w = new BinaryWriter(ms);
        int dataBytes = Samples.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(SampleRate); w.Write(SampleRate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(dataBytes);
        foreach (var s in Samples)
            w.Write((short)Math.Round(Math.Clamp(s, -1f, 1f) * short.MaxValue));
        w.Flush();
        return ms.ToArray();
    }
}

/// <summary>
/// The voices, inside the app: sherpa-onnx (k2-fsa, Apache 2.0) running Supertonic 3 (Supertone) for every language, and
/// Piper voices next to it for whoever picks one.
///
/// It replaces piper.exe, which was started for every line and loaded its 60 MB model each time: 0.45-0.58 s before a
/// line could sound, of which 0.06-0.16 s was the speech itself (measured 2026-10-01, i5-12400F). It also could not load
/// the newer Piper voices (Italian Serena, the Korean voice) and covered a language only with a 63 MB download per voice.
/// Supertonic is one 139 MB model for 31 languages with ten voices.
///
/// One line is made at a time, on one thread: the models are not meant for parallel calls, and more threads made a line
/// only 1.5x faster for 4-10x the CPU time (onnxruntime's worker threads spin) on a PC that is also running a game.
///
/// Next to a game it costs a lot (measured 23 October 2026, i5-12400F, today's coach lines): every loaded voice holds about
/// 220 MB, a Piper "high" voice as much as a medium one or Supertonic; a line takes 1.9 s of a core with a Piper "high"
/// voice, 0.9 s with Supertonic, 0.34 s with a Piper medium voice. With five coaches on five Piper voices PitCrew stood at
/// 1.2 GB and lines came up to 74 s late in Le Mans Ultimate. So a model nobody spoke with for <see cref="IdleRelease"/>
/// is let go (Supertonic stays unused when every coach has a Piper voice, it is only the fallback), and lines are made
/// at below-normal priority: when the game needs the core, the game gets it.
/// </summary>
public sealed class SpeechEngine : IDisposable
{
    public const string SupertonicPrefix = "supertonic:";

    /// <summary>
    /// Supertonic's voices in the order of voice.bin (sherpa-onnx builds it from the style files sorted by name), so the
    /// index is the speaker id. Checked by pitch: 0-4 at 165-195 Hz, 5-9 at 88-125 Hz.
    /// </summary>
    public static readonly string[] SupertonicVoiceNames = { "F1", "F2", "F3", "F4", "F5", "M1", "M2", "M3", "M4", "M5" };

    /// <summary>The languages Supertonic 3 reads (its model card).</summary>
    public static readonly HashSet<string> SupertonicLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "ko", "ja", "ar", "bg", "cs", "da", "de", "el", "es", "et", "fi", "fr", "hi", "hr", "hu", "id", "it",
        "lt", "lv", "nl", "pl", "pt", "ro", "ru", "sk", "sl", "sv", "tr", "uk", "vi"
    };

    /// <summary>
    /// Flow-matching steps per line. Each step costs about the same; at 4 a one-sentence line takes 0.4-0.8 s on one core
    /// of an i5-12400F (2: 0.23-0.46 s, 8: 0.8-1.5 s). A Supertonic → Whisper round trip in 8 languages: 2 steps garbled
    /// most lines, 3 still some (Korean worst), 4 was as clear as 5.
    /// </summary>
    public const int SupertonicSteps = 4;

    /// <summary>
    /// The noise Supertonic starts every line from. Without a seed it is new each time: the same sentence came out five ways,
    /// 2.6 dB apart, and the sentences of one line (made one by one) sounded like slightly different speakers, "the voice
    /// changes mid-sentence" (2 October 2026). Any fixed value does; this one is not special.
    /// </summary>
    public const int SupertonicSeed = 1234;

    /// <summary>
    /// The loudness every line is brought to: the speech in it (pauses left out) at this RMS, in dBFS. Supertonic's own level
    /// varied 4 dB between the coaches (Carlo -24, Ed -20) and 2.5 dB between the sentences of one line, and one of Jack's
    /// sentences peaked at +2.2 dBFS, past what a WAV holds: it clipped. Piper voices are brought to the same level.
    /// </summary>
    public const float TargetLoudnessDb = -21f;

    /// <summary>Piper models kept loaded (about 220 MB each in memory); the least recently used one goes when a fourth is needed.</summary>
    private const int MaxPiperModels = 3;

    /// <summary>A model unused this long is let go; the next line in that voice loads it again (0.8-1.4 s).</summary>
    public TimeSpan IdleRelease { get; set; } = TimeSpan.FromMinutes(5);

    private static readonly string[] SupertonicFiles =
    {
        "duration_predictor.int8.onnx", "text_encoder.int8.onnx", "vector_estimator.int8.onnx", "vocoder.int8.onnx",
        "tts.json", "unicode_indexer.bin", "voice.bin"
    };

    private readonly string _supertonicDir;
    private readonly string _espeakDir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private OfflineTts? _supertonic;
    private readonly Dictionary<string, OfflineTts> _piper = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _piperUse = new();
    private readonly Dictionary<string, long> _piperUsedAt = new(StringComparer.OrdinalIgnoreCase);
    private long _supertonicUsedAt;
    private readonly Timer _idleTimer;
    private bool _disposed;

    public event Action<string>? OnDiagnostic;

    /// <param name="supertonicDir">The folder with the Supertonic 3 files (int8, as sherpa-onnx publishes them).</param>
    /// <param name="espeakDir">sherpa-onnx's espeak-ng-data, for Piper voices.</param>
    public SpeechEngine(string supertonicDir, string espeakDir)
    {
        _supertonicDir = supertonicDir;
        _espeakDir = espeakDir;
        _idleTimer = new Timer(_ => ReleaseIdleModels(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public static bool HasSupertonic(string dir) =>
        Directory.Exists(dir) && SupertonicFiles.All(f => File.Exists(Path.Combine(dir, f)));

    public bool SupertonicPresent => HasSupertonic(_supertonicDir);

    public bool EspeakPresent => File.Exists(Path.Combine(_espeakDir, "phontab"));

    public static bool IsSupertonic(string voice) =>
        voice.StartsWith(SupertonicPrefix, StringComparison.OrdinalIgnoreCase);

    public static string SupertonicVoice(string name) => SupertonicPrefix + name;

    /// <summary>The speaker id of "supertonic:M1" (5), or -1 for anything else.</summary>
    public static int SupertonicSpeaker(string voice) =>
        IsSupertonic(voice) ? Array.IndexOf(SupertonicVoiceNames, voice[SupertonicPrefix.Length..].ToUpperInvariant()) : -1;

    /// <summary>Load Supertonic now (0.7-0.8 s) instead of at the first line.</summary>
    public async Task<bool> LoadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return await Task.Run(() => BelowNormal(() =>
            {
                _supertonicUsedAt = Environment.TickCount64;
                return (_supertonic ??= LoadSupertonic()) != null;
            }));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Run on a pool thread lowered to below normal for the time of the work. One thread (NumThreads 1) means onnxruntime
    /// computes on this very thread, so the whole line yields to the game when the cores are busy.
    /// </summary>
    private static T BelowNormal<T>(Func<T> work)
    {
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        thread.Priority = ThreadPriority.BelowNormal;
        try
        {
            return work();
        }
        finally
        {
            thread.Priority = priority;
        }
    }

    /// <summary>Every 30 s: let go of the models nobody spoke with for <see cref="IdleRelease"/>. Skipped while a line is made.</summary>
    private void ReleaseIdleModels()
    {
        if (_disposed || !_gate.Wait(0)) return;
        try
        {
            long now = Environment.TickCount64, idle = (long)IdleRelease.TotalMilliseconds;
            if (_supertonic != null && now - _supertonicUsedAt > idle)
            {
                _supertonic.Dispose();
                _supertonic = null;
                OnDiagnostic?.Invoke($"[TTS] Released Supertonic, unused for {IdleRelease.TotalSeconds:0} s");
            }
            foreach (var path in _piperUse.Where(p => now - _piperUsedAt.GetValueOrDefault(p) > idle).ToList())
            {
                _piperUse.Remove(path);
                _piperUsedAt.Remove(path);
                if (_piper.Remove(path, out var old)) old.Dispose();
                OnDiagnostic?.Invoke($"[TTS] Released Piper voice {Path.GetFileName(path)}, unused for {IdleRelease.TotalSeconds:0} s");
            }
        }
        catch (Exception ex)
        {
            OnDiagnostic?.Invoke($"[TTS] Releasing idle voices failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Speak a line into samples, silence at both ends cut off. <paramref name="voice"/> is "supertonic:M1" or the full path
    /// of a converted Piper model; <paramref name="language"/> ("nl") tells Supertonic how to read the text. Null when it
    /// could not be made (the reason goes to <see cref="OnDiagnostic"/>).
    /// </summary>
    public async Task<SpeechAudio?> SynthesizeAsync(string text, string voice, string language, float speed, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || _disposed) return null;
        await _gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed) return null;   // a model unloaded while this waited would be loaded again, with nothing left to free it
            return await Task.Run(() => BelowNormal(() => Synthesize(text, voice, language, speed)));
        }
        finally
        {
            _gate.Release();
        }
    }

    private SpeechAudio? Synthesize(string text, string voice, string language, float speed)
    {
        OfflineTts? tts;
        var config = new OfflineTtsGenerationConfig { Speed = speed };
        text = SpeechText.ForSpeech(text, language);
        if (IsSupertonic(voice))
        {
            _supertonicUsedAt = Environment.TickCount64;
            tts = _supertonic ??= LoadSupertonic();
            int speaker = SupertonicSpeaker(voice);
            // "es-ar" is read as Spanish: Supertonic knows languages, not regions
            string baseLang = language.Split('-')[0];
            string lang = SupertonicLanguages.Contains(baseLang) ? baseLang.ToLowerInvariant() : "en";
            config.Sid = speaker >= 0 ? speaker : Array.IndexOf(SupertonicVoiceNames, "M1");
            config.NumSteps = SupertonicSteps;
            config.Extra["lang"] = lang;
            config.Extra["seed"] = SupertonicSeed;
            text = SpeechText.ForSupertonic(text, lang);
        }
        else
        {
            tts = GetPiper(voice);
            config.Sid = 0;
        }
        if (tts == null) return null;

        var sw = Stopwatch.StartNew();
        var audio = tts.GenerateWithConfig(text, config, null);
        try
        {
            var samples = audio.Samples;
            int rate = audio.SampleRate;
            if (samples.Length == 0)
            {
                OnDiagnostic?.Invoke($"[TTS] {VoiceLabel(voice)} made no sound for '{Shorten(text)}'");
                return null;
            }
            var result = new SpeechAudio(Normalize(TrimSilence(samples, rate), rate), rate);
            OnDiagnostic?.Invoke($"[TTS] {VoiceLabel(voice)}: {result.Seconds:F2} s audio in {sw.ElapsedMilliseconds} ms, '{Shorten(text)}'");
            return result;
        }
        finally
        {
            audio.Dispose();
        }
    }

    private OfflineTts? LoadSupertonic()
    {
        if (!HasSupertonic(_supertonicDir))
        {
            OnDiagnostic?.Invoke($"[TTS] Supertonic not found in {_supertonicDir}");
            return null;
        }
        try
        {
            var sw = Stopwatch.StartNew();
            var config = new OfflineTtsConfig();
            config.Model.Supertonic.DurationPredictor = Path.Combine(_supertonicDir, "duration_predictor.int8.onnx");
            config.Model.Supertonic.TextEncoder = Path.Combine(_supertonicDir, "text_encoder.int8.onnx");
            config.Model.Supertonic.VectorEstimator = Path.Combine(_supertonicDir, "vector_estimator.int8.onnx");
            config.Model.Supertonic.Vocoder = Path.Combine(_supertonicDir, "vocoder.int8.onnx");
            config.Model.Supertonic.TtsJson = Path.Combine(_supertonicDir, "tts.json");
            config.Model.Supertonic.UnicodeIndexer = Path.Combine(_supertonicDir, "unicode_indexer.bin");
            config.Model.Supertonic.VoiceStyle = Path.Combine(_supertonicDir, "voice.bin");
            config.Model.NumThreads = 1;
            config.Model.Provider = "cpu";
            var tts = new OfflineTts(config);
            OnDiagnostic?.Invoke($"[TTS] Supertonic loaded in {sw.ElapsedMilliseconds} ms ({tts.NumSpeakers} voices, {tts.SampleRate} Hz)");
            return tts;
        }
        catch (Exception ex)
        {
            // DllNotFoundException when sherpa-onnx's native files are missing, among others
            OnDiagnostic?.Invoke($"[TTS] Supertonic failed to load: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private OfflineTts? GetPiper(string modelPath)
    {
        if (_piper.TryGetValue(modelPath, out var loaded))
        {
            _piperUsedAt[modelPath] = Environment.TickCount64;
            _piperUse.Remove(modelPath);
            _piperUse.AddFirst(modelPath);
            return loaded;
        }
        if (!File.Exists(modelPath) || !PiperVoiceConverter.IsConverted(modelPath))
        {
            OnDiagnostic?.Invoke($"[TTS] Piper voice missing or not converted: {modelPath}");
            return null;
        }
        if (!EspeakPresent)
        {
            OnDiagnostic?.Invoke($"[TTS] espeak-ng-data missing in {_espeakDir}, Piper voices cannot speak");
            return null;
        }
        try
        {
            var sw = Stopwatch.StartNew();
            var config = new OfflineTtsConfig();
            config.Model.Vits.Model = modelPath;
            config.Model.Vits.Tokens = PiperVoiceConverter.TokensPath(modelPath);
            config.Model.Vits.DataDir = _espeakDir;
            config.Model.NumThreads = 1;
            config.Model.Provider = "cpu";
            var tts = new OfflineTts(config);
            _piper[modelPath] = tts;
            _piperUsedAt[modelPath] = Environment.TickCount64;
            _piperUse.AddFirst(modelPath);
            while (_piperUse.Count > MaxPiperModels)
            {
                var oldest = _piperUse.Last!.Value;
                _piperUse.RemoveLast();
                _piperUsedAt.Remove(oldest);
                if (_piper.Remove(oldest, out var old)) old.Dispose();
            }
            OnDiagnostic?.Invoke($"[TTS] Piper voice {Path.GetFileName(modelPath)} loaded in {sw.ElapsedMilliseconds} ms");
            return tts;
        }
        catch (Exception ex)
        {
            OnDiagnostic?.Invoke($"[TTS] Piper voice {Path.GetFileName(modelPath)} failed to load: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Supertonic puts 0.4-0.7 s of silence before and after every line: before is delay for every line, after is a gap
    /// before the next speaker. Kept: 30 ms in front, 80 ms behind.
    /// </summary>
    internal static float[] TrimSilence(float[] samples, int rate)
    {
        float peak = 0;
        foreach (var s in samples) peak = Math.Max(peak, Math.Abs(s));
        if (peak <= 0) return samples;
        float threshold = peak * 0.02f;

        int first = Array.FindIndex(samples, s => Math.Abs(s) > threshold);
        int last = Array.FindLastIndex(samples, s => Math.Abs(s) > threshold);
        if (first < 0) return samples;
        first = Math.Max(0, first - rate * 30 / 1000);
        last = Math.Min(samples.Length - 1, last + rate * 80 / 1000);
        return samples[first..(last + 1)];
    }

    /// <summary>
    /// Bring a line to <see cref="TargetLoudnessDb"/>: the level of its speech (20 ms frames within 20 dB of the loudest,
    /// so pauses between words do not count), then a soft limiter above -3 dBFS so a loud syllable rounds off instead of
    /// clipping. The gain stays within 1/4..4 (-12..+12 dB): a near-silent line is not blown up.
    /// </summary>
    internal static float[] Normalize(float[] samples, int rate)
    {
        int frame = Math.Max(1, rate / 50);
        int frames = samples.Length / frame;
        if (frames == 0) return samples;
        var energy = new double[frames];
        double loudest = 0;
        for (int f = 0; f < frames; f++)
        {
            double sum = 0;
            for (int i = f * frame; i < (f + 1) * frame; i++) sum += samples[i] * (double)samples[i];
            energy[f] = sum / frame;
            loudest = Math.Max(loudest, energy[f]);
        }
        if (loudest <= 1e-10) return samples;
        double floor = loudest / 100;   // -20 dB
        double speech = 0;
        int counted = 0;
        foreach (var e in energy)
            if (e >= floor) { speech += e; counted++; }
        double rms = Math.Sqrt(speech / Math.Max(1, counted));
        float gain = (float)Math.Clamp(Math.Pow(10, TargetLoudnessDb / 20) / rms, 0.25, 4.0);

        const float knee = 0.7f, room = 0.99f - knee;
        var result = new float[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            float x = samples[i] * gain;
            float a = Math.Abs(x);
            result[i] = a <= knee ? x : Math.Sign(x) * (knee + room * MathF.Tanh((a - knee) / room));
        }
        return result;
    }

    private static string VoiceLabel(string voice) => IsSupertonic(voice) ? voice : Path.GetFileNameWithoutExtension(voice);

    private static string Shorten(string text) => text.Length <= 50 ? text : text[..50] + "...";

    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(30);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleTimer.Dispose();
        // A native model freed under a running inference crashes the process. One that does not finish in time is left to the
        // end of the process, and the gate was not taken then, so it is not released either.
        if (!_gate.Wait(DisposeWait))
        {
            OnDiagnostic?.Invoke("[TTS] speech still running at shutdown; its model stays loaded");
            return;
        }
        try
        {
            _supertonic?.Dispose();
            _supertonic = null;
            foreach (var tts in _piper.Values) tts.Dispose();
            _piper.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }
}
