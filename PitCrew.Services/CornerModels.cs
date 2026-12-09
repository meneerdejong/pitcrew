namespace PitCrewSharp.Services;

/// <summary>
/// Represents a detected corner on a track
/// </summary>
public class Corner
{
    public int CornerNumber { get; set; }
    public float EntryDistance { get; set; }      // LapDistance at corner entry
    public float ApexDistance { get; set; }       // LapDistance at apex
    public float ExitDistance { get; set; }       // LapDistance at corner exit
    public float TypicalBrakePoint { get; set; }  // Learned brake point
    public string Direction { get; set; } = "";   // "Left" or "Right"
    public string CornerType { get; set; } = "";  // "Hairpin", "Chicane", "Fast", "Medium", "Slow"
    public string CornerName { get; set; } = "";  // Named corner (e.g. "Eau Rouge", "La Source") from CrewChief data
    public bool IsOvertakingSpot { get; set; }    // Common overtaking location from CrewChief data
}

/// <summary>
/// Track layout with all corners
/// </summary>
public class TrackLayout
{
    public string TrackName { get; set; } = "";
    public string TrackVariation { get; set; } = "";
    public float TrackLength { get; set; }
    public List<Corner> Corners { get; set; } = new();
    public DateTime LastUpdated { get; set; }
    public int LapsAnalyzed { get; set; }
    public string GameVersion { get; set; } = "";
}

/// <summary>
/// Data collected for a single corner pass
/// </summary>
public class CornerPassData
{
    public int SessionId { get; set; }
    public int LapNumber { get; set; }
    public int CornerNumber { get; set; }
    
    // Timing
    public float EntryTime { get; set; }
    public float ApexTime { get; set; }
    public float ExitTime { get; set; }
    public float CornerTime => ExitTime - EntryTime;
    
    // Brake data
    public float BrakePointDistance { get; set; }
    public float MaxBrakePressure { get; set; }
    public float BrakeDuration { get; set; }
    
    // Speed data
    public float EntrySpeed { get; set; }
    public float ApexSpeed { get; set; }
    public float ExitSpeed { get; set; }
    public float MinSpeed { get; set; }
    
    // Gear data
    public int EntryGear { get; set; }            // Gear at corner entry
    public int ApexGear { get; set; }             // Gear at min-speed point (apex)
    public int ExitGear { get; set; }             // Gear at corner exit

    // Technique indicators
    public bool TrailBraking { get; set; }        // Brake + Steering overlap
    public float ThrottleOnApex { get; set; }     // Early throttle application
    public float MaxSteering { get; set; }
    public float CoastingDuration { get; set; }   // Seconds with no brake & no throttle (dead zone)
    
    // Screenshot UUIDs — one per corner phase, referencing files in Screenshots folder
    /// <summary>UUID of screenshot captured at first brake input</summary>
    public string? ScreenshotBrakeId { get; set; }
    /// <summary>UUID of screenshot captured when steering exceeds threshold (turn-in)</summary>
    public string? ScreenshotTurnInId { get; set; }
    /// <summary>UUID of screenshot captured at throttle application past 50%</summary>
    public string? ScreenshotThrottleId { get; set; }
    /// <summary>UUID of screenshot captured when steering straightens (corner exit)</summary>
    public string? ScreenshotExitId { get; set; }
    public DateTime Timestamp { get; set; }
}

/// <summary>
/// Analysis result for a corner
/// </summary>
public class CornerAnalysis
{
    public int CornerNumber { get; set; }
    public float AverageTime { get; set; }
    public float BestTime { get; set; }
    public float WorstTime { get; set; }
    public float TimeVariance { get; set; }
    public float TimeLostVsBest { get; set; }     // How much slower than theoretical best
    
    // Brake analysis
    public float AverageBrakePoint { get; set; }
    public float BrakePointVariance { get; set; }
    public float OptimalBrakePoint { get; set; }  // From best lap
    public float BrakePointDelta { get; set; }    // How early/late vs optimal
    
    // Technique suggestions
    public string PrimaryIssue { get; set; } = "";
    public string Suggestion { get; set; } = "";
    public List<string> ScreenshotIds { get; set; } = new();

    // Gear analysis (vs best lap)
    public int BestLapApexGear { get; set; }      // Apex gear from fastest pass
    public bool GearMismatch { get; set; }         // Current avg gear differs from best
    public string GearAdvice { get; set; } = "";   // Computed gear suggestion

    // Speed comparison (vs best lap)
    public float BestLapEntrySpeed { get; set; }
    public float BestLapMinSpeed { get; set; }
    public float BestLapExitSpeed { get; set; }
    public float ExitSpeedDeltaVsBest { get; set; } // Avg exit speed minus best exit speed
    public float ExitSpeedTrend { get; set; }       // Positive = improving over recent laps
}
