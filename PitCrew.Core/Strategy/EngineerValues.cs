using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Core.Strategy;

// Waarden in Carlo's zinnen. De tekst ("62 litres", "lap 12", "a fresh set
// of softs") maakt CarloPhrases ervan, zodat de kern los blijft van taal.

public readonly record struct Litres(float Value);
public readonly record struct LitresPerLap(float Value);

/// <summary>Een ronde bij nummer: "lap 12".</summary>
public readonly record struct LapNumber(int Value);

/// <summary>Een aantal ronden: "three laps".</summary>
public readonly record struct LapCount(float Value);

/// <summary>Wat er bij een stop gebeurt: brandstof en/of banden.</summary>
public readonly record struct StopWork(float Fuel, bool Tyres, CompoundKind Compound, float LitresPerLap);

public readonly record struct TyreSet(CompoundKind Kind);
public readonly record struct DriverName(string Value);
public readonly record struct Minutes(float Value);

/// <summary>Aantal setupwijzigingen: "one change", "three changes".</summary>
public readonly record struct ChangeCount(int Value);

/// <summary>Aantal stops: "two stops".</summary>
public readonly record struct StopCount(int Value);

/// <summary>Een plek in de uitslag: "P7".</summary>
public readonly record struct RacePosition(int Value);

/// <summary>
/// Traffic where you come out of the pits: slower-class cars just ahead ("two GT4 cars"), or a rival of your own class
/// (by name) when there are none.
/// </summary>
public readonly record struct TrafficRef(int Slower, string SlowerClass, string? Rival);

/// <summary>Een setupwijziging, als zin: "soften the front anti-roll bar".</summary>
public readonly record struct ChangeRef(SetupChange Change);

/// <summary>De reden van een setupwijziging, als zin: "the fronts lock under braking".</summary>
public readonly record struct SymptomRef(SetupChange Change);

/// <summary>Waar Carlo naartoe praat. In de app: tekst en stem. In de simulatie: een logboek.</summary>
public interface IEngineerOutput
{
    void Say(CoachMessage message);
    void AdviceReady(SetupAdvice advice);
    void StrategyReady(StrategySnapshot snapshot);
    void Log(string text);
}

/// <summary>Wat Carlo al wist voor deze sessie: van eerder dit weekend of uit eerdere sessies.</summary>
public sealed class EngineerHistory
{
    public float LitresPerLap { get; set; }
    public float FuelMultiplier { get; set; } = 1f;
    public float AvgLapTime { get; set; }

    /// <summary>The best clean lap; the length of a timed race comes from it before the start (see RaceEngineer.RaceLengthPace).</summary>
    public float BestLapTime { get; set; }
    public float TyreWearPerLap { get; set; }
    public float TyreMultiplier { get; set; } = 1f;

    /// <summary>"eerder dit weekend", "eerdere sessies".</summary>
    public string Source { get; set; } = "";
}

/// <summary>Where Carlo's fuel figure comes from, for the screen in the chosen language.</summary>
public enum FuelSourceKind { None, Off, Measured, History }

/// <summary>De stand van de strategie, voor het scherm en de AI-chat.</summary>
public sealed class StrategySnapshot
{
    public RacePlan Plan { get; init; } = new();
    public StrategyResult? Result { get; init; }
    public float LitresPerLap { get; init; }
    public string FuelSource { get; init; } = "";

    /// <summary>
    /// The same as FuelSource, for the screen: the app words it in the chosen language (the Dutch summary below was what the
    /// Carlo tab showed, also in the English app: the 0.8.2 review on overtake.gg). With History, <see cref="HistorySource"/>
    /// says which history; empty means earlier this weekend.
    /// </summary>
    public FuelSourceKind FuelSourceKind { get; init; }
    public string HistorySource { get; init; } = "";

    /// <summary>The race length in laps Carlo works with (0 if unknown), the lap to show as "now", the measured pit loss (0: not yet).</summary>
    public float TotalLaps { get; init; }
    public int NowLap { get; init; }
    public float PitLoss { get; init; }
    public float AvgLapTime { get; init; }
    public float TyreWearPerLap { get; init; }
    public bool Live { get; init; }
    public float FuelNow { get; init; }
    public int LapInProgress { get; init; }

    /// <summary>Leesbare samenvatting (Nederlands), meerdere regels.</summary>
    public string Summary { get; init; } = "";

    /// <summary>Dezelfde samenvatting in het Engels, voor de AI-chat met Carlo.</summary>
    public string SummaryEnglish { get; init; } = "";
}
