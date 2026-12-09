using System.Data.SQLite;
using System.Text.Json;

namespace PitCrewSharp.Services;

public sealed record TelemetryUploadBatch(int ServerId, string Key, IReadOnlyList<int> RowIds, string Json);

public partial class LocalTelemetryStore
{
    public List<(int LocalId, int ServerId)> GetReadyUploadCompletions()
    {
        var result = new List<(int, int)>();
        using var query = new SQLiteCommand(@"SELECT s.id, s.server_id FROM sessions s
            WHERE s.upload_completion_pending = 1 AND s.synced = 1 AND s.server_id > 0 AND s.ended_at IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM telemetry t WHERE t.session_id = s.id AND t.synced = 0)
              AND NOT EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.synced = 0)
              AND NOT EXISTS (SELECT 1 FROM corner_passes c WHERE c.session_id = s.id AND c.synced = 0)
              AND NOT EXISTS (SELECT 1 FROM pending_telemetry_batches b WHERE b.session_id = s.id)", _connection);
        using var rows = query.ExecuteReader();
        while (rows.Read()) result.Add((rows.GetInt32(0), rows.GetInt32(1)));
        return result;
    }

    public void MarkUploadCompletionSent(int localId, int serverId)
    {
        using var query = new SQLiteCommand("UPDATE sessions SET upload_completion_pending = 0 "
            + "WHERE id = @id AND server_id = @server", _connection);
        query.Parameters.AddWithValue("@id", localId); query.Parameters.AddWithValue("@server", serverId);
        query.ExecuteNonQuery();
    }

    public bool HasPendingTelemetryBatches()
    {
        using var query = new SQLiteCommand("SELECT EXISTS(SELECT 1 FROM pending_telemetry_batches)", _connection);
        return Convert.ToInt32(query.ExecuteScalar()) != 0;
    }

    /// <summary>Persist the exact wire payload before sending it. Retention or a restart cannot reshape a retry.</summary>
    public TelemetryUploadBatch? GetTelemetryUploadBatch(int localId, int serverId, int limit,
        Func<int, List<SyncTelemetry>, TelemetryUploadBatch> prepare)
    {
        bool stale = false;
        using (var read = new SQLiteCommand("SELECT server_id, client_batch_id, row_ids, payload_json "
            + "FROM pending_telemetry_batches WHERE session_id = @id", _connection))
        {
            read.Parameters.AddWithValue("@id", localId);
            using var row = read.ExecuteReader();
            if (row.Read())
            {
                stale = row.GetInt32(0) != serverId;
                if (!stale) return new TelemetryUploadBatch(serverId, row.GetString(1),
                    JsonSerializer.Deserialize<int[]>(row.GetString(2))!, row.GetString(3));
            }
        }
        if (stale)
        {
            using var clear = new SQLiteCommand("DELETE FROM pending_telemetry_batches WHERE session_id = @id", _connection);
            clear.Parameters.AddWithValue("@id", localId); clear.ExecuteNonQuery();
            AppLog.Sync.Append($"Discarded outdated telemetry snapshot for local session {localId}{Environment.NewLine}");
        }
        var frames = GetUnsyncedTelemetry(localId, limit);
        if (frames.Count == 0) return null;
        var batch = prepare(serverId, frames);
        using var insert = new SQLiteCommand("INSERT INTO pending_telemetry_batches "
            + "(session_id, server_id, client_batch_id, row_ids, payload_json) VALUES (@id, @server, @key, @rows, @json)", _connection);
        insert.Parameters.AddWithValue("@id", localId);
        insert.Parameters.AddWithValue("@server", serverId);
        insert.Parameters.AddWithValue("@key", batch.Key);
        insert.Parameters.AddWithValue("@rows", JsonSerializer.Serialize(batch.RowIds));
        insert.Parameters.AddWithValue("@json", batch.Json);
        insert.ExecuteNonQuery();
        return batch;
    }

    public void CompleteTelemetryUploadBatch(int localId, TelemetryUploadBatch batch)
    {
        using var transaction = _connection!.BeginTransaction();
        using (var pending = new SQLiteCommand("SELECT COUNT(*) FROM pending_telemetry_batches "
            + "WHERE session_id = @id AND server_id = @server AND client_batch_id = @key", _connection))
        {
            pending.Parameters.AddWithValue("@id", localId);
            pending.Parameters.AddWithValue("@server", batch.ServerId);
            pending.Parameters.AddWithValue("@key", batch.Key);
            if (Convert.ToInt32(pending.ExecuteScalar()) != 1)
                throw new InvalidOperationException("The acknowledged batch is no longer pending in this profile");
        }
        using (var mark = new SQLiteCommand("UPDATE telemetry SET synced = 1 WHERE session_id = @id AND id IN ("
            + string.Join(",", batch.RowIds.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture))) + ")", _connection))
        {
            mark.Parameters.AddWithValue("@id", localId); mark.ExecuteNonQuery();
        }
        using (var clear = new SQLiteCommand("DELETE FROM pending_telemetry_batches WHERE session_id = @id AND client_batch_id = @key", _connection))
        {
            clear.Parameters.AddWithValue("@id", localId); clear.Parameters.AddWithValue("@key", batch.Key); clear.ExecuteNonQuery();
        }
        using (var completion = new SQLiteCommand("UPDATE sessions SET upload_completion_pending = 1 WHERE id = @id", _connection))
        {
            completion.Parameters.AddWithValue("@id", localId); completion.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
