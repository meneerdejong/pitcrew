using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What one corner asks of the car: the hardest cornering of the driver's usual pass, as a share of what the car holds at
/// that speed (<see cref="CarLimit.LatAt"/>). 1 = all of it.
/// </summary>
/// <param name="Kph">The speed where the pass corners hardest.</param>
/// <param name="Passes">How many passes of this session it is the median of.</param>
public readonly record struct CornerUse(int Turn, GripBand Band, float Kph, float Share, int Passes);

/// <summary>What the driver uses of the car in one kind of corner (the median over its corners), or under braking.</summary>
public readonly record struct BandUse(GripBand Band, float Share, int Corners);

public enum LimitVerdictKind
{
    /// <summary>Nothing to say: no limit for this car, too few passes, or nothing stands out.</summary>
    None,
    /// <summary>One kind of corner where the driver uses clearly less of the car than in the others.</summary>
    CornersWeak,
    /// <summary>The corners are used, the brakes are not.</summary>
    BrakingWeak,
    /// <summary>The same share of the car in every kind of corner, and on the brakes: the time left is not in more commitment.</summary>
    AllUsed,
}

/// <summary>What <see cref="LimitUse.Judge"/> makes of a session against the car.</summary>
/// <param name="Band">The band the verdict is about.</param>
/// <param name="Percent">
/// The share in use there, in percent of what the driver himself shows the car to hold in his best kind of corner (see
/// <see cref="LimitUse"/>): "84" is 84% of the grip the car has at that speed, on these tyres, today.
/// </param>
/// <param name="Bands">Every band that could be measured (cornering bands, and braking when it could), for the log.</param>
/// <param name="Corners">Every corner that could be measured.</param>
public sealed record LimitVerdict(LimitVerdictKind Kind, GripBand Band, float Percent, IReadOnlyList<BandUse> Bands, IReadOnlyList<CornerUse> Corners)
{
    public static readonly LimitVerdict Nothing = new(LimitVerdictKind.None, default, float.NaN, Array.Empty<BandUse>(), Array.Empty<CornerUse>());

    /// <summary>
    /// The share in use in a band, in percent of the driver's best kind of corner (what <see cref="Percent"/> is for the
    /// verdict's own band); NaN when the band or a cornering band could not be measured.
    /// </summary>
    public float RelativePercent(GripBand band)
    {
        float best = float.NaN, own = float.NaN;
        foreach (var b in Bands)
        {
            if (b.Band == band) own = b.Share;
            if (b.Band != GripBand.Braking && (float.IsNaN(best) || b.Share > best)) best = b.Share;
        }
        return best > 0 ? own / best * 100f : float.NaN;
    }

    public override string ToString() =>
        Kind + (Kind is LimitVerdictKind.None or LimitVerdictKind.AllUsed ? "" : $" {Band} {Percent:F0}%") + " ["
        + string.Join(", ", Bands.Select(b => $"{b.Band} {b.Share * 100:F0}% ({b.Corners})")) + "] "
        + string.Join(" ", Corners.Select(c => $"T{c.Turn}:{c.Kph:F0}km/h={c.Share * 100:F0}%"));
}

/// <summary>
/// How much of the car the driver uses, corner by corner: the hardest cornering of his usual pass against what the car holds
/// at that speed (<see cref="CarLimit"/>, the car as every PitCrew driver drove it), and the hardest braking of each real
/// braking zone against what the car stops with at that speed.
///
/// Per corner and not per lap: a lap whose only fast corners are flat kinks (Laguna Seca) shows little cornering force above
/// 160 km/h whoever drives it, and a flowing lap with two real stops (Suzuka) little braking; a count over the whole lap
/// called both a careful driver (the owner's recorded sessions, replayed 10 November 2026).
///
/// The level of the driver and the car's record can differ for reasons that are not the driver: a harder tyre, a full tank, a
/// cold track, less wing, a record made by few. So the verdict never rests on the level. The driver's best kind of corner is
/// taken as what the car holds today, and a kind of corner is weak when it is clearly behind that one, in the same session on
/// the same tyres: that difference is his. What the car's record adds is the shape: how much more it holds at 200 km/h than
/// at 100, the grip that comes from the air and has to be trusted before it is felt.
/// </summary>
public static class LimitUse
{
    /// <summary>Valid passes of a corner in the session before it counts.</summary>
    public const int MinPasses = 3;
    /// <summary>A kind of corner is weak from this share of the driver's best kind down (two corners or more of that kind)...</summary>
    public const float WeakBelow = 0.90f;
    /// <summary>...and when it is one corner only, which may be a crest or an off-camber one, from this.</summary>
    public const float WeakBelowSingle = 0.85f;
    /// <summary>Whatever the others do, a kind of corner at this share of the car's own record or more is not weak.</summary>
    public const float NotWeakFrom = 0.97f;
    /// <summary>
    /// Braking is weak from this share of the driver's best kind of corner down. Further off than a corner has to be: braking
    /// varies more from lap to lap, and a zone that runs downhill shows less deceleration for the same work of the tyres (the
    /// slope is not in the measure; Laguna Seca's zones came out at 0.85 for a driver who braked normally).
    /// </summary>
    public const float BrakingWeakBelow = 0.82f;
    /// <summary>From this share in every kind of corner (and 0.90 on the brakes) the driver uses the car evenly.</summary>
    public const float AllFrom = 0.95f;
    /// <summary>"All used" is only said when the best kind of corner is at least this share of the car's own record.</summary>
    public const float AllNeedsLevel = 0.90f;
    /// <summary>A braking zone counts when the car loses at least this share of its speed in it (a real stop, not a dab).</summary>
    public const float RealStopShare = 0.25f;

    private static readonly GripBand[] CornerBands = { GripBand.Slow, GripBand.Medium, GripBand.Fast };

    /// <summary>The car's record can carry a verdict: its own with medium confidence, or its class's with high (the shape of a class is shared).</summary>
    public static bool Usable(CarLimit? limit) =>
        limit != null && limit.Lat.Count >= 3 && limit.Confidence >= (limit.FromClass ? LimitConfidence.High : LimitConfidence.Medium);

    /// <summary>A corner the driver brakes or lifts for: one the car's grip decides, not the throttle pedal.</summary>
    public static bool SlowsFor(CornerRun run) => run.Braked || run.LiftPoint != null;

    /// <summary>
    /// A corner of its own: the driver really slows for it, picks the throttle up again in it and leaves it faster than its
    /// slowest point. A kink in the braking zone of the next corner (Zandvoort's Gerlach before Hugenholtz) is driven through
    /// on the brakes, and a curve the car accelerates through with a breath off the throttle (the Hunserug after it) is the
    /// engine's, not the tyres': their cornering force says nothing about what the driver dares.
    /// </summary>
    public static bool OwnCorner(CornerRun run) =>
        SlowsFor(run) && run.ThrottleOn != null && run.ExitSpeed > run.MinSpeed + 0.5f && run.EntrySpeed - run.MinSpeed >= SlowsBy;

    /// <summary>The car loses at least this much speed (m/s) into a corner of its own.</summary>
    public const float SlowsBy = 1.5f;

    /// <summary>
    /// "All of the car is used" can be said: the car's own record, made by enough drivers. With a record made by one or two,
    /// the driver may be most of it himself (the owner's own sessions are a third of the archive), and he would be told he is
    /// on the limit of a car nobody else has explored.
    /// </summary>
    public static bool CanSayAllUsed(CarLimit limit) => !limit.FromClass && limit.Confidence == LimitConfidence.High;

    /// <summary>
    /// The corners of a session against the car: per corner the median over its valid passes that were a corner of their own
    /// (<see cref="OwnCorner"/>) with no other car in them, each against what the car holds at that speed under the load the
    /// road put on the tyres there (<see cref="CarLimit.HoldsAt"/>).
    /// </summary>
    public static List<CornerUse> Corners(CarLimit limit, IEnumerable<IReadOnlyList<CornerRun>> runsPerTurn)
    {
        var corners = new List<CornerUse>();
        foreach (var runs in runsPerTurn)
        {
            var shares = new List<float>();
            var speeds = new List<float>();
            foreach (var r in runs)
            {
                if (!r.Valid || r.InTraffic || !OwnCorner(r) || float.IsNaN(r.PeakLat) || float.IsNaN(r.PeakLatSpeed) || r.PeakLat <= 0) continue;
                float holds = limit.HoldsAt(r.PeakLatSpeed * 3.6f, r.PeakLatVert);
                if (float.IsNaN(holds) || holds <= 0) continue;
                shares.Add(r.PeakLat / holds);
                speeds.Add(r.PeakLatSpeed);
            }
            if (shares.Count < MinPasses) continue;
            float speed = Median(speeds);
            corners.Add(new CornerUse(runs[0].TurnNumber, GripEnvelope.CorneringBand(speed), speed * 3.6f, Median(shares), shares.Count));
        }
        return corners;
    }

    /// <summary>
    /// The braking of a session against the car: per real braking zone the median over its passes of the hardest deceleration
    /// against what the car stops with at that speed; over the zones the upper quartile, since the hardest stops show what the
    /// driver dares. NaN with fewer than two zones.
    /// </summary>
    public static float Braking(CarLimit limit, IEnumerable<IReadOnlyList<CornerRun>> runsPerTurn, out int zones)
    {
        var perZone = new List<float>();
        foreach (var runs in runsPerTurn)
        {
            var shares = new List<float>();
            foreach (var r in runs)
            {
                if (!r.Valid || r.InTraffic || !r.Braked || float.IsNaN(r.PeakDecel) || float.IsNaN(r.PeakDecelSpeed)) continue;
                if (r.EntrySpeed < 25f || r.EntrySpeed - r.MinSpeed < RealStopShare * r.EntrySpeed) continue;
                float stops = limit.BrakeAt(r.PeakDecelSpeed * 3.6f);
                if (float.IsNaN(stops) || stops <= 0) continue;
                shares.Add(r.PeakDecel / stops);
            }
            if (shares.Count >= MinPasses) perZone.Add(Median(shares));
        }
        zones = perZone.Count;
        if (perZone.Count < 2) return float.NaN;
        perZone.Sort();
        return perZone[Math.Min(perZone.Count - 1, (int)MathF.Ceiling(0.75f * (perZone.Count - 1)))];
    }

    /// <summary>The verdict over a session's passes (per turn, as the corner coach keeps them).</summary>
    public static LimitVerdict Judge(CarLimit? limit, IEnumerable<IReadOnlyList<CornerRun>> runsPerTurn)
    {
        if (!Usable(limit)) return LimitVerdict.Nothing;
        var all = runsPerTurn.Where(r => r.Count > 0).ToList();
        var corners = Corners(limit!, all);
        var bands = new List<BandUse>();
        foreach (var band in CornerBands)
        {
            var inBand = corners.Where(c => c.Band == band).Select(c => c.Share).ToList();
            if (inBand.Count > 0) bands.Add(new BandUse(band, Median(inBand), inBand.Count));
        }
        float braking = limit!.Brake.Count >= 3 ? Braking(limit, all, out int zones) : Zones(out zones);
        var cornerBands = bands.ToList();
        if (!float.IsNaN(braking)) bands.Add(new BandUse(GripBand.Braking, braking, zones));
        if (cornerBands.Count < 2) return new LimitVerdict(LimitVerdictKind.None, default, float.NaN, bands, corners);

        var best = cornerBands.MaxBy(b => b.Share);
        var weak = cornerBands.MinBy(b => b.Share);
        float rel = weak.Share / best.Share;
        if (rel <= (weak.Corners >= 2 ? WeakBelow : WeakBelowSingle) && weak.Share < NotWeakFrom)
            return new LimitVerdict(LimitVerdictKind.CornersWeak, weak.Band, rel * 100f, bands, corners);

        float relBraking = float.IsNaN(braking) ? float.NaN : braking / best.Share;
        if (!float.IsNaN(relBraking) && relBraking <= BrakingWeakBelow && braking < NotWeakFrom)
            return new LimitVerdict(LimitVerdictKind.BrakingWeak, GripBand.Braking, relBraking * 100f, bands, corners);

        // "All used" includes the brakes: with a brake curve for the car the stops must have been measured, or a session heard
        // "you use all of it" halfway and "your braking is weak" at its end (the owner's Suzuka practice, replayed 10 November).
        bool brakesUsed = limit.Brake.Count < 3 ? float.IsNaN(relBraking) || relBraking >= 0.90f : relBraking >= 0.90f;
        if (CanSayAllUsed(limit) && rel >= AllFrom && best.Share >= AllNeedsLevel && brakesUsed)
            return new LimitVerdict(LimitVerdictKind.AllUsed, weak.Band, rel * 100f, bands, corners);
        return new LimitVerdict(LimitVerdictKind.None, default, float.NaN, bands, corners);
    }

    /// <summary>The corner to start with in a weak band: the one whose usual pass asks the least of the car. Null without one.</summary>
    public static CornerUse? WeakestCorner(LimitVerdict verdict, GripBand band)
    {
        var inBand = verdict.Corners.Where(c => c.Band == band).ToList();
        return inBand.Count == 0 ? null : inBand.MinBy(c => c.Share);
    }

    private static float Zones(out int zones) { zones = 0; return float.NaN; }

    private static float Median(List<float> values)
    {
        var v = values.OrderBy(x => x).ToList();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2f;
    }
}
