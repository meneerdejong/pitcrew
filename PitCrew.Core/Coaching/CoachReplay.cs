namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Een opgenomen sessie (rijen uit de lokale database) opnieuw door het
/// sessiespoor halen: om van eerdere sessies de beste doorkomst per bocht te
/// kennen, en om een bochtkaart te bouwen voor een baan die we al kennen.
/// </summary>
public static class CoachReplay
{
    public static SessionTrace Replay(IEnumerable<CoachSample> samples, float trackLength)
    {
        var trace = new SessionTrace(trackLength);
        foreach (var s in samples) trace.Add(s);
        return trace;
    }

    /// <summary>
    /// De snelste ronde zonder pits of ongeldig-vlag, als venster van lijn tot lijn.
    /// </summary>
    public static (TraceWindow Window, float LapTime)? FastestCleanLap(SessionTrace trace)
    {
        float L = trace.TrackLength;
        (TraceWindow, float)? best = null;
        for (int lap = 0; lap <= trace.LapIndex; lap++)
        {
            if (!trace.TryGetWindow(lap * L, (lap + 1) * L, out var w)) continue;
            if (!TrackCornerMap.IsCleanReferenceLap(w, w.Count)) continue;
            float t = w.Time[^1] - w.Time[0];
            if (t < 10f) continue;
            if (best == null || t < best.Value.Item2) best = (w, t);
        }
        return best;
    }

    /// <summary>
    /// Alle doorkomsten van alle bochten in het spoor. Rondes met een stuk
    /// pitstraat erin (uitloop, inloop) tellen niet mee.
    /// </summary>
    public static List<CornerRun> MeasureAll(SessionTrace trace, TrackCornerMap map, string source)
    {
        var runs = new List<CornerRun>();
        float L = trace.TrackLength;
        for (int lap = 0; lap <= trace.LapIndex; lap++)
        {
            // Een ronde met pitstraat erin (uit- of inloopronde) telt niet mee.
            bool pitLap = trace.AnyFlag(lap * L, (lap + 1) * L, SessionTrace.FlagInPit);

            foreach (var turn in map.Turns)
            {
                var run = CornerMeasure.Measure(trace, map, turn, lap, source);
                if (run == null) continue;
                runs.Add(pitLap ? Invalidate(run) : run);
            }
        }
        return runs;
    }

    /// <summary>
    /// Every lap of the trace that is whole, on the ten-metre grid: the laps of an earlier session for the driver's own best
    /// corners as one lap (<see cref="CombinedLap"/>). At most <see cref="CombinedLap.MaxLaps"/>, the quickest.
    /// </summary>
    public static List<GridLap> GridLaps(SessionTrace trace, string source)
    {
        var laps = new List<GridLap>();
        for (int lap = 0; lap <= trace.LapIndex; lap++)
            if (GridLap.From(trace, lap, source) is { } grid) laps.Add(grid);
        return laps.OrderBy(l => l.Time).Take(CombinedLap.MaxLaps).ToList();
    }

    private static CornerRun Invalidate(CornerRun r) => new()
    {
        TurnNumber = r.TurnNumber, Lap = r.Lap, Source = r.Source, Valid = false, InvalidReason = "pit",
        SegmentTime = r.SegmentTime, CornerTime = r.CornerTime, StraightLength = r.StraightLength, ExitTime = r.ExitTime,
        BrakePoint = r.BrakePoint, PeakBrake = r.PeakBrake,
        BrakeRelease = r.BrakeRelease, LiftPoint = r.LiftPoint, MinThrottle = r.MinThrottle,
        TurnIn = r.TurnIn, ApexPoint = r.ApexPoint, MinSpeed = r.MinSpeed, ThrottleOn = r.ThrottleOn,
        FullThrottle = r.FullThrottle, ThrottleLifted = r.ThrottleLifted, EntrySpeed = r.EntrySpeed,
        ExitSpeed = r.ExitSpeed, ApexGear = r.ApexGear, Window = null,
    };

    /// <summary>
    /// Alleen de snelste paar doorkomsten per bocht bewaren (met spoor); de rest kan weg.
    /// Meer dan één, want de coach vertrouwt een beste pas als hij nog eens gehaald is.
    /// </summary>
    public static List<CornerRun> TopPerTurn(IEnumerable<CornerRun> runs, int count = 3) =>
        runs.Where(r => r.Valid)
            .GroupBy(r => r.TurnNumber)
            .SelectMany(g => g.OrderBy(r => r.TechTime).Take(count))
            .ToList();
}
