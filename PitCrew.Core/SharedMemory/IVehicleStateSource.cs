using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Wat een game naast de gewone telemetrie over de auto zelf vertelt: schade per onderdeel,
/// welke wielen de grond raken en hoe groot de wielen zijn. Alleen de BeamNG-koppeling levert
/// dit (PCB3); de drift-telling, de destructie-modus en de keuze van de modus lezen het hier.
/// </summary>
public interface IVehicleStateSource
{
    /// <summary>Schade uit het laatste pakket; null als de game het niet per onderdeel kent.</summary>
    VehicleDamage? Damage { get; }

    /// <summary>De stand van de auto voor de destructie-telling; null zonder PCB3.</summary>
    StuntFrame? Stunt { get; }

    /// <summary>Grootste wielstraal (m), 0 als onbekend. Monstertrucks rijden op ~0,8 m.</summary>
    float WheelRadius { get; }
}
