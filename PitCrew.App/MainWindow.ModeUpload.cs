using System;
using System.Threading.Tasks;

namespace PitCrewSharp.App;

/// <summary>
/// Destruction runs and rally stages to the server, for the leaderboards (0.8.4; drift runs go the same way in
/// MainWindow.Drift.cs). Fails quietly: what is not sent stays unsynced and the next run or sync tries again.
/// </summary>
public partial class MainWindow
{
    private bool _modeUploadRunning;

    private async Task UploadModeRunsAsync()
    {
        if (_profileSwitching || _modeUploadRunning || !_apiClient.IsLoggedIn) return;
        _modeUploadRunning = true;
        var profileToken = _profileSync.ProfileToken;
        try
        {
            foreach (var run in _localStore.GetUnsyncedDestructionRuns())
            {
                var (ok, _) = await _apiClient.PostJsonAsync("/api/destruction/runs", run.ToUploadPayload());
                profileToken.ThrowIfCancellationRequested();
                if (!ok) { SyncLog($"DESTRUCTION RUN UPLOAD FAILED: {run.ExternalRef}"); continue; }
                _localStore.MarkDestructionRunSynced(run.ExternalRef);
                SyncLog($"DESTRUCTION RUN UPLOADED: {run.ExternalRef} ({run.DestructionPoints + run.StylePoints:F0})");
            }
            foreach (var stage in _localStore.GetUnsyncedRallyStages())
            {
                var (ok, _) = await _apiClient.PostJsonAsync("/api/rally/stages", stage.ToUploadPayload());
                profileToken.ThrowIfCancellationRequested();
                if (!ok) { SyncLog($"RALLY STAGE UPLOAD FAILED: {stage.ExternalRef}"); continue; }
                _localStore.MarkRallyStageSynced(stage.ExternalRef);
                SyncLog($"RALLY STAGE UPLOADED: {stage.ExternalRef} ({stage.TrackName} {stage.StageTime:F2} s)");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SyncLog($"MODE UPLOAD ERROR: {ex.Message}");
        }
        finally
        {
            _modeUploadRunning = false;
        }
    }
}
