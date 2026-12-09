using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Services;

/// <summary>
/// Jack's corner work for the website (10 Oct 2026): the control figures, the rung of the skill ladder and a table per
/// corner, measured in the app (the server cannot measure corners) and sent with the session. Since 22 November 2026 also
/// the corners as the Jack tab draws them (turn-in, apex, exit) and the car's temperature windows, so the website's map,
/// chart and car picture match the app. One builder for Windows and Linux.
/// </summary>
public static class CornerCoachPayload
{
    /// <summary>The figures of one recorded session, or null when it has no corner map or no samples (nothing to say).</summary>
    public static object? Build(LocalTelemetryStore store, int localId)
    {
        if (store.GetSessionTrackInfo(localId) is not { Length: > 0 } info) return null;
        var map = store.LoadCoachTrackMap(info.Game, info.Track, info.Variation);
        if (map == null) return null;
        var samples = store.ReadCoachSamples(localId);
        if (samples.Count == 0) return null;

        // The real corner names (La Source, Eau Rouge...), as the coach uses them while driving
        map.ClearNames();
        var (catalog, exact) = CornerNameCatalog.For(info.Game, info.Track, info.Variation);
        map.ApplyNames(catalog, exact);

        var laps = store.GetLapTimesForSession(localId).Where(l => l.Valid && l.LapTime > 0).Select(l => l.LapTime).ToList();
        var runs = CoachReplay.MeasureAll(CoachReplay.Replay(samples, info.Length), map, $"upload:{localId}");
        if (runs.Count == 0) return null;
        var score = SkillLadder.Score(runs, map, laps);
        var rung = SkillLadder.WeakestRung(score);
        float? N(float v) => float.IsNaN(v) ? null : MathF.Round(v, 2);

        return new
        {
            version = 1,
            brake_point_spread_m = N(score.BrakePointSpread),
            lap_spread_s = N(score.LapSpread),
            min_speed_delta_kph = N(score.MinSpeedDelta),
            corners_counted = score.Corners,
            rung = rung switch
            {
                SkillRung.Consistency => "consistency", SkillRung.Rotation => "rotation", SkillRung.Line => "line",
                SkillRung.TrailBraking => "trail", _ => "brake_point",
            },
            corners = SkillLadder.CornerTable(runs, map).Select(c => new
            {
                turn = map.TurnByNumber(c.Turn)?.Label ?? c.Turn, // the circuit's number, as Jack says it
                name = c.Name,
                passes = c.Passes,
                brake_spread_m = c.BrakeSpread is float b ? MathF.Round(b, 1) : (float?)null,
                best_min_kph = MathF.Round(c.BestMinKph, 1),
                median_min_kph = MathF.Round(c.MedianMinKph, 1),
                time_left_s = MathF.Round(c.TimeLeft, 3),
            }).ToList(),
            turns = map.DrawnCorners().Select(c => new
            {
                turn = c.Label, name = c.Name,
                start_m = MathF.Round(c.Start, 1), apex_m = MathF.Round(c.Apex, 1), end_m = MathF.Round(c.End, 1),
            }).ToList(),
            heat = HeatWindows(store, info.Game, localId),
        };
    }

    /// <summary>
    /// The car's temperature windows, so the website colours tyres and brakes as the app does (HeatColors): this car's
    /// measured window where there is one, else the general slick, and the brake material by class. A window RaceRoom gives
    /// live is not kept with the session, so there the measured or general one is sent.
    /// </summary>
    private static object HeatWindows(LocalTelemetryStore store, string game, int localId)
    {
        var car = store.GetSessionCar(localId);
        var tyres = TyreWindow.FromLimit(CarLimits.Find(game, car?.Car, car?.CarClass)) ?? TyreWindow.Default;
        var brakes = BrakeWindow.For(game, car?.CarClass ?? "");
        return new
        {
            tyre_cold = MathF.Round(tyres.Cold, 1), tyre_hot = MathF.Round(tyres.AxleHot, 1), tyre_over = MathF.Round(tyres.Overheating, 1),
            brake_cold = brakes.Cold, brake_hot = brakes.Hot, brake_danger = brakes.Danger,
        };
    }
}
