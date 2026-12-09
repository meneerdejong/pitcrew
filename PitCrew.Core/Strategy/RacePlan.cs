using System.Globalization;

namespace PitCrewSharp.Core.Strategy;

/// <summary>Hoe lang de race is: een aantal ronden, of een aantal minuten.</summary>
public enum RaceLength { Laps, Minutes }

/// <summary>Wat de speler over het weer weet (de voorspelling in het spel, of de kalender).</summary>
public enum WeatherForecast { Dry, Wet, RainExpected, DryingExpected }

/// <summary>
/// Wat Carlo over de race moet weten om een strategie te maken: hoe lang,
/// hoe snel brandstof en banden opgaan (de instellingen van de race), of
/// bijtanken mag, verplichte stops, en het weer.
///
/// De speler vult dit in op Carlo's pagina, of het komt uit de
/// kampioenschapskalender als die bij deze baan een ronde heeft. Het verbruik
/// zelf staat hier niet in: dat meet Carlo.
/// </summary>
public sealed class RacePlan
{
    public RaceLength LengthKind { get; set; } = RaceLength.Laps;

    /// <summary>Ronden, als de race op ronden gaat. Nul: onbekend.</summary>
    public int Laps { get; set; }

    /// <summary>Minuten, als de race op tijd gaat. Nul: onbekend.</summary>
    public int Minutes { get; set; }

    /// <summary>
    /// Een tijdrace: na afloop van de klok nog een hele ronde extra (sommige
    /// series en servers doen dat). De ronde die loopt als de klok op nul
    /// staat, wordt altijd afgemaakt en telt Carlo sowieso mee.
    /// </summary>
    public bool ExtraLap { get; set; }

    /// <summary>Een opwarmronde achter de safety car kost ook brandstof.</summary>
    public bool FormationLap { get; set; }

    /// <summary>Brandstofverbruik zoals in de race-instellingen: 0 = uit, 1 = normaal, 2 = dubbel.</summary>
    public float FuelMultiplier { get; set; } = 1f;

    /// <summary>Bandenslijtage zoals in de race-instellingen: 0 = uit, 1 = normaal, 3 = drie keer zo snel.</summary>
    public float TyreWearMultiplier { get; set; } = 1f;

    public bool RefuellingAllowed { get; set; } = true;

    /// <summary>Hoeveel keer je verplicht naar binnen moet.</summary>
    public int MandatoryStops { get; set; }

    /// <summary>Bij een verplichte stop moeten er ook nieuwe banden op.</summary>
    public bool MandatoryTyreChange { get; set; }

    public WeatherForecast Weather { get; set; } = WeatherForecast.Dry;

    /// <summary>Rond welke ronde het weer omslaat (regen verwacht / opdrogen). Nul: onbekend.</summary>
    public int WeatherChangeLap { get; set; }

    /// <summary>Hoeveel ronden brandstof er als marge in de tank blijft.</summary>
    public float ReserveLaps { get; set; } = 1f;

    /// <summary>Waar het plan vandaan komt, om te tonen: "handmatig", "kampioenschap ronde 3".</summary>
    public string Source { get; set; } = "";

    /// <summary>
    /// The race this plan was made for (<see cref="RaceKey"/>: game, track and layout), or empty when it was made with no
    /// game running: then it belongs to the first race that starts after it, and gets that race's key there. A plan made by
    /// hand used to stay for ever, so "10 laps, one mandatory stop with tyres" from one evening was Carlo's plan for every
    /// race in three other games the next day, and he called the driver in for it ten times (11 November 2026).
    /// </summary>
    public string MadeFor { get; set; } = "";

    /// <summary>When the player made the plan (UTC). Not set in a plan saved before 11 November 2026: such a plan belongs to no race any more.</summary>
    public DateTime MadeAt { get; set; }

    /// <summary>Is er genoeg ingevuld om mee te rekenen?</summary>
    public bool IsSet => LengthKind == RaceLength.Laps ? Laps > 0 : Minutes > 0;

    /// <summary>The plan says something that is true of one race only: its length, its stops, its weather.</summary>
    public bool HasRaceFacts => IsSet || MandatoryStops > 0 || MandatoryTyreChange || Weather != WeatherForecast.Dry || WeatherChangeLap > 0;

    /// <summary>How a race is told apart: the game, the track and its layout.</summary>
    public static string RaceKey(string? game, string? track, string? variation) =>
        $"{game?.Trim()}|{track?.Trim()}|{variation?.Trim()}".ToLowerInvariant();

    /// <summary>
    /// A plan made by hand that holds race facts for another race than the one at <paramref name="here"/>: made on another
    /// track or in another game, or saved before plans knew their race.
    /// </summary>
    public bool IsForAnotherRace(string here) =>
        Source == "handmatig" && HasRaceFacts && (MadeAt == default || (MadeFor.Length > 0 && !string.Equals(MadeFor, here, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The same plan without what belongs to one race (length, mandatory stops, the forecast). What the player set for his
    /// game stays: the multipliers, refuelling, the reserve, the formation lap, the extra lap.
    /// </summary>
    public RacePlan WithoutTheRace()
    {
        var plan = Clone();
        plan.Laps = 0;
        plan.Minutes = 0;
        plan.MandatoryStops = 0;
        plan.MandatoryTyreChange = false;
        plan.Weather = WeatherForecast.Dry;
        plan.WeatherChangeLap = 0;
        plan.MadeFor = "";
        plan.MadeAt = default;
        return plan;
    }

    /// <summary>
    /// The plan as it holds for the race at <paramref name="here"/>: without the race facts when it was made for another
    /// race, and marked as this race's when it was made with no game running. <paramref name="changed"/>: save it again.
    /// </summary>
    public RacePlan ForRace(string here, out bool changed, out bool dropped)
    {
        changed = dropped = false;
        if (Source != "handmatig") return this;
        if (IsForAnotherRace(here)) { changed = dropped = true; return WithoutTheRace(); }
        if (HasRaceFacts && MadeFor.Length == 0)
        {
            changed = true;
            var plan = Clone();
            plan.MadeFor = here;
            return plan;
        }
        return this;
    }

    public RacePlan Clone() => (RacePlan)MemberwiseClone();

    /// <summary>Korte leesbare vorm voor het scherm, bv. "25 ronden, brandstof 2×, 1 verplichte stop".</summary>
    public string Describe()
    {
        if (!IsSet) return "nog niet ingevuld";

        var parts = new List<string>
        {
            LengthKind == RaceLength.Laps ? $"{Laps} ronden" : $"{Minutes} minuten" + (ExtraLap ? " + 1 ronde" : ""),
        };
        if (FuelMultiplier != 1f) parts.Add(FuelMultiplier == 0 ? "brandstof uit" : $"brandstof {Multiplier(FuelMultiplier)}");
        if (TyreWearMultiplier != 1f) parts.Add(TyreWearMultiplier == 0 ? "bandenslijtage uit" : $"banden {Multiplier(TyreWearMultiplier)}");
        if (!RefuellingAllowed) parts.Add("niet bijtanken");
        if (MandatoryStops > 0)
            parts.Add($"{MandatoryStops} verplichte stop{(MandatoryStops > 1 ? "s" : "")}" + (MandatoryTyreChange ? " met banden" : ""));
        if (FormationLap) parts.Add("opwarmronde");
        parts.Add(Weather switch
        {
            WeatherForecast.Wet => "nat",
            WeatherForecast.RainExpected => WeatherChangeLap > 0 ? $"regen rond ronde {WeatherChangeLap}" : "regen verwacht",
            WeatherForecast.DryingExpected => WeatherChangeLap > 0 ? $"droogt op rond ronde {WeatherChangeLap}" : "droogt op",
            _ => "droog",
        });
        return string.Join(", ", parts);
    }

    public static string Multiplier(float m) =>
        m.ToString("0.#", CultureInfo.InvariantCulture) + "×";
}
