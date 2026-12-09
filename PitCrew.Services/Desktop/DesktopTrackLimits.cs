using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.TrackLimits;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Attaches the optional track-limit observations to a frame, before diagnostics, coaching and the recording see it, as Windows' MainWindow.TrackLimits does.</summary>
public sealed class DesktopTrackLimits : IDisposable
{
    public delegate bool AcSnapshot(string track, string? layout, string car, out TrackLimitTelemetry? snapshot);

    private const long FreshMilliseconds = 2500;
    private readonly Ams2TrackGeometryService _geometry;
    private readonly AcLapValidityJoiner _acLapValidity = new();
    private readonly AcSnapshot _ac;
    private readonly Func<long> _now;
    private readonly Action<string> _log;
    private TelemetryData? _frame;
    private long _frameAt;
    private DateTime _errorAt;

    public DesktopTrackLimits(AcSnapshot ac, Action<string> log, Func<string?>? findInstall = null, Func<long>? now = null)
    {
        _ac = ac; _log = log; _geometry = new Ams2TrackGeometryService(findInstall); _now = now ?? (() => Environment.TickCount64);
    }

    /// <summary>The frame the measurements window may show: none when it is older than a read gap.</summary>
    public TelemetryData? Frame => _now() - _frameAt < FreshMilliseconds ? _frame : null;
    public string GeometryState(string game) => game == "AMS2" ? _geometry.Status.ToString() : "";

    public void Enrich(TelemetryData? data, string game, bool replayViewing)
    {
        _frame = data;
        _frameAt = _now();
        if (data == null) return; // a transient read gap must not clear an observed invalid lap
        if (replayViewing || data.Replay?.Active == true) { data.TrackLimits = null; _frame = null; return; }
        if (game != "AC") _acLapValidity.Reset();
        if (data.GameState != GameState.IngamePlaying)
        {
            if (data.GameState is GameState.FrontEnd or GameState.Exited) _acLapValidity.Reset();
            data.TrackLimits = null;
            _frame = null;
            return;
        }
        try
        {
            if (game == "AC") EnrichAc(data);
            else if (game == "AMS2")
            {
                data.TrackLimits = Observation(data, "AMS2.sharedmemory");
                data.TrackLimits.LapValid = !data.LapInvalidated;
                data.TrackLimits.Channels["ams2.crash_state"] = data.CrashState;
                for (int i = 0; i < Math.Min(4, data.Terrain.Length); i++)
                    data.TrackLimits.Channels[$"ams2.terrain_w{i}"] = data.Terrain[i];
                data.TrackLimits.Channels["ams2.build"] = data.BuildVersion;
                if (!data.ViewingOtherCar) _geometry.Enrich(data);
            }
            else if (game == "ACE")
            {
                data.TrackLimits ??= Observation(data, "ACE.sharedmemory");
                data.TrackLimits.LapValid = !data.LapInvalidated;
                // The legacy tyre-out field stays zero even off-track; deliberately leave it unknown.
            }
            else if (game == "ACR") data.TrackLimits ??= Observation(data, "ACR.sharedmemory"); // CurveCut/OutOfTrack policy names are not live verdicts.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or ArgumentException or KeyNotFoundException)
        {
            if (DateTime.UtcNow - _errorAt <= TimeSpan.FromSeconds(30)) return;
            _errorAt = DateTime.UtcNow;
            _log("TrackMeasurements: " + error.GetType().Name + ": " + error.Message);
        }
    }

    private void EnrichAc(TelemetryData data)
    {
        TrackLimitTelemetry? csp = null;
        if (!data.ViewingOtherCar && _ac(data.TrackName, data.TrackVariation, data.CarName, out var snapshot) && snapshot != null)
        {
            csp = snapshot;
            data.TrackLimits = csp;
        }
        else
        {
            data.TrackLimits = Observation(data, "AC.sharedmemory");
            data.TrackLimits.WheelsOutside = data.TyresOut is >= 0 and <= 4 ? data.TyresOut : null;
        }
        var validity = _acLapValidity.Apply(data, csp);
        data.LapInvalidated = validity.CurrentValid == false;
        data.LapValidityKnown = validity.CurrentValid.HasValue;
        data.PreviousLapValid = validity.CompletedLapValid;
        data.TrackLimits!.JoinedLapValidityKnown = data.LapValidityKnown;
        data.TrackLimits.JoinedPreviousLapValid = data.PreviousLapValid;
    }

    private static TrackLimitTelemetry Observation(TelemetryData data, string source) => new()
    {
        Source = source, ObservedAtUtc = data.Timestamp, SourceSequence = data.SequenceNumber,
        SourceVersion = data.Version > 0 ? "memory:" + data.Version : "",
        TrackId = data.TrackName, LayoutId = data.TrackVariation, CarId = data.CarName
    };

    public void Dispose() { _frame = null; _geometry.Dispose(); }
}
