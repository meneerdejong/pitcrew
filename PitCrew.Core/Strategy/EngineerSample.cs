namespace PitCrewSharp.Core.Strategy;

/// <summary>Soort sessie, zoals Carlo hem ziet.</summary>
public enum EngineerSession { Other, Practice, Qualify, TimeTrial, Formation, Race }

/// <summary>Waar de auto is ten opzichte van de pits.</summary>
public enum PitPhase { None, Entering, InBox, Exiting, Garage }

/// <summary>Een andere auto in het veld, voor de tactiek (undercut, uit de pits komen).</summary>
/// <summary>Class: the car's class (empty when the game does not say), for traffic and rivals in a multiclass race.</summary>
public readonly record struct EngineerCar(string Name, int Position, int LapsCompleted, float LapDistance, bool InPit, bool IsPlayer,
    string Class = "");

/// <summary>
/// Eén meetmoment voor Carlo. De app vult het uit de telemetrie, de
/// simulatie uit de database; Carlo zelf weet niets van spellen.
/// Eenheden: meters, seconden, liters, graden Celsius, km/u alleen waar vermeld.
/// </summary>
public sealed class EngineerSample
{
    /// <summary>Doorlopende tijd in seconden (de klok van de app of de speltijd in de simulatie).</summary>
    public float Time { get; set; }

    public EngineerSession Session { get; set; }

    /// <summary>De race is gestart (groen). False op de grid en in de opwarmronde.</summary>
    public bool RaceStarted { get; set; }

    /// <summary>Het spel draait (niet in het menu). Carlo praat ook in de garage, maar meet dan niet.</summary>
    public bool InCar { get; set; }

    public int LapsCompleted { get; set; }
    public float LapDistance { get; set; }
    public float TrackLength { get; set; }
    public float LastLapTime { get; set; }
    public bool LapInvalid { get; set; }
    public float SessionTimeRemaining { get; set; }
    public int LapsInEvent { get; set; }

    public float FuelLitres { get; set; }
    public float FuelCapacity { get; set; }

    /// <summary>Slijtage per band (VL, VR, AL, AR), 0 = nieuw.</summary>
    public float[] TyreWear { get; } = new float[4];
    public string Compound { get; set; } = "";

    public PitPhase Pit { get; set; }
    /// <summary>A drive-through or stop-and-go is waiting to be served (the game's pit schedule).</summary>
    public bool PenaltyPending { get; set; }

    /// <summary>Regen 0..1.</summary>
    public float Rain { get; set; }

    /// <summary>Speed in m/s.</summary>
    public float Speed { get; set; }
    public float Throttle { get; set; }
    public float Brake { get; set; }
    public float Steering { get; set; }

    /// <summary>Gierhoeksnelheid (rad/s) en dwars-/lengtesnelheid in het autoframe (m/s).</summary>
    public float YawRate { get; set; }
    public float LateralVelocity { get; set; }
    public float LongitudinalVelocity { get; set; }

    /// <summary>Dwarsversnelling (m/s²).</summary>
    public float LateralAccel { get; set; }
    /// <summary>Lengteversnelling (m/s²), positief bij remmen (AMS2's local z). NaN: het spel geeft hem niet.</summary>
    public float LongitudinalAccel { get; set; } = float.NaN;

    /// <summary>Per wiel sliphoek, belasting (N) en camber (graden); null als het spel ze niet geeft (zie TelemetryData).</summary>
    public float[]? TyreSlipAngle { get; set; }
    public float[]? TyreLoad { get; set; }
    public float[]? TyreCamber { get; set; }

    public float[] TyreRps { get; } = new float[4];
    public float[] TyreTemp { get; } = new float[4];
    public float[] TyreTempLeft { get; } = new float[4];
    public float[] TyreTempCentre { get; } = new float[4];
    public float[] TyreTempRight { get; } = new float[4];
    public float[] BrakeTemp { get; } = new float[4];

    /// <summary>Rijhoogte per wiel, in cm (zoals AMS2 en LMU hem geven).</summary>
    public float[] RideHeight { get; } = new float[4];

    public float WaterTemp { get; set; }
    public float TrackTemp { get; set; }
    public float Rpm { get; set; }
    public float MaxRpm { get; set; }
    public int Gear { get; set; }
    public int NumGears { get; set; }

    /// <summary>Stand van de auto volgens de telemetrie: remverdeling (0..1, voor), vleugels, TC, ABS (-1 = niet aanwezig).</summary>
    public float BrakeBias { get; set; }
    public float WingFront { get; set; }
    public float WingRear { get; set; }
    public int Tc { get; set; } = -1;
    public int Abs { get; set; } = -1;

    /// <summary>Full course yellow / safety car, en of de pits dan open zijn.</summary>
    public bool FullCourseYellow { get; set; }
    public bool PitsOpen { get; set; } = true;

    public int Position { get; set; }

    /// <summary>Het veld, of leeg als het spel dat niet geeft.</summary>
    public List<EngineerCar> Cars { get; } = new();

    /// <summary>Deel van de huidige ronde, 0..1.</summary>
    public float LapFraction => TrackLength > 0 ? Math.Clamp(LapDistance / TrackLength, 0f, 0.999f) : 0f;

    /// <summary>De ronde die nu gereden wordt, zoals het spel hem nummert.</summary>
    public int LapInProgress => LapsCompleted + 1;

    public float WorstTyreWear => MathF.Max(MathF.Max(TyreWear[0], TyreWear[1]), MathF.Max(TyreWear[2], TyreWear[3]));
}
