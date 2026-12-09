namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What Jack remembers of the earlier sessions on this track (SessionRecall), said in a practice, a qualifying or a time attack:
///  - early in the session, once, the one thing worth knowing from before: the first time here (or the first time in this game
///    on a circuit known from another game), the corner that caught you out
///    last time, the corner we worked on last time (checked first), a run of sessions each quicker than the last, or the best to
///    beat;
///  - when a lap beats every earlier session with this car here (instead of the plain personal-best praise);
///  - at the end of the session, against the best from before.
/// The owner, 21 October 2026: "let the coaches have memory of previous sessions".
/// </summary>
public sealed partial class CornerCoach
{
    private SessionRecall? _recall;
    private bool _memoryBriefed;
    private bool _memoryBestSaid;

    /// <summary>Set by the app once the earlier sessions are read (after <see cref="StartSession"/>); null for none.</summary>
    public SessionRecall? Recall
    {
        get => _recall;
        set
        {
            _recall = value;
            BriefMemory();
        }
    }

    private IReadOnlyList<CommunityCorner>? _community;
    private bool _communitySaid;

    /// <summary>What the other PitCrew drivers find hard here (<see cref="CommunityInsights"/>); set by the app when it is in.</summary>
    public IReadOnlyList<CommunityCorner>? Community
    {
        get => _community;
        set
        {
            _community = value;
            BriefCommunity();
        }
    }

    /// <summary>
    /// Once a session in a practice, when the map is final: the corner where the other PitCrew drivers here leave the most time
    /// between their usual pass and their best. A tenth and a half or more, and the corner must be on this map.
    /// </summary>
    private void BriefCommunity()
    {
        if (_communitySaid || _community is not { Count: > 0 } list || _mode != CoachMode.Technique || _sessionOver) return;
        if (_map == null || _map.Provisional) return;
        var pick = list.Where(c => !float.IsNaN(c.TimeLeft) && c.TimeLeft >= 0.15f)
            .Select(c => (Corner: c, Turn: CommunityInsights.OnMap(c, _map)))
            .Where(x => x.Turn != null)
            .OrderByDescending(x => x.Corner.TimeLeft)
            .FirstOrDefault();
        if (pick.Turn == null) return;
        _communitySaid = true;
        var msg = new CoachMessage { Priority = 3, Topic = "community", MaxDelay = 240 }
            .Add("cc_community_corner", new TurnRef(pick.Turn, _map), new Seconds(pick.Corner.TimeLeft));
        Enqueue(msg);
        _out.Log($"community: T{pick.Turn.Number} ({pick.Corner.Name ?? "-"}), {pick.Corner.Drivers} drivers, " +
                 $"{pick.Corner.TimeLeft:F2} s typical, brake point moves {pick.Corner.BrakeSpread:F1} m");
    }

    /// <summary>The lap just reported beat the best of every earlier session with this car here (Jack said so).</summary>
    public bool LastLapBeatMemory { get; private set; }

    private void ResetMemory()
    {
        _community = null;
        _communitySaid = false;
        _recall = null;
        _memoryBriefed = false;
        _memoryBestSaid = false;
        LastLapBeatMemory = false;
    }

    /// <summary>
    /// Once per session, as soon as the memory and a map are there: one line, queued like his other work so it waits for a
    /// free moment (in the out-lap, usually). Without a map by the first lap line (a track without a saved map), a line that
    /// needs no corners. Nothing when there is nothing worth saying.
    /// </summary>
    private void BriefMemory(bool atLapLine = false)
    {
        if (_memoryBriefed || _recall is not { } r || _mode != CoachMode.Technique || _sessionOver) return;
        bool mapReady = _map != null && !_map.Provisional;
        if (!r.FirstVisit && !mapReady && !atLapLine) return;   // the corners need the map: wait for it, at most a lap
        _memoryBriefed = true;
        var msg = new CoachMessage { Priority = 3, Topic = "memory", MaxDelay = 120 };
        if (r.FirstVisit && r.MostDrivenOtherGame is { } otherGame)
            msg.Add("mem_known_other_game", CircuitIdentity.SpokenGame(otherGame));
        else if (r.FirstVisit) msg.Add("mem_first_visit");
        // Qualifying: the time to beat, no homework (Qualifying)
        else if (Qualifying) { if (r.BestSameCar > 0) msg.Add("mem_last_best", new LapTimeValue(r.BestSameCar)); else return; }
        else if (mapReady && r.TroubleTurn(_map!) is { } trouble)
            msg.Add("mem_trouble_turn", new TurnRef(trouble.Turn, _map!, Short: true), new Times(trouble.Count));
        else if (mapReady && PreferredTurn is int pref && _map!.TurnByNumber(pref) is { } focus)
            msg.Add("mem_focus_again", new TurnRef(focus, _map!));
        else if (r.ImprovingSessions >= 3) msg.Add("mem_progress", r.ImprovingSessions);
        else if (r.BestSameCar > 0) msg.Add("mem_last_best", new LapTimeValue(r.BestSameCar));
        else if (r.NewCar) msg.Add("mem_new_car");
        else return;
        Enqueue(msg);
        _out.Log($"memory: {string.Join(" ", msg.Phrases.Select(p => p.Key))} ({r.Sessions.Count} earlier sessions here)");
    }

    /// <summary>
    /// From <see cref="OnLapTime"/>: a valid lap quicker than every earlier session with this car here, said once a session
    /// (a later, still quicker lap is the plain personal best again).
    /// </summary>
    private void CheckMemoryBest(float lapTime, bool valid)
    {
        LastLapBeatMemory = false;
        if (_memoryBestSaid || !valid || _mode != CoachMode.Technique || _recall is not { BestSameCar: > 0 } r) return;
        float gain = r.BestSameCar - lapTime;
        if (gain < 0.05f) return;
        _memoryBestSaid = true;
        LastLapBeatMemory = true;
        Enqueue(new CoachMessage { Priority = 6, Topic = "memory-best" }.Add("mem_beat_best", new Seconds(gain)));
    }

    /// <summary>For the wrap at the end of the session: today's best against the best of the earlier sessions.</summary>
    private void AddMemoryWrap(CoachMessage msg)
    {
        if (_recall is not { BestSameCar: > 0 } r || _cleanLaps.Count == 0) return;
        float today = _cleanLaps.Min(), before = r.BestSameCar;
        if (today < before - 0.05f) msg.Add("mem_wrap_faster", new Seconds(before - today));
        else if (today - before <= 3f) msg.Add("mem_wrap_slower", new Seconds(MathF.Max(0.05f, today - before)));
    }
}
