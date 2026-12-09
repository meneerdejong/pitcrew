namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// One earlier session on this track and layout, as the coaches remember it (the owner, 21 October 2026: "let the coaches have
/// memory of previous sessions"). Built from what the app keeps of it anyway (the lap times, where the car went off, the spins)
/// and from the note the coaches leave at its end (the class position, Carlo's last setup step): so it also works for the
/// sessions driven before there was a memory.
/// </summary>
public sealed class SessionMemory
{
    public int SessionId { get; init; }
    /// <summary>The game as stored ("Automobilista 2"); set for the sessions from other games (<see cref="SessionRecall.OtherGames"/>).</summary>
    public string Game { get; init; } = "";
    public DateTime StartedUtc { get; init; }
    public string Car { get; init; } = "";
    /// <summary>The game's session state as stored (Practice, Qualify, Race, TimeAttack, Test).</summary>
    public string SessionType { get; init; } = "";
    public bool Wet { get; init; }
    public int Laps { get; init; }
    /// <summary>The best valid lap, 0 when there was none.</summary>
    public float BestLap { get; init; }
    /// <summary>Where each off began (lap distance, m). Only Automobilista 2 reports the surface; empty for the other games.</summary>
    public IReadOnlyList<float> OffDistances { get; init; } = Array.Empty<float>();
    public int Spins { get; init; }

    // ── From the note at the end of the session (sessions driven with the memory) ──
    /// <summary>The finishing place, in the class in a multiclass race; null when not noted.</summary>
    public int? FinishRank { get; init; }
    public int? GridRank { get; init; }
    /// <summary>The cars in the race (in the class in a multiclass race).</summary>
    public int? FieldSize { get; init; }
    /// <summary>The player's class, set only when the race had more than one.</summary>
    public string? ClassName { get; init; }
    /// <summary>Carlo's last setup step, "Param|Axle|Direction|Symptom" (SetupChange), or null.</summary>
    public string? SetupStep { get; init; }

    public bool IsRace => SessionType == "Race";
    public bool IsPracticeLike => SessionType is "Practice" or "Test" or "Qualify" or "TimeAttack";
}

/// <summary>
/// The memory at the start of a session: the earlier sessions on this track and layout, newest first, and what the coaches make
/// of them. Laps in the other condition (wet against dry) are no mark to beat, so the bests compare like with like.
/// </summary>
public sealed class SessionRecall
{
    public SessionRecall(IReadOnlyList<SessionMemory> sessions, string car, bool wet = false)
    {
        Sessions = sessions;
        Car = car ?? "";
        Wet = wet;
    }

    public IReadOnlyList<SessionMemory> Sessions { get; }
    public string Car { get; }
    public bool Wet { get; }

    private bool SameCar(SessionMemory s) => string.Equals(s.Car, Car, StringComparison.OrdinalIgnoreCase);

    /// <summary>Never driven on this track and layout in this game (in this profile).</summary>
    public bool FirstVisit => Sessions.Count == 0;

    /// <summary>
    /// The sessions on the same circuit in the other games, newest first (<see cref="CircuitIdentity"/>). Their lap times are no
    /// mark to beat (another car, other physics), but the circuit is no new one: Monza in RaceRoom after Monza in AMS2 is not
    /// "the first time on this track" (the owner, 28 October 2026).
    /// </summary>
    public IReadOnlyList<SessionMemory> OtherGames { get; init; } = Array.Empty<SessionMemory>();

    /// <summary>The game with the most laps on this circuit among the others, or null.</summary>
    public string? MostDrivenOtherGame => OtherGames.GroupBy(s => s.Game).OrderByDescending(g => g.Sum(s => s.Laps))
        .Select(g => g.Key).FirstOrDefault(g => g.Length > 0);

    /// <summary>The track is known, this car on it is not.</summary>
    public bool NewCar => Sessions.Count > 0 && !Sessions.Any(SameCar);

    /// <summary>The last session with this car here.</summary>
    public SessionMemory? LastSameCar => Sessions.FirstOrDefault(SameCar);

    /// <summary>The best laps of the sessions with this car here in the same condition, newest first.</summary>
    public IReadOnlyList<float> BestsSameCar =>
        Sessions.Where(s => SameCar(s) && s.Wet == Wet && s.BestLap > 0).Select(s => s.BestLap).ToList();

    /// <summary>The best lap ever with this car here in the same condition, 0 when none.</summary>
    public float BestSameCar => BestsSameCar.DefaultIfEmpty(0f).Min();

    /// <summary>How many sessions in a row (the newest backwards) were each quicker than the one before; 0 or 1: no run.</summary>
    public int ImprovingSessions
    {
        get
        {
            var bests = BestsSameCar;
            if (bests.Count < 2) return 0;
            int n = 1;
            while (n < bests.Count && bests[n - 1] < bests[n] - 0.05f) n++;
            return n >= 2 ? n : 0;
        }
    }

    /// <summary>The last race here (any car) with a noted result.</summary>
    public SessionMemory? LastRace => Sessions.FirstOrDefault(s => s.IsRace && s.FinishRank is > 0);

    /// <summary>
    /// The corner where the car went off two or more times in the last session with this car, and how often. An off belongs to
    /// the corner from 50 m before its start to 80 m after its end (running wide on the exit), as the off calls and Jack's
    /// corner runs place it.
    /// </summary>
    public (TrackTurn Turn, int Count)? TroubleTurn(TrackCornerMap map)
    {
        if (LastSameCar is not { } last || last.OffDistances.Count < 2 || map.Turns.Count == 0) return null;
        var counts = new Dictionary<int, int>();
        foreach (var d in last.OffDistances)
            if (TurnFor(map, d) is { } turn) counts[turn.Number] = counts.GetValueOrDefault(turn.Number) + 1;
        if (counts.Count == 0) return null;
        var top = counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First();
        return top.Value >= 2 && map.TurnByNumber(top.Key) is { } t ? (t, top.Value) : null;
    }

    /// <summary>The corner an off at this lap distance belongs to, or null between corners.</summary>
    public static TrackTurn? TurnFor(TrackCornerMap map, float lapDistance)
    {
        // Of the corners whose stretch holds it: the latest one already entered (an off on the exit of one corner, in the
        // 50 m before the next, is the first one's), else the one about to be entered.
        TrackTurn? entered = null, ahead = null;
        float enteredInto = float.MaxValue, aheadInto = float.MaxValue;
        foreach (var turn in map.Turns)
        {
            float into = map.Forward(turn.Start - 50f, lapDistance);
            if (into > map.Forward(turn.Start - 50f, turn.End + 80f)) continue;
            if (into >= 50f && into < enteredInto) { enteredInto = into; entered = turn; }
            else if (into < 50f && into < aheadInto) { aheadInto = into; ahead = turn; }
        }
        return entered ?? ahead;
    }
}
