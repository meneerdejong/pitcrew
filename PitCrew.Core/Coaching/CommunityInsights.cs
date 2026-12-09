namespace PitCrewSharp.Core.Coaching;

/// <summary>One driver's figures for one corner (the server numbers the drivers, it does not name them).</summary>
public sealed record InsightDriver(int Driver, float? TimeLeft, float? BrakeSpread);

/// <summary>A corner of one source (a game's name for the track) as the server sends it.</summary>
public sealed record InsightCorner(int Turn, string? Name, IReadOnlyList<InsightDriver> Drivers);

/// <summary>One source: <paramref name="SameTrack"/> when it is this session's own game, track and layout.</summary>
public sealed record InsightSource(bool SameTrack, IReadOnlyList<InsightCorner> Corners);

/// <summary>
/// A corner as the other PitCrew drivers drive it: how many drivers, the typical time between their usual pass and their best
/// (the median over the drivers) and how far their brake point moves.
/// </summary>
public sealed record CommunityCorner(int Turn, string? Name, int Drivers, float TimeLeft, float BrakeSpread);

/// <summary>
/// What the other PitCrew drivers find hard on this circuit (the owner, 28 October 2026: "the coaches should also be able to
/// gather information from other PitCrew users who already driven the track"). The sources are the track's names in every
/// game on the same circuit (<see cref="CircuitIdentity"/>); a corner with a name (Curva Grande) is the same corner in every
/// game, one without a name only counts from this game's own track, where the numbers are the same.
/// </summary>
public static class CommunityInsights
{
    /// <summary>Fewer drivers than this is one driver's habit, not something the track does.</summary>
    public const int MinDrivers = 2;

    public static List<CommunityCorner> Merge(IEnumerable<InsightSource> sources)
    {
        var byCorner = new Dictionary<string, (int Turn, string? Name, Dictionary<int, (List<float> Left, List<float> Brake)> Drivers)>();
        foreach (var source in sources)
            foreach (var corner in source.Corners)
            {
                string? name = string.IsNullOrWhiteSpace(corner.Name) ? null : corner.Name.Trim();
                if (name == null && !source.SameTrack) continue;
                string key = name != null ? "n:" + name.ToLowerInvariant() : "t:" + corner.Turn;
                if (!byCorner.TryGetValue(key, out var entry))
                    byCorner[key] = entry = (corner.Turn, name, new Dictionary<int, (List<float>, List<float>)>());
                foreach (var d in corner.Drivers)
                {
                    if (!entry.Drivers.TryGetValue(d.Driver, out var lists))
                        entry.Drivers[d.Driver] = lists = (new List<float>(), new List<float>());
                    if (d.TimeLeft is float t && float.IsFinite(t)) lists.Left.Add(t);
                    if (d.BrakeSpread is float b && float.IsFinite(b)) lists.Brake.Add(b);
                }
            }

        var result = new List<CommunityCorner>();
        foreach (var (_, (turn, name, drivers)) in byCorner)
        {
            if (drivers.Count < MinDrivers) continue;
            var left = drivers.Values.Where(v => v.Left.Count > 0).Select(v => Median(v.Left)).ToList();
            var brake = drivers.Values.Where(v => v.Brake.Count > 0).Select(v => Median(v.Brake)).ToList();
            result.Add(new CommunityCorner(turn, name, drivers.Count,
                left.Count >= MinDrivers ? Median(left) : float.NaN,
                brake.Count >= MinDrivers ? Median(brake) : float.NaN));
        }
        return result.OrderBy(c => c.Turn).ToList();
    }

    /// <summary>This corner on the player's map: by its name, else (same track) by the circuit's number.</summary>
    public static TrackTurn? OnMap(CommunityCorner corner, TrackCornerMap map) =>
        corner.Name != null
            ? map.Turns.FirstOrDefault(t => string.Equals(t.Name?.Trim(), corner.Name, StringComparison.OrdinalIgnoreCase))
            : map.Turns.FirstOrDefault(t => t.Label == corner.Turn && string.IsNullOrEmpty(t.Name));

    private static float Median(List<float> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2f;
    }
}
