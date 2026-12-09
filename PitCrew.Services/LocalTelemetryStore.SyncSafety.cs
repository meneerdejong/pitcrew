using System.Data.SQLite;
using System.Text.Json;

namespace PitCrewSharp.Services;

public partial class LocalTelemetryStore
{
    private void EnsureClientSessionIds()
    {
        using var missing = new SQLiteCommand("SELECT COUNT(*) FROM sessions WHERE client_session_id IS NULL OR client_session_id = ''", _connection);
        if (Convert.ToInt64(missing.ExecuteScalar()) == 0) return;
        using var cmd = new SQLiteCommand("UPDATE sessions SET client_session_id = lower(hex(randomblob(16))) "
            + "WHERE client_session_id IS NULL OR client_session_id = ''", _connection);
        cmd.ExecuteNonQuery();
    }

    public int GetPullOffset(int localId)
    {
        using var cmd = new SQLiteCommand("SELECT pull_offset FROM sessions WHERE id = @id", _connection);
        cmd.Parameters.AddWithValue("@id", localId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Returns a managed incomplete download. Local/legacy recordings and retained/trimmed sessions are never overwritten.</summary>
    public int GetIncompleteDownloadCount()
    {
        if (_connection == null) return 0;
        using var cmd = new SQLiteCommand("SELECT COUNT(*) FROM sessions WHERE sync_origin='server' AND pull_completed=0 AND telemetry_trimmed_at IS NULL", _connection);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public (int ServerId, bool Managed, bool Complete) GetCloudDownloadState(int localId)
    {
        using var cmd = new SQLiteCommand("SELECT server_id, sync_origin, pull_completed, telemetry_trimmed_at FROM sessions WHERE id=@id", _connection);
        cmd.Parameters.AddWithValue("@id", localId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException(PitCrewSharp.Services.Localization.L.Get("ui.dashboard.select_session"));
        return (reader.IsDBNull(0) ? 0 : reader.GetInt32(0), reader.GetString(1) == "server" && reader.IsDBNull(3), reader.GetInt32(2) != 0);
    }

    /// <summary>Refresh the lightweight index without discarding cached samples or advancing their download cursor.</summary>
    public int RefreshCloudSessionMetadata(JsonElement session)
    {
        int serverId = session.GetProperty("id").GetInt32();
        var localId = LocalSessionIdForServer(serverId);
        if (localId is not int id) return InsertPulledSession(session);
        var state = GetCloudDownloadState(id);
        if (!state.Managed) return 0;
        if (session.TryGetProperty("total_telemetry", out var count) && count.TryGetInt64(out var total))
        {
            using var cmd = new SQLiteCommand("UPDATE sessions SET pull_completed=0 WHERE id=@id AND @total > (SELECT COUNT(*) FROM telemetry WHERE session_id=@id)", _connection);
            cmd.Parameters.AddWithValue("@id", id); cmd.Parameters.AddWithValue("@total", total); cmd.ExecuteNonQuery();
        }
        return id;
    }

    public (int LocalId, int Offset, bool Complete, long? AfterId) PrepareSessionPull(JsonElement server)
    {
        int serverId = server.GetProperty("id").GetInt32();
        int localId = 0, offset = 0;
        bool complete = false, trimmed = false;
        string origin = "legacy";
        long? afterId = null;
        using (var cmd = new SQLiteCommand("SELECT id, pull_offset, pull_completed, telemetry_trimmed_at, sync_origin, pull_after_id "
            + "FROM sessions WHERE server_id = @sid ORDER BY id LIMIT 1", _connection))
        {
            cmd.Parameters.AddWithValue("@sid", serverId);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                localId = reader.GetInt32(0); offset = reader.GetInt32(1);
                complete = reader.GetInt32(2) != 0; trimmed = !reader.IsDBNull(3);
                origin = reader.GetString(4); afterId = reader.IsDBNull(5) ? null : reader.GetInt64(5);
            }
        }
        if (localId == 0) return (InsertPulledSession(server), 0, false, null);
        // Counts cannot establish origin: older servers may contain duplicate rows. Never erase a local/unknown recording.
        if (origin != "server" || trimmed) return (localId, offset, true, afterId);
        if (!complete)
        {
            if (offset > 0 && !afterId.HasValue)
            {
                RestartManagedPull(localId); // An offset-only partial copy cannot be safely resumed across server retention.
                return (localId, 0, false, null);
            }
            return (localId, offset, false, afterId);
        }

        long Count(string table, string suffix = "")
        {
            using var cmd = new SQLiteCommand($"SELECT COUNT(*) FROM {table} WHERE session_id = @id {suffix}", _connection);
            cmd.Parameters.AddWithValue("@id", localId);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        bool missingFrames = server.TryGetProperty("total_telemetry", out var frames) && frames.TryGetInt64(out var n)
            && n > Count("telemetry");
        bool missingLaps = server.TryGetProperty("total_laps", out var laps) && laps.TryGetInt64(out var l)
            && l > Count("lap_times");
        if ((!missingFrames && !missingLaps) || Count("telemetry", "AND synced = 0") != 0
            || Count("lap_times", "AND synced = 0") != 0) return (localId, offset, true, afterId);

        RestartManagedPull(localId);
        return (localId, 0, false, null);
    }
    private void RestartManagedPull(int localId)
    {
        // Only a session explicitly created by the download path can be rebuilt from the server. Local/legacy rows stay intact.
        using var transaction = _connection!.BeginTransaction();
        foreach (var sql in new[] { "DELETE FROM telemetry WHERE session_id = @id AND synced = 1",
            "DELETE FROM lap_times WHERE session_id = @id AND synced = 1",
            "UPDATE sessions SET pull_completed = 0, pull_offset = 0, pull_after_id = NULL WHERE id = @id" })
        {
            using var cmd = new SQLiteCommand(sql, _connection);
            cmd.Parameters.AddWithValue("@id", localId); cmd.ExecuteNonQuery();
        }
        transaction.Commit();
    }

}
