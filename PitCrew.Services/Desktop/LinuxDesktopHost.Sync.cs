using System.Text.Json;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed record DesktopSyncResult(int UploadedSessions, int UploadedFrames, int UploadedLaps,
    int DownloadedSessions, int DownloadedFrames, IReadOnlyList<string> Errors, bool AlreadyRunning = false, bool CurrentWaits = false);

public enum DesktopSyncStage { Idle, Uploading, Index, Downloading, Complete, Cancelled, Failed }
public sealed record DesktopSyncProgress(DesktopSyncStage Stage, int UploadedSessions, int UploadedFrames, int DownloadedSessions, int DownloadedFrames)
{
    public bool IsRunning => Stage is DesktopSyncStage.Uploading or DesktopSyncStage.Index or DesktopSyncStage.Downloading;
}

public sealed partial class LinuxDesktopHost
{
    private DesktopSyncProgress _syncProgress = new(DesktopSyncStage.Idle, 0, 0, 0, 0);
    private CancellationToken _syncProgressProfile;
    private CancellationTokenSource? _activeSyncCancellation;
    public DesktopSyncProgress SyncProgress
    {
        get { lock (_state) return _syncProgressProfile == ProfileToken ? _syncProgress : new(DesktopSyncStage.Idle, 0, 0, 0, 0); }
    }
    public int IncompleteDownloads { get { lock (_state) return Store.GetIncompleteDownloadCount(); } }
    public void CancelSynchronization()
    {
        CancellationTokenSource? operation;
        lock (_state) operation = _syncProgressProfile == ProfileToken ? _activeSyncCancellation : null;
        try { operation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private readonly SemaphoreSlim _cloudDownloads = new(1, 1);
    public async Task EnsureSessionTelemetryAsync(int localId, CancellationToken cancellationToken = default)
    {
        CloudSessionCache cache; CancellationToken profile;
        lock (_state) { profile = ProfileToken; cache = new(Store, _api, _state, _cloudDownloads); }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(profile, cancellationToken, _lifetime.Token);
        await cache.EnsureSessionAsync(localId, null, linked.Token);
    }

    public async Task<DesktopSyncResult> SynchronizeAsync(CancellationToken cancellationToken = default, bool downloadAllTelemetry = false)
    {
        ProfileSyncGate.Lease? acquired; PitCrewApiClient api;
        lock (_state) { if (_disposed) return new(0, 0, 0, 0, 0, []); acquired = _sync.TryBegin(); api = _api; }
        using var lease = acquired;
        if (lease == null) return new(0, 0, 0, 0, 0, [], AlreadyRunning: true);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, cancellationToken, _lifetime.Token);
        var token = linked.Token;
        if (!api.IsLoggedIn || OfflineMode) return new(0, 0, 0, 0, 0, [L.Get("ui.sync.login_first")]);
        var errors = new List<string>();
        int uploaded = 0, frames = 0, laps = 0, downloaded = 0, received = 0;
        bool currentWaits = false;
        var stage = DesktopSyncStage.Uploading;
        lock (_state) { _syncProgressProfile = lease.Token; _activeSyncCancellation = linked; }
        void Publish()
        {
            lock (_state)
            {
                if (_syncProgressProfile != lease.Token || !ReferenceEquals(api, _api)) return;
                _syncProgress = new(stage, uploaded, frames, downloaded, received);
            }
            Notify();
        }
        Publish();
        T Read<T>(Func<T> action) { lock (_state) { token.ThrowIfCancellationRequested(); return action(); } }
        void Write(Action action) { lock (_state) { token.ThrowIfCancellationRequested(); action(); } }
        void Ack(Action action)
        {
            lock (_state)
            {
                lease.Token.ThrowIfCancellationRequested(); _lifetime.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(api, _api)) throw new OperationCanceledException(lease.Token);
                action();
            }
        }
        try
        {
            foreach (var session in Read(Store.GetUnsyncedSessions))
            {
                if (Read(() => Store.CurrentSessionId == session.LocalId)) { currentWaits = true; continue; }
                var serverId = Read(() => Store.GetServerSessionId(session.LocalId));
                if (serverId <= 0)
                {
                    var created = await api.SyncSessionAsync(session, [], [], token);
                    token.ThrowIfCancellationRequested();
                    if (created.Error == PitCrewApiClient.SessionDeleted)
                    { Write(() => Store.ForgetServerCopy(session.LocalId)); continue; }   // deleted on the website: kept here only
                    if (!created.Success) { errors.Add(created.Error ?? L.Get("ui.account.login_failed")); continue; }
                    serverId = created.ServerSessionId;
                    Write(() => Store.StoreServerSessionId(session.LocalId, serverId));
                }
                if (await UploadFrames(session.LocalId, serverId)) { uploaded++; Publish(); }
            }
            foreach (var (localId, serverId, _) in Read(Store.GetPartialSyncedSessions))
            {
                if (Read(() => Store.CurrentSessionId == localId)) { currentWaits = true; continue; }
                await UploadFrames(localId, serverId);
            }
            foreach (var (localId, serverId, _) in Read(Store.GetSessionsWithUnsyncedLapTimes))
            {
                if (Read(() => Store.CurrentSessionId == localId)) { currentWaits = true; continue; }
                foreach (var lap in Read(() => Store.GetUnsyncedLapTimes(localId)))
                {
                    if (await api.SendLapTimeAsync(serverId, lap))
                    { Ack(() => Store.MarkLapTimesSynced([lap.LocalId])); laps++; }
                    token.ThrowIfCancellationRequested();
                    // Deleted on the website: its laps stay here and are not retried
                    if (api.WasDeletedOnServer(serverId)) { Write(() => Store.ForgetServerCopy(localId)); break; }
                }
            }
            foreach (var (localId, serverId, _) in Read(Store.GetSessionsWithUnsyncedCornerPasses))
            {
                if (Read(() => Store.CurrentSessionId == localId)) { currentWaits = true; continue; }
                while (true)
                {
                    var passes = Read(() => Store.GetUnsyncedCornerPasses(localId, 100));
                    if (passes.Count == 0) break;
                    var outcome = await api.SendCornerPassesAsync(serverId, passes.Select(p => p.Pass).ToList());
                    if (outcome == PitCrewApiClient.CornerUpload.Failed) { token.ThrowIfCancellationRequested(); break; }
                    Ack(() => Store.MarkCornerPassesSynced(passes.Select(p => p.LocalId).ToList()));
                    token.ThrowIfCancellationRequested();
                }
            }
            foreach (var (localId, serverId) in Read(Store.GetReadyUploadCompletions))
            {
                if (await api.CompleteSessionUploadAsync(serverId, token))
                    Ack(() => Store.MarkUploadCompletionSent(localId, serverId));
                token.ThrowIfCancellationRequested();
            }
            foreach (var session in Read(Store.GetAllSessions))
            {
                if (Read(() => Store.CurrentSessionId == session.Id)) continue;
                var serverId = Read(() => Store.GetServerSessionId(session.Id));
                if (serverId <= 0 || Read(() => _cornerCoachSent.Contains(serverId) || Store.GetCoachSetting("ui_linux_corner_v1_" + serverId) == "sent")) continue;
                var path = Read(Store.GetDatabasePath);
                var payload = await Task.Run(() =>
                {
                    using var read = LocalTelemetryStore.OpenForReading(path);
                    return CornerCoachPayload.Build(read, session.Id);
                }, token);
                token.ThrowIfCancellationRequested();
                if (payload != null)
                {
                    var (ok, _) = await api.PostJsonAsync($"/api/session/{serverId}/corner-coach", payload);
                    if (ok) Ack(() => { _cornerCoachSent.Add(serverId); Store.SaveCoachSetting("ui_linux_corner_v1_" + serverId, "sent"); });
                    token.ThrowIfCancellationRequested();
                }
                else Write(() => _cornerCoachSent.Add(serverId));
            }
            foreach (var (key, value) in Read(Store.GetUnsyncedCoachSettings))
            {
                if (!key.EndsWith("_system_prompt", StringComparison.Ordinal)) continue;
                if (await api.SaveCoachPromptAsync(key[..^"_system_prompt".Length], value))
                    Write(() => { if (Store.GetCoachSetting(key) == value) Store.MarkCoachSettingsSynced([key]); });
                token.ThrowIfCancellationRequested();
            }
            await _modes.UploadPendingAsync(token);
            await api.RunAnalysisAllAsync();
            token.ThrowIfCancellationRequested();

            stage = DesktopSyncStage.Index; Publish();
            CloudSessionCache cache;
            lock (_state) cache = new(Store, api, _state, _cloudDownloads);
            downloaded = await cache.RefreshIndexAsync(token, count => { downloaded = count; Publish(); }); Publish();
            if (downloadAllTelemetry)
            {
                stage = DesktopSyncStage.Downloading; Publish();
                await cache.DownloadAllAsync(p => { received = p.ReceivedFrames; Publish(); }, token);
            }

        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) when (token.IsCancellationRequested) { token.ThrowIfCancellationRequested(); throw; }
        catch (Exception error) { errors.Add(LogRedactor.RedactSecrets(error.Message)); }
        finally
        {
            stage = token.IsCancellationRequested ? DesktopSyncStage.Cancelled : errors.Count > 0 ? DesktopSyncStage.Failed : DesktopSyncStage.Complete;
            lock (_state) { if (ReferenceEquals(_activeSyncCancellation, linked)) _activeSyncCancellation = null; }
            Publish();
        }
        return new(uploaded, frames, laps, downloaded, received, errors, CurrentWaits: currentWaits);

        async Task<bool> UploadFrames(int localId, int serverId)
        {
            while (true)
            {
                var batch = Read(() => Store.GetTelemetryUploadBatch(localId, serverId, PitCrewApiClient.TelemetryBatchSize,
                    api.PrepareTelemetryBatch));
                if (batch == null) break;
                if (!await api.SendPreparedTelemetryBatchAsync(batch, token))
                {
                    // Deleted on the website during the upload: kept here only, not retried
                    if (api.WasDeletedOnServer(serverId)) { Write(() => Store.ForgetServerCopy(localId)); return false; }
                    errors.Add(L.Get("ui.sync.batch_failed", localId)); return false;
                }
                Write(() => Store.CompleteTelemetryUploadBatch(localId, batch));
                frames += batch.RowIds.Count; Publish();
            }
            Write(() => Store.MarkSessionSynced(localId, serverId));
            return true;
        }
    }
}
