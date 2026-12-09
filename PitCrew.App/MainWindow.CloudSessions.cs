using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

public partial class MainWindow
{
    private readonly object _cloudStoreGate = new();
    private readonly SemaphoreSlim _cloudDownloads = new(1, 1);
    private CloudSessionCache CloudCache => new(_localStore, _apiClient, _cloudStoreGate, _cloudDownloads);

    private async Task<bool> EnsureCloudSessionAsync(int serverId, CancellationToken profile)
    {
        try
        {
            if (_localStore.LocalSessionIdForServer(serverId) is not int localId)
            {
                await CloudCache.RefreshIndexAsync(profile);
                profile.ThrowIfCancellationRequested();
                if (_localStore.LocalSessionIdForServer(serverId) is not int refreshed) return false;
                localId = refreshed;
            }
            await CloudCache.EnsureSessionAsync(localId, p => ShowChat(L.Get("ui.sync.cache_progress", p.CompletedSessions, p.ReceivedFrames)), profile);
            profile.ThrowIfCancellationRequested();
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception)
        {
            if (!profile.IsCancellationRequested && !_closing) ShowChat(L.Get("ui.sync.download_failed"));
            return false;
        }
    }

    /// <summary>
    /// A lap's trace: from this PC's copy of the session when it is the player's own, else from the server. Another driver's
    /// session has no local copy: from 4 November 2026 such a pick loaded nothing, and the comparison kept showing the
    /// player's own lap (15 November 2026, "it just showed the same data twice").
    /// </summary>
    private async Task<(List<CircuitTopViewRenderer.LapPoint> Points, double Time)> CachedLapAsync(int sessionId, string spec, CancellationToken profile)
    {
        int localId = sessionId;
        if (_apiClient.IsLoggedIn && !_dashboardUsesLocalSessions)
        {
            if (_localStore.LocalSessionIdForServer(sessionId) is null || !await EnsureCloudSessionAsync(sessionId, profile)
                || _localStore.LocalSessionIdForServer(sessionId) is not int mapped)
                return await ServerLapAsync(sessionId, spec);
            localId = mapped;
        }
        profile.ThrowIfCancellationRequested();
        var laps = _localStore.GetLapTimesForSession(localId);
        var lap = spec == "best" ? laps.Where(l => l.Valid && l.LapTime > 0).OrderBy(l => l.LapTime).FirstOrDefault()
            : int.TryParse(spec, out var number) ? laps.FirstOrDefault(l => l.LapNumber == number) : null;
        if (lap == null) return ([], 0);
        return (ConvertLocalLapPoints(_localStore.GetLapPositionsLocal(localId, lap.LapNumber, lap.LapTime)), lap.LapTime);
    }

    /// <summary>A lap's trace as the server has it (/api/telemetry/&lt;id&gt;/lap/&lt;n&gt;/positions; any driver's session).</summary>
    private async Task<(List<CircuitTopViewRenderer.LapPoint> Points, double Time)> ServerLapAsync(int sessionId, string spec)
    {
        var resp = await _apiClient.GetLapPositionsAsync(sessionId, spec);
        if (resp is not { } json || !json.TryGetProperty("points", out var pts) || pts.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            LogAction("LapLoad", $"server {sessionId}:{spec}: nothing");
            return ([], 0);
        }
        double time = json.TryGetProperty("lap_time", out var lt) && lt.ValueKind == System.Text.Json.JsonValueKind.Number ? lt.GetDouble() : 0;
        var points = ParseLapPoints(pts);
        LogAction("LapLoad", $"server {sessionId}:{spec}: {points.Count} points, {time:F3} s");
        return (points, time);
    }

    private async void DownloadOffline_Click(object sender, RoutedEventArgs e)
    {
        if (_accountActionBusy || _profileSwitching || !_apiClient.IsLoggedIn) return;
        using var lease = _profileSync.TryBegin();
        if (lease == null) { ShowChat(L.Get("ui.sync.already_running")); return; }
        var button = (Button)sender;
        _syncInProgress = true; button.IsEnabled = false;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
        _offlineDownloadCancellation = operation;
        OfflineDownloadCancel.Visibility = Visibility.Visible;
        try
        {
            await CloudCache.RefreshIndexAsync(operation.Token);
            await CloudCache.DownloadAllAsync(p => ShowChat(L.Get("ui.sync.cache_progress", p.CompletedSessions, p.ReceivedFrames)), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            ShowChat(L.Get("ui.sync.offline_ready"));
        }
        catch (OperationCanceledException) { if (!lease.Token.IsCancellationRequested) ShowChat(L.Get("ui.sync.cancelled")); }
        catch (Exception) { if (!lease.Token.IsCancellationRequested && !_closing) ShowChat(L.Get("ui.sync.download_failed")); }
        finally
        {
            _offlineDownloadCancellation = null; _syncInProgress = false;
            if (!_closing) { button.IsEnabled = true; OfflineDownloadCancel.Visibility = Visibility.Collapsed; }
        }
    }
    private CancellationTokenSource? _offlineDownloadCancellation;
    private void CancelOfflineDownload_Click(object sender, RoutedEventArgs e) => _offlineDownloadCancellation?.Cancel();
}
