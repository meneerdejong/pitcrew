//! Race control as RaceRoom gives it (port of `Models/RaceControl.cs`).

/// A penalty that is not served in the pits (RaceRoom): drive-through and stop-and-go are in `PitSchedule`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum RacePenalty {
    #[default]
    None = 0,
    /// Give the time gained back by lifting until the game says it is done.
    SlowDown,
    /// Seconds added to the race time.
    Time,
}

/// The window of a mandatory pit stop (RaceRoom's PitWindowStatus).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum PitWindowState {
    /// No mandatory stop, or the game does not say.
    #[default]
    None = 0,
    Closed,
    Open,
    /// The mandatory stop is being made.
    Stopping,
    Done,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum StartMode {
    Unknown = -1,
    #[default]
    Standing = 0,
    Rolling = 1,
    Formation = 2,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum StartPhase {
    Unknown = -1,
    /// On the grid, on the formation lap or rolling to the line, waiting for the own group's green.
    #[default]
    Waiting = 0,
    /// The group leader is in the start corridor: the green is about to come.
    Corridor = 1,
    Green = 2,
}

/// A start offence the game has noted, penalised when the group goes green.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum StartOffence {
    #[default]
    None = 0,
    JumpedStart = 1,
    WrongSide = 2,
}

/// The race start as RaceRoom gives it since API 3.6 (driver-controlled rolling starts and starts in class groups),
/// for the player's car. Distances in metres, speeds in m/s; `None` or -1 where the game gives none.
#[derive(Debug, Clone, PartialEq)]
pub struct StartProcedure {
    pub mode: StartMode,
    /// Start groups released one after another (1 = everyone together).
    pub groups: i32,
    /// The player's start group, 0-based.
    pub group: i32,
    pub phase: StartPhase,
    /// Place in the group's formation, 0 = the group leader who starts the race; -1 when not in it (a pit lane start).
    pub formation_slot: i32,
    /// The speed to hold, for the leader his limit.
    pub formation_speed: f32,
    /// The leader only: slower than this he counts as too slow.
    pub leader_minimum_speed: f32,
    /// Where the start corridor begins, as a lap distance.
    pub corridor_lap_distance: f32,
    /// The side of the track to keep: true = right, false = left, `None` = not said.
    pub keep_right: Option<bool>,
    /// The car to follow, by its driver's name; `None` for the leader.
    pub follow: Option<String>,
    /// Seconds before the player may leave the pit lane after a late start from it.
    pub pit_lane_wait: f32,
    pub offence: StartOffence,
}

impl Default for StartProcedure {
    fn default() -> Self {
        Self {
            mode: StartMode::default(),
            groups: -1,
            group: -1,
            phase: StartPhase::default(),
            formation_slot: -1,
            formation_speed: -1.0,
            leader_minimum_speed: -1.0,
            corridor_lap_distance: -1.0,
            keep_right: None,
            follow: None,
            pit_lane_wait: -1.0,
            offence: StartOffence::default(),
        }
    }
}
