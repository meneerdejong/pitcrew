namespace PitCrewSharp.Core.Models;

/// <summary>
/// Optional, source-labelled observations. Null means unavailable. Surface validity,
/// AI corridors, approximate road edges and the game's verdict are distinct facts.
/// Never infer a legal boundary, penalty or tyre-count rule from missing values.
/// </summary>
public sealed class TrackLimitTelemetry
{
    public string Source { get; set; } = "";
    public string SourceVersion { get; set; } = "";
    public DateTime ObservedAtUtc { get; set; }
    public double? SourceTimeSeconds { get; set; }
    public long? SourceSequence { get; set; }
    public string TrackId { get; set; } = "";
    public string LayoutId { get; set; } = "";
    public string CarId { get; set; } = "";
    public int? WheelsOutside { get; set; }
    public int? AllowedTyresOut { get; set; }
    public bool? PenaltiesEnabled { get; set; }
    public bool? LapValid { get; set; }
    /// <summary>Join metadata, separate from the raw source's LapValid observation.</summary>
    public bool? JoinedLapValidityKnown { get; set; }
    public bool? JoinedPreviousLapValid { get; set; }
    public int? LapCuts { get; set; }
    public int? LastLapCuts { get; set; }
    public int? PenaltyType { get; set; }
    public double? PenaltyParameter { get; set; }
    public double? LimitSteps { get; set; }
    public int? StepsPerPenalty { get; set; }
    public int? StepsPerPoint { get; set; }
    public int? NumPenalties { get; set; }
    public double? PathLateralM { get; set; }
    public double? TrackEdgeM { get; set; }
    public double? AiLeftM { get; set; }
    public double? AiRightM { get; set; }
    public float[]? BodySizeM { get; set; }
    public string GeometrySource { get; set; } = "";
    public string GeometryKind { get; set; } = "";
    public double? GeometryLeftM { get; set; }
    public double? GeometryRightM { get; set; }
    public double? GeometryLateralM { get; set; }
    public int? GeometryFlag { get; set; }
    public WheelTrackTelemetry[] Wheels { get; set; } = [];
    /// <summary>Additional named, finite raw channels; names are protocol identifiers, not a shared unit/enum.</summary>
    public Dictionary<string, double> Channels { get; set; } = new();
}

public sealed class WheelTrackTelemetry
{
    public float[]? ContactPoint { get; set; }
    public float[]? Position { get; set; }
    public float[]? ContactNormal { get; set; }
    public float[]? OutsideDirection { get; set; }
    public double? WidthM { get; set; }
    public double? RadiusM { get; set; }
    public bool? SurfaceValid { get; set; }
    public int? SurfaceSection { get; set; }
    public int? SurfaceOrigin { get; set; }
    public int? SurfaceType { get; set; }
    public string SurfaceName { get; set; } = "";
    public bool? SurfacePitlane { get; set; }
    public double? SurfaceGrip { get; set; }
    public int? ContactMaterialId1 { get; set; }
    public int? ContactMaterialId2 { get; set; }
    public bool? InContact { get; set; }
    public Dictionary<string, double> Channels { get; set; } = new();
}
