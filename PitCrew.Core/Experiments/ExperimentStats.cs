namespace PitCrewSharp.Core.Experiments;

/// <summary>
/// The difference between the two variants of a proef (Docs/PROEF-VAN-DE-WEEK.md) in one measure, with the noise it is read
/// against.
/// </summary>
/// <param name="Difference">Variant B minus variant A (medians), in the unit of the measure.</param>
/// <param name="Noise">The standard error of that difference: two medians from their own spread.</param>
public readonly record struct VariantEffect(float Difference, float Noise, int CountA, int CountB)
{
    /// <summary>
    /// The difference is at least twice its noise, the rule of Carlo's stint comparison (GripEnvelope.Compare), so a proef
    /// never names what the laps cannot carry. The noise of a few passes is itself uncertain, and "twice" then calls a
    /// difference where there is none too often (simulated, 26 Oct: 10% false alarms at 6 passes a variant, 7% at 13), so
    /// <see cref="ExperimentStats.Compare"/> has already widened the noise for small counts to keep that near 5%.
    /// </summary>
    public bool Clear => Noise > 0 && MathF.Abs(Difference) >= 2f * Noise;
}

/// <summary>
/// The arithmetic behind a proef: medians and their spread (robust against the one pass where something else happened),
/// the difference between two variants, how many passes it takes to see a difference of a given size, and the sign test
/// that decides when a group of drivers points the same way.
/// </summary>
public static class ExperimentStats
{
    /// <summary>The median distance from the median, scaled to a standard deviation (×1.4826).</summary>
    public const float MadToSd = 1.4826f;

    /// <summary>The standard error of a median is about this many times that of a mean (√(π/2)).</summary>
    public const float MedianEfficiency = 1.2533f;

    public static float Median(IReadOnlyList<float> values)
    {
        if (values.Count == 0) return float.NaN;
        var v = values.OrderBy(x => x).ToList();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2f;
    }

    /// <summary>The spread as a standard deviation, from the median distance to the median. NaN with fewer than two values.</summary>
    public static float Spread(IReadOnlyList<float> values)
    {
        if (values.Count < 2) return float.NaN;
        float m = Median(values);
        return Median(values.Select(x => MathF.Abs(x - m)).ToList()) * MadToSd;
    }

    /// <summary>The standard error of the median of these values.</summary>
    public static float MedianError(IReadOnlyList<float> values) =>
        values.Count < 2 ? float.NaN : MedianEfficiency * Spread(values) / MathF.Sqrt(values.Count);

    /// <summary>
    /// How much wider the noise of a median of <paramref name="n"/> passes is taken: 1 + 1.5/n, so that "twice the noise"
    /// is about 2 + 3/n standard errors. Simulated (26 Oct) for normal passes, that keeps false alarms near 5% from four
    /// passes up (2.5 at six, 2.3 at ten, 2.1 at thirty).
    /// </summary>
    public static float SmallCountWidening(int n) => 1f + 1.5f / Math.Max(1, n);

    /// <summary>
    /// B against A, or null when either has fewer than <paramref name="minEach"/> values. A spread of zero (the same value
    /// every time, or too few distinct values) gives no noise and so never a clear difference.
    /// </summary>
    public static VariantEffect? Compare(IReadOnlyList<float> a, IReadOnlyList<float> b, int minEach = 3)
    {
        if (a.Count < minEach || b.Count < minEach) return null;
        float ea = MedianError(a), eb = MedianError(b);
        float noise = MathF.Sqrt(ea * ea + eb * eb) * SmallCountWidening(Math.Min(a.Count, b.Count));
        return new VariantEffect(Median(b) - Median(a), float.IsNaN(noise) ? 0f : noise, a.Count, b.Count);
    }

    /// <summary>
    /// Several effects of the same kind (one per corner) as one: weighted by how sure each is (inverse variance). Effects
    /// without noise are left out. Null when none is left.
    /// </summary>
    public static VariantEffect? Pool(IEnumerable<VariantEffect> effects)
    {
        double sum = 0, weights = 0;
        int a = 0, b = 0;
        foreach (var e in effects)
        {
            if (!(e.Noise > 0)) continue;
            double w = 1.0 / (e.Noise * e.Noise);
            sum += w * e.Difference;
            weights += w;
            a += e.CountA;
            b += e.CountB;
        }
        if (weights <= 0) return null;
        return new VariantEffect((float)(sum / weights), (float)Math.Sqrt(1.0 / weights), a, b);
    }

    /// <summary>
    /// Passes per variant for a difference of <paramref name="effect"/> to come out clear about half the time, when one
    /// pass varies by <paramref name="sd"/>: n ≥ 2 · (2 · w(n) · 1.25 · sd / effect)², with the widening w(n) of
    /// <see cref="SmallCountWidening"/>. More passes make it clear more often.
    /// </summary>
    public static int PassesNeeded(float sd, float effect)
    {
        if (!(sd > 0) || !(MathF.Abs(effect) > 0)) return int.MaxValue;
        double ratio = MedianEfficiency * sd / Math.Abs(effect);
        int n = 2;
        for (int i = 0; i < 30; i++)
        {
            double need = 2.0 * Math.Pow(2.0 * SmallCountWidening(n) * ratio, 2);
            int next = (int)Math.Ceiling(Math.Max(2.0, need));
            if (next == n) break;
            n = Math.Min(next, 100000);
        }
        return n;
    }

    /// <summary>
    /// The two-sided sign test: the chance that this many drivers or more point one way when the change does nothing
    /// (each driver a coin toss). Drivers without a measurable difference are not counted.
    /// </summary>
    public static double SignTest(int up, int down)
    {
        int n = up + down;
        if (n == 0) return 1.0;
        int k = Math.Max(up, down);
        double tail = 0;
        for (int i = k; i <= n; i++) tail += Binomial(n, i);
        return Math.Min(1.0, 2.0 * tail / Math.Pow(2, n));
    }

    private static double Binomial(int n, int k)
    {
        double r = 1;
        for (int i = 1; i <= k; i++) r = r * (n - k + i) / i;
        return r;
    }
}
