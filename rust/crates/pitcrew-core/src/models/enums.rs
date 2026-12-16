//! AMS2/PC2 shared memory enumerations and constants (version 14), the vocabulary all readers translate into.
//! Port of `SharedMemory/AMS2Enums.cs`. Variant names are the C# names: `{:?}` prints what `ToString()` printed.

pub const SHARED_MEMORY_VERSION: i32 = 14;
pub const STRING_LENGTH_MAX: usize = 64;
pub const STORED_PARTICIPANTS_MAX: usize = 64;
pub const TYRE_COMPOUND_NAME_LENGTH_MAX: usize = 40;
pub const TYRE_MAX: usize = 4;
pub const VEC_MAX: usize = 3;
pub const SHARED_MEMORY_NAME: &str = "$pcars2$";

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum GameState {
    #[default]
    Exited = 0,
    FrontEnd,
    IngamePlaying,
    IngamePaused,
    IngameInMenuTimeTicking,
    IngameRestarting,
    IngameReplay,
    FrontEndReplay,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum SessionState {
    #[default]
    Invalid = 0,
    Practice,
    Test,
    Qualify,
    FormationLap,
    Race,
    TimeAttack,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum RaceState {
    #[default]
    Invalid = 0,
    NotStarted,
    Racing,
    Finished,
    Disqualified,
    Retired,
    DNF,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum FlagColour {
    #[default]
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
    Chequered,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum PitMode {
    #[default]
    None = 0,
    DrivingIntoPits,
    InPit,
    DrivingOutOfPits,
    InGarage,
    DrivingOutOfGarage,
}

/// Bits of `TelemetryData::car_flags`.
pub mod car_flags {
    pub const HEADLIGHT: u32 = 1 << 0;
    pub const ENGINE_ACTIVE: u32 = 1 << 1;
    pub const ENGINE_WARNING: u32 = 1 << 2;
    pub const SPEED_LIMITER: u32 = 1 << 3;
    pub const ABS: u32 = 1 << 4;
    pub const HANDBRAKE: u32 = 1 << 5;
    pub const TCS: u32 = 1 << 6;
    pub const SCS: u32 = 1 << 7;
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum CrashDamageState {
    #[default]
    None = 0,
    Offtrack,
    LargeProp,
    Spinning,
    Rolling,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum PitSchedule {
    #[default]
    None = 0,
    PlayerRequested,
    EngineerRequested,
    DamageRequested,
    Mandatory,
    DriveThrough,
    StopGo,
    PitspotOccupied,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum FlagReason {
    #[default]
    None = 0,
    SoloCrash,
    VehicleCrash,
    VehicleObstruction,
}

/// Bits of `TelemetryData::drs_state`.
pub mod drs_state {
    pub const INSTALLED: u32 = 1 << 0;
    pub const ZONE_RULES: u32 = 1 << 1;
    pub const AVAILABLE_NEXT: u32 = 1 << 2;
    pub const AVAILABLE_NOW: u32 = 1 << 3;
    pub const ACTIVE: u32 = 1 << 4;
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum ErsDeploymentMode {
    #[default]
    None = 0,
    Off,
    Build,
    Balanced,
    Attack,
    Qual,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum YellowFlagState {
    Invalid = -1,
    #[default]
    NoFlag = 0,
    Pending,
    PitsClosed,
    PitLeadLap,
    PitsOpen,
    PitsOpen2,
    LastLap,
    Resume,
    RaceHalt,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum LaunchStage {
    Invalid = -1,
    #[default]
    Off = 0,
    Rev,
    On,
}

/// Bits of `TelemetryData::tyre_flags`.
pub mod tyre_flags {
    pub const ATTACHED: u32 = 1 << 0;
    pub const INFLATED: u32 = 1 << 1;
    pub const IS_ON_GROUND: u32 = 1 << 2;
}
