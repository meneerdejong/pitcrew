namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Jack and the lap of the fastest corners (12 November 2026). The owner: "One player may have the fastest round but he might
/// not have the best corners ... We should be able to combine the fastest corners ... to create the fastest theoretical lap.
/// This should also work if there is only one player."
///
/// Two laps, by the same rules (<see cref="CombinedLap"/>):
///  - the driver's own: every lap of this session and of the earlier sessions with this car here, kept on a ten-metre grid
///    (<see cref="GridLap"/>), cut at the corners of the map. It needs no server and no other driver;
///  - everyone's: the night's file for this car and track (<see cref="FieldLap"/>), when the app has one and the night
///    calls it good.
/// Jack names them, he does not coach a corner from them (the corner he works on still comes from the driver's own passes):
///  - in the overview of a track, once, one sentence on what is possible here, the nearest first: the driver's own best
///    corners together, else the fastest corners driven here, else the lap the car's limits allow (CornerCoach.CarLap);
///  - when asked where the time is: the driver's own combined lap, and the piece where the fastest corners driven here
///    are furthest ahead of his own best pass, clock against clock;
///  - at the end of a session: today's best corners together against today's best lap.
/// </summary>
public sealed partial class CornerCoach
{
    /// <summary>The best lap must leave this much to the combined lap before it is worth a sentence (s).</summary>
    public const float CombinedWorth = 0.15f;
    /// <summary>With fewer laps than this the best corners together say little yet.</summary>
    public const int CombinedMinLaps = 4;
    /// <summary>A piece of everyone's lap must be this much quicker than the driver's own best pass of it (s).</summary>
    public const float FieldPieceWorth = 0.2f;
    /// <summary>More than this on one piece is not a way of driving it but something else (another layout, a pit lane).</summary>
    public const float FieldPieceMost = 5f;
    private const int MaxGridLaps = 150;

    private readonly List<(bool Wet, GridLap Lap)> _gridLaps = new();
    private readonly List<GridLap> _historyLaps = new();
    private FieldLap? _fieldLap;
    private int _gridLapNext = int.MinValue;
    private readonly Dictionary<bool, (int Session, int History, TrackCornerMap? Map, CombinedLap? Lap)> _combined = new();

    private void ResetCombined()
    {
        _gridLaps.Clear();
        _historyLaps.Clear();
        _fieldLap = null;
        _gridLapNext = int.MinValue;
        _combined.Clear();
    }

    /// <summary>The laps of the earlier sessions with this car here, in these conditions (the app reads them in the background).</summary>
    public void AddHistoryLaps(IEnumerable<GridLap> laps)
    {
        int before = _historyLaps.Count;
        _historyLaps.AddRange(laps.Where(l => l.Time > 0f).OrderBy(l => l.Time).Take(CombinedLap.MaxLaps));
        if (_historyLaps.Count > before) _out.Log($"ronden uit eerdere sessies voor de beste bochten samen: {_historyLaps.Count - before}");
    }

    /// <summary>The conditions changed: the earlier sessions' laps are of the other weather (the app adds the right ones again).</summary>
    private void ForgetHistoryLaps() => _historyLaps.Clear();

    /// <summary>The night's lap of every driver's fastest corners for this car and track, or null for none.</summary>
    public void SetFieldLap(FieldLap? lap)
    {
        _fieldLap = lap;
        if (lap != null)
            _out.Log($"snelste bochten van alle rijders: {lap.LapTime:F3} tegen een beste ronde van {lap.BestLapTime:F3}, " +
                     $"{lap.Laps} ronden van {lap.Drivers} rijders, {lap.Trust}{(lap.Good ? "" : " (niet gebruikt)")}");
    }

    /// <summary>The night's lap of every driver's fastest corners, when Jack has one.</summary>
    public FieldLap? FieldLap => _fieldLap;

    /// <summary>
    /// A lap is over the line: it is kept on the grid, with the laps before it that were not whole in the trace yet. The
    /// trace holds the last three laps; a lap with a jump in it (back to the pits) is never whole and is passed over.
    /// </summary>
    private void NoteGridLaps(int finishedLap)
    {
        if (_trace == null) return;
        for (int lap = Math.Max(_gridLapNext, finishedLap - 2); lap <= finishedLap; lap++)
        {
            var grid = GridLap.From(_trace, lap);
            if (grid == null)
            {
                if (lap == finishedLap) break;      // its last metres are not on the grid yet: at the next line
                _gridLapNext = lap + 1;
                continue;
            }
            _gridLaps.Add((_wet, grid));
            _gridLapNext = lap + 1;
        }
        if (_gridLaps.Count > MaxGridLaps)
        {
            // The slowest go: a best corner is not in a cool-down lap
            var slowest = _gridLaps.OrderByDescending(g => g.Lap.Time).First();
            _gridLaps.Remove(slowest);
        }
    }

    private List<GridLap> OwnLaps(bool todayOnly)
    {
        var laps = _gridLaps.Where(g => g.Wet == _wet).Select(g => g.Lap).ToList();
        if (!todayOnly) laps.AddRange(_historyLaps);
        return laps;
    }

    /// <summary>
    /// The driver's own best corners as one lap: this session's laps and, unless <paramref name="todayOnly"/>, those of the
    /// earlier sessions with this car here. Null without a final map, without a valid lap, or with a piece never passed.
    /// </summary>
    public CombinedLap? OwnCombined(bool todayOnly = false)
    {
        if (_map is not { Provisional: false } map) return null;
        int session = _gridLaps.Count, history = todayOnly ? 0 : _historyLaps.Count;
        if (_combined.TryGetValue(todayOnly, out var kept) && kept.Session == session && kept.History == history && kept.Map == map)
            return kept.Lap;
        var lap = CombinedLap.Build(OwnLaps(todayOnly), CombinedLap.Borders(map));
        _combined[todayOnly] = (session, history, map, lap);
        if (lap != null)
            _out.Log($"beste bochten samen{(todayOnly ? " (vandaag)" : "")}: {lap.LapTime:F3} tegen een beste ronde van {lap.BestLapTime:F3} " +
                     $"({lap.Gain:F3} s, aansluiten {lap.Joins:F3} s), {lap.Pieces.Count} stukken uit {lap.LapsUsed} van {lap.Laps} ronden" +
                     (lap.Thin ? ", dun" : ""));
        return lap;
    }

    /// <summary>The own combined lap when it is worth naming: enough laps, every piece passed twice, and clearly under the best lap.</summary>
    private CombinedLap? OwnCombinedWorth(bool todayOnly = false) =>
        OwnCombined(todayOnly) is { Thin: false } lap && lap.Laps >= CombinedMinLaps && lap.Gain >= CombinedWorth ? lap : null;

    /// <summary>The slowest corner of the map between two places on the lap: the corner a piece is about.</summary>
    private TrackTurn? TurnIn(float from, float to)
    {
        if (_map is not { } map) return null;
        float span = map.Forward(from, to);
        if (span <= 0f) span = map.TrackLength;
        return map.Turns.Where(t => map.Forward(from, t.Apex) <= span).OrderBy(t => t.MinSpeedKph).FirstOrDefault();
    }

    /// <summary>The corner of the piece where the driver's best lap leaves the most to his own combined lap, and how much (s).</summary>
    public (TrackTurn Turn, float Seconds)? OwnCombinedMost()
    {
        if (OwnCombinedWorth() is not { MostGain: { } piece }) return null;
        return TurnIn(piece.From, piece.To) is { } turn ? (turn, piece.Gain) : null;
    }

    /// <summary>
    /// The sentence for the overview on the lap of the fastest corners: the driver's own when he has one worth naming, else
    /// everyone's when it lies under the lap Jack compares with. Null for neither.
    /// </summary>
    private CoachMessage? CombinedLapLine()
    {
        if (OwnCombinedWorth() is { } own)
            return new CoachMessage { Priority = 2, Topic = "tech-overview-combined" }
                .Add("cc_ov_combined", new LapTimeValue(own.LapTime), new Seconds(own.Gain));
        if (_fieldLap is { Good: true } field && (_rivalLapTime <= 0 || field.LapTime < _rivalLapTime * (1f - CarLapWorthShare)))
            return new CoachMessage { Priority = 2, Topic = "tech-overview-combined" }.Add("cc_ov_field", new LapTimeValue(field.LapTime));
        return null;
    }

    /// <summary>
    /// The piece of the lap where the fastest corners driven here are furthest ahead of the driver's own best pass: its
    /// corner and the seconds, clock against clock on the night's own piece. Null when the night's lap is not known or not
    /// good, the map is not final, or no piece has <see cref="FieldPieceWorth"/> in it.
    /// </summary>
    public (TrackTurn Turn, float Seconds)? FieldHasMost()
    {
        if (_fieldLap is not { Good: true } field || _map is not { Provisional: false }) return null;
        var laps = OwnLaps(todayOnly: false);
        if (laps.Count == 0) return null;
        (TrackTurn Turn, float Seconds)? most = null;
        foreach (var piece in field.Pieces)
        {
            float own = CombinedLap.QuickestPass(laps, (int)MathF.Round(piece.From / GridLap.Step), (int)MathF.Round(piece.To / GridLap.Step));
            float loss = own - piece.Time;
            if (float.IsNaN(own) || !(loss >= FieldPieceWorth) || loss > FieldPieceMost) continue;
            if (TurnIn(piece.From, piece.To) is not { } turn) continue;
            if (most == null || loss > most.Value.Seconds) most = (turn, loss);
        }
        return most;
    }

    /// <summary>For the wrap at the end of the session: today's best corners together against today's best lap.</summary>
    private void AddCombinedWrap(CoachMessage msg)
    {
        if (OwnCombinedWorth(todayOnly: true) is { } today)
            msg.Add("cc_wrap_combined", new LapTimeValue(today.LapTime), new Seconds(today.Gain));
    }
}
