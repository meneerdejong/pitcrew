using System.Diagnostics;
using SherpaOnnx;

namespace PitCrewSharp.Services;

/// <summary>
/// The driver's voice as text, inside the app: Whisper (OpenAI, MIT) through sherpa-onnx, offline, for talking back to
/// the coaches on the voice-note button (TalkBack). It runs only after the button is let go, on a short recording.
///
/// The model is a download of its own (int8), only needed by whoever talks back: base (about 160 MB, bigger than the whole
/// MSI), and small for French and Korean (about 375 MB, <see cref="ModelFor"/>). Not turbo: turbo (1 GB) hears better (the
/// voice-notes tool uses it) but is far too heavy next to a game. The language is the app's: on a sentence of two seconds
/// Whisper's own guess of the language is often wrong, and the coaches answer in the app's language anyway.
/// </summary>
public sealed class SpeechRecognizer : IDisposable
{
    /// <summary>
    /// A Whisper the app downloads: its files with their size (for the progress bar; the download checks the length it is
    /// sent), and the folder it goes in (%LOCALAPPDATA%\PitCrew\Speech\whisper-base).
    /// </summary>
    public sealed record WhisperModel(string Name, string Url, (string Name, long Bytes)[] Files)
    {
        public long DownloadBytes => Files.Sum(f => f.Bytes);

        public string Folder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Speech", "whisper-" + Name);
    }

    public static readonly WhisperModel Base = new("base", "https://huggingface.co/csukuangfj/sherpa-onnx-whisper-base/resolve/main/", new[]
    {
        ("base-encoder.int8.onnx", 29_120_534L),
        ("base-decoder.int8.onnx", 130_672_026L),
        ("base-tokens.txt", 816_730L),
    });

    public static readonly WhisperModel Small = new("small", "https://huggingface.co/csukuangfj/sherpa-onnx-whisper-small/resolve/main/", new[]
    {
        ("small-encoder.int8.onnx", 112_442_483L),
        ("small-decoder.int8.onnx", 262_226_114L),
        ("small-tokens.txt", 816_730L),
    });

    /// <summary>
    /// The Whisper for a language. Small for French and Korean, where it hears clearly more than base (of the talk-back
    /// sentences in tools/talkback-sim, French 81% against 70%, Korean 87% against 79%), worth the bigger download and about
    /// 0.7 s more per sentence (about a second against 0.3 s). A small Japanese probe of eight phrases with two synthetic
    /// voices favoured small over base in quiet and simulated noise; see tools/japanese/WhisperProbe. This is not a substitute
    /// for testing Japanese drivers with a real microphone. Every other language base: small was not tried there.
    /// </summary>
    public static WhisperModel ModelFor(string lang) => Language(lang) is "fr" or "ko" or "ja" ? Small : Base;

    /// <summary>
    /// Silence put after the recording before Whisper hears it. The recording stops when the button is let go, often right on
    /// the last word, and small then loses that word ("je rent" for "je rentre"); with half a second it still did now and then
    /// in engine noise. Base hears the same or a little better with it, and neither takes longer (tools/talkback-sim --tail).
    /// </summary>
    private const double TailSeconds = 1.0;

    private readonly object _lock = new();
    private readonly string? _folder;
    private readonly Timer _idleTimer;
    private OfflineRecognizer? _recognizer;
    private string _loadedLang = "";
    private long _usedAt;
    private bool _disposed;

    /// <param name="folder">
    /// One Whisper for every language (tools/talkback-sim compares them); null: the app's download for each language.
    /// </param>
    public SpeechRecognizer(string? folder = null)
    {
        _folder = folder;
        _idleTimer = new Timer(_ => ReleaseIfIdle(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Let Whisper go as soon as a recognition is done. Loaded, base holds about 300 MB (small more), and it stayed for the
    /// rest of the session: PitCrew went from 1.3 to 1.6 GB at the first voice note in AC EVO (23 October 2026). The app
    /// loads it while the button is held (MainWindow.TalkBack.cs), 0.6-1 s against notes of 1.4-3 s, so a note is rarely
    /// kept waiting for it. Off for tools/talkback-sim, which hears hundreds of sentences in a row.
    /// </summary>
    public bool ReleaseAfterUse { get; set; }

    /// <summary>
    /// Whisper is let go when it was loaded but not used this long: the button was pressed and the note was too long for
    /// talking back, or <see cref="ReleaseAfterUse"/> is off.
    /// </summary>
    public TimeSpan IdleRelease { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Where the Whisper for a language is.</summary>
    public string FolderFor(string lang) => _folder ?? ModelFor(lang).Folder;

    /// <summary>
    /// Threads for one recognition. Two: a short sentence is done in well under a second with base, about a second with
    /// small (tools/talkback-sim measures it), and more threads spin next to a game for little gain (as for the voices,
    /// SpeechEngine).
    /// </summary>
    public int Threads { get; set; } = 2;

    public event Action<string>? OnDiagnostic;

    public bool IsInstalled(string lang)
    {
        var folder = FolderFor(lang);
        return ModelFile(folder, "*encoder*.onnx") != null && ModelFile(folder, "*decoder*.onnx") != null
            && ModelFile(folder, "*tokens.txt") != null;
    }

    /// <summary>
    /// A file of the model in <paramref name="folder"/>, int8 first. By pattern, so tools/talkback-sim can compare another
    /// Whisper (turbo) from its own folder.
    /// </summary>
    private static string? ModelFile(string folder, string pattern)
    {
        try
        {
            return Directory.Exists(folder)
                ? Directory.GetFiles(folder, pattern).Where(f => !f.EndsWith(".part")).OrderBy(f => f.Contains("int8") ? 0 : 1).FirstOrDefault()
                : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>"fr" for "fr", "fr-FR" or "FR": Whisper's language code.</summary>
    private static string Language(string? lang) => (lang ?? "").Split('-', '_')[0].ToLowerInvariant();

    /// <summary>Whether the model for this language is loaded (another language's does not count: it is loaded again).</summary>
    public bool IsLoaded(string lang)
    {
        lock (_lock) return _recognizer != null && _loadedLang == Language(lang);
    }

    /// <summary>Load the model for a language now (half a second for base, more for small) instead of at the first sentence.</summary>
    public bool Load(string lang)
    {
        lock (_lock) return Recognizer(lang) != null;
    }

    /// <summary>
    /// What was said in <paramref name="samples"/> (mono, -1..1, any rate: sherpa-onnx resamples), in
    /// <paramref name="lang"/> ("nl"). Empty when nothing was heard or the model is missing.
    /// </summary>
    public string Transcribe(float[] samples, int sampleRate, string lang)
    {
        lock (_lock)
        {
            var recognizer = Recognizer(lang);
            if (recognizer == null || samples.Length == 0) return "";
            var sw = Stopwatch.StartNew();
            try
            {
                var padded = new float[samples.Length + (int)(sampleRate * TailSeconds)];
                Array.Copy(samples, padded, samples.Length);
                using var stream = recognizer.CreateStream();
                stream.AcceptWaveform(sampleRate, padded);
                recognizer.Decode(stream);
                var text = stream.Result.Text.Trim();
                OnDiagnostic?.Invoke($"heard in {sw.ElapsedMilliseconds} ms ({samples.Length / (double)sampleRate:0.0} s of sound, {lang}): \"{text}\"");
                return text;
            }
            catch (Exception ex)
            {
                OnDiagnostic?.Invoke($"recognition failed: {ex.Message}");
                return "";
            }
            finally
            {
                if (ReleaseAfterUse) Release("after the note");
            }
        }
    }

    /// <summary>Call inside the lock.</summary>
    private void Release(string why)
    {
        if (_recognizer == null) return;
        _recognizer.Dispose();
        _recognizer = null;
        _loadedLang = "";
        OnDiagnostic?.Invoke($"Whisper released {why}");
    }

    /// <summary>
    /// Call inside the lock. The model is loaded again when the language changes: Whisper's language is fixed per load, and
    /// French and Korean have a model of their own.
    /// </summary>
    private OfflineRecognizer? Recognizer(string lang)
    {
        if (_disposed || !IsInstalled(lang)) return null;
        lang = Language(lang);
        _usedAt = Environment.TickCount64;
        if (_recognizer != null && _loadedLang == lang) return _recognizer;
        _recognizer?.Dispose();
        _recognizer = null;
        _loadedLang = "";
        var folder = FolderFor(lang);
        var sw = Stopwatch.StartNew();
        try
        {
            var config = new OfflineRecognizerConfig();
            config.ModelConfig.Whisper.Encoder = ModelFile(folder, "*encoder*.onnx")!;
            config.ModelConfig.Whisper.Decoder = ModelFile(folder, "*decoder*.onnx")!;
            config.ModelConfig.Whisper.Language = lang;
            config.ModelConfig.Whisper.Task = "transcribe";
            config.ModelConfig.Tokens = ModelFile(folder, "*tokens.txt")!;
            config.ModelConfig.NumThreads = Math.Max(1, Threads);
            config.ModelConfig.Provider = "cpu";
            config.DecodingMethod = "greedy_search";
            _recognizer = new OfflineRecognizer(config);
            _loadedLang = lang;
            OnDiagnostic?.Invoke($"Whisper loaded from {Path.GetFileName(folder)} for {lang} in {sw.ElapsedMilliseconds} ms ({Threads} threads)");
        }
        catch (Exception ex)
        {
            OnDiagnostic?.Invoke($"Whisper not loaded: {ex.Message}");
        }
        return _recognizer;
    }

    /// <summary>
    /// Download the model for a language into its folder. Progress is 0..1 over all files; a file is written as .part and
    /// only renamed when its whole length arrived, so a broken download never counts as installed.
    /// </summary>
    public async Task<bool> DownloadAsync(string lang, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var model = ModelFor(lang);
        var folder = FolderFor(lang);
        Directory.CreateDirectory(folder);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PitCrew");
        long done = 0, total = model.DownloadBytes;
        try
        {
            foreach (var (name, bytes) in model.Files)
            {
                var target = Path.Combine(folder, name);
                if (File.Exists(target)) { done += bytes; progress?.Report(done / (double)total); continue; }
                var part = target + ".part";
                using (var response = await http.GetAsync(model.Url + name, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    response.EnsureSuccessStatusCode();
                    long expected = response.Content.Headers.ContentLength ?? -1;
                    await using var input = await response.Content.ReadAsStreamAsync(ct);
                    await using (var output = File.Create(part))
                    {
                        var buffer = new byte[81920];
                        long got = 0;
                        int n;
                        while ((n = await input.ReadAsync(buffer, ct)) > 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, n), ct);
                            got += n;
                            progress?.Report(Math.Min(1.0, (done + got) / (double)total));
                        }
                        if (expected >= 0 && got != expected)
                            throw new IOException($"{name}: {got} of {expected} bytes");
                    }
                }
                File.Move(part, target, overwrite: true);
                done += bytes;
            }
            OnDiagnostic?.Invoke($"Whisper {model.Name} downloaded to {folder}");
            return true;
        }
        catch (Exception ex)
        {
            OnDiagnostic?.Invoke(ex is OperationCanceledException ? "download cancelled" : $"download failed: {ex.Message}");
            foreach (var (name, _) in model.Files)
                try { File.Delete(Path.Combine(folder, name + ".part")); } catch { }
            return false;
        }
    }

    /// <summary>Every 5 s: let Whisper go after <see cref="IdleRelease"/> without a load or a recognition. Skipped while one runs.</summary>
    private void ReleaseIfIdle()
    {
        if (!Monitor.TryEnter(_lock)) return;
        try
        {
            if (_recognizer != null && Environment.TickCount64 - _usedAt >= IdleRelease.TotalMilliseconds)
                Release($"unused for {IdleRelease.TotalSeconds:0} s");
        }
        catch (Exception ex)
        {
            OnDiagnostic?.Invoke($"Whisper release failed: {ex.Message}");
        }
        finally
        {
            Monitor.Exit(_lock);
        }
    }

    public void Dispose()
    {
        _idleTimer.Dispose();
        lock (_lock)
        {
            _disposed = true;
            _recognizer?.Dispose();
            _recognizer = null;
        }
    }
}
