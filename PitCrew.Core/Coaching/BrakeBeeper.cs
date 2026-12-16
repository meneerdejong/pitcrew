namespace PitCrewSharp.Core.Coaching;

/// <summary>A count-down beep to play: <see cref="Count"/> 1 to 4 (4 is the brake point), <see cref="Delay"/> seconds from now.</summary>
public readonly record struct BrakeCountBeep(int Count, float Delay);

/// <summary>
/// The brake trainer's sound (13 December 2026, the owner: a steady count-down of three beeps, brake on the third; hard
/// braking beeps fast, 100% a continuous tone, the beeps slowing down as the pressure bleeds off; after his first drives the
/// same day: four beeps, brake on the fourth). What to play when; the app's audio (PitCrew.Services BrakeBeepVoice) makes
/// the sound.
///
/// The count-down: four beeps <see cref="CountSpacing"/> apart, the fourth on the brake point. Timed like Jack's spoken
/// count-down: the time to the brake point at the speed of now, less the time from "play" to the ear
/// (<see cref="Latency"/>), and handed out a frame early with the exact delay, so it lands between two telemetry frames. A beep
/// that would come more than <see cref="MostLate"/> late is left out (a late "brake" is a wrong one), as are the beeps of a
/// zone the driver is already braking for. A game that moves the car along the lap fewer times a second than it sends frames
/// (LMU: the lap distance 5 times a second, the speed 50) would make the beeps jump by up to 0.2 s: between two moves the gap
/// is carried on with the speed.
///
/// While braking the beeps follow the target, not the pedal (<see cref="IntervalFor"/>): the owner's "as brake pressure bleeds
/// off" is what the driver should do, and a tone that followed the foot would only echo it back, with no news in it. The meter
/// shows how the foot compares; the ear says where the target is going, without looking.
/// </summary>
public sealed class BrakeBeeper
{
    /// <summary>Beeps in the count-down; the last is the brake point.</summary>
    public const int Counts = 4;
    /// <summary>Seconds between the count-down beeps: steady, and short enough for a brake point after a short straight.</summary>
    public const float CountSpacing = 0.5f;
    /// <summary>
    /// A beep due within this many seconds is handed out now, with its delay: more than the gap between two telemetry frames,
    /// or the last beep is lost when the frame after this one is past the brake point (Fuji replay, LMU at 16 frames a second:
    /// 10 of 49 braking zones had only two beeps at 0.06 s).
    /// </summary>
    public const float FrameAhead = 0.15f;
    /// <summary>A beep due longer ago than this is left out.</summary>
    public const float MostLate = 0.1f;
    /// <summary>The driver is braking already (as Jack's count-down takes it): no more count-down beeps for this zone.</summary>
    public const float BrakingAlready = 0.30f;

    /// <summary>A target at or over this is the continuous tone (the trace's peak is rounded to 5%, so 100% is 1.0).</summary>
    public const float ContinuousFrom = 0.975f;
    /// <summary>Under this target the beeps stop: the release.</summary>
    public const float SilentBelow = 0.08f;
    /// <summary>Seconds from one beep to the next at a light target (<see cref="SlowAt"/> and below) and at a hard one (<see cref="FastAt"/>).</summary>
    public const float SlowestInterval = 0.5f, FastestInterval = 0.08f;
    public const float SlowAt = 0.10f, FastAt = 0.95f;

    /// <summary>Seconds from "play" to the driver's ear (Jack's AudioLatency plus his CueShift); 0 for a recording.</summary>
    public float Latency { get; set; } = 0.15f;

    private int _turn = -1;
    private float _lastGap = float.MaxValue;
    private int _done;
    private float _gapSeen = float.NaN, _gapSeenAt;

    private static readonly IReadOnlyList<BrakeCountBeep> None = Array.Empty<BrakeCountBeep>();

    public void Reset()
    {
        _turn = -1;
        _lastGap = float.MaxValue;
        _done = 0;
        _gapSeen = float.NaN;
    }

    /// <summary>
    /// The count-down beeps due now for the brake point ahead (<see cref="BrakeTrainer.NextBrake"/>). <paramref name="hold"/>:
    /// someone else has the air for this brake point (Jack counting down to it himself, the spotter): its beeps are left out.
    /// <paramref name="now"/>: any clock in seconds, for a lap distance that did not move since the frame before.
    /// </summary>
    public IReadOnlyList<BrakeCountBeep> Count((int Turn, float Gap)? next, float speed, float brake, bool hold, float now)
    {
        if (next is not { } n)
        {
            _turn = -1;
            _gapSeen = float.NaN;
            return None;
        }
        // Another brake point, or the same one a lap later
        if (n.Turn != _turn || n.Gap > _lastGap + 20f)
        {
            _turn = n.Turn;
            _done = 0;
            _gapSeen = float.NaN;
        }
        _lastGap = n.Gap;
        // The same gap as before: the game has not moved the car yet; it has moved on at its speed since the gap was new
        float gap = n.Gap;
        if (gap == _gapSeen) gap = Math.Max(0f, gap - speed * Math.Clamp(now - _gapSeenAt, 0f, 0.5f));
        else { _gapSeen = gap; _gapSeenAt = now; }
        if (_done >= Counts || speed < 5f) return None;

        float timeTo = gap / speed;
        List<BrakeCountBeep>? due = null;
        while (_done < Counts)
        {
            int k = _done + 1;
            float delay = timeTo - ((Counts - k) * CountSpacing + Latency);
            if (delay > FrameAhead) break;
            _done++;
            if (delay < -MostLate || hold || brake >= BrakingAlready) continue;
            (due ??= new()).Add(new BrakeCountBeep(k, Math.Max(0f, delay)));
        }
        return due ?? None;
    }

    /// <summary>
    /// Seconds from one beep to the next for this meter: null for silence (not braking, or the target bled off to the release),
    /// 0 for the continuous tone (a target of 100%).
    /// </summary>
    public static float? Interval(BrakeMeterState? meter) =>
        meter is { Phase: BrakeMeterPhase.Braking } m ? IntervalFor(m.Target) : null;

    /// <summary>
    /// Seconds between the beeps for a target pressure: <see cref="SlowestInterval"/> at <see cref="SlowAt"/>, down to
    /// <see cref="FastestInterval"/> at <see cref="FastAt"/>, evenly on a log scale (each 10% of pressure the same step in rhythm,
    /// as the ear hears it); the continuous tone from <see cref="ContinuousFrom"/>, silence under <see cref="SilentBelow"/>.
    /// </summary>
    public static float? IntervalFor(float target)
    {
        if (float.IsNaN(target) || target < SilentBelow) return null;
        if (target >= ContinuousFrom) return 0f;
        float f = Math.Clamp((target - SlowAt) / (FastAt - SlowAt), 0f, 1f);
        return SlowestInterval * MathF.Pow(FastestInterval / SlowestInterval, f);
    }

    /// <summary>How long one beep of the rhythm lasts: a little under half the interval, between 25 and 60 ms.</summary>
    public static float PulseLength(float interval) => Math.Clamp(interval * 0.45f, 0.025f, 0.06f);
}
