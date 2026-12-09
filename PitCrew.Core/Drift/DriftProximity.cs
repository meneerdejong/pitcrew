namespace PitCrewSharp.Core.Drift;

/// <summary>
/// Hoe krap de auto op dit moment rijdt: de ruimte tot de vaste wereld (muren,
/// vangrails, bomen) en tot de dichtstbijzijnde andere auto.
///
/// Wat een game niet kan meten is NaN, niet nul: nul betekent "raakt het bijna". Alleen
/// BeamNG vult dit nu; de koppeling daar meet het zelf (pitcrew.lua). AMS2 en LMU geven
/// wel de posities van de andere auto's maar niets over de baanrand, Assetto Corsa geeft
/// geen van beide. Daarom kijkt de drift-telling eerst of een waarde er wel is.
/// </summary>
/// <param name="WallLeft">Ruimte links naast de auto (m).</param>
/// <param name="WallRight">Ruimte rechts naast de auto (m).</param>
/// <param name="WallNearest">Kleinste ruimte rondom de auto (m).</param>
/// <param name="WallBearingDeg">Waar die zit t.o.v. de neus (graden, + is rechts).</param>
/// <param name="OtherCount">Aantal andere voertuigen in de wereld.</param>
/// <param name="OtherGap">Ruimte tussen de carrosserieën van ons en de dichtstbijzijnde (m).</param>
/// <param name="OtherBearingDeg">Waar die staat t.o.v. onze neus (graden, + is rechts).</param>
/// <param name="OtherHeadingDeg">Verschil in rijrichting (graden); rond nul is dezelfde kant op.</param>
/// <param name="OtherClosing">Naderingssnelheid (m/s, + is dichterbij komen).</param>
/// <param name="OtherSpeed">Snelheid van die auto (m/s).</param>
/// <param name="OtherSlipDeg">Zijn drifthoek (graden), zelfde afspraak als de onze.</param>
public readonly record struct DriftProximity(
    float WallLeft,
    float WallRight,
    float WallNearest,
    float WallBearingDeg,
    int OtherCount,
    float OtherGap,
    float OtherBearingDeg,
    float OtherHeadingDeg,
    float OtherClosing,
    float OtherSpeed,
    float OtherSlipDeg)
{
    /// <summary>Niets gemeten: elke game die dit niet kan, levert dit.</summary>
    public static DriftProximity None => new(
        float.NaN, float.NaN, float.NaN, 0, 0, float.NaN, 0, 0, 0, 0, 0);

    public bool HasWall => !float.IsNaN(WallNearest);
    public bool HasOther => !float.IsNaN(OtherGap);

    /// <summary>Snelheid van die auto in km/h, zoals de rest van de app rekent.</summary>
    public float OtherSpeedKmh => OtherSpeed * 3.6f;
}

/// <summary>
/// Een telemetriebron die ook de ruimte om de auto heen kent. Los van ITelemetryReader:
/// het hoort niet bij elk frame telemetrie, en de meeste games kunnen het niet.
/// </summary>
public interface IProximitySource
{
    /// <summary>De laatste meting, of <see cref="DriftProximity.None"/>.</summary>
    DriftProximity Proximity { get; }
}
