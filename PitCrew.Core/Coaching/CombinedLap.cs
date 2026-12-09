namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// One driven lap on a grid of ten metres, from the start line: the clock and the speed on every edge, and where it was in
/// traffic or off the road. What <see cref="CombinedLap"/> works with; made from the session's trace (live, or an earlier
/// session played back), so it holds no more than a lap needs to be kept for a whole session and the sessions before it.
/// </summary>
public sealed class GridLap
{
    public const float Step = 10f;

    /// <summary>The lap time (s).</summary>
    public float Time { get; }
    /// <summary>Seconds since the line on every edge (edge e lies at e × <see cref="Step"/> metres); NaN where not known.</summary>
    public float[] T { get; }
    /// <summary>Speed on every edge (m/s); NaN where not known.</summary>
    public float[] V { get; }
    /// <summary>Per edge, for the ten metres after it: off the track, wide, in the pits, under yellow, or where the game
    /// took the lap away (track limits).</summary>
    public bool[] Spoiled { get; }
    /// <summary>Per edge: a car within about a second, or close in front (its tow, its braking).</summary>
    public bool[] Traffic { get; }
    /// <summary>A lap whose time counts: not through the pits, not taken away by the game.</summary>
    public bool Valid { get; }
    /// <summary>Where the lap comes from ("session", "history:412"): to tell how many sessions a combined lap is made of.</summary>
    public string Source { get; }
    /// <summary>The lap of its trace.</summary>
    public int Lap { get; }
    public int Size => V.Length;

    public GridLap(float time, float[] t, float[] v, bool[]? spoiled = null, bool[]? traffic = null, bool valid = true,
        string source = "session", int lap = 0)
    {
        Time = time;
        T = t;
        V = v;
        Spoiled = spoiled ?? new bool[v.Length];
        Traffic = traffic ?? new bool[v.Length];
        Valid = valid;
        Source = source;
        Lap = lap;
    }

    /// <summary>Lap <paramref name="lap"/> of a trace, line to line; null when the trace does not hold all of it in one piece.</summary>
    public static GridLap? From(SessionTrace trace, int lap, string source = "session")
    {
        float length = trace.TrackLength;
        if (length < 500f) return null;
        float u0 = lap * length;
        if (!trace.TryGetWindow(u0, u0 + length, out var w)) return null;
        float t0 = w.TimeAt(u0);
        float time = w.TimeAt(u0 + length) - t0;
        if (!(time > 0f)) return null;
        int n = (int)MathF.Floor(length / Step) + 1;
        var t = new float[n];
        var v = new float[n];
        var spoiled = new bool[n];
        var traffic = new bool[n];
        for (int e = 0; e < n; e++)
        {
            float u = u0 + e * Step;
            t[e] = w.TimeAt(u) - t0;
            v[e] = w.Speed[w.IndexAt(u)];
        }
        const byte spoil = SessionTrace.FlagInPit | SessionTrace.FlagOffTrack | SessionTrace.FlagWide | SessionTrace.FlagYellow;
        const byte near = SessionTrace.FlagTraffic | SessionTrace.FlagTow;
        int first = w.IndexAt(u0), last = w.IndexAt(u0 + length);
        bool invalid = (w.Flags[first] & SessionTrace.FlagInvalidated) != 0;
        for (int i = first; i <= last; i++)
        {
            int e = Math.Clamp((int)((w.UAt(i) - u0) / Step), 0, n - 1);
            byte f = w.Flags[i];
            if ((f & spoil) != 0) spoiled[e] = true;
            if ((f & near) != 0) traffic[e] = true;
            // Where the game takes the lap away is where the track limits were broken: that stretch is no example. The
            // rest of the lap keeps the flag and was driven like any other.
            bool now = (f & SessionTrace.FlagInvalidated) != 0;
            if (now && !invalid) spoiled[e] = true;
            invalid = now;
        }
        return new GridLap(time, t, v, spoiled, traffic, TrackCornerMap.IsCleanReferenceLap(w, w.Count), source, lap);
    }
}

/// <summary>
/// One piece of a combined lap: from where to where (m along the lap; <see cref="To"/> before <see cref="From"/> is across
/// the line), the time of the pass it is made of and the lap that pass comes from, what its joins add, its slowest speed
/// (m/s), and what the best lap did on the same piece (NaN when that lap could not be timed there).
/// </summary>
public sealed record CombinedPiece(float From, float To, float Time, float Join, GridLap Lap, float MinSpeed,
    float BestLapTime, float Gain, int Passes);

/// <summary>
/// The fastest corners put together into one lap (12 November 2026). The owner: "One player may have the fastest round but
/// he might not have the best corners ... We should be able to combine the fastest corners ... to create the fastest
/// theoretical lap. This should also work if there is only one player. Like when the player does not connect to the PitCrew
/// system and uses the program locally." This is that lap from the laps the app has itself: this session's and the earlier
/// sessions with the car here. The night does the same over every driver in the archive
/// (Server/tools/archive/combined_lap.py, read here as <see cref="FieldLap"/>); the rules are the same, and so are the
/// numbers on the same laps (tools/combined-lap-test).
///
///  - The lap is cut where a piece of work begins: a little before the braking point (or the lift) of a corner. So a piece
///    is a corner with the straight after it, the gain of a good exit lands in the same piece, and two pieces meet where
///    a car does the least: at speed, in a straight line, on the throttle. The piece across the line is the end of a lap
///    with the start of the same lap, so the pieces of one lap add up to its lap time.
///  - Per piece the quickest pass counts that a second pass backs up (ConfirmedBest's rule: one lucky or cut pass is no
///    target); not a pass off the track or under yellow, and not one in traffic while there are clean ones. The best lap's
///    own passes always count: that lap was driven.
///  - Where pieces of different laps meet, the lap has to be drivable. Arriving slower than the next pass set off: that
///    pass is driven that much slower until its own slowing down brings the two together (a slower car accelerates harder,
///    so keeping the gap is the careful side). Arriving faster: braking earlier. Both are added to the time. The chain of
///    passes with the least time in all is the combined lap, and it is never slower than the best lap.
///
/// Not in it: tyres, fuel and setup. It is the lap that was shown to be possible piece by piece. On the archive, of 123
/// drivers with twenty laps or more on one track, 34 drove the combined lap of their first half in their second half, and
/// those who got quicker at all closed nine tenths of the gap to it (median).
/// </summary>
public sealed class CombinedLap
{
    public const int MinEdges = 50;
    /// <summary>100 m: a shorter piece joins the one before it, and no piece starts this close to the line.</summary>
    public const int MinPieceBins = 10;
    public const int MaxCandidates = 4;
    public const int MaxLaps = 200;
    /// <summary>m/s on average over a piece: a quicker pass comes from missing frames.</summary>
    public const float MaxSpeed = 120f;
    /// <summary>m/s: two passes this close at a border need no join.</summary>
    public const float SameSpeed = 0.05f;
    public const float BrakeDefault = 9f, BrakeMin = 4f, BrakeMax = 40f;
    public const float SpeedFloor = 1f;

    private CombinedLap(float lapTime, GridLap best, float joins, int laps, IReadOnlyList<CombinedPiece> pieces, float[] speed)
    {
        LapTime = lapTime;
        BestLap = best;
        Joins = joins;
        Laps = laps;
        Pieces = pieces;
        Speed = speed;
    }

    /// <summary>The combined lap (s).</summary>
    public float LapTime { get; }
    /// <summary>The best lap it is made beside: the quickest valid one of the laps given.</summary>
    public GridLap BestLap { get; }
    public float BestLapTime => BestLap.Time;
    /// <summary>What the best lap leaves to the combined lap (s), never negative.</summary>
    public float Gain => MathF.Max(BestLapTime - LapTime, 0f);
    /// <summary>What making the pieces fit together added (s).</summary>
    public float Joins { get; }
    /// <summary>How many laps it was chosen from, and how many it is made of.</summary>
    public int Laps { get; }
    public int LapsUsed => Pieces.Select(p => p.Lap).Distinct().Count();
    /// <summary>How many sessions the laps it is made of come from.</summary>
    public int SourcesUsed => Pieces.Select(p => p.Lap.Source).Distinct().Count();
    public IReadOnlyList<CombinedPiece> Pieces { get; }
    /// <summary>The speed on every edge of the lap as driven then (m/s).</summary>
    public float[] Speed { get; }
    /// <summary>A piece with only one pass that counts: a lap to show, not yet one to hold a driver to.</summary>
    public bool Thin => Laps < 3 || Pieces.Any(p => p.Passes < 2);

    /// <summary>The piece where the best lap leaves the most to the combined lap, or null when it leaves nothing anywhere.</summary>
    public CombinedPiece? MostGain => Pieces.Where(p => p.Gain > 0f).OrderByDescending(p => p.Gain).FirstOrDefault();

    /// <summary>
    /// Where the pieces start on this map, as edges of the grid: at each corner that has an entry of its own (a braking
    /// point or a lift), where its stretch begins. A corner taken flat or straight out of the one before stays in that
    /// one's piece. None within <see cref="MinPieceBins"/> of the line or of the border before it.
    /// </summary>
    public static IReadOnlyList<int> Borders(TrackCornerMap map)
    {
        int size = (int)MathF.Floor(map.TrackLength / GridLap.Step) + 1;
        var marks = new List<int>();
        foreach (var turn in map.Turns.Where(t => t.Braked || t.Lifted).OrderBy(t => t.SegmentStart))
        {
            int m = (int)MathF.Round(turn.SegmentStart / GridLap.Step);
            if (m < MinPieceBins || m > size - 1 - MinPieceBins) continue;
            if (marks.Count > 0 && m - marks[^1] < MinPieceBins) continue;
            marks.Add(m);
        }
        return marks;
    }

    /// <summary>Every piece as the edges it runs over, in the order driven; the last one crosses the line. Without two borders
    /// the lap is one piece and there is nothing to combine.</summary>
    public static List<int[]> PiecesOf(IReadOnlyList<int> marks, int size)
    {
        var pieces = new List<int[]>();
        if (marks.Count < 2)
        {
            pieces.Add(Enumerable.Range(0, size).ToArray());
            return pieces;
        }
        for (int i = 0; i + 1 < marks.Count; i++)
            pieces.Add(Enumerable.Range(marks[i], marks[i + 1] - marks[i] + 1).ToArray());
        pieces.Add(Enumerable.Range(marks[^1], size - marks[^1]).Concat(Enumerable.Range(0, marks[0] + 1)).ToArray());
        return pieces;
    }

    private sealed class Pass
    {
        public required int Piece { get; init; }
        public required float Seconds { get; init; }
        public required int Lap { get; init; }
        public required float[] V { get; init; }
        public bool Traffic { get; init; }
        public bool Road { get; init; } = true;
        public bool Clean => Road && !Traffic;
    }

    private static Pass?[] Measure(GridLap lap, int index, List<int[]> pieces)
    {
        var passes = new Pass?[pieces.Count];
        for (int k = 0; k < pieces.Count; k++)
        {
            int[] edges = pieces[k];
            float seconds;
            if (pieces.Count == 1) seconds = lap.Time;
            else
            {
                float t0 = lap.T[edges[0]], t1 = lap.T[edges[^1]];
                if (float.IsNaN(t0) || float.IsNaN(t1)) continue;
                // The piece across the line: from its start to the end of the lap, and from the line to its end
                seconds = edges[^1] > edges[0] ? t1 - t0 : lap.Time - t0 + t1;
            }
            float length = (edges.Length - 1) * GridLap.Step;
            if (!(seconds > 0f) || length / seconds > MaxSpeed) continue;
            var v = new float[edges.Length];
            bool known = true, traffic = false, road = true;
            for (int i = 0; i < edges.Length; i++)
            {
                v[i] = lap.V[edges[i]];
                if (float.IsNaN(v[i]) || v[i] < 0f) known = false;
                traffic |= lap.Traffic[edges[i]];
                road &= !lap.Spoiled[edges[i]];
            }
            if (!known) continue;
            passes[k] = new Pass { Piece = k, Seconds = seconds, Lap = index, V = v, Traffic = traffic, Road = road };
        }
        return passes;
    }

    /// <summary>ConfirmedBest on passes sorted by time: the index of the quickest one that a second pass backs up.</summary>
    public static int TrustedFrom(IReadOnlyList<float> seconds)
    {
        if (seconds.Count < 2) return 0;
        for (int i = 0; i < Math.Min(seconds.Count - 1, 4); i++)
            if (seconds[i + 1] - seconds[i] <= Math.Max(0.12f, seconds[i] * 0.02f)) return i;
        return 1;
    }

    private static (List<Pass> Chosen, int Clean) CandidatesOf(List<Pass> passes, Pass? own)
    {
        var clean = passes.Where(p => p.Clean).OrderBy(p => p.Seconds).ToList();
        // A piece only driven in traffic (a car that was only raced) is made of those passes: hindered is slower, towed a
        // little quicker, and the lap says it is thin there.
        var pool = clean.Count > 0 ? clean : passes.Where(p => p.Road).OrderBy(p => p.Seconds).ToList();
        int start = pool.Count > 0 ? TrustedFrom(pool.Select(p => p.Seconds).ToList()) : 0;
        var chosen = pool.Skip(start).Take(MaxCandidates).ToList();
        if (own != null && !chosen.Contains(own)) chosen.Add(own);
        return (chosen, clean.Count);
    }

    /// <summary>
    /// The quickest pass that counts between two edges of the grid (<paramref name="toEdge"/> at or before
    /// <paramref name="fromEdge"/>: across the line), by the same rules as a piece of the combined lap: on the road, clean
    /// passes before passes in traffic, and the quickest one a second pass backs up. NaN when nobody passed it that way.
    /// For holding a driver's laps against a piece that was cut somewhere else (<see cref="FieldLap"/>).
    /// </summary>
    public static float QuickestPass(IEnumerable<GridLap> laps, int fromEdge, int toEdge)
    {
        var clean = new List<float>();
        var near = new List<float>();
        foreach (var lap in laps)
        {
            if (fromEdge < 0 || toEdge < 0 || fromEdge >= lap.Size || toEdge >= lap.Size) continue;
            float t0 = lap.T[fromEdge], t1 = lap.T[toEdge];
            if (float.IsNaN(t0) || float.IsNaN(t1)) continue;
            float seconds = toEdge > fromEdge ? t1 - t0 : lap.Time - t0 + t1;
            if (!(seconds > 0f)) continue;
            bool traffic = false, road = true;
            for (int e = fromEdge, n = 0; n <= lap.Size; e = (e + 1) % lap.Size, n++)
            {
                traffic |= lap.Traffic[e];
                road &= !lap.Spoiled[e];
                if (e == toEdge && n > 0) break;
            }
            if (road) (traffic ? near : clean).Add(seconds);
        }
        var pool = clean.Count > 0 ? clean : near;
        if (pool.Count == 0) return float.NaN;
        pool.Sort();
        return pool[TrustedFrom(pool)];
    }

    public static double StretchTime(float[] v)
    {
        double sum = 0;
        for (int i = 0; i + 1 < v.Length; i++) sum += GridLap.Step / Math.Max(0.5 * ((double)v[i] + v[i + 1]), SpeedFloor);
        return sum;
    }

    /// <summary>The pass with speeds b, entered at <paramref name="arrive"/> instead of b[0]. Slower: it keeps that gap to its
    /// own speed until its own slowing down brings the two together. Not slower: as it was.</summary>
    public static float[] Slowed(float[] b, float arrive)
    {
        float gap = b[0] - arrive;
        if (gap < SameSpeed) return b;
        var driven = (float[])b.Clone();
        float top = b[0];
        for (int i = 0; i < b.Length; i++)
        {
            top = MathF.Max(top, b[i]);
            if (i > 0 && b[i] <= top - gap) break;
            driven[i] = MathF.Max(top - gap, SpeedFloor);
        }
        return driven;
    }

    /// <summary>The pass with speeds a, that has to be down to <paramref name="leave"/> at its end: it brakes earlier, as hard
    /// as <paramref name="brake"/> (m/s²).</summary>
    public static float[] Braked(float[] a, float leave, float brake)
    {
        if (a[^1] - leave < SameSpeed) return a;
        var driven = (float[])a.Clone();
        for (int i = a.Length - 1; i >= 0; i--)
        {
            float cap = MathF.Sqrt(leave * leave + 2f * brake * (a.Length - 1 - i) * GridLap.Step);
            if (cap >= a[i]) break;
            driven[i] = cap;
        }
        return driven;
    }

    /// <summary>Seconds added where the pass with speeds a hands over to the pass with speeds b.</summary>
    public static double JoinCost(float[] a, float[] b, float brake) =>
        a[^1] < b[0] ? StretchTime(Slowed(b, a[^1])) - StretchTime(b) : StretchTime(Braked(a, b[0], brake)) - StretchTime(a);

    private static float PeakBraking(float[] v)
    {
        float most = 0f;
        for (int i = 0; i + 3 < v.Length; i++)
            most = MathF.Max(most, (v[i] * v[i] - v[i + 3] * v[i + 3]) / (2f * 3 * GridLap.Step));
        return most;
    }

    /// <summary>One pass per piece with the least time in all, the joins between neighbours counted, round the lap.</summary>
    private static List<Pass> BestChain(List<List<Pass>> candidates, float brake)
    {
        if (candidates.Count == 1) return new List<Pass> { candidates[0].MinBy(p => p.Seconds)! };
        var cache = new Dictionary<(Pass, Pass), double>();
        double Cost(Pass a, Pass b) => cache.TryGetValue((a, b), out double c) ? c : cache[(a, b)] = JoinCost(a.V, b.V, brake);

        double bestTotal = double.MaxValue;
        List<Pass>? bestPicks = null;
        foreach (var first in candidates[0])
        {
            var reach = new List<(double Total, List<Pass> Picks)> { (first.Seconds, new List<Pass> { first }) };
            for (int k = 1; k < candidates.Count; k++)
            {
                var step = new List<(double, List<Pass>)>();
                foreach (var p in candidates[k])
                {
                    var (total, picks) = reach.MinBy(r => r.Total + Cost(r.Picks[^1], p));
                    step.Add((total + Cost(picks[^1], p) + p.Seconds, new List<Pass>(picks) { p }));
                }
                reach = step;
            }
            foreach (var (total, picks) in reach)
            {
                double all = total + Cost(picks[^1], first);
                if (all < bestTotal) (bestTotal, bestPicks) = (all, picks);
            }
        }
        return bestPicks!;
    }

    /// <summary>
    /// The chosen passes driven as one lap: the lap time, what each piece takes more than its own pass because of its joins,
    /// and the speeds of every piece as driven then. What a piece carries to its end (it never slows down enough to lose
    /// the gap it started with) is handed on to the next piece, round the lap until it settles.
    /// </summary>
    public static (double Total, double[] Extra, float[][] Driven) Assemble(IReadOnlyList<float> seconds, IReadOnlyList<float[]> raw, float brake)
    {
        int k = raw.Count;
        var driven = raw.Select(v => (float[])v.Clone()).ToArray();
        if (k == 1) return (seconds[0], new double[1], driven);
        for (int round = 0; round < 3; round++)
            for (int i = 0; i < k; i++)
                driven[i] = (float[])Slowed(raw[i], driven[(i + k - 1) % k][^1]).Clone();
        for (int i = 0; i < k; i++)
            driven[i] = (float[])Braked(driven[i], driven[(i + 1) % k][0], brake).Clone();
        var extra = new double[k];
        for (int i = 0; i < k; i++) extra[i] = Math.Max(StretchTime(driven[i]) - StretchTime(raw[i]), 0);
        return (seconds.Sum(s => (double)s) + extra.Sum(), extra, driven);
    }

    /// <summary>
    /// The combined lap of these laps (one car, one track, one kind of weather), cut at <paramref name="borders"/>. Null
    /// when there is no lap to make: no valid lap among them, or a piece nobody could be timed on.
    /// </summary>
    public static CombinedLap? Build(IEnumerable<GridLap> given, IReadOnlyList<int> borders)
    {
        var laps = given.Where(l => l.Time > 0f).OrderBy(l => l.Time).Take(MaxLaps).ToList();
        if (laps.Count == 0) return null;
        int size = laps.GroupBy(l => l.Size).OrderByDescending(g => g.Count()).First().Key;
        laps = laps.Where(l => l.Size == size).ToList();
        if (size < MinEdges) return null;
        int bestIndex = laps.FindIndex(l => l.Valid);       // sorted by time: the quickest lap that counts
        if (bestIndex < 0) return null;
        var marks = borders.Where(m => m >= MinPieceBins && m <= size - 1 - MinPieceBins).OrderBy(m => m).ToList();
        var pieces = PiecesOf(marks, size);
        int k = pieces.Count;

        var byPiece = Enumerable.Range(0, k).Select(_ => new List<Pass>()).ToList();
        var ofLap = new List<Pass?[]>();
        for (int i = 0; i < laps.Count; i++)
        {
            var passes = Measure(laps[i], i, pieces);
            ofLap.Add(passes);
            foreach (var p in passes)
                if (p != null) byPiece[p.Piece].Add(p);
        }

        var candidates = new List<List<Pass>>();
        var cleanPasses = new int[k];
        for (int piece = 0; piece < k; piece++)
        {
            var (chosen, clean) = CandidatesOf(byPiece[piece], ofLap[bestIndex][piece]);
            if (chosen.Count == 0) return null;
            candidates.Add(chosen);
            cleanPasses[piece] = clean;
        }

        var braking = candidates.SelectMany(c => c).Select(p => PeakBraking(p.V)).Where(b => b >= 2f).OrderBy(b => b).ToList();
        float brake = braking.Count == 0 ? BrakeDefault
            : Math.Clamp(braking.Count % 2 == 1 ? braking[braking.Count / 2] : (braking[braking.Count / 2 - 1] + braking[braking.Count / 2]) / 2f,
                BrakeMin, BrakeMax);

        var picks = BestChain(candidates, brake);
        var (total, extra, driven) = Assemble(picks.Select(p => p.Seconds).ToList(), picks.Select(p => p.V).ToList(), brake);
        var best = laps[bestIndex];
        var own = ofLap[bestIndex];
        if (total >= best.Time)
        {
            // Nothing beats the best lap: the combined lap is that lap. Where it could not be timed on a piece the
            // chain's pass stands in for the speeds; the lap time is the lap's own.
            picks = picks.Select((p, i) => own[i] ?? p).ToList();
            total = best.Time;
            extra = new double[k];
            driven = picks.Select(p => (float[])p.V.Clone()).ToArray();
        }

        var result = new List<CombinedPiece>();
        var speed = Enumerable.Repeat(float.NaN, size).ToArray();
        for (int piece = 0; piece < k; piece++)
        {
            var pick = picks[piece];
            var mine = own[piece];
            float join = (float)extra[piece];
            result.Add(new CombinedPiece(pieces[piece][0] * GridLap.Step, pieces[piece][^1] * GridLap.Step, pick.Seconds, join,
                laps[pick.Lap], pick.V.Min(), mine?.Seconds ?? float.NaN,
                mine != null ? mine.Seconds - pick.Seconds - join : float.NaN, cleanPasses[piece]));
            for (int i = 0; i < pieces[piece].Length; i++)
            {
                int e = pieces[piece][i];
                speed[e] = float.IsNaN(speed[e]) ? driven[piece][i] : MathF.Min(speed[e], driven[piece][i]);
            }
        }
        return new CombinedLap((float)total, best, (float)extra.Sum(), laps.Count, result, speed);
    }
}
