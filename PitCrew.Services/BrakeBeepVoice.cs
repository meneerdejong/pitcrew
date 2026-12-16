using NAudio.Wave;
using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// The brake trainer's beeps as sound (what <see cref="BrakeBeeper"/> decides): one input of the cue player's mixer that
/// stays in it, so a beep starts on the sample and not half a second later as a new output would. Silence when there is
/// nothing to play.
///
/// The count-down beeps are short and high, the last (the brake point) higher and longer; the rhythm while braking is a
/// lower tone, the same one held for 100%. Each beep fades in and out over a few milliseconds (no click). Loud as the coach
/// volume says, a good step under the voices, and down to <see cref="DuckedGain"/> while a coach speaks (<see cref="Ducked"/>):
/// the words go first. The beeps do not duck the game themselves.
///
/// The rhythm needs a fresh <see cref="SetRate"/> every telemetry frame: without one for <see cref="StaleSeconds"/> it goes
/// silent by itself. When LMU closed a practice right before a corner (13 December 2026) no frame came to say "stop" and the
/// held tone went on after the game had gone.
///
/// <see cref="Read"/> is the clock: a beep handed in with a delay plays that many samples after what has been read so far. A
/// recording (tools/corner-coach-sim --brake-beeps) reads the samples between two telemetry frames and gets the same sound.
/// </summary>
public sealed class BrakeBeepVoice : ISampleProvider
{
    public const int SampleRate = CuePlayer.SampleRate;
    public const float CountHz = 880f, LastCountHz = 1320f, PulseHz = 660f;
    public const float CountLength = 0.08f, LastCountLength = 0.16f;
    /// <summary>Peak level at 100% coach volume (-14 dBFS, a sine's RMS 3 dB under that): some 4 to 6 dB under a coach line,
    /// as a high pure tone sounds louder than speech at the same level.</summary>
    public const float Level = 0.2f;
    /// <summary>The beeps' share while a coach speaks.</summary>
    public const float DuckedGain = 0.3f;
    private const float RampSeconds = 0.004f;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1);

    /// <summary>The coach volume (0..2, as the slider): the beeps follow it.</summary>
    public float Volume { get; set; } = 0.8f;

    /// <summary>The beeps next to the coaches (0..2, the player's beep volume), on top of <see cref="Volume"/>.</summary>
    public float Balance { get; set; } = 1f;

    /// <summary>Seconds without a <see cref="SetRate"/> before the rhythm stops by itself (the frames stopped coming).</summary>
    public float StaleSeconds { get; set; } = 0.5f;

    /// <summary>A coach speaks now: the beeps go down under him.</summary>
    public Func<bool>? Ducked { get; set; }

    private readonly object _lock = new();
    private readonly List<(long From, long Until, float Hz)> _counts = new();
    private long _position;
    private float? _interval;
    private long _nextPulse, _pulseEnd;
    private double _phase;
    private float _hz = PulseHz, _envelope, _duck = 1f;
    private long _fedAt;

    /// <summary>Samples read so far: the clock beeps are scheduled on.</summary>
    public long Position { get { lock (_lock) return _position; } }

    /// <summary>Count-down beep <paramref name="count"/> (1..4), <paramref name="delay"/> seconds from now.</summary>
    public void Count(int count, float delay)
    {
        lock (_lock)
        {
            long from = _position + (long)(Math.Max(0f, delay) * SampleRate);
            bool last = count >= BrakeBeeper.Counts;
            long length = (long)((last ? LastCountLength : CountLength) * SampleRate);
            _counts.Add((from, from + length, last ? LastCountHz : CountHz));
        }
    }

    /// <summary>The rhythm while braking (<see cref="BrakeBeeper.Interval"/>): null silent, 0 the held tone, else seconds between beeps.</summary>
    public void SetRate(float? interval)
    {
        lock (_lock)
        {
            _fedAt = _position;
            if (interval is not float iv) { _interval = null; return; }
            // From silence the first beep comes at once (the brake point); a new pace counts from the last beep
            if (_interval == null) _nextPulse = _position;
            else if (iv > 0 && _interval > 0) _nextPulse = Math.Min(_nextPulse, _pulseStart + (long)(iv * SampleRate));
            _interval = iv;
        }
    }

    private long _pulseStart;

    /// <summary>Everything off at once (the trainer switched off, a new session).</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _counts.Clear();
            _interval = null;
            _pulseEnd = 0;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        bool ducked = Ducked?.Invoke() == true;
        lock (_lock)
        {
            float step = 1f / (RampSeconds * SampleRate);
            float duckStep = 1f / (0.05f * SampleRate);
            float duckTo = ducked ? DuckedGain : 1f;
            float gain = Level * Math.Clamp(Volume, 0f, VoiceOutput.MaxPercent / 100f) * Math.Clamp(Balance, 0f, 2f);
            if (_interval != null && _position - _fedAt > (long)(StaleSeconds * SampleRate)) _interval = null;
            for (int i = 0; i < count; i++)
            {
                long p = _position + i;
                bool on = false;
                foreach (var c in _counts)
                    if (p >= c.From && p < c.Until) { on = true; _hz = c.Hz; break; }
                if (!on && _interval is float iv)
                {
                    if (iv <= 0f) on = true;
                    else
                    {
                        if (p >= _nextPulse)
                        {
                            _pulseStart = p;
                            _pulseEnd = p + (long)(BrakeBeeper.PulseLength(iv) * SampleRate);
                            _nextPulse = p + (long)(iv * SampleRate);
                        }
                        on = p < _pulseEnd;
                    }
                    if (on) _hz = PulseHz;
                }
                _envelope = on ? Math.Min(1f, _envelope + step) : Math.Max(0f, _envelope - step);
                _duck = _duck < duckTo ? Math.Min(duckTo, _duck + duckStep) : Math.Max(duckTo, _duck - duckStep);
                _phase += 2 * Math.PI * _hz / SampleRate;
                if (_phase > 2 * Math.PI) _phase -= 2 * Math.PI;
                buffer[offset + i] = _envelope <= 0f ? 0f
                    : VoiceOutput.Shape((float)Math.Sin(_phase) * _envelope * _duck * gain);
            }
            _position += count;
            _counts.RemoveAll(c => c.Until <= _position);
        }
        return count;
    }
}
