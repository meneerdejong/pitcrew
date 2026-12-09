namespace PitCrewSharp.Core.Models;

/// <summary>
/// Schade zoals een game die per onderdeel kent (BeamNG via de koppeling, PCB3). De drift-telling
/// gebruikt het om een verloren bumper te belonen en een wiel uit het lood als crash te zien; de
/// destructie-modus telt er de sloop mee.
/// </summary>
/// <param name="Destruction">0..1: hoeveel van de auto kapot is, gewogen naar de waarde van de onderdelen.</param>
/// <param name="PartsDamaged">Onderdelen met zichtbare schade.</param>
/// <param name="PartsLost">Plaatwerkdelen kapot of eraf, opgeteld sinds laden of resetten van het voertuig.</param>
/// <param name="LastLostPart">Naam (uit het spel) van het laatst verloren plaatwerkdeel.</param>
/// <param name="AlignmentDamage">0..1: zwaarste schade aan ophanging of besturing.</param>
/// <param name="AlignmentAxle">Welke as die schade heeft: 1 voor, 2 achter, 3 beide, 0 onbekend.</param>
/// <param name="WheelsBroken">Bits FL FR RL RR: wiel eraf.</param>
/// <param name="TyresDeflated">Bits FL FR RL RR: band lek.</param>
public sealed record VehicleDamage(
    float Destruction,
    int PartsDamaged,
    int PartsLost,
    string LastLostPart,
    float AlignmentDamage,
    int AlignmentAxle,
    int WheelsBroken,
    int TyresDeflated)
{
    public static readonly VehicleDamage None = new(0f, 0, 0, "", 0f, 0, 0, 0);
}
