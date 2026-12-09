using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Services.VoiceLab;

/// <summary>A language in the Voice Lab: the espeak voice Piper reads it with, and the locale for the file name.</summary>
public sealed record VoiceLabLanguage(string Code, string Espeak, string Locale);

/// <summary>What the training script reports, one JSON line at a time (see Resources/VoiceLab/voicelab.py).</summary>
public sealed record VoiceLabEvent(string Event, JsonElement Data)
{
    public int Int(string name) => Data.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
    public double Double(string name) => Data.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : 0;
    public string Str(string name) => Data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

/// <summary>
/// The Voice Lab (29 October 2026): a player records the coach lines in their own voice, and their own graphics card
/// turns those takes into a Piper voice the coaches can speak with. Optionally they share it with the community.
///
/// Everything lives in %LOCALAPPDATA%\PitCrew\VoiceLab: a private Python (uv), torch with CUDA, piper-tts with its
/// training code, the base voice to start from, and per language a project with the takes and the training. None of it
/// is in the installer: it is a few GB, and only players who make a voice need it. Training runs natively on Windows;
/// the one compiled part piper needs (the alignment search) is replaced by a numba version, so no compiler is needed.
///
/// The base voice is the LJ Speech medium checkpoint: public domain, trained from scratch, and Piper fine-tunes from it
/// in any language. piper-tts is GPL-3.0 and is downloaded on its own, not shipped with PitCrew.
/// </summary>
public sealed class VoiceLabService
{
    public const string UvVersion = "0.13.1";
    private const string UvSha256 = "3b2661a463a5baea7f5076ea2b25ab71d77f36a6c0d809e5350651792f80a672";
    public const string TorchVersion = "2.8.0";
    public const string PiperVersion = "1.8.0";
    private const string BaseCheckpointUrl =
        "https://huggingface.co/datasets/rhasspy/piper-checkpoints/resolve/main/en/en_US/ljspeech/medium/lj-med_1000.ckpt";
    private const long BaseCheckpointBytes = 845_889_993;
    /// <summary>The training loads the whole checkpoint (it is a pickle), so only this exact file is used.</summary>
    private const string BaseCheckpointSha256 = "dcf2449bdbdaad09256a08dfac211c59f6b36ce8d3f244fd844a9eb1d7384c7c";
    /// <summary>Bumped when a setup step changes, so an older lab redoes only what it lacks.</summary>
    private const int SetupVersion = 1;

    public static readonly IReadOnlyList<VoiceLabLanguage> Languages = new[]
    {
        new VoiceLabLanguage("nl", "nl", "nl_NL"), new VoiceLabLanguage("en", "en-us", "en_US"),
        new VoiceLabLanguage("de", "de", "de_DE"), new VoiceLabLanguage("fr", "fr-fr", "fr_FR"),
        new VoiceLabLanguage("es", "es", "es_ES"), new VoiceLabLanguage("it", "it", "it_IT"),
        new VoiceLabLanguage("pl", "pl", "pl_PL"), new VoiceLabLanguage("ko", "ko", "ko_KR"),
        new VoiceLabLanguage("ru", "ru", "ru_RU"), new VoiceLabLanguage("pt", "pt-br", "pt_BR"),
    };

    /// <summary>Takes needed before training is worth it (about 25 minutes); all lines is best.</summary>
    public const int MinimumTakes = 300;
    /// <summary>
    /// Steps on top of the base voice: about 40 minutes on an RTX 3070 Ti (4.5 steps a second). Measured 29 Oct 2026 on
    /// 300 lines: understandable after 6000 steps (22 min). The player can stop earlier, or train on (+ a third).
    /// </summary>
    public const int DefaultSteps = 10000;

    public string Root { get; }
    private string Uv => Path.Combine(Root, "bin", "uv.exe");
    private string Python => Path.Combine(Root, "env", "Scripts", "python.exe");
    private string Script => Path.Combine(Root, "kit", "voicelab.py");
    public string BaseCheckpoint => Path.Combine(Root, "base", "ljspeech-medium.ckpt");

    private Process? _training;
    public bool IsTraining => _training is { HasExited: false };

    public VoiceLabService(string? root = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "VoiceLab");
    }

    public static VoiceLabLanguage Language(string code) => Languages.FirstOrDefault(l => l.Code == code) ?? Languages[1];

    // ------------------------------------------------------------------------------------------------------------
    // the graphics card
    // ------------------------------------------------------------------------------------------------------------

    public sealed record GpuInfo(string Name, double VramGb, bool Nvidia);

    /// <summary>The first NVIDIA card from nvidia-smi (comes with every NVIDIA driver); null when there is none.</summary>
    public static async Task<GpuInfo?> FindGpuAsync()
    {
        try
        {
            var (code, output) = await RunAsync("nvidia-smi", "--query-gpu=name,memory.total --format=csv,noheader,nounits",
                null, TimeSpan.FromSeconds(10));
            if (code != 0) return null;
            var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            var parts = first?.Split(',');
            if (parts is not { Length: >= 2 } || !double.TryParse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var mb))
                return null;
            return new GpuInfo(parts[0].Trim(), Math.Round(mb / 1024, 1), true);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Training needs about 6 GB of video memory at batch 8; 8 GB trains at batch 16.</summary>
    public static bool CanTrain(GpuInfo? gpu) => gpu is { Nvidia: true, VramGb: >= 5.5 };

    public static long FreeDiskBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch { return long.MaxValue; }
    }

    /// <summary>The lab with Python, torch and the base voice takes about 7 GB; a project about 1 GB more.</summary>
    public const long DiskNeeded = 9L * 1024 * 1024 * 1024;

    // ------------------------------------------------------------------------------------------------------------
    // setup
    // ------------------------------------------------------------------------------------------------------------

    public bool IsSetUp => File.Exists(Python) && File.Exists(BaseCheckpoint) && ReadSetupVersion() >= SetupVersion;

    private int ReadSetupVersion()
    {
        try { return int.Parse(File.ReadAllText(Path.Combine(Root, "setup.version")).Trim()); }
        catch { return 0; }
    }

    /// <summary>
    /// Install what the lab needs, step by step; a step already done is skipped, so a broken download just runs again.
    /// <paramref name="progress"/> gets (step 1..5, percent within the step).
    /// </summary>
    public async Task SetupAsync(IProgress<(int Step, int Percent)> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Root);
        var env = UvEnvironment();

        progress.Report((1, 0));
        if (!File.Exists(Uv))
        {
            var zip = Path.Combine(Root, "uv.zip");
            await DownloadAsync($"https://github.com/astral-sh/uv/releases/download/{UvVersion}/uv-x86_64-pc-windows-msvc.zip",
                zip, 15_000_000, p => progress.Report((1, p)), ct);
            if (!Sha256(zip).Equals(UvSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(zip);
                throw new InvalidOperationException("uv download does not match its checksum");
            }
            ZipFile.ExtractToDirectory(zip, Path.Combine(Root, "bin"), overwriteFiles: true);
            File.Delete(zip);
        }

        progress.Report((2, 0));
        if (!File.Exists(Python))
            await RunCheckedAsync(Uv, $"venv \"{Path.Combine(Root, "env")}\" --python 3.11", env, ct);

        progress.Report((3, 0));
        if (!await PythonHasAsync("torch", ct))
            await RunCheckedAsync(Uv, $"pip install --python \"{Python}\" torch=={TorchVersion} --index-url https://download.pytorch.org/whl/cu128",
                env, ct, TimeSpan.FromMinutes(60));
        if (!await PythonHasAsync("piper.train", ct) || !await PythonHasAsync("numba", ct))
            await RunCheckedAsync(Uv, $"pip install --python \"{Python}\" \"piper-tts[train]=={PiperVersion}\" numba soundfile",
                env, ct, TimeSpan.FromMinutes(30));
        // The download cache holds a second copy of torch (about 3 GB); the environment has its own.
        try { await RunAsync(Uv, "cache clean", env, TimeSpan.FromMinutes(5)); } catch { }

        progress.Report((4, 0));
        if (!File.Exists(BaseCheckpoint) || new FileInfo(BaseCheckpoint).Length != BaseCheckpointBytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BaseCheckpoint)!);
            var part = BaseCheckpoint + ".part";
            await DownloadAsync(BaseCheckpointUrl, part, BaseCheckpointBytes, p => progress.Report((4, p)), ct);
            if (new FileInfo(part).Length != BaseCheckpointBytes || !Sha256(part).Equals(BaseCheckpointSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidOperationException("base voice download does not match its checksum");
            }
            File.Move(part, BaseCheckpoint, overwrite: true);
        }

        progress.Report((5, 0));
        WriteKit();
        var check = await RunScriptAsync("check", ct);
        if (check?.Data.TryGetProperty("cuda", out var cuda) != true || !cuda.GetBoolean())
            throw new InvalidOperationException("torch does not see the graphics card (CUDA)");
        File.WriteAllText(Path.Combine(Root, "setup.version"), SetupVersion.ToString());
        progress.Report((5, 100));
    }

    /// <summary>The scripts ship inside PitCrew; written out again every setup and every start, so an app update brings
    /// the new ones.</summary>
    public void WriteKit()
    {
        var kit = Path.Combine(Root, "kit");
        Directory.CreateDirectory(kit);
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in new[] { "voicelab.py", "monotonic_align_core.py" })
        {
            using var stream = assembly.GetManifestResourceStream($"PitCrew.VoiceLab.{name}")
                ?? throw new InvalidOperationException($"{name} is not in the app");
            using var file = File.Create(Path.Combine(kit, name));
            stream.CopyTo(file);
        }
    }

    private Dictionary<string, string> UvEnvironment() => new()
    {
        ["UV_CACHE_DIR"] = Path.Combine(Root, "cache"),
        ["UV_PYTHON_INSTALL_DIR"] = Path.Combine(Root, "python"),
        ["UV_NO_PROGRESS"] = "1",
    };

    private async Task<bool> PythonHasAsync(string module, CancellationToken ct)
    {
        if (!File.Exists(Python)) return false;
        var (code, _) = await RunAsync(Python, $"-c \"import importlib.util,sys;sys.exit(0 if importlib.util.find_spec('{module}') else 1)\"",
            null, TimeSpan.FromMinutes(2), ct);
        return code == 0;
    }

    // ------------------------------------------------------------------------------------------------------------
    // projects: one per language
    // ------------------------------------------------------------------------------------------------------------

    public string ProjectDir(string lang) => Path.Combine(Root, "projects", lang);
    public string TakesDir(string lang) => Path.Combine(ProjectDir(lang), "takes");
    public string WorkDir(string lang) => Path.Combine(ProjectDir(lang), "work");
    public string ListPath(string lang) => Path.Combine(ProjectDir(lang), "lines.csv");

    public int CountTakes(string lang) =>
        Directory.Exists(TakesDir(lang)) ? Directory.EnumerateFiles(TakesDir(lang), "*.wav").Count() : 0;

    public bool HasTake(string lang, string id) => File.Exists(Path.Combine(TakesDir(lang), id + ".wav"));

    /// <summary>The voice id for PitCrew's voices folder: nl_NL-pitcrew_andre-medium.</summary>
    public static string VoiceId(string lang, string name)
    {
        var slug = new string(name.ToLowerInvariant().Normalize(NormalizationForm.FormD)
            .Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9').Take(24).ToArray());
        return $"{Language(lang).Locale}-pitcrew_{(slug.Length > 0 ? slug : "voice")}-medium";
    }

    public string ExportPath(string lang, string name) => Path.Combine(ProjectDir(lang), "export", VoiceId(lang, name) + ".onnx");

    public sealed record TrainingStatus(string State, int Step, int Total, int EtaSeconds);

    /// <summary>What status.json last said (the training survives the app: it can be resumed later).</summary>
    public TrainingStatus? ReadStatus(string lang)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(WorkDir(lang), "status.json")));
            var r = doc.RootElement;
            int Get(string n) => r.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : 0;
            return new TrainingStatus(r.GetProperty("state").GetString() ?? "", Get("step"), Get("total"), Get("eta_s"));
        }
        catch
        {
            return null;
        }
    }

    public bool HasCheckpoint(string lang)
    {
        var work = WorkDir(lang);
        // Match voicelab.py's last_checkpoint: current training saves periodic and paused checkpoints outside the logs.
        if (File.Exists(Path.Combine(work, "pause.ckpt"))
            || File.Exists(Path.Combine(work, "checkpoints", "latest.ckpt"))) return true;
        var logs = Path.Combine(work, "lightning_logs");
        return Directory.Exists(logs)
            && Directory.EnumerateFiles(logs, "last.ckpt", SearchOption.AllDirectories).Any();
    }

    /// <summary>Takes -> dataset (trimmed, levelled). Events: prepare (done/total), prepared (lines, minutes).</summary>
    public async Task<VoiceLabEvent?> PrepareAsync(string lang, IReadOnlyList<VoiceLabLine> lines, Action<VoiceLabEvent> onEvent,
        CancellationToken ct)
    {
        VoiceLabLines.WriteList(ListPath(lang), lines);
        Directory.CreateDirectory(WorkDir(lang));
        return await RunScriptAsync($"prepare --work \"{WorkDir(lang)}\" --recordings \"{TakesDir(lang)}\" --list \"{ListPath(lang)}\"",
            ct, onEvent);
    }

    /// <summary>
    /// Start (or resume) training; returns when it stops: finished, paused (<see cref="PauseTraining"/>) or failed.
    /// Runs below normal priority, so the PC stays usable.
    /// </summary>
    public async Task<VoiceLabEvent?> TrainAsync(string lang, Action<VoiceLabEvent> onEvent, CancellationToken ct, int steps = DefaultSteps)
    {
        var args = $"train --work \"{WorkDir(lang)}\" --base \"{BaseCheckpoint}\" --espeak {Language(lang).Espeak} --steps {steps}";
        return await RunScriptAsync(args, ct, onEvent, training: true);
    }

    /// <summary>Asks the training to stop after the current step; it saves and can be resumed.</summary>
    public void PauseTraining(string lang)
    {
        try { File.WriteAllText(Path.Combine(WorkDir(lang), "stop"), ""); } catch { }
    }

    /// <summary>A test line in the voice as it is now (also while it trains).</summary>
    public async Task<string?> SampleAsync(string lang, string text, CancellationToken ct)
    {
        var output = Path.Combine(ProjectDir(lang), "sample.wav");
        var result = await RunScriptAsync($"sample --work \"{WorkDir(lang)}\" --text \"{text.Replace("\"", "'")}\" --out \"{output}\"", ct);
        return result?.Event == "sample" ? output : null;
    }

    /// <summary>The finished voice as .onnx + .onnx.json, ready for <see cref="VoiceManagerService.ImportVoice"/>.</summary>
    public async Task<string?> ExportAsync(string lang, string name, CancellationToken ct)
    {
        var output = ExportPath(lang, name);
        var result = await RunScriptAsync($"export --work \"{WorkDir(lang)}\" --out \"{output}\" --name \"{name.Replace("\"", "'")}\"", ct);
        return result?.Event == "exported" ? output : null;
    }

    public string LastError { get; private set; } = "";

    /// <summary>Run voicelab.py; every JSON line goes to <paramref name="onEvent"/>; returns the last event.</summary>
    private async Task<VoiceLabEvent?> RunScriptAsync(string args, CancellationToken ct, Action<VoiceLabEvent>? onEvent = null,
        bool training = false)
    {
        LastError = "";
        var info = new ProcessStartInfo(Python, $"-X utf8 \"{Script}\" {args}")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.Combine(Root, "kit"),
        };
        info.Environment["PYTHONUNBUFFERED"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["NUMBA_CACHE_DIR"] = Path.Combine(Root, "cache", "numba");
        using var process = new Process { StartInfo = info };
        VoiceLabEvent? last = null;
        var stderrTail = new Queue<string>();
        process.OutputDataReceived += (_, e) =>
        {
            // One event per line; anything another library prints on the same line (a progress bar ends in a carriage return, not a
            // new line) comes before it.
            var start = e.Data?.LastIndexOf("{\"event\"", StringComparison.Ordinal) ?? -1;
            if (start < 0) return;
            try
            {
                using var doc = JsonDocument.Parse(e.Data![start..]);
                var ev = new VoiceLabEvent(doc.RootElement.GetProperty("event").GetString() ?? "", doc.RootElement.Clone());
                last = ev;
                if (ev.Event == "error") LastError = ev.Str("reason");
                onEvent?.Invoke(ev);
            }
            catch (JsonException) { }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderrTail)
            {
                stderrTail.Enqueue(e.Data);
                while (stderrTail.Count > 30) stderrTail.Dequeue();
            }
            if (training) AppendLog(e.Data);
        };
        process.Start();
        try { if (training) process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        if (training) _training = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        finally
        {
            if (training) _training = null;
        }
        if (process.ExitCode != 0 && LastError.Length == 0)
        {
            lock (stderrTail) LastError = stderrTail.LastOrDefault(l => l.Contains("Error", StringComparison.Ordinal)) ?? stderrTail.LastOrDefault() ?? $"exit {process.ExitCode}";
        }
        return process.ExitCode == 0 ? last : null;
    }

    private void AppendLog(string line)
    {
        try { File.AppendAllText(Path.Combine(Root, "training.log"), line + Environment.NewLine); } catch { }
    }

    // ------------------------------------------------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------------------------------------------------

    private static async Task<(int Code, string Output)> RunAsync(string file, string args, Dictionary<string, string>? env,
        TimeSpan timeout, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        if (env != null) foreach (var (k, v) in env) info.Environment[k] = v;
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        return (process.ExitCode, await output + await error);
    }

    private static async Task RunCheckedAsync(string file, string args, Dictionary<string, string> env, CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var (code, output) = await RunAsync(file, args, env, timeout ?? TimeSpan.FromMinutes(10), ct);
        if (code != 0)
        {
            var tail = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(3);
            throw new InvalidOperationException(string.Join(" ", tail).Trim());
        }
    }

    private static async Task DownloadAsync(string url, string path, long expectedBytes, Action<int> progress, CancellationToken ct)
    {
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PitCrew-VoiceLab");
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? expectedBytes;
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = File.Create(path);
        var buffer = new byte[1 << 16];
        long done = 0;
        var lastPercent = -1;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            var percent = (int)(done * 100 / Math.Max(1, total));
            if (percent != lastPercent) progress(lastPercent = percent);
        }
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
