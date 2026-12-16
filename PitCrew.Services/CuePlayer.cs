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
/// </summary>
public sealed class CuePlayer : IDisposable
{
    public const int SampleRate = 22050;

    private IWavePlayer? _output;
    private MixingSampleProvider? _mixer;
    private int _device = int.MinValue;
    private readonly object _lock = new();

    public float Volume { get; set; } = 0.8f;

    /// <summary>Open de uitvoer (opnieuw als het apparaat veranderd is).</summary>
    public void EnsureStarted(int deviceNumber)
    {
        lock (_lock)
        {
            if (_output != null && _device == deviceNumber) return;
            StopOutput();
            try
            {
                _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1))
                {
                    ReadFully = true,
                };
                foreach (var input in _attached) _mixer.AddMixerInput(input);
                _output = AudioDevices.CreateOutput(deviceNumber, desiredLatency: 80, numberOfBuffers: 2);
                _output.Init(_mixer);
                VoiceOutput.ResetMixer(_output);
                _output.Play();
                _device = deviceNumber;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CuePlayer] start mislukt: {ex.Message}");
                StopOutput();
            }
        }
    }

    public bool Ready => _output != null;

    private readonly List<ISampleProvider> _attached = new();

    /// <summary>
    /// A source that plays for as long as the player is open (the brake trainer's beeps, <see cref="BrakeBeepVoice"/>): mono at
    /// <see cref="SampleRate"/>, always returning the samples asked (silence when quiet). It stays when the device changes.
    /// It does not count as <see cref="AnyAudible"/>: it is no coach speaking, and the game is not ducked for it.
    /// </summary>
    public void Attach(ISampleProvider source)
    {
        lock (_lock)
        {
            if (_attached.Contains(source)) return;
            _attached.Add(source);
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
            if (_mixer != null) foreach (var input in _attached) _mixer.AddMixerInput(input);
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

    private void StopOutput()
    {
        try { _output?.Stop(); } catch { }
        try { _output?.Dispose(); } catch { }
        _output = null;
        _mixer = null;
    }

    public void Dispose()
    {
        lock (_lock) StopOutput();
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
