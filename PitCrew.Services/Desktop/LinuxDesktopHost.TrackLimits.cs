using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private DesktopTrackLimits? _trackLimitsSource;
    private DesktopTrackLimits _trackLimits => _trackLimitsSource ??= new(
        (string track, string? layout, string car, out TrackLimitTelemetry? snapshot) => _modes.TryGetAcTrackLimits(track, layout, car, out snapshot),
        Log, OfflineMode ? () => null : null);

    /// <summary>Called with _state held, before the recording and the coaches see the frame.</summary>
    private void EnrichTrackLimits(TelemetryData? frame, string game) => _trackLimits.Enrich(frame, game, Engine.ReplayViewingOverride);

    public TrackLimitsReport TrackLimitsNow()
    {
        lock (_state) return TrackLimitsReport.Build(_currentGame, _trackLimits.Frame, Engine.ReplayViewingOverride ? "" : _trackLimits.GeometryState(_currentGame));
    }
}
