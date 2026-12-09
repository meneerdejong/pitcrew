namespace PitCrewSharp.Core.Models;

/// <summary>
/// Native replay evidence, independent of the live player's identity. Nulls mean unavailable, never normal-speed playback
/// or the player's car. A user may explicitly select replay viewing for a feed without a native replay flag.
/// </summary>
public sealed record ReplayTelemetry
{
    public bool? Active { get; init; }
    public double? PositionSeconds { get; init; }
    public float? PlaybackSpeed { get; init; }
    public string FocusId { get; init; } = "";
    public string TimelineId { get; init; } = "";
    public float[]? FocusWorldPosition { get; init; }
    public double? FocusDistanceMeters { get; init; }
    public bool VehicleTelemetryAvailable { get; init; }
    public bool InputsAvailable { get; init; }
    public bool WheelTelemetryAvailable { get; init; }
    public bool FieldAvailable { get; init; }
    public bool WeatherAvailable { get; init; }
    public bool RaceClockAvailable { get; init; }
}
