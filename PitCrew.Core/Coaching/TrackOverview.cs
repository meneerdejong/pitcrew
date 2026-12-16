namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The whole lap at a glance, for Jack: which corners follow each other so closely that they are driven as one (a
/// sequence), which exits lead onto long straights, and the key corner (the one onto the longest straight) with the one
/// before it.
///
/// The owner (8 October 2026): Jack needs an overview of the whole track; he must know when corners come in succession,
/// focus on exit speeds, and use the corner before the key one to place the car for it. Until 13 December 2026 the key corner
/// was always the last one before the line, "the most important corner, its exit runs all the way to the line". The owner
/// questioned that, rightly: an exit costs time along the straight after it, and the line changes nothing (Monaco's last
/// corner leads onto a short run; Portier, onto the tunnel, matters more). Now it is the corner with the longest straight
/// after it, which on most tracks is still the last one. A corner's own time already holds the first 250 m after its exit
/// (CornerRun.TechTime); the rest of a long straight did not count, so a weak exit onto the main straight weighed no more than
/// one onto a short run to a hairpin. <see cref="Weight"/> adds that.
/// </summary>
public sealed class TrackOverview
{
    /// <summary>Corners closer than this (end of one to the start of the next, metres) are driven as one sequence.</summary>
    public const float SequenceGap = 120f;
    /// <summary>A straight at least this long after a corner makes its exit one that counts.</summary>
    public const float KeyStraight = 400f;
    /// <summary>The corner before last sets up the last one when it ends at most this far before it.</summary>
    public const float SetupGap = 250f;

    public TrackCornerMap Map { get; }
    /// <summary>Two or more corners in succession, in the order driven; flat kinks only count inside a sequence of real corners.</summary>
    public IReadOnlyList<List<TrackTurn>> Sequences { get; }
    /// <summary>The real corner with the longest straight after it, when that straight is at least <see cref="KeyStraight"/>;
    /// null on a track without a long straight (then no corner is "the most important one").</summary>
    public TrackTurn? KeyTurn { get; }
    /// <summary>The corner before <see cref="KeyTurn"/>, when it is close enough to decide where the car is for it.</summary>
    public TrackTurn? SetupTurn { get; }
    /// <summary>Corners other than the key one with a long straight after them, longest straight first.</summary>
    public IReadOnlyList<(TrackTurn Turn, float Straight)> KeyExits { get; }

    private TrackOverview(TrackCornerMap map, List<List<TrackTurn>> sequences, TrackTurn? key, TrackTurn? setup,
        List<(TrackTurn, float)> keyExits)
    {
        Map = map;
        Sequences = sequences;
        KeyTurn = key;
        SetupTurn = setup;
        KeyExits = keyExits;
    }

    /// <summary>Metres from the end of a corner to the start of the next one.</summary>
    public float StraightAfter(TrackTurn turn) => Map.Forward(turn.End, Map.Next(turn).Start);

    /// <summary>
    /// How much a second lost in this corner matters for choosing what to work on: 1 for most corners, more for an exit
    /// onto a long straight (up to 1.4 for a kilometre: the key corner gets its weight from its straight, nothing on top), and
    /// a little for the corner that sets the key one up. The loss Jack names stays the measured one; this only orders the
    /// corners.
    /// </summary>
    public float Weight(TrackTurn turn)
    {
        if (turn.Flat) return 1f;
        float straight = StraightAfter(turn);
        float w = 1f + Math.Clamp((straight - 250f) / 1875f, 0f, 0.4f);
        if (turn == SetupTurn) w += 0.1f;
        return w;
    }

    public static TrackOverview? Build(TrackCornerMap? map)
    {
        if (map == null || map.Turns.Count < 2) return null;
        var turns = map.Turns;
        int n = turns.Count;

        // Sequences: chains of corners with less than SequenceGap between them (or linked: no full throttle in between).
        // A chain may wrap past the line (the last corners into the first): it starts at a corner whose predecessor is apart.
        bool Joined(int i) // turn i and the one after it
        {
            var a = turns[i];
            var b = turns[(i + 1) % n];
            return b.Linked || a.GroupedWithNext || map.Forward(a.End, b.Start) < SequenceGap;
        }
        var sequences = new List<List<TrackTurn>>();
        int startAt = Enumerable.Range(0, n).FirstOrDefault(i => !Joined((i - 1 + n) % n), -1);
        if (startAt >= 0)
        {
            for (int k = 0; k < n; k++)
            {
                int i = (startAt + k) % n;
                if (Joined((i - 1 + n) % n) && sequences.Count > 0 && k > 0) sequences[^1].Add(turns[i]);
                else sequences.Add(new List<TrackTurn> { turns[i] });
            }
        }
        // Only chains with at least two real corners (a flat kink before a hairpin is no sequence to drive as one).
        // One named complex (Imola's Tamburello, three turns of one name) is already one corner to the driver.
        sequences = sequences.Where(s => s.Count(t => !t.Flat) >= 2 && !(s[0].Name != null && s[0].Name == s[^1].Name)).ToList();

        var real = turns.Where(t => !t.Flat).ToList();
        float Straight(TrackTurn t) => map.Forward(t.End, map.Next(t).Start);
        // The key corner: the longest straight after it. A tie goes to the later corner (the one nearer the line).
        TrackTurn? key = real.Where(t => Straight(t) >= KeyStraight)
            .OrderByDescending(Straight).ThenByDescending(t => real.IndexOf(t)).FirstOrDefault();
        TrackTurn? setup = null;
        if (key != null && real.Count >= 3)
        {
            // A chicane (Spa's Bus Stop) is one corner: the one that sets it up comes before its first part. The corner
            // before may lie on the lap before (a key corner at the start of the lap).
            var first = key;
            for (int guard = 0; first.GroupPart > 1 && guard < n; guard++) first = map.Previous(first);
            int at = real.IndexOf(first);
            var before = at >= 0 ? real[(at - 1 + real.Count) % real.Count] : null;
            if (before != null && before != key && map.Forward(before.End, first.Start) <= SetupGap
                && !(before.Name != null && before.Name == key.Name))
                setup = before;
        }

        var keyExits = real.Where(t => t != key && Straight(t) >= KeyStraight)
            .Select(t => (t, Straight(t)))
            .OrderByDescending(x => x.Item2)
            .ToList();
        return new TrackOverview(map, sequences, key, setup, keyExits);
    }

    /// <summary>One line for the logs.</summary>
    public override string ToString() =>
        $"{Map.Turns.Count} bochten; reeksen {string.Join(" ", Sequences.Select(s => $"T{s[0].Number}-T{s[^1].Number}"))}; " +
        $"sleutel T{KeyTurn?.Number.ToString() ?? "-"} ({(KeyTurn != null ? StraightAfter(KeyTurn) : 0):F0} m), " +
        $"opzet T{SetupTurn?.Number.ToString() ?? "-"}; uitgangen {string.Join(" ", KeyExits.Select(k => $"T{k.Turn.Number}:{k.Straight:F0}m"))}";
}
