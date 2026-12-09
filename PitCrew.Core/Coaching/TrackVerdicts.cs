using System.Text.Json;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Where this game takes the lap on this track (13 November 2026). Every game judges track limits its own way and none says
/// how; the archive's night counts it (Server/tools/archive/track_limits.py): per game, track and layout every lap that
/// turned invalid in the middle of a lap, with its place and its driver as a number, and how often all four wheels off the
/// road cost the lap. Read from %LOCALAPPDATA%\PitCrew\Reference\track-limits\ (index.json lists the layouts by the names
/// the game gives); on the owner's game PC that folder is a link into the archive.
///
/// The file is about a game on a track, not about a car, and it holds no names. Jack lays the lost laps on his own corners
/// (<see cref="Spots"/>) and names a corner only when it stands out and more than one driver lost a lap there: one driver
/// who keeps losing laps in one place is his habit, several are the game's line.
/// </summary>
public sealed class TrackVerdicts
{
    /// <summary>Fewer laps lost than this on the whole layout say nothing yet about where.</summary>
    public const int MinLost = 10;
    /// <summary>A corner is a place where the game takes laps from this many of them, lost by this many drivers.</summary>
    public const int MinSpotLost = 4;
    public const int MinSpotDrivers = 2;
    /// <summary>... and with this share of all the laps lost here, or a quarter more than an even spread over the corners
    /// when that is more (six corners: 21 %; from nine corners on the 15 % decides). Tried and dropped on 13 November: twice
    /// what the middle corner loses. On Cascavel in Automobilista 2 four of the six corners take 107 of the 112 lost laps
    /// between them, the middle corner is one of the four, and nothing stood out at all.</summary>
    public const float MinSpotShare = 0.15f;
    public const float SpotOverEven = 1.25f;
    /// <summary>A lap lost further than this past a corner's exit (m) is lost on the straight, not in the corner.</summary>
    public const float AfterExit = 150f;
    /// <summary>Fewer excursions with all four wheels off than this give no share worth saying.</summary>
    public const int MinFourOff = 20;
    /// <summary>Fewer laps than this were not enough to say anything about a track.</summary>
    public const int MinLaps = 20;

    private TrackVerdicts(string game, string track, string variation, float trackLength, int laps, int lost, int drivers,
        IReadOnlyList<LostLap> lostAt, int fourKept, int fourLost)
    {
        Game = game;
        Track = track;
        Variation = variation;
        TrackLength = trackLength;
        Laps = laps;
        Lost = lost;
        Drivers = drivers;
        LostAt = lostAt;
        FourKept = fourKept;
        FourLost = fourLost;
    }

    public string Game { get; }
    public string Track { get; }
    public string Variation { get; }
    public float TrackLength { get; }
    /// <summary>The laps the game judged (sessions without a verdict are not in it), and how many of them it took.</summary>
    public int Laps { get; }
    public int Lost { get; }
    /// <summary>Drivers with a session on this layout.</summary>
    public int Drivers { get; }
    /// <summary>Every lap lost: where the verdict fell (m along the lap) and whose lap it was.</summary>
    public IReadOnlyList<LostLap> LostAt { get; }
    /// <summary>Excursions with all four wheels off the road that kept the lap, and that lost it. Both 0 where nothing tells
    /// how many wheels were off.</summary>
    public int FourKept { get; }
    public int FourLost { get; }

    /// <summary>Enough laps to say something about this track at all.</summary>
    public bool Known => Laps >= MinLaps;

    /// <summary>The share of the laps driven that the game took (0..1).</summary>
    public float LostShare => Laps > 0 ? Math.Min(1f, Lost / (float)Laps) : 0f;

    /// <summary>How often all four wheels off the road cost the lap (0..1), or null with too few of them to tell.</summary>
    public float? FourOffLostShare => FourKept + FourLost >= MinFourOff ? FourLost / (float)(FourKept + FourLost) : null;

    /// <summary>The night's file for one game, track and layout, or null when it is not one or the game gave no verdict there.</summary>
    public static TrackVerdicts? Parse(JsonElement root)
    {
        static float F(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetSingle(out float f) && float.IsFinite(f) ? f : float.NaN;
        static int N(float f) => float.IsNaN(f) || f < 0 ? 0 : (int)Math.Min(f, 10_000_000f);
        static string S(JsonElement e, string key) =>
            e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        if (root.ValueKind != JsonValueKind.Object || F(root, "version") != 1f) return null;
        if (!root.TryGetProperty("verdict_known", out var known) || known.ValueKind != JsonValueKind.True) return null;
        // A file from before the lost laps were kept one by one says where per 100 m only: not laid on corners here
        if (!root.TryGetProperty("lost_at", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        float length = F(root, "track_length");
        if (!(length >= 300f)) return null;
        var lostAt = new List<LostLap>();
        foreach (var e in list.EnumerateArray())
        {
            if (lostAt.Count >= 20000) break;
            if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() < 2 || e[0].ValueKind != JsonValueKind.Number
                || e[1].ValueKind != JsonValueKind.Number || !e[0].TryGetSingle(out float at) || !float.IsFinite(at)
                || at < 0 || at > length * 1.01f) continue;
            lostAt.Add(new LostLap(Math.Min(at, length), e[1].TryGetInt32(out int who) && who > 0 ? who : 0));
        }
        int kept = 0, lost = 0;
        if (S(root, "wheels_from").Length > 0 && root.TryGetProperty("four_off", out var four))
        {
            kept = N(F(four, "kept"));
            lost = N(F(four, "lost"));
        }
        return new TrackVerdicts(S(root, "game"), S(root, "track"), S(root, "variation"), length, N(F(root, "laps_judged")),
            lostAt.Count, N(F(root, "drivers")), lostAt, kept, lost);
    }

    /// <summary>
    /// The corners where this game takes laps, most first: each lost lap goes to the corner whose stretch it fell in (from
    /// just before its brake point to the next corner's, as Jack times a corner), unless it fell far past the exit; the
    /// parts of a chicane count as one corner. A corner is named only when it stands out (see the constants). Empty when
    /// the map is not of this layout, or nothing stands out.
    /// </summary>
    public IReadOnlyList<LostLapSpot> Spots(TrackCornerMap? map)
    {
        var perCorner = PerCorner(map);
        if (perCorner.Count == 0 || Lost < MinLost) return Array.Empty<LostLapSpot>();
        float share = MathF.Max(MinSpotShare, SpotOverEven / perCorner.Count);
        return perCorner
            .Where(s => s.Lost >= MinSpotLost && s.Drivers >= MinSpotDrivers && s.Share >= share)
            .OrderByDescending(s => s.Lost).ThenBy(s => s.Turn.Start)
            .ToList();
    }

    /// <summary>
    /// Every corner of the map (a chicane once, as its first part) with the laps the game took there, in the order driven:
    /// also the corners where it took none. Empty when the map is not of this layout. Laps lost on a straight are in none
    /// of them, so the shares need not add up to one.
    /// </summary>
    public IReadOnlyList<LostLapSpot> PerCorner(TrackCornerMap? map)
    {
        if (map == null || map.Turns.Count == 0 || map.TrackLength <= 0) return Array.Empty<LostLapSpot>();
        if (MathF.Abs(map.TrackLength - TrackLength) > MathF.Max(25f, 0.01f * TrackLength)) return Array.Empty<LostLapSpot>();   // another layout
        float scale = map.TrackLength / TrackLength;
        var perTurn = new Dictionary<TrackTurn, (int Lost, HashSet<int> Drivers)>();
        foreach (var lap in LostAt)
        {
            if (TurnOf(map, lap.At * scale) is not { } turn) continue;
            if (!perTurn.TryGetValue(turn, out var seen)) perTurn[turn] = seen = (0, new HashSet<int>());
            seen.Drivers.Add(lap.Driver);
            perTurn[turn] = (seen.Lost + 1, seen.Drivers);
        }
        return map.Turns.Where(t => t.GroupPart <= 1)
            .Select(t => perTurn.TryGetValue(t, out var seen)
                ? new LostLapSpot(t, seen.Lost, seen.Drivers.Count, Lost > 0 ? seen.Lost / (float)Lost : 0f)
                : new LostLapSpot(t, 0, 0, 0f))
            .ToList();
    }

    /// <summary>The corner a place on the lap belongs to (the first part of its chicane), or null on a straight.</summary>
    public static TrackTurn? TurnOf(TrackCornerMap map, float lapDistance)
    {
        int n = map.Turns.Count;
        for (int i = 0; i < n; i++)
        {
            var turn = map.Turns[i];
            float stretch = n == 1 ? map.TrackLength : map.Forward(turn.SegmentStart, map.Turns[(i + 1) % n].SegmentStart);
            float into = map.Forward(turn.SegmentStart, lapDistance);
            if (into >= stretch) continue;
            if (into > map.Forward(turn.SegmentStart, turn.End) + AfterExit) return null;
            return turn.GroupPart > 1 ? map.Turns[((i - (turn.GroupPart - 1)) % n + n) % n] : turn;
        }
        return null;
    }
}

/// <summary>One lap the game took: where the verdict fell (m along the lap) and the driver as a number (0: not known).</summary>
public readonly record struct LostLap(float At, int Driver);

/// <summary>
/// A corner where the game takes laps: how many it took there, from how many drivers, and the share of all the laps lost on
/// this track (0..1).
/// </summary>
public sealed record LostLapSpot(TrackTurn Turn, int Lost, int Drivers, float Share);
