using System.Windows;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.TrackLimits;

namespace PitCrewSharp.App;

public partial class MainWindow
{
    private readonly Ams2TrackGeometryService _trackGeometry = new();
    private readonly AcLapValidityJoiner _acLapValidity = new();
#if DEBUG
    private TrackResearchRecorder? _trackResearch;

    private void StartTrackResearch()
    {
        var folder = System.IO.Path.GetDirectoryName(_debugRecorder.OutputPath)!;
        _trackResearch = new TrackResearchRecorder(folder);
        _trackResearch.Failed += message => Dispatcher.BeginInvoke(() =>
        {
            LogAction("TrackResearchFailed", message);
            ShowChat(PitCrewSharp.Services.Localization.L.Get("ui.debug.write_failed", message));
        });
        LogAction("TrackResearchStart", _trackResearch.Path);
    }

    private void StopTrackResearch()
    {
        _trackResearch?.Dispose();
        _trackResearch = null;
    }
#endif
    private TrackLimitsWindow? _trackLimitsWindow;
    private TelemetryData? _trackLimitsFrame;
    private long _trackLimitsFrameAt;
    private DateTime _trackLimitsErrorAt;

    private void TrackLimits_Click(object sender, RoutedEventArgs e)
    {
        if (_trackLimitsWindow != null) { _trackLimitsWindow.Activate(); return; }
        _trackLimitsWindow = new TrackLimitsWindow(() =>
            (_currentGameType, Environment.TickCount64 - _trackLimitsFrameAt < 2500 ? _trackLimitsFrame : null,
                !Replaying && _currentGameType == "AMS2" ? _trackGeometry.Status.ToString() : ""));
        _trackLimitsWindow.Closed += (_, _) => _trackLimitsWindow = null;
        _trackLimitsWindow.Show();
    }

    /// <summary>Attach optional observations before diagnostics, coaching and the recording see the frame.</summary>
    private void EnrichTrackLimits(TelemetryData? data)
    {
        _trackLimitsFrame = data;
        _trackLimitsFrameAt = Environment.TickCount64;
        if (Replaying) { _acLapValidity.Reset(); return; }
        if (data == null) return; // a transient native read gap must not clear an observed invalid lap
        UpdateProximitySource();
        // In a replay the app's replay field; while driving its live field (the other cars: AC's own memory has none)
        if (_currentGameType == "AC" && !_acProximity.TryEnrichReplay(data)) _acProximity.TryEnrichLive(data);
        if (_coachingEngine.ReplayViewingOverride || data.Replay?.Active == true)
        { data.TrackLimits = null; _trackLimitsFrame = null; return; }
        if (_currentGameType != "AC") _acLapValidity.Reset();
        if (data.GameState != GameState.IngamePlaying)
        {
            if (data.GameState is GameState.FrontEnd or GameState.Exited) _acLapValidity.Reset();
            data.TrackLimits = null;
            _trackLimitsFrame = null;
            return;
        }
        try
        {
            UpdateProximitySource();
            if (_currentGameType == "AC")
            {
                TrackLimitTelemetry? csp = null;
                if (data.GameState == GameState.IngamePlaying && !data.ViewingOtherCar &&
                    _acProximity.TryGetTrackLimits(data.TrackName, data.TrackVariation, data.CarName, out var snapshot) && snapshot != null)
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
            else if (_currentGameType == "AMS2")
            {
                data.TrackLimits = Observation(data, "AMS2.sharedmemory");
                data.TrackLimits.LapValid = !data.LapInvalidated;
                data.TrackLimits.Channels["ams2.crash_state"] = data.CrashState;
                for (int i = 0; i < Math.Min(4, data.Terrain.Length); i++)
                    data.TrackLimits.Channels[$"ams2.terrain_w{i}"] = data.Terrain[i];
                data.TrackLimits.Channels["ams2.build"] = data.BuildVersion;
                if (data.GameState == GameState.IngamePlaying && !data.ViewingOtherCar) _trackGeometry.Enrich(data);
            }
            else if (_currentGameType == "ACC")
            {
                data.TrackLimits ??= Observation(data, "ACC.sharedmemory");
                // This is the current-lap verdict, not the independently unavailable completed-lap verdict.
                data.TrackLimits.LapValid = !data.LapInvalidated;
                data.TrackLimits.WheelsOutside = data.TyresOut is >= 0 and <= 4 ? data.TyresOut : null;
            }
            else if (_currentGameType == "ACE")
            {
                data.TrackLimits ??= Observation(data, "ACE.sharedmemory");
                data.TrackLimits.LapValid = !data.LapInvalidated;
                // The legacy tyre-out field stays zero even off-track; deliberately leave it unknown.
            }
            else if (_currentGameType == "ACR")
            {
                data.TrackLimits ??= Observation(data, "ACR.sharedmemory");
                // CurveCut/OutOfTrack policy names are not live verdicts.
            }
        }
        catch (Exception ex)
        {
            if (DateTime.UtcNow - _trackLimitsErrorAt > TimeSpan.FromSeconds(30))
            {
                _trackLimitsErrorAt = DateTime.UtcNow;
                LogAction("TrackMeasurements", ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    private static TrackLimitTelemetry Observation(TelemetryData data, string source) => new()
    {
        Source = source, ObservedAtUtc = data.Timestamp, SourceSequence = data.SequenceNumber,
        SourceVersion = data.Version > 0 ? "memory:" + data.Version : "",
        TrackId = data.TrackName, LayoutId = data.TrackVariation, CarId = data.CarName
    };

    private void CloseTrackMeasurements()
    {
#if DEBUG
        StopTrackResearch();
#endif
        _trackLimitsWindow?.Close();
        _trackLimitsFrame = null;
        _trackGeometry.Dispose();
    }
}
