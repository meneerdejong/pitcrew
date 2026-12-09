using NAudio.Wave;

namespace PitCrewSharp.Services.VoiceLab;

/// <summary>What the lab thinks of one take; <see cref="Problem"/> is empty when it is fine to keep.</summary>
public sealed record TakeReport(double Seconds, double PeakDb, double LoudDb, double NoiseDb, string Problem)
{
    public bool Ok => Problem.Length == 0;
}

/// <summary>
/// Records takes for the Voice Lab: 22050 Hz mono 16-bit, the format Piper trains on, from the microphone the player
/// picks. Each take is checked as soon as it stops: too loud (clipped), too quiet, too short for its text, or noisy.
/// A take is written next to its final name and only moved there when the player keeps it.
/// </summary>
public sealed class VoiceLabRecorder : IDisposable
{
    public static readonly WaveFormat Format = new(22050, 16, 1);

    private WaveInEvent? _input;
    private WaveFileWriter? _writer;
    private readonly List<short> _samples = new();
    private string? _pendingPath;

    /// <summary>The level of the last 50 ms, 0..1 (peak), for the meter.</summary>
    public event Action<float>? Level;

    public bool IsRecording => _writer != null;

    public static IReadOnlyList<string> Microphones()
    {
        var names = new List<string>();
        for (var i = 0; i < WaveInEvent.DeviceCount; i++) names.Add(WaveInEvent.GetCapabilities(i).ProductName);
        return names;
    }

    /// <summary>Opens the microphone and keeps it open: the meter moves before a take starts, and a take starts at once.</summary>
    public void Open(int device)
    {
        Close();
        _input = new WaveInEvent { DeviceNumber = device, WaveFormat = Format, BufferMilliseconds = 50 };
        _input.DataAvailable += OnData;
        _input.StartRecording();
    }

    public void Close()
    {
        if (_input == null) return;
        try { _input.StopRecording(); } catch { }
        _input.DataAvailable -= OnData;
        _input.Dispose();
        _input = null;
        Discard();
    }

    /// <summary>After the line was spoken, this long quiet ends the take by itself (<see cref="PauseHeard"/>). Long enough
    /// for a comma or a breath in a long line.</summary>
    public const double AutoStopSeconds = 1.4;

    /// <summary>The voice was heard and then <see cref="AutoStopSeconds"/> of quiet: the line is said. Once per take, on the
    /// microphone's thread.</summary>
    public event Action? PauseHeard;

    private readonly PauseWatch _pause = new();

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var peak = 0;
        double sum = 0;
        var count = 0;
        bool recording;
        lock (_samples)
        {
            for (var i = 0; i + 1 < e.BytesRecorded; i += 2)
            {
                var s = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                peak = Math.Max(peak, Math.Abs((int)s));
                sum += s * (double)s;
                count++;
                if (_writer != null) _samples.Add(s);
            }
            _writer?.Write(e.Buffer, 0, e.BytesRecorded);
            recording = _writer != null;
        }
        Level?.Invoke(peak / 32768f);
        if (recording && count > 0 && _pause.Update(Math.Sqrt(sum / count) / 32768.0, count / (double)Format.SampleRate))
            PauseHeard?.Invoke();
    }

    /// <summary>Start a take that will become <paramref name="path"/> when kept.</summary>
    public void Start(string path)
    {
        if (_input == null) throw new InvalidOperationException("no microphone open");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        lock (_samples)
        {
            _samples.Clear();
            _pendingPath = path;
            _writer = new WaveFileWriter(path + ".take", Format);
            _pause.Reset();
        }
    }

    /// <summary>Stop the take and check it against its text.</summary>
    public TakeReport Stop(string text)
    {
        short[] samples;
        lock (_samples)
        {
            _writer?.Dispose();
            _writer = null;
            samples = _samples.ToArray();
        }
        _lastTake = samples;
        return Check(samples, Format.SampleRate, text);
    }

    private short[]? _lastTake;

    /// <summary>Quiet kept before the first word and after the last one (<see cref="Trim"/>).</summary>
    public const double LeadSeconds = 0.25, TailSeconds = 0.35;

    /// <summary>Keep the last take: it becomes its line's file (replacing an older take of that line), the long quiet before
    /// and after the words cut off. The owner's first 50 takes (30 October 2026) had 0.6 to 1.5 s before the first word and up
    /// to 2.4 s after the last: the time to read the line and to reach the key.</summary>
    public void Keep()
    {
        if (_pendingPath == null) return;
        var path = _pendingPath;
        _pendingPath = null;
        if (_lastTake is { } take && Trim(take, Format.SampleRate) is { } trimmed && trimmed.Length < take.Length)
        {
            try
            {
                using (var writer = new WaveFileWriter(path, Format)) writer.WriteSamples(trimmed, 0, trimmed.Length);
                File.Delete(path + ".take");
                return;
            }
            catch (IOException) { }   // as recorded, then
        }
        File.Move(path + ".take", path, overwrite: true);
    }

    /// <summary>The take from <see cref="LeadSeconds"/> before its first loud 20 ms to <see cref="TailSeconds"/> after its
    /// last; null when no voice is found (it is then kept as it is).</summary>
    public static short[]? Trim(short[] samples, int rate)
    {
        var window = rate / 50;
        var levels = new List<double>();
        for (var i = 0; i + window <= samples.Length; i += window)
        {
            double sum = 0;
            for (var j = i; j < i + window; j++) sum += samples[j] * (double)samples[j];
            levels.Add(Math.Sqrt(sum / window) / 32768.0);
        }
        if (levels.Count == 0) return null;
        var sorted = levels.OrderBy(l => l).ToList();
        var room = sorted[sorted.Count / 10];
        var loud = sorted[(int)(sorted.Count * 0.9)];
        var threshold = Math.Max(room * 4, loud * 0.1);   // well above the room, and a tenth of the voice
        var first = levels.FindIndex(l => l > threshold);
        var last = levels.FindLastIndex(l => l > threshold);
        if (first < 0) return null;
        var from = Math.Max(0, first * window - (int)(LeadSeconds * rate));
        var to = Math.Min(samples.Length, (last + 1) * window + (int)(TailSeconds * rate));
        return samples[from..to];
    }

    public void Discard()
    {
        lock (_samples)
        {
            _writer?.Dispose();
            _writer = null;
        }
        if (_pendingPath != null)
        {
            try { File.Delete(_pendingPath + ".take"); } catch { }
            _pendingPath = null;
        }
    }

    /// <summary>
    /// Problems, in the order a player fixes them: clipped (move back or turn the input down), too quiet (closer, or
    /// up), far too short for its text (cut off or a line skipped), and a loud background between the words.
    /// </summary>
    public static TakeReport Check(short[] samples, int rate, string text)
    {
        var seconds = samples.Length / (double)rate;
        if (samples.Length < rate / 4) return new TakeReport(seconds, -96, -96, -96, "empty");
        var clipped = samples.Count(s => s >= 32700 || s <= -32700);
        var peak = samples.Max(s => Math.Abs((int)s)) / 32768.0;
        // Loudness and background from 20 ms windows: the loudest tenth is the voice, the quietest tenth the room.
        var window = rate / 50;
        var levels = new List<double>();
        for (var i = 0; i + window <= samples.Length; i += window)
        {
            double sum = 0;
            for (var j = i; j < i + window; j++) sum += samples[j] * (double)samples[j];
            levels.Add(Math.Sqrt(sum / window) / 32768.0);
        }
        levels.Sort();
        double Db(double v) => 20 * Math.Log10(Math.Max(v, 1e-5));
        var loud = Db(levels[(int)(levels.Count * 0.9)]);
        var noise = Db(levels[(int)(levels.Count * 0.1)]);
        var words = Math.Max(1, text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);
        var voiced = levels.Count(l => Db(l) > noise + 12) / 50.0;
        var problem =
            clipped > rate / 1000 ? "clipped" :
            loud < -32 ? "quiet" :
            voiced < words * 0.12 && words >= 3 ? "short" :
            noise > -45 || loud - noise < 25 ? "noisy" : "";
        return new TakeReport(seconds, Db(peak), loud, noise, problem);
    }

    public void Dispose() => Close();
}

/// <summary>
/// The end of a spoken line in a take (VoiceLabRecorder.PauseHeard): the room's level is the quietest moment so far (the half
/// second before the first word); the voice is well above it, a pause close to it again for
/// <see cref="VoiceLabRecorder.AutoStopSeconds"/>.
/// </summary>
public sealed class PauseWatch
{
    private double _room = 1, _quietFor;
    private bool _voiceHeard, _sent;

    public void Reset()
    {
        _room = 1;
        _quietFor = 0;
        _voiceHeard = _sent = false;
    }

    /// <summary>The RMS level (0..1) of the next <paramref name="seconds"/> of sound; true once, when the pause is long enough.</summary>
    public bool Update(double level, double seconds)
    {
        _room = Math.Min(_room, level);
        var voice = Math.Max(_room * 6, 0.02);   // -34 dB at least
        var quiet = Math.Max(_room * 3, 0.008);
        if (level > voice) { _voiceHeard = true; _quietFor = 0; return false; }
        if (!_voiceHeard || level > quiet) { _quietFor = 0; return false; }
        _quietFor += seconds;
        if (_quietFor < VoiceLabRecorder.AutoStopSeconds || _sent) return false;
        _sent = true;
        return true;
    }
}
