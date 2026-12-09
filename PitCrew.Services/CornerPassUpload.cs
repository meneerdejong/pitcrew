namespace PitCrewSharp.Services;

/// <summary>
/// The corner detection's passes to the server, as part of the sync (MainWindow.PerformSyncCoreAsync). Saved since March,
/// never sent until 17 October 2026: the server's corner benchmarks and the per-corner summary of its analysis read them.
/// Only sessions already on the server; per session in the order driven, in batches, at most <c>maxBatches</c> a round
/// (the first sync brings the whole backlog: 7,716 passes on the game PC). A batch the server refuses (the session is
/// gone there) is marked too, or it would be offered every sync; one that failed waits for the next sync.
/// </summary>
public static class CornerPassUpload
{
    public static async Task<(int Passes, int Batches)> RunAsync(
        LocalTelemetryStore store,
        Func<int, IReadOnlyList<CornerPassData>, Task<PitCrewApiClient.CornerUpload>> send,
        int maxBatches, Action<string> log, CancellationToken cancellationToken = default)
    {
        int batches = 0, passes = 0;
        foreach (var (localId, serverId, track) in store.GetSessionsWithUnsyncedCornerPasses())
        {
            while (batches < maxBatches)
            {
                var batch = store.GetUnsyncedCornerPasses(localId, PitCrewApiClient.CornerBatchSize);
                if (batch.Count == 0) break;
                batches++;
                cancellationToken.ThrowIfCancellationRequested();
                var result = await send(serverId, batch.Select(b => b.Pass).ToList());
                cancellationToken.ThrowIfCancellationRequested();
                if (result == PitCrewApiClient.CornerUpload.Failed)
                {
                    log($"  Corner passes of session {localId} ({track}) not sent, next sync");
                    return (passes, batches);
                }
                store.MarkCornerPassesSynced(batch.Select(b => b.LocalId).ToList());
                if (result == PitCrewApiClient.CornerUpload.Refused)
                {
                    log($"  Corner passes of session {localId} ({track}) refused by the server (server session {serverId}): not sent again");
                    store.MarkAllCornerPassesSynced(localId);
                    break;
                }
                passes += batch.Count;
            }
            if (batches >= maxBatches) break;
        }
        if (passes > 0) log($"Corner passes sent: {passes} in {batches} batches");
        return (passes, batches);
    }
}
