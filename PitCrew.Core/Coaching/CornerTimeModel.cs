namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What a difference in one corner is worth in time, from 33,150 real corner passes of all PitCrew drivers (pace research of
/// 23 Oct 2026, Docs/RESEARCH-PACE-2026-10-23.md §3.2). Within the same driver and corner, section time went with:
/// the speed at the slowest point, the brake point and the point of full throttle. The cost per unit falls with the speed of
/// the corner: a km/h in a hairpin is worth more than in a fast sweeper.
///
/// Out of sample (driver against the fastest driver) the formula ranks laps at r = 0.88 and has the right scale per corner
/// (slope 1.14). It only covers braking corners and what these three points explain (R² about 0.3 per pass), so Jack says
/// "about".
/// </summary>
public static class CornerTimeModel
{
    // Band centres (slowest point, km/h) and the seconds per unit there: per km/h at the slowest point, per metre of brake
    // point, per metre of full throttle. Bands of the research: below 90, 90-130, 130-170, above 170 km/h.
    private static readonly float[] Kph = { 70f, 110f, 150f, 190f };
    private static readonly float[] PerKph = { 0.038f, 0.026f, 0.023f, 0.015f };
    private static readonly float[] PerMetreBrake = { 0.0027f, 0.0017f, 0.0018f, 0.0011f };
    private static readonly float[] PerMetreThrottle = { 0.0034f, 0.0025f, 0.0013f, 0.0008f };

    /// <summary>Below this a time is not worth saying.</summary>
    public const float Worth = 0.03f;

    /// <summary>Seconds per km/h at the slowest point, for a corner whose slowest point is <paramref name="apexKph"/>.</summary>
    public static float SecondsPerKph(float apexKph) => Interp(apexKph, PerKph);
    /// <summary>Seconds per metre that the brake point is earlier (or later and still making the corner).</summary>
    public static float SecondsPerMetreBrake(float apexKph) => Interp(apexKph, PerMetreBrake);
    /// <summary>Seconds per metre that full throttle comes later.</summary>
    public static float SecondsPerMetreThrottle(float apexKph) => Interp(apexKph, PerMetreThrottle);

    /// <summary>
    /// The time a finding costs, or null for a kind the formula does not cover. <paramref name="apexKph"/> is the slowest
    /// point of the pass it is measured against.
    /// </summary>
    public static float? Seconds(FindingKind kind, float value, float apexKph) => kind switch
    {
        FindingKind.ApexSlow => value * SecondsPerKph(apexKph),
        FindingKind.BrakeEarly => value * SecondsPerMetreBrake(apexKph),
        FindingKind.ThrottleLate or FindingKind.ThrottleTimid => value * SecondsPerMetreThrottle(apexKph),
        _ => null,
    };

    private static float Interp(float x, float[] ys)
    {
        if (x <= Kph[0]) return ys[0];
        for (int i = 1; i < Kph.Length; i++)
            if (x <= Kph[i])
            {
                float f = (x - Kph[i - 1]) / (Kph[i] - Kph[i - 1]);
                return ys[i - 1] + f * (ys[i] - ys[i - 1]);
            }
        return ys[^1];
    }
}
