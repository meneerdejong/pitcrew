namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The engine of one car in one game, measured: what it delivers at the wheels at every engine speed, per kilogram, from
/// the full-throttle frames of every PitCrew driver who drove it (Server/tools/archive/car_power.py, run by the night).
/// No game file is read for it. Where the game gives the engine torque in its telemetry (Automobilista 2) the shape of
/// the curve is the game's own; the measurement was checked against that: over 151 gear pairs the shift point it gives
/// is a median 25 rpm from the one the game's torque gives (11 November 2026).
///
/// Where to shift up follows from the curve and the gear ratios alone. At the same road speed the air is the same in
/// both gears, so staying in the gear pays for as long as the engine gives more power at this engine speed than at the
/// one it would drop to (<see cref="ShiftRpm"/>). Most engines pull to the limiter in the low gears; some are past their
/// best well before it, and almost every driver holds those too long.
/// </summary>
public sealed class CarPower
{
    /// <summary>The curve, rising engine speed: W/kg at the wheels.</summary>
    public IReadOnlyList<(float Rpm, float Wkg)> Curve { get; init; } = Array.Empty<(float, float)>();
    /// <summary>The curve is measured up to here: the limiter, or as far as anyone held full throttle.</summary>
    public float RpmTo { get; init; }
    public float PeakRpm { get; init; }
    public float PeakWkg { get; init; }
    /// <summary>The curve's shape is the game's own engine torque (the measurement only set its level).</summary>
    public bool FromGame { get; init; }
    public int Sessions { get; init; }
    public LimitConfidence Confidence { get; init; }
    /// <summary>Engine speed per road speed (rpm per m/s) in each gear: the median over the sessions measured. A car with
    /// ratios in its setup differs from this; the app prefers what it sees in the session itself (<see cref="DrivenRatios"/>).</summary>
    public IReadOnlyDictionary<int, float> Gears { get; init; } = new Dictionary<int, float>();
    /// <summary>The night's own shift points with those ratios (gear left, rpm): only the gears to shift before the top.</summary>
    public IReadOnlyDictionary<int, int> NightShift { get; init; } = new Dictionary<int, int>();

    /// <summary>The same numbers as car_power.py: the search step, and how far under the top of the measurement a shift point counts as "before the limiter".</summary>
    public const float ShiftStep = 25f, EarlyBy = 0.015f, EarlyByRpm = 100f;

    /// <summary>The power at this engine speed (W/kg): straight between the points, flat outside them.</summary>
    public float At(float rpm)
    {
        if (Curve.Count == 0) return float.NaN;
        if (rpm <= Curve[0].Rpm) return Curve[0].Wkg;
        for (int i = 1; i < Curve.Count; i++)
        {
            if (rpm > Curve[i].Rpm) continue;
            var (r0, p0) = Curve[i - 1];
            var (r1, p1) = Curve[i];
            return r1 > r0 ? p0 + (p1 - p0) * (rpm - r0) / (r1 - r0) : p1;
        }
        return Curve[^1].Wkg;
    }

    /// <summary>
    /// The engine speed to shift up at when the next gear drops the engine to <paramref name="ratio"/> of its speed (0.78
    /// for a wide step, 0.9 for a close one), or null when the engine is still worth more in this gear at the top of what
    /// was measured: take it to the limiter.
    /// </summary>
    public float? ShiftRpm(float ratio)
    {
        if (Curve.Count < 6 || !(ratio > 0.5f && ratio < 0.98f)) return null;
        for (float rpm = RpmTo; rpm * ratio > Curve[0].Rpm; rpm -= ShiftStep)
        {
            if (At(rpm) < At(rpm * ratio)) continue;
            return rpm >= RpmTo - MathF.Max(EarlyByRpm, EarlyBy * RpmTo) ? null : rpm;
        }
        return null;
    }

    /// <summary>
    /// What the engine gives at this engine speed against what it would give in the next gear at the same road speed, as a
    /// share: +0.08 is 8% more in this gear (stay), -0.08 is 8% less (the shift is overdue). NaN without a curve.
    /// </summary>
    public float Edge(float rpm, float ratio)
    {
        float here = At(rpm), next = At(rpm * ratio);
        return next > 0f ? here / next - 1f : float.NaN;
    }

    public override string ToString() =>
        FormattableString.Invariant($"peak {PeakWkg:0} W/kg at {PeakRpm:0} rpm, measured to {RpmTo:0}, {(FromGame ? "the game's torque" : "measured")}, {Sessions} sessions, {Confidence}");
}

/// <summary>
/// The gear ratios as the session shows them: per gear the engine speed per road speed (rpm per m/s), the median of the
/// frames in which the car is driven in that gear. From second gear up (first is the clutch and wheelspin), as the night's
/// measurement. A setup with another final drive or other ratios is seen within a few seconds per gear.
/// </summary>
public sealed class DrivenRatios
{
    public const int MinSamples = 40;
    private const int Keep = 160, MinGear = 2, MedianEvery = 20;
    private const float MinSpeed = 12f, MinRpm = 500f;

    private sealed class Ring
    {
        public readonly float[] Values = new float[Keep];
        public int Count, Next, SinceMedian;
        public float Median = float.NaN;
    }

    private readonly Dictionary<int, Ring> _gears = new();

    public void Reset() => _gears.Clear();

    /// <summary>One telemetry frame. Only frames under drive count: throttle open, no brake, at speed.</summary>
    public void Add(int gear, float rpm, float speed, float throttle, float brake)
    {
        if (gear < MinGear || speed < MinSpeed || rpm < MinRpm || throttle < 0.5f || brake > 0.02f) return;
        float ratio = rpm / speed;
        if (!float.IsFinite(ratio) || ratio <= 0f) return;
        if (!_gears.TryGetValue(gear, out var ring)) _gears[gear] = ring = new Ring();
        ring.Values[ring.Next] = ratio;
        ring.Next = (ring.Next + 1) % Keep;
        if (ring.Count < Keep) ring.Count++;
        if (++ring.SinceMedian >= MedianEvery || (ring.Count == MinSamples && float.IsNaN(ring.Median)))
        {
            ring.SinceMedian = 0;
            var sorted = ring.Values.AsSpan(0, ring.Count).ToArray();
            Array.Sort(sorted);
            ring.Median = sorted[sorted.Length / 2];
        }
    }

    /// <summary>Engine speed per road speed in this gear (rpm per m/s), or null while too few frames were seen.</summary>
    public float? Of(int gear) =>
        _gears.TryGetValue(gear, out var ring) && ring.Count >= MinSamples && !float.IsNaN(ring.Median) ? ring.Median : null;
}

/// <summary>
/// Where the driver shifts up: the engine speed on the last frame before the next gear, when the throttle had been held
/// (0.4 s at 95% or more, no brake). A frame or two of neutral between the gears, as some games show, is looked through.
/// </summary>
public sealed class ShiftWatch
{
    private const float HeldSeconds = 0.4f, FullFrom = 0.95f, MinSpeed = 12f, NeutralFor = 0.5f;
    private const int Most = 400;

    private readonly List<(int Gear, float Rpm)> _shifts = new();
    private float _fullSince = float.NaN;
    private int _gear;
    private float _rpm, _time;
    private bool _held;
    private (int Gear, float Rpm, float At)? _throughNeutral;

    public IReadOnlyList<(int Gear, float Rpm)> Shifts => _shifts;

    public void Reset()
    {
        _shifts.Clear();
        _fullSince = float.NaN;
        _gear = 0;
        _held = false;
        _throughNeutral = null;
    }

    /// <summary>One telemetry frame; <paramref name="time"/> in seconds on any steady clock.</summary>
    public void Add(float time, int gear, float rpm, float speed, float throttle, float brake)
    {
        if (gear != _gear && _gear >= 2)
        {
            if (gear == _gear + 1 && _held) Note(_gear, _rpm);
            else if (gear == 0 && _held) _throughNeutral = (_gear, _rpm, time);
        }
        else if (gear != _gear && _gear == 0 && _throughNeutral is { } left)
        {
            if (gear == left.Gear + 1 && time - left.At <= NeutralFor) Note(left.Gear, left.Rpm);
            _throughNeutral = null;
        }

        bool full = throttle >= FullFrom && brake < 0.02f;
        if (!full) _fullSince = float.NaN;
        else if (float.IsNaN(_fullSince)) _fullSince = time;
        _held = full && time - _fullSince >= HeldSeconds && speed > MinSpeed && rpm > 500f;
        _gear = gear;
        _rpm = rpm;
        _time = time;
    }

    private void Note(int gear, float rpm)
    {
        if (_shifts.Count >= Most) _shifts.RemoveAt(0);
        _shifts.Add((gear, rpm));
    }
}

public enum ShiftVerdictKind { None, Late, Early }

/// <param name="Gear">The gear the example is from (the one with the most shifts among those that are off).</param>
/// <param name="BestRpm">Where that gear is best left; for a gear that goes to the limiter, just under the top of the measurement.</param>
/// <param name="DrivenRpm">Where the driver leaves it (the median).</param>
/// <param name="Cost">What it gives away at the moment of the shift, as a share of the power (0.08 = 8%).</param>
public readonly record struct ShiftVerdict(ShiftVerdictKind Kind, int Gear, float BestRpm, float DrivenRpm, float Cost, int Shifts);

/// <summary>
/// The driver's shifting held against the engine: does he hold the gears too long (the next gear would have given more
/// for a while already), or shift too early (the gear still had more to give)? Judged in power, not in rpm: on a flat
/// stretch of the curve 300 rpm either way costs nothing and is not worth a word.
/// </summary>
public static class ShiftAdvice
{
    /// <summary>A gear counts from this many shifts, the session from this many in all.</summary>
    public const int MinShiftsGear = 3, MinShifts = 8;
    /// <summary>From this share of the power given away at the shift it is worth saying.</summary>
    public const float WorthSaying = 0.04f;
    /// <summary>
    /// And only when the shift is this far from the point (rpm, or this share of it when that is more). On a peaky engine
    /// 150 rpm past the point already reads as 4% at that instant, but it lasts a tenth of a second: a few thousandths per
    /// shift. 500 rpm late costs ten times that on every straight.
    /// </summary>
    public const float WorthRpm = 200f, WorthShare = 0.03f;

    /// <summary>Nobody is told to hold a gear past this share of the game's own maximum engine speed (where the HUD's light comes on anyway).</summary>
    public const float NeverPast = 0.97f;

    /// <param name="ratio">For a gear: what the next gear drops the engine speed to (0.8), or null when not known.</param>
    /// <param name="maxRpm">The game's own maximum engine speed for the car, 0 when it gives none.</param>
    public static ShiftVerdict Judge(CarPower power, Func<int, float?> ratio, IReadOnlyList<(int Gear, float Rpm)> shifts, float maxRpm = 0f)
    {
        if (shifts.Count < MinShifts || power.Curve.Count < 6) return default;
        ShiftVerdict late = default, early = default;
        foreach (var group in shifts.GroupBy(s => s.Gear))
        {
            var rpms = group.Select(s => s.Rpm).OrderBy(x => x).ToList();
            if (rpms.Count < MinShiftsGear || ratio(group.Key) is not { } r || !(r > 0.5f && r < 0.98f)) continue;
            float driven = rpms[rpms.Count / 2];
            float? best = power.ShiftRpm(r);
            // A gear that goes to the limiter: "best" is the top of what was measured, less the margin a driver needs
            float target = best ?? power.RpmTo - MathF.Max(CarPower.EarlyByRpm, CarPower.EarlyBy * power.RpmTo);
            if (maxRpm > 0f) target = MathF.Min(target, NeverPast * maxRpm);
            float edge = power.Edge(MathF.Min(driven, power.RpmTo), r);
            if (float.IsNaN(edge)) continue;
            float far = MathF.Max(WorthRpm, WorthShare * target);
            if (best is { } b && driven - b >= far && -edge >= WorthSaying)
            {
                if (rpms.Count > late.Shifts) late = new ShiftVerdict(ShiftVerdictKind.Late, group.Key, b, driven, -edge, rpms.Count);
            }
            else if (target - driven >= far && edge >= WorthSaying)
            {
                if (rpms.Count > early.Shifts) early = new ShiftVerdict(ShiftVerdictKind.Early, group.Key, target, driven, edge, rpms.Count);
            }
        }
        // Late in one gear and early in another is a driver shifting on his own marker, not a habit to name
        if (late.Kind != ShiftVerdictKind.None && early.Kind != ShiftVerdictKind.None) return default;
        return late.Kind != ShiftVerdictKind.None ? late : early;
    }
}

/// <summary>
/// What Carlo says when asked where to shift, worked out from the engine and the ratios: every gear to the limiter, one
/// engine speed for all, the low gears to the limiter and the high ones earlier, or a spread.
/// </summary>
public enum ShiftPlanKind { Unknown, Limiter, One, FromGear, Spread }

/// <param name="FromGear">For <see cref="ShiftPlanKind.FromGear"/>: the first gear to leave before the limiter.</param>
/// <param name="Rpm">The engine speed to shift at (for a spread: in the lowest gear that has one).</param>
/// <param name="RpmHigh">For a spread: in the highest gear that has one.</param>
public readonly record struct ShiftPlan(ShiftPlanKind Kind, int FromGear, int Rpm, int RpmHigh)
{
    /// <summary>Shift points this close together are said as one number.</summary>
    public const float SameWithin = 200f;

    /// <param name="points">Per gear left (rising): the engine speed to shift at, or null for "to the limiter".</param>
    public static ShiftPlan From(IReadOnlyList<(int Gear, float? Rpm)> points)
    {
        if (points.Count == 0) return default;
        var early = points.Where(p => p.Rpm != null).Select(p => (p.Gear, Rpm: p.Rpm!.Value)).ToList();
        if (early.Count == 0) return new ShiftPlan(ShiftPlanKind.Limiter, 0, 0, 0);
        float low = early.Min(p => p.Rpm), high = early.Max(p => p.Rpm);
        // The one number for several gears: the middle one, the lower of the two for an even count (too early costs less
        // than too late on an engine that is falling away)
        int middle = Hundred(early.Select(p => p.Rpm).OrderBy(x => x).ElementAt((early.Count - 1) / 2));
        bool lowGearsToLimiter = points[0].Rpm == null;
        // The gears that have a point are the top ones, with the lower ones going to the limiter: "from fourth up"
        if (lowGearsToLimiter && points.SkipWhile(p => p.Rpm == null).All(p => p.Rpm != null))
            return new ShiftPlan(ShiftPlanKind.FromGear, early[0].Gear, middle, 0);
        if (high - low <= SameWithin || early.Count == 1)
            return new ShiftPlan(ShiftPlanKind.One, 0, middle, 0);
        return new ShiftPlan(ShiftPlanKind.Spread, 0, Hundred(early[0].Rpm), Hundred(early[^1].Rpm));
    }

    /// <summary>An engine speed as it is said: to the hundred.</summary>
    public static int Hundred(float rpm) => (int)(MathF.Round(rpm / 100f, MidpointRounding.AwayFromZero) * 100f);
}
