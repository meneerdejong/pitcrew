using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace PitCrewSharp.Services;

/// <summary>Een kort stukje geluid, klaar om zonder vertraging af te spelen.</summary>
public sealed class CueClip
{
    public float[] Samples { get; }
    public float Duration => Samples.Length / (float)CuePlayer.SampleRate;

    public CueClip(float[] samples) { Samples = samples; }
}

/// <summary>
/// Speelt Jacks aftel-woorden en aanwijzingen op de tel af.
///
/// De gewone spraak (TtsService) spreekt een bericht pas in als het aan de beurt
/// is en opent een nieuw afspeelapparaat: een halve tot hele seconde voor er iets klinkt.
/// Voor "drie, twee, een, rem" is dat onbruikbaar. Hier staat één uitvoer
/// permanent open met een mixer die stilte speelt; een woord dat vooraf is
/// ingesproken gaat er direct in. Wat overblijft is de buffer van de uitvoer
/// (~80 ms), en die rekent de coach mee.
///
/// Gedeelde modus (WaveOutEvent), net als de gewone spraak: AMS2 houdt zijn
/// geluid.
///
/// The line repairs itself (16 December 2026). In an AMS2 race the owner heard no beep at all: when another program takes the
/// sound card for itself (a game or driver in exclusive mode), Windows drops every open line. NAudio then keeps saying
/// "playing" and reports nothing, and this player counted as ready while it stayed silent until PitCrew was restarted.
/// So every read by the sound card is noted (<see cref="Heartbeat"/>), and once a second <see cref="Watch"/> looks: no read
/// for <see cref="StaleSeconds"/>, or no line, means open it again. Both are in sync.log.
/// </summary>
public sealed class CuePlayer : IDisposable
{
    public const int SampleRate = 22050;

    /// <summary>Seconds without the sound card asking for samples before the line counts as dead (it asks every 40 ms).</summary>
    public const double StaleSeconds = 1.5;

    private const int WatchMilliseconds = 1000;

    private readonly Func<int, IWavePlayer> _create;
    private IWavePlayer? _output;
    private MixingSampleProvider? _mixer;
    private Heartbeat? _heartbeat;
    private Timer? _watch;
    private int _device = int.MinValue;
    private bool _failing, _disposed;
    private readonly object _lock = new();      // the mixer and what goes into it: held for a moment only
    private readonly object _openLock = new();  // opening and closing the line, which can take long when the sound card is stuck

    public float Volume { get; set; } = 0.8f;

    /// <param name="create">Opens the output for a device number; the sound card itself when left out (a test gives its own).</param>
    public CuePlayer(Func<int, IWavePlayer>? create = null) =>
        _create = create ?? (device => AudioDevices.CreateOutput(device, desiredLatency: 80, numberOfBuffers: 2));

    /// <summary>
    /// Open the output, or open it again when the player chose another device. Cheap to call every frame: a line that failed
    /// or died is not tried here but by <see cref="Watch"/>.
    /// </summary>
    public void EnsureStarted(int deviceNumber)
    {
        if (_device == deviceNumber || _disposed) return;
        lock (_openLock)
        {
            if (_device == deviceNumber || _disposed) return;
            _device = deviceNumber;
            Open();
            _watch ??= new Timer(_ => Watch(), null, WatchMilliseconds, WatchMilliseconds);
        }
    }

    /// <summary>Once a second: a line the sound card stopped reading, or one that would not open, is opened again.</summary>
    private void Watch()
    {
        if (!Monitor.TryEnter(_openLock)) return;   // still busy opening
        try
        {
            if (_disposed) return;
            if (_output != null)
            {
                if (_heartbeat is { } beat && beat.SecondsSinceRead < StaleSeconds) return;
                if (!_failing) Log($"the sound card stopped taking sound (device {_device}): opening it again");
                _failing = true;
            }
            Open();
        }
        finally { Monitor.Exit(_openLock); }
    }

    /// <summary>Under <see cref="_openLock"/>.</summary>
    private void Open()
    {
        StopOutput();
        IWavePlayer? output = null;
        try
        {
            var mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)) { ReadFully = true };
            var beat = new Heartbeat(mixer);
            output = _create(_device);
            output.Init(beat);
            VoiceOutput.ResetMixer(output);
            lock (_lock)
            {
                // What was asked while the line was dead is late by now
                foreach (var (input, reopened) in _attached) { reopened?.Invoke(); mixer.AddMixerInput(input); }
                _mixer = mixer;
                _heartbeat = beat;
                _output = output;
            }
            output.Play();
            if (_failing) Log($"sound is back (device {_device})");
            _failing = false;
        }
        catch (Exception ex)
        {
            if (!_failing) Log($"cannot open the sound output (device {_device}), trying again every second: {ex.Message}");
            _failing = true;
            if (_output == null) try { output?.Dispose(); } catch { }
            StopOutput();
        }
    }

    private static void Log(string text) =>
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] CuePlayer: {text}{Environment.NewLine}");

    public bool Ready => _output != null;

    private readonly List<(ISampleProvider Source, Action? Reopened)> _attached = new();

    /// <summary>
    /// A source that plays for as long as the player is open (the brake trainer's beeps, <see cref="BrakeBeepVoice"/>): mono at
    /// <see cref="SampleRate"/>, always returning the samples asked (silence when quiet). It stays when the device changes.
    /// It does not count as <see cref="AnyAudible"/>: it is no coach speaking, and the game is not ducked for it.
    /// <paramref name="reopened"/> runs when the line is opened again, for the source to forget what it still had to play.
    /// </summary>
    public void Attach(ISampleProvider source, Action? reopened = null)
    {
        lock (_lock)
        {
            if (_attached.Any(a => a.Source == source)) return;
            _attached.Add((source, reopened));
            _mixer?.AddMixerInput(source);
        }
    }

    /// <summary>A clip of any cue player sounds now (Jack's count-down, a spotter call): the game ducks for it too.</summary>
    public static bool AnyAudible => Environment.TickCount64 < Interlocked.Read(ref _audibleUntil);
    private static long _audibleUntil;

    public void Play(CueClip clip)
    {
        lock (_lock)
        {
            if (_mixer == null) return;
            var provider = VoiceOutput.Boost(new ClipProvider(clip), Volume);
            _mixer.AddMixerInput(provider);
            long until = Environment.TickCount64 + (long)(clip.Duration * 1000) + 50;
            if (until > Interlocked.Read(ref _audibleUntil)) Interlocked.Exchange(ref _audibleUntil, until);
        }
    }

    public void StopAll()
    {
        lock (_lock)
        {
            _mixer?.RemoveAllMixerInputs();
            if (_mixer != null) foreach (var (input, _) in _attached) _mixer.AddMixerInput(input);
        }
        Interlocked.Exchange(ref _audibleUntil, 0);
    }

    /// <summary>
    /// Maak een clip van een WAV (zoals de stem hem maakt): naar mono op onze
    /// samplefrequentie, en de stilte aan begin en eind eraf - die stilte is
    /// precies de vertraging die we niet willen.
    /// </summary>
    public static CueClip? Load(byte[] wav)
    {
        try
        {
            using var ms = new MemoryStream(wav);
            using var reader = new WaveFileReader(ms);
            ISampleProvider source = reader.ToSampleProvider();
            if (source.WaveFormat.Channels > 1) source = source.ToMono();
            if (source.WaveFormat.SampleRate != SampleRate)
                source = new WdlResamplingSampleProvider(source, SampleRate);

            var all = new List<float>();
            var buffer = new float[4096];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                for (int i = 0; i < read; i++) all.Add(buffer[i]);

            // A fixed threshold cut quiet consonants from some voices. Follow this clip's own level and retain
            // the same small lead-in and tail as normal speech, without putting the original long silence back.
            float peak = all.Count == 0 ? 0 : all.Max(v => MathF.Abs(v));
            if (peak <= 0) return null;
            float threshold = peak * 0.01f;
            int start = all.FindIndex(v => MathF.Abs(v) > threshold);
            int end = all.FindLastIndex(v => MathF.Abs(v) > threshold);
            if (start < 0 || end <= start) return null;
            start = Math.Max(0, start - SampleRate * 30 / 1000);
            end = Math.Min(all.Count - 1, end + SampleRate * 80 / 1000);
            return new CueClip(all.GetRange(start, end - start + 1).ToArray());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CuePlayer] WAV laden mislukt: {ex.Message}");
            return null;
        }
    }

    /// <summary>Lets go of the line. Closing one the sound card dropped can hang in Windows, so nobody waits for it long.</summary>
    private void StopOutput()
    {
        IWavePlayer? old;
        lock (_lock)
        {
            old = _output;
            _output = null;
            _mixer = null;
            _heartbeat = null;
        }
        if (old == null) return;
        Task.Run(() =>
        {
            try { old.Stop(); } catch { }
            try { old.Dispose(); } catch { }
        }).Wait(500);
    }

    public void Dispose()
    {
        lock (_openLock)
        {
            _disposed = true;
            _watch?.Dispose();
            StopOutput();
        }
    }

    /// <summary>The mixer as the sound card reads it, with the time of the last read.</summary>
    private sealed class Heartbeat(ISampleProvider source) : ISampleProvider
    {
        private long _readAt = Environment.TickCount64;

        public double SecondsSinceRead => (Environment.TickCount64 - Interlocked.Read(ref _readAt)) / 1000.0;
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            Interlocked.Exchange(ref _readAt, Environment.TickCount64);
            return source.Read(buffer, offset, count);
        }
    }

    private sealed class ClipProvider : ISampleProvider
    {
        private readonly CueClip _clip;
        private int _position;

        public ClipProvider(CueClip clip) { _clip = clip; }

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, _clip.Samples.Length - _position);
            if (n <= 0) return 0;
            Array.Copy(_clip.Samples, _position, buffer, offset, n);
            _position += n;
            return n;
        }
    }
}
