using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// A session's corners the way Jack measures them: his corner map for the track (with the circuit's own corner numbers,
/// LoadCoachTrackMap) and every pass of every corner (CoachReplay). One source for every corner number PitCrew shows or
/// says: Jack on track, the AI coaches' tools and the coaches' write-up (owner, 15 Oct 2026: Jack, the drawer and the guides
/// must all say the same corner number).
/// </summary>
public sealed record SessionCorners(string Game, string Track, string Variation, float Length, TrackCornerMap Map, List<CornerRun> Runs)
{
    /// <summary>
    /// The session's fastest corners joined into one lap (<see cref="CombinedLap"/>, cut at this map's corners); null when
    /// the session has no valid lap or a piece nobody passed. The driver's own laps only: it needs no server.
    /// </summary>
    public CombinedLap? Combined { get; init; }

    /// <summary>The corner of the piece where the best lap leaves the most to the combined lap, and how much (s); null for none.</summary>
    public (TrackTurn Turn, float Seconds)? CombinedMost()
    {
        if (Combined?.MostGain is not { } piece) return null;
        float span = Map.Forward(piece.From, piece.To);
        if (span <= 0f) span = Map.TrackLength;
        var turn = Map.Turns.Where(t => Map.Forward(piece.From, t.Apex) <= span).OrderBy(t => t.MinSpeedKph).FirstOrDefault();
        return turn == null ? null : (turn, piece.Gain);
    }

    /// <summary>Null when the track has no corner map yet (Jack builds one from the first clean laps).</summary>
    public static SessionCorners? Measure(LocalTelemetryStore store, int sessionId)
    {
        if (store.GetSessionTrackInfo(sessionId) is not { } info) return null;
        var map = store.LoadCoachTrackMap(info.Game, info.Track, info.Variation)
                  ?? store.LoadCoachTrackMapSameLength(info.Game, info.Track, info.Variation, info.Length);
        if (map is not { Turns.Count: > 0 }) return null;
        float length = info.Length > 0 ? info.Length : map.TrackLength;
        var trace = CoachReplay.Replay(store.ReadCoachSamples(sessionId), length);
        return new SessionCorners(info.Game, info.Track, info.Variation, length, map, CoachReplay.MeasureAll(trace, map, "session"))
        {
            Combined = CombinedLap.Build(CoachReplay.GridLaps(trace, "session"), CombinedLap.Borders(map)),
        };
    }

    /// <summary>
    /// The write-up's corner analysis from Jack's passes: per corner the clean passes, speeds, brake point and pressure,
    /// trail braking, and the time lost as the AI tool gives it (the typical clean pass against the best one).
    /// </summary>
    public CornerAnalysisResult ToCornerAnalysis()
    {
        var result = new CornerAnalysisResult();
        foreach (var turn in Map.Turns.OrderBy(t => t.Number))
        {
            var clean = Runs.Where(r => r.TurnNumber == turn.Number && r.Valid).ToList();
            if (clean.Count == 0) continue;
            // Jack never measures against a pass made in another car's tow
            var best = clean.Where(r => !r.Towed).OrderBy(r => r.TechTime).FirstOrDefault() ?? clean.OrderBy(r => r.TechTime).First();
            float typical = Median(clean.Select(r => r.TechTime));
            var braked = clean.Where(r => r.BrakePoint.HasValue).ToList();
            result.Corners.Add(new CornerData
            {
                CornerNumber = turn.Number,
                Passes = clean.Count,
                AvgEntrySpeed = clean.Average(r => r.EntrySpeed) * 3.6f,
                AvgApexSpeed = clean.Average(r => r.MinSpeedKph),
                AvgMinSpeed = clean.Average(r => r.MinSpeedKph),
                AvgExitSpeed = clean.Average(r => r.ExitSpeed) * 3.6f,
                BestApexTime = best.TechTime,
                AvgApexTime = typical,
                // Where braking starts, in metres from the line; 0 for a corner taken without braking
                AvgBrakeDistance = braked.Count > 0 ? braked.Average(r => r.BrakePoint!.Value) : 0,
                AvgBrakePressure = braked.Count > 0 ? braked.Average(r => r.PeakBrake) : 0,
                AvgTrailBraking = TrailShare(braked, best),
                TimeLoss = clean.Count >= 2 ? typical - best.TechTime : 0,
                // The newest clean passes against the best, as Jack and the corner_stats tool judge them
                Findings = clean.Count >= 2
                    ? CornerDiagnosis.Diagnose(clean.Where(r => r != best).OrderByDescending(r => r.Lap).Take(5).ToList(), best, turn, Map)
                        .Where(f => f.Score >= 1f).Select(f => f.Kind).ToList()
                    : new List<FindingKind>(),
            });
        }
        result.WorstCorners = result.Corners.Where(c => c.Passes >= 2).OrderByDescending(c => c.TimeLoss).Take(5).ToList();
        // The fastest corners of the session as one lap, when it says something: every piece passed twice, and under the best lap
        if (Combined is { Thin: false, Gain: >= 0.05f } combined)
        {
            result.CombinedLapTime = combined.LapTime;
            result.CombinedGain = combined.Gain;
            result.CombinedLaps = combined.LapsUsed;
            if (CombinedMost() is var (turn, seconds))
            {
                result.CombinedMostCorner = turn.Number;
                result.CombinedMostGain = seconds;
            }
        }
        return result;
    }

    /// <summary>
    /// Trail braking as a share of the best pass's: how far past turn-in the typical pass stays on the brake, against the
    /// best pass (capped at 100 %). So it agrees with Jack's "released too early" (ReleaseTooEarly) under it in the write-up;
    /// counting the passes that trail-brake at all said "100 %" right above "hold the brake longer" (Donington 286, T9). A
    /// best pass with hardly any trail: the share of passes that trail-brake.
    /// </summary>
    private float TrailShare(List<CornerRun> braked, CornerRun best)
    {
        if (braked.Count == 0) return 0;
        float? Trail(CornerRun r) => r.BrakeRelease is float release && r.TurnIn is float turnIn ? Map.Delta(turnIn, release) : null;
        if (Trail(best) is float bestTrail && bestTrail >= 5f)
        {
            var trails = braked.Select(Trail).Where(x => x.HasValue).Select(x => Math.Max(0f, x!.Value)).ToList();
            return trails.Count > 0 ? Math.Min(1f, Median(trails) / bestTrail) : 0;
        }
        return braked.Count(r => Trail(r) > 0) / (float)braked.Count;
    }

    private static float Median(IEnumerable<float> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2f;
    }
}
