using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Models;

/// <summary>
/// Complete telemetry data model - populated from AMS2 Shared Memory v14
/// Covers all fields available in the shared memory struct
/// </summary>
public class TelemetryData
{
    /// <summary>What the adapter can prove about playback and the focused car; null for legacy readers.</summary>
    public ReplayTelemetry? Replay { get; set; }
    /// <summary>Optional game observations for surface/track-limit research and replay; unknown stays null.</summary>
    public TrackLimitTelemetry? TrackLimits { get; set; }
    /// <summary>False explicitly means the lap verdict is unavailable; null preserves older adapter semantics.</summary>
    public bool? LapValidityKnown { get; set; }
    /// <summary>Previous-lap verdict only when joined to the current native lap counter.</summary>
    public bool? PreviousLapValid { get; set; }

    // Timestamps
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    
    // Version (for debugging)
    public uint Version { get; set; }
    public uint BuildVersion { get; set; }
    public uint SequenceNumber { get; set; }
    
    // Game State
    public GameState GameState { get; set; }
    public SessionState SessionState { get; set; }
    public RaceState RaceState { get; set; }

    /// <summary>
    /// The camera is on another car than the player's (a replay, spectating online). The car state in the frame (speed, inputs,
    /// tyres) is then that car's, not the player's.
    /// </summary>
    public bool ViewingOtherCar { get; set; }

    // Track & Car Info
    public string TrackName { get; set; } = "";
    public string TrackVariation { get; set; } = "";
    public string TranslatedTrackName { get; set; } = "";
    public string TranslatedTrackVariation { get; set; } = "";
    public string CarName { get; set; } = "";
    /// <summary>The car's name as the game shows it, when CarName is an id (Assetto Corsa's ui_car.json); "" otherwise.</summary>
    public string CarDisplayName { get; set; } = "";
    public string CarClass { get; set; } = "";
    public float TrackLength { get; set; }
    
    // Position & Lap
    public int Position { get; set; }
    public int NumParticipants { get; set; }
    public int CurrentLap { get; set; }
    public int LapsCompleted { get; set; }
    public float LapDistance { get; set; }
    public int CurrentSector { get; set; }
    public bool LapInvalidated { get; set; }
    public string PlayerName { get; set; } = "";

    /// <summary>
    /// The online server of this session as a hash (<see cref="SharedMemory.OnlineLobby"/>), for games that tell which
    /// server it is (LMU); null offline or when the game does not say. PitCrew users with the same id share a voice room.
    /// </summary>
    public string? OnlineLobbyId { get; set; }
    
    // Timing
    public float CurrentLapTime { get; set; }
    public float LastLapTime { get; set; }
    public float BestLapTime { get; set; }
    public float PersonalBestLapTime { get; set; }
    public float WorldBestLapTime { get; set; }
    public float Sector1Time { get; set; }
    public float Sector2Time { get; set; }
    public float Sector3Time { get; set; }
    public float FastestSector1 { get; set; }
    public float FastestSector2 { get; set; }
    public float FastestSector3 { get; set; }
    public float PersonalFastestSector1 { get; set; }
    public float PersonalFastestSector2 { get; set; }
    public float PersonalFastestSector3 { get; set; }
    public float WorldFastestSector1 { get; set; }
    public float WorldFastestSector2 { get; set; }
    public float WorldFastestSector3 { get; set; }
    public int NumSectors { get; set; }
    public float SplitTimeAhead { get; set; }
    public float SplitTimeBehind { get; set; }
    public float SplitTime { get; set; }  // Delta at last sector boundary vs best lap
    public float SessionTimeRemaining { get; set; }
    
    // Inputs (unfiltered for accuracy)
    public float Throttle { get; set; }
    public float Brake { get; set; }
    public float Steering { get; set; }  // -1 to 1
    public float Clutch { get; set; }
    public float Handbrake { get; set; }
    
    // Car State
    public float Speed { get; set; }  // m/s
    public float SpeedKph => Speed * 3.6f;
    public float RPM { get; set; }
    public float MaxRPM { get; set; }
    public int Gear { get; set; }  // -1 = R, 0 = N, 1+ = gears
    public int NumGears { get; set; }
    public uint CarFlags { get; set; }
    public bool ABSActive { get; set; }
    public bool TCSActive => (CarFlags & (uint)SharedMemory.CarFlags.TCS) != 0;
    public bool SpeedLimiterActive => (CarFlags & (uint)SharedMemory.CarFlags.SpeedLimiter) != 0;
    public bool EngineActive => (CarFlags & (uint)SharedMemory.CarFlags.EngineActive) != 0;
    public bool EngineWarning => (CarFlags & (uint)SharedMemory.CarFlags.EngineWarning) != 0;
    public float BoostAmount { get; set; }
    public bool BoostActive { get; set; }
    public float OdometerKM { get; set; }
    public float EngineTorque { get; set; }
    public float EngineSpeed { get; set; }  // rad/s
    public float TurboBoostPressure { get; set; }
    public float BrakeBias { get; set; }
    public int AntiLockSetting { get; set; }
    public int TractionControlSetting { get; set; }
    
    // Fuel
    public float FuelLevel { get; set; }  // 0-1
    public float FuelCapacity { get; set; }  // Liters
    public float FuelLiters => FuelLevel * FuelCapacity;
    public float FuelPressure { get; set; }
    
    // Clutch state
    public float ClutchTemp { get; set; }  // Kelvin
    public float ClutchWear { get; set; }
    public bool ClutchOverheated { get; set; }
    public bool ClutchSlipping { get; set; }
    
    // Tyres (FL, FR, RL, RR)
    public float[] TyreTemp { get; set; } = new float[4];
    public float[] TyreTempLeft { get; set; } = new float[4];
    public float[] TyreTempCenter { get; set; } = new float[4];
    public float[] TyreTempRight { get; set; } = new float[4];
    public float[] TyreWear { get; set; } = new float[4];
    public float[] TyrePressure { get; set; } = new float[4];
    public float[] BrakeTemp { get; set; } = new float[4];
    public float[] BrakeDamage { get; set; } = new float[4];
    public float[] SuspensionDamage { get; set; } = new float[4];
    public float[] SuspensionTravel { get; set; } = new float[4];
    public float[] SuspensionVelocity { get; set; } = new float[4];
    public float[] RideHeight { get; set; } = new float[4];
    public float[] TyreRPS { get; set; } = new float[4];
    public float[] TyreY { get; set; } = new float[4];
    public float[] TyreHeightAboveGround { get; set; } = new float[4];
    public float[] TyreTreadTemp { get; set; } = new float[4];  // Kelvin
    public float[] TyreLayerTemp { get; set; } = new float[4];  // Kelvin
    public float[] TyreCarcassTemp { get; set; } = new float[4];  // Kelvin
    public float[] TyreRimTemp { get; set; } = new float[4];  // Kelvin
    public float[] TyreInternalAirTemp { get; set; } = new float[4];  // Kelvin
    public uint[] TyreFlags { get; set; } = new uint[4];
    public uint[] Terrain { get; set; } = new uint[4];
    public string[] TyreCompound { get; set; } = new string[4] { "", "", "", "" };
    
    // Wings / Aero
    public float[] Wings { get; set; } = new float[2]; // front, rear
    
    // Motion & Physics
    public float[] Orientation { get; set; } = new float[3];
    public float[] LocalVelocity { get; set; } = new float[3];
    public float[] WorldVelocity { get; set; } = new float[3];
    public float[] AngularVelocity { get; set; } = new float[3];
    public float[] LocalAcceleration { get; set; } = new float[3];
    public float[] WorldAcceleration { get; set; } = new float[3];
    public float[] ExtentsCentre { get; set; } = new float[3];
    public float[] WorldPosition { get; set; } = new float[3];
    public float[] WheelLocalPositionY { get; set; } = new float[4];

    /// <summary>
    /// Per wheel (FL, FR, RL, RR), null when this game's reader does not read it (26 October 2026, for Carlo's camber and
    /// balance advice later): the slip angle (LMU worked out in degrees from the contact patch; AC and ACC their own number,
    /// whose size the GripChannels line in sync.log shows), the vertical load on the tyre (N) and the dynamic camber
    /// (degrees). A game can fill a field it does not use with zeros (ACC load and camber, by its own document): GripChannels
    /// says which.
    /// </summary>
    public float[]? TyreSlipAngle { get; set; }
    public float[]? TyreLoad { get; set; }
    public float[]? TyreCamber { get; set; }

    /// <summary>
    /// What force feedback is made of (26 October 2026): the self-aligning torque per wheel (Nm, the AC family's mz), null when
    /// not read, and the torque around the steering shaft (Nm, LMU), NaN when not read. When the front tyres pass their peak
    /// the aligning torque falls away before the grip does: the steering going light.
    /// </summary>
    public float[]? TyreAligningTorque { get; set; }
    public float SteeringShaftTorque { get; set; } = float.NaN;

    /// <summary>
    /// AMS2's tyre slip speed (m/s), grip and lateral stiffness per wheel: still in its shared memory but marked obsolete in
    /// the header, read only so the GripChannels line shows whether AMS2 still fills them (26 October 2026). Null elsewhere.
    /// </summary>
    public float[]? TyreSlipSpeed { get; set; }
    public float[]? TyreGrip { get; set; }
    public float[]? TyreLateralStiffness { get; set; }

    /// <summary>
    /// The car's own temperature windows (°C) as the game gives them: cold, optimal and hot, the points where its HUD turns a
    /// tyre or brake blue, green and red (RaceRoom, per car and tyre; 28 October 2026). Null when the game gives none: Carlo
    /// then uses his own limits, which are a guess for the car.
    /// </summary>
    public float[]? TyreTempWindow { get; set; }
    public float[]? BrakeTempWindow { get; set; }

    /// <summary>
    /// The force feedback the game sends, as a share of the wheel's full force before it is clamped (RaceRoom since 21 October
    /// 2026, the in-game FFB graph): beyond 1 either way the wheel clips, and the driver feels nothing more of the front tyres.
    /// NaN when the game does not give it.
    /// </summary>
    public float SteeringForceOutput { get; set; } = float.NaN;

    /// <summary>
    /// The force feedback signal of a game whose scale is not proven yet (9 December 2026): finalFF on the physics page of
    /// Assetto Corsa, ACC, AC EVO and AC Rally, FFBTorque in LMU's generic block. No document says whether 1 is the wheel's full
    /// force, nor whether the game clamps it first, so no coach uses it: FfbSignalLog writes per lap where it flattens out. Once a
    /// test drive shows the wheel clips past a known level, the game's reader fills <see cref="SteeringForceOutput"/> instead.
    /// NaN when the game does not give it.
    /// </summary>
    public float SteeringForceRaw { get; set; } = float.NaN;

    // Temperatures
    public float OilTemp { get; set; }
    public float OilPressure { get; set; }
    public float WaterTemp { get; set; }
    public float WaterPressure { get; set; }
    public float AmbientTemp { get; set; }
    public float TrackTemp { get; set; }
    
    // Damage
    public float AeroDamage { get; set; }
    public float EngineDamage { get; set; }
    public uint CrashState { get; set; }
    /// <summary>Tyres off the track surface, for a game that gives a count instead of a surface per wheel (AC); -1 unknown.</summary>
    public int TyresOut { get; set; } = -1;
    public int LastCollisionIndex { get; set; }
    public float LastCollisionMagnitude { get; set; }
    /// <summary>
    /// Damage a game gives as one number for the whole car (RaceRoom, 28 October 2026): the suspension, which other games give
    /// per corner (<see cref="SuspensionDamage"/>), and the gearbox. 0..1 like the rest.
    /// </summary>
    public float SuspensionDamageOverall { get; set; }
    public float GearboxDamage { get; set; }

    // Pit
    public PitMode PitMode { get; set; }
    public PitSchedule PitSchedule { get; set; }
    public int EnforcedPitStopLap { get; set; }
    /// <summary>
    /// The window of a mandatory stop (RaceRoom): where it stands, and its first and last lap, or minute in a timed race
    /// (<see cref="PitWindowInMinutes"/>); -1 when there is none. AMS2 gives one lap instead (<see cref="EnforcedPitStopLap"/>).
    /// </summary>
    public PitWindowState PitWindow { get; set; }
    public int PitWindowStart { get; set; } = -1;
    public int PitWindowEnd { get; set; } = -1;
    public bool PitWindowInMinutes { get; set; }

    // Flags
    public FlagColour HighestFlag { get; set; }

    /// <summary>
    /// Le Mans Ultimate's local yellows as it gives them (mSectorFlag per sector, the yellow state, the game phase, the
    /// player's sector, own phase and flag), for sync.log only. They are not used for the flags yet: in a race at Spa (18
    /// September 2026) the sector flags read as yellow on 89% of the frames, so only the full-course yellow counts, and the
    /// local yellows were never called ("Yellow flags were not seen", 23 October). The log of the next drive shows what the
    /// values mean. Only on a frame where one of them changed; null otherwise and for the other games.
    /// </summary>
    public string? LmuFlagRaw { get; set; }
    public FlagReason FlagReason { get; set; }
    public YellowFlagState YellowFlagState { get; set; }

    /// <summary>
    /// Race control as RaceRoom gives it (28 October 2026; -1 where the game does not say): the track-limit warnings of this
    /// session, the incident points and the server's maximum (also -1 without a maximum), the places gained under a yellow
    /// that must be given back, whether the player caused the yellow, a penalty that is not served in the pits (drive-through
    /// and stop-and-go are in <see cref="PitSchedule"/>), and where the closest yellow is: its lap distance in metres, since
    /// 23 October the incident itself and no longer the start of the yellow zone 350 m before it.
    /// </summary>
    public int TrackLimitWarnings { get; set; } = -1;
    public int IncidentPoints { get; set; } = -1;
    public int MaxIncidentPoints { get; set; } = -1;
    public int YellowPlacesGained { get; set; }
    public bool YellowCausedByPlayer { get; set; }
    public RacePenalty OpenPenalty { get; set; }
    /// <summary>Why the open penalty was given, in the game's own numbers per penalty kind (RaceRoom PenaltyReason: for a
    /// drive-through 1 cutting, 2 pit-lane speeding, 3 jumped start, 4 ignored blue; for a stop-and-go 1-2 cutting, 3 an overtake
    /// under yellow); -1 not known.</summary>
    public int PenaltyReason { get; set; } = -1;
    public float YellowAtLapDistance { get; set; } = -1f;

    /// <summary>The race start as RaceRoom gives it since API 3.6 (rolling and staggered starts); null elsewhere.</summary>
    public StartProcedure? Start { get; set; }

    // DRS & ERS
    public DrsState DrsState { get; set; }
    public ErsDeploymentMode ErsDeploymentMode { get; set; }
    public bool ErsAutoMode { get; set; }

    /// <summary>Hybrid battery charge, 0 to 1; -1 when the game gives none (only Le Mans Ultimate does).</summary>
    public float BatteryCharge { get; set; } = -1f;
    /// <summary>Hybrid motor (Le Mans Ultimate): 0 none, 1 off, 2 driving the car, 3 regenerating.</summary>
    public int ElectricMotorState { get; set; }
    /// <summary>Brake migration (Le Mans Ultimate), as the garage shows it: 0 to 2.5, how far the bias moves forward at full
    /// pedal; -1 when the car has none or the game gives none.</summary>
    public float BrakeMigration { get; set; } = -1f;
    /// <summary>Hybrid motor map (Le Mans Ultimate), the level as the car shows it; -1 when the car has none or the game
    /// gives none.</summary>
    public int MotorMap { get; set; } = -1;

    // Input state (raw joypad)
    public uint JoyPad0 { get; set; }
    public uint DPad { get; set; }
    
    // Weather
    public float RainDensity { get; set; }
    public float SnowDensity { get; set; }
    public float WindSpeed { get; set; }
    public float WindDirectionX { get; set; }
    public float WindDirectionY { get; set; }
    public float CloudBrightness { get; set; }
    
    // Session info
    public float SessionDuration { get; set; }
    public int SessionAdditionalLaps { get; set; }
    public uint LapsInEvent { get; set; }
    public bool SessionIsPrivate { get; set; }
    public LaunchStage LaunchStage { get; set; }

    // Participants (other drivers) - stored as arrays for the full grid
    public ParticipantData[] Participants { get; set; } = Array.Empty<ParticipantData>();

    /// <summary>
    /// The other cars where a game gives no more of them than where they are (Assetto Corsa EVO: no names, places or laps), with
    /// <see cref="Participants"/> empty. Only the spotter's side calls use them: the coaches that follow the field need the names.
    /// </summary>
    public CarPosition[] OtherCars { get; set; } = Array.Empty<CarPosition>();

    /// <summary>
    /// Seen from above, the game's world is the mirror image of AMS2's and LMU's (Assetto Corsa EVO, measured 22 October 2026:
    /// the path bends the other way than x and z say while the lateral g points left). Whoever makes left and right out of world
    /// positions (the spotter) swaps them; distances, laps and the track map are not affected.
    /// </summary>
    public bool WorldMirrored { get; set; }

    /// <summary>
    /// The race's winner has taken the flag, for a game that says so without giving the field (Assetto Corsa EVO's session
    /// phase): the player's next time over the line is the end of their race, a lap down or not.
    /// </summary>
    public bool LeaderFinished { get; set; }

    /// <summary>
    /// Is the player actively racing?
    /// </summary>
    public bool IsRacing =>
        GameState == GameState.IngamePlaying &&
        (SessionState == SessionState.Practice ||
         SessionState == SessionState.Qualify ||
         SessionState == SessionState.Race ||
         SessionState == SessionState.TimeAttack);

    /// <summary>
    /// Lateral G-force (from local acceleration X)
    /// </summary>
    public float LateralG => LocalAcceleration[0] / 9.81f;
    
    /// <summary>
    /// Longitudinal G-force (from local acceleration Z)
    /// </summary>
    public float LongitudinalG => LocalAcceleration[2] / 9.81f;

    /// <summary>
    /// Debug string for telemetry verification
    /// </summary>
    public string DebugSummary => 
        $"v{Version} | {GameState} | {SessionState} | " +
        $"{CarName} @ {TrackName} | " +
        $"P{Position}/{NumParticipants} Lap {CurrentLap} | " +
        $"{SpeedKph:F0} km/h | {RPM:F0}/{MaxRPM:F0} RPM | Gear {Gear}";
}

/// <summary>Another car known only by where it is (<see cref="TelemetryData.OtherCars"/>): an id that stays the same through the
/// session, and its place in the world as <see cref="TelemetryData.WorldPosition"/> gives the player's.</summary>
public readonly record struct CarPosition(string Id, float X, float Y, float Z);

/// <summary>
/// Data for a single participant (opponent or player)
/// </summary>
public class ParticipantData
{
    /// <summary>Native vehicle/entry identity within this session, independent of a driver change; empty when unavailable.</summary>
    public string VehicleId { get; set; } = "";
    public bool IsActive { get; set; }
    public string Name { get; set; } = "";
    public string CarName { get; set; } = "";
    public string CarClass { get; set; } = "";
    public float[] WorldPosition { get; set; } = new float[3];
    public float CurrentLapDistance { get; set; }
    public int RacePosition { get; set; }
    public int LapsCompleted { get; set; }
    public int CurrentLap { get; set; }
    public int CurrentSector { get; set; }
    public float Speed { get; set; }  // m/s
    public float SpeedKph => Speed * 3.6f;
    public float[] Orientation { get; set; } = new float[3];
    public RaceState RaceState { get; set; }
    public PitMode PitMode { get; set; }
    public float FastestLapTime { get; set; }
    public float LastLapTime { get; set; }
    public float CurrentSector1Time { get; set; }
    public float CurrentSector2Time { get; set; }
    public float CurrentSector3Time { get; set; }
    public uint HighestFlag { get; set; }
    public uint HighestFlagReason { get; set; }
    public uint Nationality { get; set; }
    public bool LapInvalidated { get; set; }
    public PitSchedule PitSchedule { get; set; }
    public float FastestSector1Time { get; set; }
    public float FastestSector2Time { get; set; }
    public float FastestSector3Time { get; set; }
}
