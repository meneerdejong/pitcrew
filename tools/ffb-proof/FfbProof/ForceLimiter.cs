namespace FfbProof;

/// <summary>
/// The only way a force reaches the wheel. A direct drive base can hurt, so everything the game asks for passes here: scaled
/// down to the chosen strength, never above <see cref="Ceiling"/>, built up slowly, limited in how fast it may change, and
/// taken away when the game goes silent. A stop is latched: only a restart of the tool clears it.
/// </summary>
public sealed class ForceLimiter
{
    /// <summary>Share of the wheel's full force that this tool never exceeds, whatever is on the command line.</summary>
    public const double Ceiling = 0.5;

    private readonly double _slewPerSecond, _rampSeconds, _ceiling;
    private double _strength;
    private double _ramp, _output;

    /// <param name="ceiling">The app's helper passes its own: the player decides there. The proof tool keeps the default.</param>
    public ForceLimiter(double strength, double slewPerSecond = 8, double rampSeconds = 2, double ceiling = Ceiling)
    {
        _ceiling = ceiling;
        _strength = double.IsFinite(strength) ? Math.Clamp(strength, 0, ceiling) : 0;
        _slewPerSecond = slewPerSecond;
        _rampSeconds = rampSeconds;
    }

    public bool Stopped { get; private set; }
    public double Strength => _strength;
    public long BadValues { get; private set; }

    /// <summary>A new strength, within the ceiling. The slew limit carries it over: it can not make the force jump.</summary>
    public void SetStrength(double strength) => _strength = double.IsFinite(strength) ? Math.Clamp(strength, 0, _ceiling) : 0;

    /// <summary>Latched: the force is zero at once and stays zero.</summary>
    public void Stop()
    {
        Stopped = true;
        _output = 0;
        _ramp = 0;
    }

    /// <param name="wanted">What the game asks, -1..1 of its full scale.</param>
    /// <param name="dt">Seconds since the last step.</param>
    /// <param name="gameSilent">No packet from the game for too long.</param>
    public double Step(double wanted, double dt, bool gameSilent)
    {
        if (Stopped) return 0;
        if (!double.IsFinite(wanted)) { BadValues++; wanted = 0; }
        dt = double.IsFinite(dt) ? Math.Clamp(dt, 0, 0.05) : 0;   // a stalled loop must not earn a big step

        // Silent: fade out, and build up again from nothing when the game returns.
        _ramp = gameSilent ? 0 : Math.Min(1, _ramp + dt / _rampSeconds);
        double target = Math.Clamp(Math.Clamp(wanted, -1, 1) * _strength * _ramp, -_ceiling, _ceiling);

        double room = _slewPerSecond * dt;
        _output += Math.Clamp(target - _output, -room, room);
        return _output;
    }
}
