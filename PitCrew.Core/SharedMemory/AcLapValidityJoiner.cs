using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>Source associations only; these values do not establish an atomic physics verdict.</summary>
public sealed record AcLapValidityObservation(bool? CurrentValid, bool? CompletedLapValid);

/// <summary>
/// Joins already freshness/identity-checked CSP observations to the native AC lap count.
/// A seen invalid verdict is retained for that native lap, including CSP's early valid reset.
/// The caller must pass null when CSP is missing/stale, and must not feed live CSP into replay.
/// </summary>
public sealed class AcLapValidityJoiner
{
    private bool _hasNativeLap;
    private string _track = "", _layout = "", _car = "";
    private int _lap;
    private bool _invalidSeen;

    public void Reset()
    {
        _hasNativeLap = false;
        _track = _layout = _car = "";
        _lap = 0;
        _invalidSeen = false;
    }

    public AcLapValidityObservation Apply(TelemetryData frame, TrackLimitTelemetry? csp)
    {
        ArgumentNullException.ThrowIfNull(frame);
        string track = Normalize(frame.TrackName), layout = Normalize(frame.TrackVariation), car = Normalize(frame.CarName);
        if (track.Length == 0 || car.Length == 0 || frame.TrackVariation == null || frame.LapsCompleted < 0)
        {
            Reset();
            return new(null, null);
        }
        bool sameIdentity = _hasNativeLap && Same(track, _track) && Same(layout, _layout) && Same(car, _car);
        // A skipped/reset counter cannot identify the previous observed lap unambiguously.
        bool completedOneLap = sameIdentity && (long)frame.LapsCompleted == (long)_lap + 1;
        if (!sameIdentity || frame.LapsCompleted != _lap) _invalidSeen = false;
        _hasNativeLap = true;
        _track = track;
        _layout = layout;
        _car = car;
        _lap = frame.LapsCompleted;

        bool matches = csp != null && csp.LayoutId != null
            && Same(track, Normalize(csp.TrackId)) && Same(layout, Normalize(csp.LayoutId))
            && Same(car, Normalize(csp.CarId))
            && Channel(csp, "ac.csp.lap_count") is double count
            && count == Math.Truncate(count) && count == _lap;
        bool? current = matches ? csp!.LapValid : null;
        if (current == false) _invalidSeen = true;
        if (_invalidSeen) current = false; // neither true nor unknown clears a witnessed invalid lap
        bool? completed = completedOneLap && matches
            ? BooleanChannel(csp!, "ac.csp.last_lap_valid") : null;
        return new(current, completed);
    }

    private static double? Channel(TrackLimitTelemetry data, string name) =>
        data.Channels != null && data.Channels.TryGetValue(name, out double value) && double.IsFinite(value) ? value : null;

    private static bool? BooleanChannel(TrackLimitTelemetry data, string name) =>
        Channel(data, name) switch { 0 => false, 1 => true, _ => null };

    private static string Normalize(string? id) => id?.Trim(' ', '\t', '\r', '\n', '\0') ?? "";
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
