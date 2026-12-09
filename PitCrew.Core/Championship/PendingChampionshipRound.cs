namespace PitCrewSharp.Core.Championship;

/// <summary>A locally captured round, retained until a future synchronizer can safely acknowledge it.</summary>
public sealed class PendingChampionshipRound
{
    public int SchemaVersion { get; set; } = 1;
    public string SeasonId { get; set; } = "";
    public int RoundNumber { get; set; }
    public int LocalSessionId { get; set; }
    public string Game { get; set; } = "";
    public string Track { get; set; } = "";
    public string Variation { get; set; } = "";
    public string PlayerName { get; set; } = "";
    /// <summary>Stable local event identity; older outbox entries have none and must not be reconstructed.</summary>
    public string EventId { get; set; } = "";
    /// <summary>Shared-memory observations, not independent proof of who actually started the race.</summary>
    public ChampionshipStartObservation? StartObservation { get; set; }
    /// <summary>Immutable copies made immediately before and after locally applying this result.</summary>
    public ChampionshipSeasonSnapshot? BeforeResult { get; set; }
    public ChampionshipSeasonSnapshot? AfterResult { get; set; }
    /// <summary>False if the captured order does not account for every participant and the player exactly once.</summary>
    public bool ClassificationComplete { get; set; }
    public List<ChampionshipCapturedParticipant> CapturedOrder { get; set; } = [];
    public List<ChampionshipRoundResult> Results { get; set; } = [];
    public List<DriverFeedEntry> Feed { get; set; } = [];
    /// <summary>How far the server has this round; see <see cref="ChampionshipRoundSync"/>.</summary>
    public string SyncState { get; set; } = ChampionshipRoundSync.Waiting;
    /// <summary>Why a person has to look at this round; empty otherwise.</summary>
    public string ReviewReason { get; set; } = "";
}

/// <summary>A round leaves the outbox only once its book is paid or it never had one.</summary>
public static class ChampionshipRoundSync
{
    public const string Waiting = "", Uploaded = "uploaded", Review = "review", Held = "held";
}

/// <summary>What the server knows of this season. Kept with the season, so a restart resumes where it was.</summary>
public sealed class ChampionshipServerLedger
{
    /// <summary>Only a season registered as protected can have its results stored and its books settled.</summary>
    public bool Protected { get; set; }
    /// <summary>The exact registration body: a retry after a lost answer must hash the same on the server.</summary>
    public string RegistrationJson { get; set; } = "";
    /// <summary>The player's name on record; the server compares each result's name with it.</summary>
    public string PlayerName { get; set; } = "";
    public int BookRound { get; set; }
    public int TitleRound { get; set; }
    public bool TitleSettled { get; set; }
}

/// <summary>A copy of the season without its outbox, so snapshots cannot recursively include themselves.</summary>
public sealed class ChampionshipSeasonSnapshot
{
    public string SeasonId { get; set; } = "";
    public int ServerSeasonId { get; set; }
    public string VehicleClassName { get; set; } = "";
    public int CurrentRound { get; set; }
    public int DifficultyLevel { get; set; }
    public int? FixedLevel { get; set; }
    public List<Driver> Drivers { get; set; } = [];
    public List<SeasonRound> Calendar { get; set; } = [];
    public List<DriverFeedEntry> Feed { get; set; } = [];
    public PlayerProfile Player { get; set; } = new();
}

/// <summary>Two AMS2 telemetry samples straddling the observed transition to racing.</summary>
public sealed class ChampionshipStartObservation
{
    public int SchemaVersion { get; set; } = 1;
    public string Source { get; set; } = "ams2_shared_memory";
    public string SeasonId { get; set; } = "";
    public int RoundNumber { get; set; }
    public int LocalSessionId { get; set; }
    public string Game { get; set; } = "";
    public string Track { get; set; } = "";
    public string Variation { get; set; } = "";
    public string CarClass { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public DateTime ObservedUtc { get; set; }
    public int BeforeReportedCount { get; set; }
    public int RacingReportedCount { get; set; }
    public bool BeforeFrameComplete { get; set; }
    public bool RacingFrameComplete { get; set; }
    public bool SameMappedField { get; set; }
    public bool MatchesChampionshipField { get; set; }
    public List<ChampionshipStartParticipant> Before { get; set; } = [];
    public List<ChampionshipStartParticipant> Racing { get; set; } = [];
    public ChampionshipSeasonSnapshot? SeasonAtObservation { get; set; }
}

public sealed class ChampionshipStartParticipant
{
    public string Name { get; set; } = "";
    public int Position { get; set; }
    public bool IsActive { get; set; }
    public string RaceState { get; set; } = "";
    public string? DriverRef { get; set; }
}

/// <summary>The raw order is kept even when a name could not be matched to the championship field.</summary>
public sealed class ChampionshipCapturedParticipant
{
    public string Name { get; set; } = "";
    public int Position { get; set; }
    public bool Dnf { get; set; }
    /// <summary>Null means the participant could not safely be matched to a known championship driver or player.</summary>
    public string? DriverRef { get; set; }
}

public sealed class ChampionshipRoundResult
{
    public string DriverRef { get; set; } = "";
    public string Name { get; set; } = "";
    public int Position { get; set; }
    public bool Dnf { get; set; }
    /// <summary>Null if ambiguous duplicate matches prevent attribution of a points delta to this entry.</summary>
    public int? PointsAwarded { get; set; }
}
