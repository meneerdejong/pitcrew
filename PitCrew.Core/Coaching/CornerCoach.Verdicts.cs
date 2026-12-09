namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Jack and where the game takes the lap (<see cref="TrackVerdicts"/>, 13 November 2026). Every game draws the line its own
/// way; the night counted, per game and track, every lap a game took and where. Jack lays those on his own corners and
/// says what stands out, in three places:
///  - in a practice, once per track while the app runs, a lap after his overview of the lap: the corner (or the two) where
///    this game takes the most laps;
///  - when the game takes the driver's own lap in such a corner: that it does so there more than elsewhere, with the share
///    of all the laps lost on this track, once per corner a session, whichever corner he is working on;
///  - when asked ("where does the game take the lap?"): the same corners, or that none stands out, and how often all four
///    wheels off the road cost the lap here.
/// A corner is named only when several drivers lost laps there (TrackVerdicts.Spots): one driver's habit is not the game's
/// line. He says where the game takes laps, not where it lets them stand: his own rule stays two wheels on the track.
/// </summary>
public sealed partial class CornerCoach
{
    /// <summary>A second corner is named beside the first when the game took at least this share of the first's laps there.</summary>
    public const float SecondSpotShare = 0.6f;
    /// <summary>Completed laps before the line on where the game takes laps: the overview of the lap comes first.</summary>
    public const int VerdictsMinLaps = 2;

    private TrackVerdicts? _verdicts;
    private (TrackVerdicts? For, TrackCornerMap? Map, IReadOnlyList<LostLapSpot> Spots) _verdictSpots;
    // Layouts whose corners were named while the app runs: practice, qualifying and race of a weekend hear it once
    private readonly HashSet<string> _verdictsBriefed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _verdictSpotSaid = new();

    private void ResetVerdicts()
    {
        _verdicts = null;
        _verdictSpots = default;
        _verdictSpotSaid.Clear();
    }

    /// <summary>What the night knows about where this game takes the lap on this track and layout, or null for nothing.</summary>
    public void SetTrackVerdicts(TrackVerdicts? verdicts)
    {
        _verdicts = verdicts;
        _verdictSpots = default;
        if (verdicts != null)
            _out.Log($"waar het spel de ronde afkeurt: {verdicts.Lost} van {verdicts.Laps} ronden kwijt, {verdicts.Drivers} rijders" +
                     (verdicts.FourOffLostShare is float four ? $", vier wielen ernaast kost de ronde in {four * 100f:F0}%" : "") +
                     (verdicts.Known ? "" : " (te weinig ronden)"));
    }

    /// <summary>What Jack knows about where this game takes the lap here.</summary>
    public TrackVerdicts? Verdicts => _verdicts;

    /// <summary>The corners of the map where this game takes laps, most first; empty without the night's file or a final map.</summary>
    public IReadOnlyList<LostLapSpot> VerdictSpots()
    {
        if (_verdicts is not { Known: true } verdicts || _map is not { Provisional: false } map) return Array.Empty<LostLapSpot>();
        if (ReferenceEquals(_verdictSpots.For, verdicts) && ReferenceEquals(_verdictSpots.Map, map)) return _verdictSpots.Spots;
        var spots = verdicts.Spots(map);
        _verdictSpots = (verdicts, map, spots);
        // Every corner with what was counted there, so a corner that is not named can be seen to have been weighed
        _out.Log("waar het spel de ronde afkeurt, per bocht: " + string.Join(", ", verdicts.PerCorner(map).Select(s =>
                     $"T{s.Turn.Number} {s.Lost} van {s.Drivers} rijders ({s.Share * 100f:F0}%)")) +
                 (spots.Count == 0 ? "; geen bocht springt eruit" : "; eruit: " + string.Join(", ", spots.Select(s => $"T{s.Turn.Number}"))));
        return spots;
    }

    /// <summary>The corners to name: the one where the game takes the most laps, and the next when it is nearly as many; in
    /// the order they are driven.</summary>
    private List<LostLapSpot> SpotsToName()
    {
        var spots = VerdictSpots();
        if (spots.Count == 0) return new List<LostLapSpot>();
        var named = new List<LostLapSpot> { spots[0] };
        if (spots.Count > 1 && spots[1].Lost >= SecondSpotShare * spots[0].Lost) named.Add(spots[1]);
        return named.OrderBy(s => s.Turn.Start).ToList();
    }

    /// <summary>At a lap line in a practice, a lap after the overview: where this game takes the lap on this track, once.</summary>
    private void BriefVerdicts()
    {
        if (Options.Brief || _verdicts == null || _completedLaps < VerdictsMinLaps || !TimeForNewWork) return;
        var named = SpotsToName();
        if (named.Count == 0) return;
        if (!_verdictsBriefed.Add($"{_verdicts.Game}|{_verdicts.Track}|{_verdicts.Variation}")) return;
        var map = _map!;
        var msg = new CoachMessage { Priority = 2, Topic = "tech-overview-limits" };
        if (named.Count > 1)
            msg.Add("cc_ov_limits_two", new TurnRef(named[0].Turn, map, Short: true), new TurnRef(named[1].Turn, map, Short: true));
        else
            msg.Add("cc_ov_limits", new TurnRef(named[0].Turn, map, Short: true));
        Enqueue(msg);
    }

    /// <summary>
    /// The game took the driver's lap in a corner where it takes laps from more drivers: Jack says so, with the share of all
    /// the laps lost on this track, once per corner a session. True when he did (nothing more is said about that pass).
    /// </summary>
    private bool SayVerdictSpot(CornerRun run, TrackTurn turn)
    {
        if (_invalidSaidLap == run.Lap || _map is not { } map) return false;
        var first = FirstPart(turn);
        // Where the verdict fell, not the whole stretch the corner is timed over: a lap taken far down the straight after
        // it is not this corner's
        if (run.LimitsAt is float at && !ReferenceEquals(TrackVerdicts.TurnOf(map, at), first)) return false;
        var spot = VerdictSpots().FirstOrDefault(s => ReferenceEquals(s.Turn, first));
        if (spot == null || !_verdictSpotSaid.Add(first.Number)) return false;
        _invalidSaidLap = run.Lap;
        Enqueue(new CoachMessage { Priority = 6, Topic = "tech-limits" }
            .Add("cc_limits_spot", new TurnRef(first, map, Short: true), new Percent(MathF.Round(spot.Share * 100f))));
        // In the corner being worked on it is an attempt that did not work out, like any other pass over the limits
        if (IsFocusPart(run.TurnNumber)) CountSpoiledPass();
        return true;
    }

    /// <summary>
    /// "Where does the game take the lap?": the corner or the two where it takes the most, else that no corner stands out
    /// with the share of all laps it takes; and how often all four wheels off the road cost the lap here, when the night
    /// could tell. Without the night's file (or before the map is final): that Jack cannot tell yet.
    /// </summary>
    public CoachMessage WhereLapsAreTaken()
    {
        var m = new CoachMessage { Priority = 3, Topic = "talkback" };
        if (_verdicts is not { Known: true } verdicts || _map is not { Provisional: false } map) return m.Add("talk_limits_unknown");
        var named = SpotsToName();
        if (named.Count > 1)
            m.Add("talk_limits_two", new TurnRef(named[0].Turn, map, Short: true), new TurnRef(named[1].Turn, map, Short: true));
        else if (named.Count == 1)
            m.Add("talk_limits_one", new TurnRef(named[0].Turn, map, Short: true), new Percent(MathF.Round(named[0].Share * 100f)));
        else
            m.Add("talk_limits_spread", new Percent(verdicts.Lost > 0 ? MathF.Max(1f, MathF.Round(verdicts.LostShare * 100f)) : 0f));
        if (!Options.Brief && verdicts.FourOffLostShare is float four)
            m.Add("talk_limits_four", new Percent(MathF.Round(four * 100f)));
        return m;
    }
}
