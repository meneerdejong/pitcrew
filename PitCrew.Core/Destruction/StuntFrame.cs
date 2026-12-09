using System.Numerics;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.Destruction;

/// <summary>
/// De stand van de auto zoals de destructie-telling hem wil hebben, uit één pakket van de game.
/// Wereldassen met Z omhoog (BeamNG). Alleen games die weten welke wielen de grond raken kunnen
/// sprongen en wheelies herkennen; zonder dat (WheelContactKnown false) telt alleen de sloop.
/// </summary>
/// <param name="SimTime">Speltijd van dit pakket (s). Loopt terug na een reset van het voertuig.</param>
/// <param name="Position">Wereldpositie (m).</param>
/// <param name="Velocity">Wereldsnelheid (m/s).</param>
/// <param name="Forward">Rijrichting (eenheidsvector).</param>
/// <param name="Up">"Omhoog" van de auto (eenheidsvector).</param>
/// <param name="WheelContact">Bits FL FR RL RR: dit wiel raakt de grond.</param>
/// <param name="WheelContactKnown">Weten we het grondcontact van alle vier de wielen?</param>
/// <param name="Damage">Schade per onderdeel.</param>
/// <param name="OtherGap">Ruimte tot het dichtstbijzijnde andere voertuig (m), NaN als onbekend.</param>
/// <param name="CollisionMagnitude">Schade die er sinds het vorige pakket bij kwam (energie, J).</param>
/// <param name="DamageDealt">
/// Schade die andere auto's door ons opliepen, opgeteld (BeamNG-koppeling vanaf PCB6); NaN als het spel dat niet meldt.
/// Valt hij terug, dan is de telling opnieuw begonnen (een andere auto, de mod opnieuw geladen).
/// </param>
/// <param name="CarsWrecked">Auto's die we total loss reden, opgeteld zoals <paramref name="DamageDealt"/>.</param>
public readonly record struct StuntFrame(
    float SimTime,
    Vector3 Position,
    Vector3 Velocity,
    Vector3 Forward,
    Vector3 Up,
    int WheelContact,
    bool WheelContactKnown,
    VehicleDamage Damage,
    float OtherGap,
    float CollisionMagnitude,
    float DamageDealt = float.NaN,
    int CarsWrecked = 0)
{
    public const int FrontLeft = 1, FrontRight = 2, RearLeft = 4, RearRight = 8;
}
