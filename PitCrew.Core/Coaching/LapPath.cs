namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The points of one lap as Jack draws and plays them: one run of distance from the line to the line, in metres.
/// </summary>
public static class LapPath
{
    /// <summary>
    /// Samples of the previous or next lap go (the distance falls back past the line), and Assetto Corsa's 0..1 positions
    /// (recorded before 28 September) become metres along the driven path. Playback reads the lap's length from its last
    /// point: a last sample just past the line made that length zero and the car stood still on Play.
    /// </summary>
    public static List<T> Clean<T>(List<T> points, Func<T, double> dist, Func<T, (double X, double Z)> pos, Func<T, double, T> withDist)
    {
        if (points.Count < 10) return points;

        double max = points.Max(dist);
        // Cut wherever the distance falls back: past the line, and back to the garage. AMS2 does not count a lap after a visit
        // to the garage, so one lap number can hold the way in, the way out and whole laps (22 November 2026); cut only at
        // half a lap, as before, they stayed together and were drawn over each other as a filled band.
        double back = max <= 1.5 ? 0.02 : 50;
        var runs = new List<(int Start, int Count, double Span)>();
        int start = 0;
        for (int i = 1; i <= points.Count; i++)
        {
            if (i < points.Count && dist(points[i]) >= dist(points[i - 1]) - back) continue;
            var part = points.GetRange(start, i - start);
            runs.Add((start, i - start, part.Max(dist) - part.Min(dist)));
            start = i;
        }
        // The run that covers the lap; of runs as long, the quickest (the fewest samples at the game's steady rate): the lap
        // asked for is most often the best one, and a whole lap driven before or after it under the same number is slower.
        double longest = runs.Max(r => r.Span);
        var pick = runs.Where(r => r.Span >= longest * 0.95).OrderBy(r => r.Count).First();
        var lap = pick.Count == points.Count ? points : points.GetRange(pick.Start, pick.Count);
        if (lap.Count < 10) return points;

        double first = dist(lap[0]), last = dist(lap[^1]);
        if (lap.Max(dist) <= 1.5 && last - first > 0.5)
        {
            double path = 0;
            for (int i = 1; i < lap.Count; i++)
            {
                var (ax, az) = pos(lap[i - 1]);
                var (bx, bz) = pos(lap[i]);
                path += Math.Sqrt((bx - ax) * (bx - ax) + (bz - az) * (bz - az));
            }
            if (path > 100)
            {
                double length = path / (last - first);
                lap = lap.Select(p => withDist(p, dist(p) * length)).ToList();
            }
        }
        return lap;
    }
}
