using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Services;

/// <summary>
/// The car itself (10 November 2026): what it holds in this game, measured over every PitCrew driver who drove it
/// (<see cref="CarLimits"/>, made by the night from the archive). With a session:
///  - Jack gets the car's limit, to hold the driver's stint against it (CornerCoach.Limit);
///  - Carlo's tyre window comes from where this car really runs instead of one window for every car (TyreWindow.FromMeasured),
///    unless the game gives the tyre's own window (RaceRoom), which replaces it on the first frame.
/// sync.log says what was found ("Awareness" lines). Not on a rally stage, a drift run or in the destruction mode: there the
/// grip is the surface's or not the point.
/// </summary>
public partial class CoachingEngine
{
    /// <summary>The measured limit of this session's car, or null when the car has none (yet).</summary>
    public CarLimit? CarLimit { get; private set; }

    /// <summary>From OnSessionStart, after the windows were reset and the corner coach started.</summary>
    private void AdoptCarLimit(TelemetryData t, string? gameName)
    {
        // The night's newer set, where there is one (the owner's game PC through the Reference folder, a player's own night).
        CarLimits.UseFile(Path.Combine(ReferenceLapStore.DefaultFolder, "car-limits.json"));
        AdoptCarPower(t, gameName);   // the engine and where to shift (CoachingEngine.ShiftPoints)
        CarLimit = RallyMode || DriftMode || DestructionMode ? null : CarLimits.Find(gameName, t.CarName, t.CarClass);
        if (_cornerCoach != null) _cornerCoach.CarLimit = CarLimit;
        if (CarLimit is not { } limit)
        {
            OnAwareness?.Invoke($"Car limit: none for {gameName} / {t.CarName} ({t.CarClass}); {CarLimits.Count} cars known, set of {CarLimits.Generated}");
            return;
        }
        OnAwareness?.Invoke($"Car limit: {limit}; downforce {(limit.HasDownforce is bool d ? (d ? "yes" : "no") : "unknown")}"
                            + (float.IsNaN(limit.AeroGain()) ? "" : $" (+{limit.AeroGain() * 100:F0}% cornering at 200 km/h)"));

        if (TyreWindow.FromLimit(limit) is { } window && limit.Working is { } w)
        {
            _tyreWindow = window;
            OnAwareness?.Invoke($"Carlo tyre window from {w.Laps} measured laps of this car (front {w.TempFront.Value.Low:F0}-{w.TempFront.Value.High:F0}, "
                                + $"rear {w.TempRear.Value.Low:F0}-{w.TempRear.Value.High:F0}): cold under {window.Cold:F0}, axle hot from {window.AxleHot:F0}, "
                                + $"overheating over {window.Overheating:F0}");
        }
    }

    /// <summary>The car's measured working range is solid enough to speak of: its own record, or its class's, and enough laps.</summary>
    private CarWorkingRange? SpokenWorkingRange =>
        CarLimit is { Confidence: >= LimitConfidence.Medium, Working: { Laps: >= TyreWindow.MeasuredMinLaps } w } ? w : null;

    /// <summary>
    /// For Carlo's answers (TalkBack.Chat): where he calls this car's tyres cold and hot, and where the car is measured to
    /// work (temperatures, pressures). <paramref name="spokenTemps"/> are the temperatures his answer reads out (the middle of
    /// the tread where the game gives it): the measured range is of TelemetryData.TyreTemp, which is the same number in every
    /// game but Assetto Corsa and AC EVO (their core runs 6-11 degrees off the tread; measured on the archive, 10 November
    /// 2026), so there the range is left out rather than held against another temperature.
    /// </summary>
    private void FillCarFacts(TalkBackFacts f, TelemetryData t, float[]? spokenTemps)
    {
        bool sameTemps = spokenTemps is { Length: >= 4 } && t.TyreTemp is { Length: >= 4 }
                         && Math.Abs((spokenTemps[0] + spokenTemps[1]) - (t.TyreTemp[0] + t.TyreTemp[1])) / 2f < 2f;
        if (sameTemps && !ReferenceEquals(_tyreWindow, TyreWindow.Default))
        {
            f.TyresCold = _tyreWindow.Cold;
            f.TyresHot = _tyreWindow.AxleHot + 8f;   // his general pair is 102 for an axle and 110 here
        }
        FillShiftFacts(f);   // "when do I shift?"
        // "What can this car do?" on this track: the lap its limits allow here (the night's IdealLap, when Jack has one)
        if (_cornerCoach?.CarLap is { } carLap)
        {
            f.CarTrackLap = carLap.LapTime;
            f.CarTrackQuick = carLap.QuickLapTime;
        }
        // "What can this car do?": its own record, or its class's when that is solid (LimitUse.Usable), in g
        if (LimitUse.Usable(CarLimit) && CarLimit is { } limit)
        {
            const float g = 9.81f;
            f.CarGripSlow = limit.LatAt(100f) / g;
            if (limit.LatMeasuredTo >= 185f) f.CarGripFast = limit.LatAt(200f) / g;
            f.CarDownforce = limit.HasDownforce;
            if (limit.Brake.Count >= 3)
            {
                f.CarBrakeSlow = limit.BrakeAt(100f) / g;
                if (limit.Brake[^1].Kph >= 185f) f.CarBrakeFast = limit.BrakeAt(200f) / g;
            }
        }
        if (SpokenWorkingRange is not { } w) return;
        if (sameTemps && w.TempFront is { } front && w.TempRear is { } rear)
        {
            f.TyreWorkLow = MathF.Min(front.Low, rear.Low);
            f.TyreWorkHigh = MathF.Max(front.High, rear.High);
        }
        if (w.PressureFront is { } pf && w.PressureRear is { } pr)
        {
            (f.PressureWorkFrontLow, f.PressureWorkFrontHigh) = (pf.Low, pf.High);
            (f.PressureWorkRearLow, f.PressureWorkRearHigh) = (pr.Low, pr.High);
        }
    }
}
