using PitCrewSharp.Core.Models;
using PitCrewSharp.Services;

namespace PitCrewSharp.App;

public partial class MainWindow
{
    private int _deltaPersonalLoadGeneration = -1;
    private CancellationTokenSource _deltaPersonalSession = new();
    private void StopPersonalDeltaLoading() => _deltaPersonalSession.Cancel();
    private void StartPersonalDeltaLoading() { StopPersonalDeltaLoading(); _deltaPersonalSession.Dispose(); _deltaPersonalSession = new(); }

    /// <summary>Wait for a known layout and length, then load the current profile's saved reference once per session.</summary>
    private async void TryLoadPersonalDelta(TelemetryData frame)
    {
        if (_currentSessionId <= 0 || _deltaPersonalLoadGeneration == _deltaGeneration
            || !LocalTelemetryStore.KnownDeltaCircuit(_memoryReader.GameName, frame.TrackName, frame.TrackVariation, frame.CarName, frame.TrackLength)) return;
        var generation = _deltaPersonalLoadGeneration = _deltaGeneration;
        var token = _profileSync.ProfileToken; var sessionToken = _deltaPersonalSession.Token; var path = _localStore.GetDatabasePath(); var session = _currentSessionId;
        var game = _memoryReader.GameName; var track = frame.TrackName; var variation = frame.TrackVariation;
        var car = frame.CarName; var length = frame.TrackLength;
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, sessionToken);
            var reference = await Task.Run(() =>
            {
                using var store = LocalTelemetryStore.OpenForReading(path);
                return store.GetPersonalBestTrace(game, track, variation, car, length, cancellation.Token);
            }, cancellation.Token);
            if (cancellation.IsCancellationRequested || token != _profileSync.ProfileToken || generation != _deltaGeneration
                || session != _currentSessionId || _localStore.GetDatabasePath() != path) return;
            if (reference != null && (_delta.PersonalBest == null || reference.LapTime < _delta.PersonalBest.LapTime))
            {
                _delta.PersonalBest = reference;
                LogAction("DeltaPersonalBest", $"{FormatTime(reference.LapTime)}, {reference.Count} points");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Delta] Personal reference: {ex.Message}"); }
    }
}
