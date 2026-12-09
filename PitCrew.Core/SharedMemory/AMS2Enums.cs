namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// AMS2/PC2 Shared Memory Enumerations and Constants
/// Direct translation from C++ SharedMemory.h - Version 14
/// </summary>

public static class Constants
{
    public const int SharedMemoryVersion = 14;
    public const int StringLengthMax = 64;
    public const int StoredParticipantsMax = 64;
    public const int TyreCompoundNameLengthMax = 40;
    public const int TyreMax = 4;
    public const int VecMax = 3;
    public const string SharedMemoryName = "$pcars2$";
}

public enum GameState
{
    Exited = 0,
    FrontEnd,
    IngamePlaying,
    IngamePaused,
    IngameInMenuTimeTicking,
    IngameRestarting,
    IngameReplay,
    FrontEndReplay
}

public enum SessionState
{
    Invalid = 0,
    Practice,
    Test,
    Qualify,
    FormationLap,
    Race,
    TimeAttack
}

public enum RaceState
{
    Invalid = 0,
    NotStarted,
    Racing,
    Finished,
    Disqualified,
    Retired,
    DNF
}

public enum FlagColour
{
    None = 0,
    Green,
    Blue,
    WhiteSlowCar,
    WhiteFinalLap,
    Red,
    Yellow,
    DoubleYellow,
    BlackAndWhite,
    BlackOrangeCircle,
    Black,
    Chequered
}

public enum PitMode
{
    None = 0,
    DrivingIntoPits,
    InPit,
    DrivingOutOfPits,
    InGarage,
    DrivingOutOfGarage
}

[Flags]
public enum CarFlags : uint
{
    None = 0,
    Headlight = 1 << 0,
    EngineActive = 1 << 1,
    EngineWarning = 1 << 2,
    SpeedLimiter = 1 << 3,
    ABS = 1 << 4,
    Handbrake = 1 << 5,
    TCS = 1 << 6,
    SCS = 1 << 7
}

public enum CrashDamageState
{
    None = 0,
    Offtrack,
    LargeProp,
    Spinning,
    Rolling
}

public enum PitSchedule
{
    None = 0,
    PlayerRequested,
    EngineerRequested,
    DamageRequested,
    Mandatory,
    DriveThrough,
    StopGo,
    PitspotOccupied
}

public enum FlagReason
{
    None = 0,
    SoloCrash,
    VehicleCrash,
    VehicleObstruction
}

[Flags]
public enum DrsState : uint
{
    None = 0,
    Installed = 1 << 0,
    ZoneRules = 1 << 1,
    AvailableNext = 1 << 2,
    AvailableNow = 1 << 3,
    Active = 1 << 4
}

public enum ErsDeploymentMode
{
    None = 0,
    Off,
    Build,
    Balanced,
    Attack,
    Qual
}

public enum YellowFlagState
{
    Invalid = -1,
    NoFlag = 0,
    Pending,
    PitsClosed,
    PitLeadLap,
    PitsOpen,
    PitsOpen2,
    LastLap,
    Resume,
    RaceHalt
}

public enum LaunchStage
{
    Invalid = -1,
    Off = 0,
    Rev,
    On
}

[Flags]
public enum TyreFlags : uint
{
    None = 0,
    Attached = 1 << 0,
    Inflated = 1 << 1,
    IsOnGround = 1 << 2
}
