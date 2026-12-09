using NAudio.Wave;

namespace PitCrewSharp.Services;

/// <summary>
/// Where and how loud the coaches speak.
///
/// Loudness (October 2026, overtake.gg "I need to boost the voices by at least 3 times"; the user turned the game down 60%
/// to hear them at 100%): lines are made at -21 dBFS speech RMS (<see cref="SpeechEngine.TargetLoudnessDb"/>), and the
/// slider used to set the Windows mixer volume of the whole app (WaveOutEvent.Volume), so 100% was the ceiling and a lower
/// slider also turned voice chat and Jack's count-down down, and Windows remembered it. Now the mixer stays at 100% and the
/// slider is a gain on the samples: 100% = <see cref="MakeUpDb"/> above the made level, up to 200% on the slider, and the
/// peaks above <see cref="Knee"/> are rounded off below <see cref="Ceiling"/> instead of clipping.
///
/// 26 October 2026, the owner in ACC: "200% was more the level I'd expect at 100%". At 100% the peaks of a line already reach
/// the ceiling, and the limiter that held them (gain down at once, back over 80 ms) took the whole syllable down with them:
/// measured on the Dutch Piper voices, 150% was 0.7-2.1 dB and 200% 1.5-2.9 dB louder than 100% instead of 3.5 and 6 dB.
/// Rounding off only the peak itself keeps the rest of the syllable at the slider's gain: 150% is now 3 dB and 200% 4.6 dB
/// louder, 100% sounds as before (1.5% of the samples touched). More than that only comes from clipping harder.
///
/// Devices: WaveOut names are cut at 31 characters ("Headphones (Logitech G PRO X Ga"), two headsets can read the same,
/// and the coach-voice list was only filled after logging in to voice chat. <see cref="List"/> gives the full Windows names
/// with "Windows default" first, and is cheap enough to call each time the list opens (a headset plugged in later shows).
/// </summary>
public static class VoiceOutput
{
    /// <summary>Gain at 100% on the slider over the level the lines are made at: -21 + 8 = -13 dBFS speech.</summary>
    public const float MakeUpDb = 8f;

    /// <summary>The slider's top, in percent.</summary>
    public const int MaxPercent = 200;

    /// <summary>Highest peak that comes out (-1 dBFS).</summary>
    public const float Ceiling = 0.89f;

    /// <summary>Samples above this (-4.4 dBFS) are rounded off towards <see cref="Ceiling"/>; below it the gain is exact.</summary>
    public const float Knee = 0.6f;

    /// <summary>Sample gain for a slider value (0.8 = 80%).</summary>
    public static float GainFor(float volume) =>
        Math.Clamp(volume, 0f, MaxPercent / 100f) * MathF.Pow(10f, MakeUpDb / 20f);

    /// <summary>The coach voice with the slider's gain and its peaks rounded off.</summary>
    public static ISampleProvider Boost(ISampleProvider source, float volume) =>
        new ShapedGainProvider(source, GainFor(volume));

    /// <summary>One sample after the gain: as it is up to <see cref="Knee"/>, above it bent smoothly towards the ceiling.</summary>
    public static float Shape(float x)
    {
        float a = MathF.Abs(x);
        if (a <= Knee) return x;
        const float room = Ceiling - Knee;
        return MathF.Sign(x) * (Knee + room * MathF.Tanh((a - Knee) / room));
    }

    /// <summary>Put the app's mixer volume back at 100% (older versions left it at the slider's value).</summary>
    public static void ResetMixer(IWavePlayer player)
    {
        try { player.Volume = 1f; } catch { }
    }

    /// <summary>Output devices: (-1, "Windows default") first, then every WaveOut device by its full Windows name.</summary>
    public static List<(int DeviceIndex, string Name)> List(string defaultName)
    {
        var devices = new List<(int, string)> { (-1, defaultName) };
        var full = FullNames();
        for (int i = 0; i < AudioDevices.OutputCount; i++)
        {
            string name;
            try { name = AudioDevices.OutputName(i); }
            catch { continue; }
            var match = full.FirstOrDefault(f => f.StartsWith(name, StringComparison.OrdinalIgnoreCase));
            if (match != null) full.Remove(match);
            devices.Add((i, match ?? name));
        }
        return devices;
    }

    /// <summary>
    /// The index of the saved device: the saved name, or a name the saved one is the cut-off start of (choices saved by
    /// 0.8.3 and earlier). -2 when it is not there (unplugged): the caller keeps the default.
    /// </summary>
    public static int Find(List<(int DeviceIndex, string Name)> devices, string? saved)
    {
        if (string.IsNullOrWhiteSpace(saved)) return -2;
        foreach (var d in devices)
            if (string.Equals(d.Name, saved, StringComparison.OrdinalIgnoreCase)) return d.DeviceIndex;
        foreach (var d in devices)
            if (d.DeviceIndex >= 0 && d.Name.StartsWith(saved, StringComparison.OrdinalIgnoreCase)) return d.DeviceIndex;
        return -2;
    }

    private static List<string> FullNames()
    {
        try
        {
            return AudioDevices.OutputEndpointNames();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>Gain, then <see cref="Shape"/> per sample: no gain riding, so the slider's step is what you hear.</summary>
    private sealed class ShapedGainProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly float _gain;

        public ShapedGainProvider(ISampleProvider source, float gain)
        {
            _source = source;
            _gain = gain;
        }

        public WaveFormat WaveFormat => _source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);
            for (int i = offset; i < offset + read; i++)
                buffer[i] = Shape(buffer[i] * _gain);
            return read;
        }
    }
}
