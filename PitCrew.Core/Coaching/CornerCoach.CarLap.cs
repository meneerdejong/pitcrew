namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Jack and the lap the car itself can do here (<see cref="IdealLap"/>, 11 November 2026). The reference lap says what the
/// quick drivers do; this says what the car's own measured limits allow where they drive. Jack uses it in two places, and
/// only when the night calls the lap good:
///  - in the overview of a track, once: the lap time the car's limits allow, when that is clearly under the quick laps;
///  - when asked where the time is: the corner where the car can carry the most more than the driver's own best there.
/// He does not coach a corner from it: the corner he works on still comes from the driver's own best and the quick laps.
/// </summary>
public sealed partial class CornerCoach
{
    private IdealLap? _carLap;

    /// <summary>The car must be able to carry this much more through a corner than the driver's best before it is said (km/h).</summary>
    public const float CarMoreKph = 5f;

    /// <summary>The car's lap must be this much under the quick laps before its time is worth a sentence (share of the lap).</summary>
    public const float CarLapWorthShare = 0.003f;

    /// <summary>The lap the car's limits allow on this track, or null for none (also for one the night does not call good).</summary>
    public void SetCarLap(IdealLap? lap)
    {
        _carLap = lap is { Good: true } ? lap : null;
        if (lap != null)
            _out.Log($"ideale ronde van de auto: {lap.LapTime:F3} tegen {lap.QuickLapTime:F3} van de snelle ronden, {lap.Trust}" +
                     (_carLap == null ? " (niet gebruikt)" : $", {lap.Corners.Count} bochten"));
    }

    /// <summary>The lap the car's limits allow here, when Jack has one he trusts.</summary>
    public IdealLap? CarLap => _carLap;

    /// <summary>The sentence for the overview: the car's own lap, when it lies clearly under the lap Jack compares with.</summary>
    private CoachMessage? CarLapLine()
    {
        if (_carLap is not { } car || _rivalLapTime <= 0) return null;
        // Against the lap Jack names in the same breath: the reference lap, or the fastest lap on record
        if (car.LapTime > _rivalLapTime * (1f - CarLapWorthShare)) return null;
        return new CoachMessage { Priority = 2, Topic = "tech-overview-car" }.Add("cc_ov_car", new LapTimeValue(car.LapTime));
    }

    /// <summary>
    /// The corner where the car can carry the most more than the driver's best pass there: the corner, both speeds (km/h)
    /// and about what that is worth (the corner formula's seconds per km/h at the slowest point). Null when the car's lap
    /// is not known, the map is not final, or no corner has <see cref="CarMoreKph"/> in it.
    /// </summary>
    public (TrackTurn Turn, float CarKph, float OwnKph, float Seconds)? CarHasMost()
    {
        if (_carLap is not { } car || _map is not { Provisional: false } map) return null;
        (TrackTurn Turn, float CarKph, float OwnKph, float Seconds)? most = null;
        foreach (var turn in map.Turns)
        {
            if (_best.GetValueOrDefault(turn.Number) is not { MinSpeed: > 0 } own) continue;
            float carKph = car.SlowestBetween(turn.Start, turn.End) * 3.6f, ownKph = own.MinSpeed * 3.6f;
            float more = carKph - ownKph;
            if (!(more >= CarMoreKph)) continue;
            float seconds = more * CornerTimeModel.SecondsPerKph(ownKph);
            if (most == null || seconds > most.Value.Seconds) most = (turn, carKph, ownKph, seconds);
        }
        return most;
    }
}
