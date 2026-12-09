namespace FfbProof;

public enum EffectKind { None = 0, Constant = 1, Ramp = 2, Square = 3, Sine = 4, Triangle = 5, SawUp = 6, SawDown = 7, Spring = 8, Damper = 9, Inertia = 10, Friction = 11, Custom = 12 }

/// <summary>
/// What a game's force feedback adds up to at this moment. The game talks to the virtual wheel in effects (HID PID, the same
/// ones DirectInput has); the real wheel gets one constant force, the sum. Force convention as in DirectInput on the X axis,
/// so a positive force here is the positive force the game meant. Time in seconds, wheel position -1..1. No hardware in here.
/// </summary>
public sealed class EffectMixer
{
    private sealed class Effect
    {
        public EffectKind Kind;
        public bool Running;
        public double StartedAt, DurationSeconds = double.PositiveInfinity, Gain = 1, DirectionX = 1;
        public double Magnitude, RampStart, RampEnd, Offset, PeriodSeconds, Phase;     // -1..1, seconds, turns
        public double Centre, PositiveCoefficient, NegativeCoefficient, PositiveSaturation = 1, NegativeSaturation = 1, DeadBand;
    }

    private readonly object _lock = new();
    private readonly Dictionary<int, Effect> _effects = new();
    private double _deviceGain = 1, _lastPacketAt = double.NegativeInfinity;
    private bool _enabled = true, _paused;
    private long _unannounced;
    private readonly Dictionary<string, long> _seen = new();
    private readonly HashSet<string> _unsupported = new();

    /// <summary>Force updates for an effect this tool never saw being made: the game started before the tool, so its report and
    /// start are gone. Its force stays out rather than being guessed, and the run says so.</summary>
    public long Unannounced { get { lock (_lock) return _unannounced; } }

    /// <summary>Time of the last packet from the game, whatever it said.</summary>
    public double LastPacketAt { get { lock (_lock) return _lastPacketAt; } }

    /// <summary>How many packets of each kind came in, for the log.</summary>
    public Dictionary<string, long> Seen() { lock (_lock) return new Dictionary<string, long>(_seen); }

    /// <summary>What the game asked for that is not mixed in (yet): the proof reports it.</summary>
    public string[] Unsupported() { lock (_lock) return _unsupported.ToArray(); }

    public void Packet(double now, string what)
    {
        lock (_lock)
        {
            _lastPacketAt = now;
            _seen[what] = _seen.GetValueOrDefault(what) + 1;
        }
    }

    public void NotMixed(string what) { lock (_lock) _unsupported.Add(what); }

    private Effect Block(int index) => _effects.TryGetValue(index, out var e) ? e : _effects[index] = new Effect();

    public void SetReport(int index, EffectKind kind, double durationMs, double gain, double directionX)
    {
        lock (_lock)
        {
            var e = Block(index);
            e.Kind = kind;
            e.DurationSeconds = durationMs is <= 0 or >= 0xFFFF ? double.PositiveInfinity : durationMs / 1000.0;
            e.Gain = Math.Clamp(gain, 0, 1);
            e.DirectionX = Math.Clamp(directionX, -1, 1);
            if (kind is EffectKind.Inertia or EffectKind.Custom) _unsupported.Add(kind.ToString());
        }
    }

    public void SetConstant(int index, double magnitude)
    {
        lock (_lock)
        {
            var e = Block(index);
            e.Magnitude = magnitude;
            if (e.Kind == EffectKind.None) _unannounced++;
        }
    }

    public void SetRamp(int index, double start, double end)
    {
        lock (_lock) { var e = Block(index); e.RampStart = start; e.RampEnd = end; }
    }

    public void SetPeriodic(int index, double magnitude, double offset, double phaseTurns, double periodSeconds)
    {
        lock (_lock)
        {
            var e = Block(index);
            e.Magnitude = magnitude; e.Offset = offset; e.Phase = phaseTurns; e.PeriodSeconds = periodSeconds;
        }
    }

    public void SetCondition(int index, double centre, double positive, double negative, double positiveSat, double negativeSat, double deadBand)
    {
        lock (_lock)
        {
            var e = Block(index);
            e.Centre = centre; e.PositiveCoefficient = positive; e.NegativeCoefficient = negative;
            e.PositiveSaturation = positiveSat; e.NegativeSaturation = negativeSat; e.DeadBand = deadBand;
        }
    }

    public void Start(int index, double now, bool solo)
    {
        lock (_lock)
        {
            if (solo) foreach (var other in _effects.Values) other.Running = false;
            var e = Block(index);
            e.Running = true;
            e.StartedAt = now;
        }
    }

    public void StopEffect(int index) { lock (_lock) Block(index).Running = false; }
    public void Free(int index) { lock (_lock) _effects.Remove(index); }
    public void SetDeviceGain(double gain) { lock (_lock) _deviceGain = Math.Clamp(gain, 0, 1); }
    public void Actuators(bool on) { lock (_lock) _enabled = on; }
    public void Pause(bool paused) { lock (_lock) _paused = paused; }
    public void StopAll() { lock (_lock) foreach (var e in _effects.Values) e.Running = false; }

    public void Reset()
    {
        lock (_lock) { _effects.Clear(); _enabled = true; _paused = false; _deviceGain = 1; }
    }

    /// <summary>The sum at this moment, not limited: that is the job of <see cref="ForceLimiter"/>.</summary>
    public double Force(double now, double position, double velocity)
    {
        lock (_lock)
        {
            if (!_enabled || _paused) return 0;
            double sum = 0;
            foreach (var e in _effects.Values)
            {
                if (!e.Running) continue;
                double age = now - e.StartedAt;
                if (age >= e.DurationSeconds) { e.Running = false; continue; }
                sum += One(e, age, position, velocity) * e.Gain;
            }
            return sum * _deviceGain;
        }
    }

    private static double One(Effect e, double age, double position, double velocity)
    {
        switch (e.Kind)
        {
            case EffectKind.Constant:
                return e.Magnitude * e.DirectionX;
            case EffectKind.Ramp:
                double share = double.IsInfinity(e.DurationSeconds) ? 0 : age / e.DurationSeconds;
                return (e.RampStart + (e.RampEnd - e.RampStart) * share) * e.DirectionX;
            case EffectKind.Square or EffectKind.Sine or EffectKind.Triangle or EffectKind.SawUp or EffectKind.SawDown:
                return (e.Magnitude * Wave(e.Kind, age, e.PeriodSeconds, e.Phase) + e.Offset) * e.DirectionX;
            case EffectKind.Spring:
                return Condition(e, position - e.Centre);
            case EffectKind.Damper:
                return Condition(e, velocity);
            case EffectKind.Friction:
                return Condition(e, Math.Sign(velocity));
            default:
                return 0;
        }
    }

    private static double Wave(EffectKind kind, double age, double period, double phase)
    {
        if (period <= 0) return 0;
        double turn = age / period + phase;
        turn -= Math.Floor(turn);
        return kind switch
        {
            EffectKind.Sine => Math.Sin(2 * Math.PI * turn),
            EffectKind.Square => turn < 0.5 ? 1 : -1,
            EffectKind.Triangle => turn < 0.25 ? 4 * turn : turn < 0.75 ? 2 - 4 * turn : 4 * turn - 4,
            EffectKind.SawUp => 2 * turn - 1,
            EffectKind.SawDown => 1 - 2 * turn,
            _ => 0
        };
    }

    /// <summary>A condition pushes against what it measures, as in DirectInput: past the dead band, by the coefficient of that
    /// side, up to the saturation of that side.</summary>
    private static double Condition(Effect e, double measured)
    {
        if (Math.Abs(measured) <= e.DeadBand) return 0;
        return measured > 0
            ? -Math.Clamp(e.PositiveCoefficient * (measured - e.DeadBand), -e.PositiveSaturation, e.PositiveSaturation)
            : -Math.Clamp(e.NegativeCoefficient * (measured + e.DeadBand), -e.NegativeSaturation, e.NegativeSaturation);
    }
}
