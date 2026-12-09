namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Hoe de coach werkt, afhankelijk van de sessie.
/// Techniek: training, test, kwalificatie, tijdrit - lijnen, remmen, aftellen.
/// Race: tactiek en aanmoediging; geen afteltellen tussen andere auto's.
/// </summary>
public enum CoachMode { Off, Technique, Race }

/// <summary>De korte woorden van het aftellen. Die staan klaar als geluid, zonder vertraging.</summary>
public enum CueWord { Three, Two, One, Brake, TurnIn, Power, Flat, Lift }

/// <summary>
/// Een zin van de coach als sleutel plus waarden, nog zonder tekst. De tekst
/// (en de vertaling) komt uit de ResponseManager: zo kan dezelfde logica in
/// elke taal praten, en blijft de kern los van tekst en geluid.
/// </summary>
public sealed record CoachPhrase(string Key, params object[] Args);

/// <summary>Verwijzing naar een bocht in een zin. Kort: alleen naam of nummer (voor het aftellen).</summary>
public readonly record struct TurnRef(TrackTurn Turn, TrackCornerMap Map, bool Short = false);

public readonly record struct Meters(float Value);
public readonly record struct Percent(float Value);
public readonly record struct Kph(float Value);
public readonly record struct Seconds(float Value);
public readonly record struct GearNo(int Value);
public readonly record struct LapTimeValue(float Value);
/// <summary>Hoe vaak iets gebeurde: "twice", "three times".</summary>
public readonly record struct Times(int Value);

/// <summary>Which note of a track guide's corner: where to brake, the apex, the exit, the usual mistake.</summary>
public enum GuideField { Brake, Apex, Exit, Mistakes }

/// <summary>
/// A track guide's note for a corner, spoken in the player's language (TrackGuides.Note). When the guide has no note in
/// that language the whole phrase is left out. Corner is the guide's own number (CornerCoach.GuideTurn), not the map's.
/// </summary>
public readonly record struct GuideNote(string Track, string Variation, int Corner, GuideField Field);

public sealed class CoachMessage
{
    private static int _nextId;

    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public List<CoachPhrase> Phrases { get; } = new();
    /// <summary>Hoger gaat voor. Terugkoppeling op de bocht waar we aan werken gaat voor algemene praat.</summary>
    public int Priority { get; init; }
    /// <summary>Soort, zodat een nieuwere versie een oudere in de wachtrij vervangt.</summary>
    public string Topic { get; init; } = "";
    /// <summary>
    /// Hoort op de tel te klinken (de aanwijzing voor het aftellen): meteen
    /// afspelen, niet achteraan in de gewone spraakrij.
    /// </summary>
    public bool Timed { get; init; }

    /// <summary>
    /// Hoe lang het bericht mag wachten op een stil moment (s). Daarna is het
    /// niet meer waar ("box deze ronde" na de pitingang) en vervalt het.
    /// </summary>
    public float MaxDelay { get; init; } = 30f;

    /// <summary>
    /// De bocht waar dit over gaat, als de tekst die zelf niet noemt ("Same again. You braked 20 metres late."). Moet het
    /// bericht een paar seconden wachten, dan zet de coach de bocht ervoor: anders hoor je het bij de volgende bocht en
    /// denk je dat het daarover gaat.
    /// </summary>
    public TurnRef? About { get; init; }

    /// <summary>
    /// Zo lang (s) wacht het bericht minstens voor het gezegd wordt. Jacks reactie op een gewonnen of verloren plaats
    /// kwam meteen, en Fred (die de inhaalactie meldt) daardoor 6 tot 21 s later (Spa, 1 oktober): Jack wacht nu op Fred.
    /// </summary>
    public float Delay { get; init; }

    public CoachMessage Add(string key, params object[] args)
    {
        Phrases.Add(new CoachPhrase(key, args));
        return this;
    }

    public override string ToString() =>
        string.Join(" | ", Phrases.Select(p => p.Key + "(" + string.Join(", ", p.Args) + ")"));
}

/// <summary>
/// Waar de coach naartoe praat. In de app: tekst via de ResponseManager en
/// geluid via TtsService/de cue-speler. In de simulatie: een logboek.
/// </summary>
public interface ICornerCoachOutput
{
    /// <summary>Hoe lang het uitspreken duurt (s). Na Prepare de echte lengte.</summary>
    float Estimate(CoachMessage message);

    /// <summary>
    /// Praat er nu iemand (een andere coach) of wacht er spraak? Dan wacht Jack zelf, in plaats van achteraan in de rij
    /// te gaan staan en twintig seconden te laat over een bocht te beginnen.
    /// </summary>
    bool Busy => false;

    /// <summary>Alvast inspreken, zodat hij later zonder wachten kan klinken.</summary>
    void Prepare(CoachMessage message);

    /// <summary>Nu uitspreken; de coach heeft het moment gekozen.</summary>
    void Say(CoachMessage message);

    /// <summary>Een aftel-woord, nu.</summary>
    void Cue(CueWord word);

    /// <summary>Het aftellen loopt: andere coaches even stil.</summary>
    void CueWindow(bool active);

    /// <summary>De bochtkaart is (opnieuw) gebouwd; bewaren.</summary>
    void MapReady(TrackCornerMap map);

    void Log(string text);
}
