namespace PitCrewSharp.Core.Models;

/// <summary>A penalty that is not served in the pits (RaceRoom): drive-through and stop-and-go are in <see cref="SharedMemory.PitSchedule"/>.</summary>
public enum RacePenalty
{
    None = 0,
    /// <summary>Give the time gained back by lifting until the game says it is done.</summary>
    SlowDown,
    /// <summary>Seconds added to the race time.</summary>
    Time,
}

/// <summary>The window of a mandatory pit stop (RaceRoom's PitWindowStatus).</summary>
public enum PitWindowState
{
    /// <summary>No mandatory stop, or the game does not say.</summary>
    None = 0,
    Closed,
    Open,
    /// <summary>The mandatory stop is being made.</summary>
    Stopping,
    Done,
}

/// <summary>
/// The race start as RaceRoom gives it since API 3.6 (21 October 2026: driver-controlled rolling starts and starts in class
/// groups), for the player's car. Distances in metres, speeds in m/s; null or -1 where the game gives none (not waiting for a
/// green).
/// </summary>
public sealed class StartProcedure
{
    public StartMode Mode { get; init; }
    /// <summary>Start groups released one after another (1 = everyone together).</summary>
    public int Groups { get; init; } = -1;
    /// <summary>The player's start group, 0-based.</summary>
    public int Group { get; init; } = -1;
    public StartPhase Phase { get; init; }
    /// <summary>Place in the group's formation, 0 = the group leader who starts the race; -1 when not in it (a pit lane start).</summary>
    public int FormationSlot { get; init; } = -1;
    /// <summary>The speed to hold, for the leader his limit.</summary>
    public float FormationSpeed { get; init; } = -1f;
    /// <summary>The leader only: slower than this he counts as too slow.</summary>
    public float LeaderMinimumSpeed { get; init; } = -1f;
    /// <summary>Where the start corridor begins, as a lap distance.</summary>
    public float CorridorLapDistance { get; init; } = -1f;
    /// <summary>The side of the track to keep: true = right, false = left, null = not said.</summary>
    public bool? KeepRight { get; init; }
    /// <summary>The car to follow, by its driver's name; null for the leader.</summary>
    public string? Follow { get; init; }
    /// <summary>Seconds before the player may leave the pit lane after a late start from it.</summary>
    public float PitLaneWait { get; init; } = -1f;
    public StartOffence Offence { get; init; }
}

public enum StartMode { Unknown = -1, Standing = 0, Rolling = 1, Formation = 2 }

public enum StartPhase
{
    Unknown = -1,
    /// <summary>On the grid, on the formation lap or rolling to the line, waiting for the own group's green.</summary>
    Waiting = 0,
    /// <summary>The group leader is in the start corridor: the green is about to come.</summary>
    Corridor = 1,
    Green = 2,
}

/// <summary>A start offence the game has noted, penalised when the group goes green.</summary>
public enum StartOffence { None = 0, JumpedStart = 1, WrongSide = 2 }
