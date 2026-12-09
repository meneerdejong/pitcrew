namespace PitCrewSharp.Core.Coaching;

public enum BalanceKind { Oversteer, Understeer }
public enum BalancePhase { Entry, Mid, Exit }

/// <summary>A real balance problem at a spot in the lap: a slide caught with countersteer, or a car that will not turn.</summary>
public readonly record struct BalanceEvent(BalanceKind Kind, BalancePhase Phase, float LapDistance, float SlipDeg);

/// <summary>
/// Over- and understeer from the way the car rotates against the steering, moment by moment, and neutral steer left alone.
///
/// The old check added up three signals: rear tyres hotter than the fronts, body slip above six degrees, and a yaw rate off
/// from what the lateral grip predicts. On the Alpine at Spa (1 October) the rears always run about eight degrees hotter, so
/// one more signal was enough; a car rotating in balance with five to seven degrees of slip, the steering still in the
/// corner and the throttle coming in (neutral steer, about 390 seconds of the race) was called "The rear is coming around
/// on entry", and La Source, which needs a lot of lock, was called understeer.
///
/// Now:
///  - Oversteer is countersteer: steering against the direction the car rotates, for a quarter of a second, with at least six
///    degrees of slip. Which sign "against" has differs per game, so it is learned from normal cornering first.
///  - Understeer is steering without rotation: the yaw rate per unit of steering (and speed) well below what this car does
///    in normal cornering, for half a second, with little slip. A hairpin needs lock but rotates accordingly: not understeer.
///  - Slip with the steering in the corner and no countersteer is neutral steer: the driver rotates the car on purpose.
/// </summary>
public sealed class BalanceDetector
{
    private int _normalSum, _normalCount;
    private float _gain = float.NaN;
    private float _overFor, _underFor;
    private bool _overLatched, _underLatched;

    /// <summary>Seconds of neutral steer so far (slip without countersteer), for the log.</summary>
    public float NeutralSeconds { get; private set; }

    public void Reset()
    {
        _overFor = _underFor = 0;
        _overLatched = _underLatched = false;
    }

    /// <param name="dt">Seconds since the previous sample.</param>
    /// <param name="speed">m/s.</param>
    /// <param name="steering">-1..1.</param>
    /// <param name="yawRate">rad/s.</param>
    /// <param name="lateralVelocity">Local velocity across the car (m/s).</param>
    /// <param name="forwardVelocity">Local velocity along the car (m/s).</param>
    public BalanceEvent? Update(float dt, float speed, float steering, float yawRate, float lateralVelocity, float forwardVelocity,
        float throttle, float brake, float lapDistance)
    {
        if (speed < 15f || dt <= 0f) { _overFor = _underFor = 0; return null; }
        dt = MathF.Min(dt, 0.25f);

        float slip = MathF.Abs(forwardVelocity) > 1f
            ? MathF.Atan2(MathF.Abs(lateralVelocity), MathF.Abs(forwardVelocity)) * 180f / MathF.PI
            : 0f;
        float p = steering * yawRate;
        float steer = MathF.Abs(steering), yaw = MathF.Abs(yawRate);

        // Normal cornering: which sign steering times yaw has in this game.
        if (steer > 0.08f && yaw > 0.15f && slip < 3f)
        {
            _normalSum += p > 0 ? 1 : -1;
            _normalCount++;
        }
        if (_normalCount < 50) return null;
        int normal = _normalSum >= 0 ? 1 : -1;

        bool counter = p * normal < 0 && steer >= 0.06f && yaw >= 0.2f;
        bool withCorner = p * normal > 0;
        float? gain = steer >= 0.06f ? yaw / (steer * speed) : null;

        // How much this car rotates per unit of steering in normal cornering, learned slowly.
        if (withCorner && gain is float g0 && slip < 4f && yaw >= 0.1f)
            _gain = float.IsNaN(_gain) ? g0 : _gain + 0.01f * (g0 - _gain);

        if (!counter && slip >= 3f && (withCorner || steer < 0.06f)) NeutralSeconds += dt;

        _overFor = counter ? _overFor + dt : MathF.Max(0, _overFor - dt);
        bool pushing = withCorner && steer >= 0.10f && gain is float g && !float.IsNaN(_gain) && g < 0.55f * _gain && slip < 3f;
        _underFor = pushing ? _underFor + dt : MathF.Max(0, _underFor - dt);

        var phase = brake > 0.1f ? BalancePhase.Entry : throttle > 0.3f ? BalancePhase.Exit : BalancePhase.Mid;
        BalanceEvent? e = null;
        if (_overFor >= 0.25f && slip >= 6f && !_overLatched)
        {
            _overLatched = true;
            e = new BalanceEvent(BalanceKind.Oversteer, phase, lapDistance, slip);
        }
        else if (_underFor >= 0.5f && !_underLatched)
        {
            _underLatched = true;
            e = new BalanceEvent(BalanceKind.Understeer, phase, lapDistance, slip);
        }
        if (_overFor == 0) _overLatched = false;
        if (_underFor == 0) _underLatched = false;
        return e;
    }
}
