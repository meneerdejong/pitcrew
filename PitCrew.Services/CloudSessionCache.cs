using System.Text.Json;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

public sealed record CloudDownloadProgress(int CompletedSessions, int ReceivedFrames);

/// <summary>Shared Windows/Linux policy: sync the small index and laps; cache samples only on explicit demand.</summary>
public sealed class CloudSessionCache(LocalTelemetryStore store, PitCrewApiClient api, object storeGate, SemaphoreSlim downloads)
{
    private T Read<T>(CancellationToken token, Func<T> read)
    { lock (storeGate) { token.ThrowIfCancellationRequested(); return read(); } }
    private void Write(CancellationToken token, Action write)
    { lock (storeGate) { token.ThrowIfCancellationRequested(); write(); } }

    public async Task<int> RefreshIndexAsync(CancellationToken token, Action<int>? progress = null)
    {
        var response = await api.PullSessionsAsync(token);
        token.ThrowIfCancellationRequested();
        if (response is not { } body || !body.TryGetProperty("sessions", out var sessions) || sessions.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException(L.Get("ui.sync.download_failed"));
        int count = 0;
        foreach (var session in sessions.EnumerateArray())
        {
            int localId = Read(token, () => store.RefreshCloudSessionMetadata(session));
            if (localId <= 0) continue; // Locally recorded/legacy data is never replaced by a cloud copy.
            var laps = await api.PullLapTimesAsync(session.GetProperty("id").GetInt32(), token);
            token.ThrowIfCancellationRequested();
            if (laps is not { } lapBody || !lapBody.TryGetProperty("laps", out var array) || array.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException(L.Get("ui.sync.download_failed"));
            Write(token, () => store.InsertPulledLapTimes(localId, array, replaceExisting: true));
            count++; progress?.Invoke(count);
        }
        return count;
    }

    public async Task EnsureSessionAsync(int localId, Action<CloudDownloadProgress>? progress, CancellationToken token)
    {
        await downloads.WaitAsync(token);
        try
        {
            var state = Read(token, () => store.GetCloudDownloadState(localId));
            if (!state.Managed || state.Complete) return;
            if (!api.IsLoggedIn) throw new InvalidOperationException(L.Get("ui.sync.login_first"));
            // Reuse cursor-repair safety for old offset-only partial downloads, only when the session is opened.
            var metadata = JsonSerializer.SerializeToElement(new { id = state.ServerId });
            var cursor = Read(token, () => store.PrepareSessionPull(metadata));
            int offset = cursor.Offset, received = 0;
            long? afterId = cursor.AfterId ?? (offset == 0 ? 0 : null);
            while (true)
            {
                var response = await api.PullTelemetryAsync(state.ServerId, offset, 1000, token, afterId);
                token.ThrowIfCancellationRequested();
                if (response is not { } body || !body.TryGetProperty("telemetry", out var array) || array.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException(L.Get("ui.sync.download_failed"));
                int count = array.GetArrayLength();
                afterId = body.TryGetProperty("next_after_id", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt64() : null;
                bool more = body.TryGetProperty("has_more", out var hasMore) && hasMore.GetBoolean();
                if (more && (count == 0 || (afterId.HasValue && afterId <= cursor.AfterId)))
                    throw new InvalidOperationException(L.Get("ui.sync.download_failed"));
                Write(token, () => store.InsertPulledTelemetry(localId, array, offset, afterId));
                offset += count; received += count;
                progress?.Invoke(new(0, received));
                cursor = (localId, offset, false, afterId);
                if (!more) break;
            }
            var laps = await api.PullLapTimesAsync(state.ServerId, token);
            token.ThrowIfCancellationRequested();
            if (laps is not { } lapBody || !lapBody.TryGetProperty("laps", out var lapArray) || lapArray.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException(L.Get("ui.sync.download_failed"));
            Write(token, () => store.InsertPulledLapTimes(localId, lapArray, completePull: true));
            progress?.Invoke(new(1, received));
        }
        finally { downloads.Release(); }
    }

    public async Task DownloadAllAsync(Action<CloudDownloadProgress>? progress, CancellationToken token)
    {
        int completed = 0, frames = 0;
        foreach (int id in Read(token, () => store.GetAllSessions().Select(s => s.Id).ToArray()))
        {
            int currentFrames = 0;
            await EnsureSessionAsync(id, p => { currentFrames = p.ReceivedFrames; progress?.Invoke(new(completed + p.CompletedSessions, frames + currentFrames)); }, token);
            if (currentFrames > 0) completed++;
            frames += currentFrames;
        }
    }
}
